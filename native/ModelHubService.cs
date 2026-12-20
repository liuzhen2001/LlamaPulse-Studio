using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace LlamaPulseNative
{
    internal sealed class HubDownloadFileSpec
    {
        public string Name;
        public string PathInRepo;
        public string Url;
        public long Size;
        public string Sha256;
        public bool IsMmproj;
    }

    internal sealed class ModelHubService : IDisposable
    {
        private readonly AppStore store;
        private readonly LlamaEngine engine;
        private readonly Action<string, object> broadcastFn;
        private readonly HttpClient directHttp;
        private readonly HttpClient proxyHttp;

        private sealed class QueuedDownloadTask
        {
            public string Id;
            public string Source;
            public string RepoId;
            public string QuantName;
            public List<HubDownloadFileSpec> Files;
            public string ModelsRoot;
        }

        private const int MaxQueueLength = 20;
        private readonly object dlLock = new object();
        private readonly List<QueuedDownloadTask> downloadQueue = new List<QueuedDownloadTask>();
        private CancellationTokenSource activeCts = null;
        private bool isDownloading = false;
        private string lastTaskSource = "";
        private string lastTaskRepoId = "";
        private string lastTaskQuantName = "";
        private List<HubDownloadFileSpec> lastTaskRequestedFiles = null;
        private string lastTaskTargetDir = "";
        private int lastPct = 0;
        private long lastReceivedBytes = 0;
        private long lastTotalBytes = 0;
        private Dictionary<string, object> lastStatus = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "state", "idle" },
            { "pct", 0 },
            { "message", "" }
        };

        private const int MaxApiResponseBytes = 8 * 1024 * 1024;
        private static readonly Regex RepoIdRegex = new Regex(@"^[A-Za-z0-9._-]+/[A-Za-z0-9._-]+$", RegexOptions.Compiled);
        private static readonly Regex ShardRegex = new Regex(@"^(.*)-(\d{5})-of-(\d{5})\.gguf$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public ModelHubService(AppStore store, LlamaEngine engine, Action<string, object> broadcastFn)
        {
            this.store = store;
            this.engine = engine;
            this.broadcastFn = broadcastFn;

            directHttp = CreateHttpClient(false);
            proxyHttp = CreateHttpClient(true);
        }

        private static HttpClient CreateHttpClient(bool useProxy)
        {
            var handler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                AllowAutoRedirect = false,
                UseProxy = useProxy
            };
            var c = new HttpClient(handler);
            c.Timeout = Timeout.InfiniteTimeSpan;
            c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "LlamaPulse-Studio/1.2");
            return c;
        }

        private HttpClient GetClientForSource(string source)
        {
            if (string.Equals(source, "huggingface", StringComparison.OrdinalIgnoreCase))
            {
                return proxyHttp;
            }
            return directHttp;
        }

        private static string NormalizeSource(string source)
        {
            string s = (source ?? "").Trim().ToLowerInvariant();
            if (s == "huggingface" || s == "hf") return "huggingface";
            if (s == "hf-mirror" || s == "hfmirror" || s == "mirror") return "hf-mirror";
            return "modelscope";
        }

        public static bool IsAllowedModelHost(string source, Uri uri)
        {
            if (uri == null || !uri.IsAbsoluteUri) return false;
            if (uri.Scheme != Uri.UriSchemeHttps) return false;
            string host = (uri.DnsSafeHost ?? "").Trim().TrimEnd('.').ToLowerInvariant();
            if (string.IsNullOrEmpty(host)) return false;

            string src = NormalizeSource(source);
            if (src == "modelscope")
            {
                return host == "modelscope.cn" ||
                       host.EndsWith(".modelscope.cn") ||
                       host.EndsWith(".aliyuncs.com") ||
                       host.EndsWith(".alicdn.com") ||
                       host.EndsWith(".cdn-go.cn");
            }
            if (src == "hf-mirror")
            {
                if (host == "hf-mirror.com" || host.EndsWith(".hf-mirror.com")) return true;
            }
            return host == "huggingface.co" ||
                   host.EndsWith(".huggingface.co") ||
                   host == "hf.co" ||
                   host.EndsWith(".hf.co") ||
                   host.EndsWith(".xethub.hf.co") ||
                   host.EndsWith(".cloudfront.net") ||
                   host.EndsWith(".amazonaws.com");
        }

        private async Task<HttpResponseMessage> SendValidatedAsync(
            HttpClient client,
            string source,
            HttpMethod method,
            Uri startUri,
            string jsonBody,
            long? rangeFrom,
            HttpCompletionOption opt,
            CancellationToken ct)
        {
            Uri currentUri = startUri;
            HttpMethod curMethod = method;
            string curBody = jsonBody;

            for (int hop = 0; hop <= 8; hop++)
            {
                if (!IsAllowedModelHost(source, currentUri))
                {
                    throw new Exception("拒绝访问未授权的模型源域名: " + (currentUri != null ? currentUri.Host : "null"));
                }

                HttpResponseMessage resp;
                using (var req = new HttpRequestMessage(curMethod, currentUri))
                {
                    if (!string.IsNullOrEmpty(curBody) && (curMethod == HttpMethod.Put || curMethod == HttpMethod.Post))
                    {
                        req.Content = new StringContent(curBody, Encoding.UTF8, "application/json");
                    }
                    if (rangeFrom.HasValue && rangeFrom.Value > 0 && curMethod == HttpMethod.Get)
                    {
                        req.Headers.Range = new RangeHeaderValue(rangeFrom.Value, null);
                    }
                    resp = await client.SendAsync(req, opt, ct).ConfigureAwait(false);
                }

                int code = (int)resp.StatusCode;
                if (code == 301 || code == 302 || code == 303 || code == 307 || code == 308)
                {
                    Uri loc = resp.Headers.Location;
                    resp.Dispose();
                    if (loc == null || hop == 8)
                    {
                        throw new Exception("模型源重定向次数过多或目标为空");
                    }
                    currentUri = loc.IsAbsoluteUri ? loc : new Uri(currentUri, loc);
                    if (code == 303)
                    {
                        curMethod = HttpMethod.Get;
                        curBody = null;
                    }
                    continue;
                }
                return resp;
            }
            throw new Exception("无法完成模型源请求");
        }

        private static readonly HashSet<string> ReservedWindowsNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        };

        private const int MaxDownloadFileCount = 32;
        private const long MaxTotalDownloadBytes = 256L * 1024 * 1024 * 1024;
        private const long MaxSingleUnknownFileBytes = 64L * 1024 * 1024 * 1024;
        private const long DiskSpaceReserveBytes = 256L * 1024 * 1024;

        private static bool IsReservedWindowsName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return true;
            string s = name.Trim().TrimEnd('.', ' ');
            if (string.IsNullOrEmpty(s)) return true;
            int dot = s.IndexOf('.');
            string stem = dot > 0 ? s.Substring(0, dot) : s;
            return ReservedWindowsNames.Contains(stem);
        }

        private static bool ContainsReparsePointInChain(string targetDir, string stopAtRoot)
        {
            try
            {
                string rootFull = Path.GetFullPath(stopAtRoot).TrimEnd(Path.DirectorySeparatorChar);
                string cur = Path.GetFullPath(targetDir).TrimEnd(Path.DirectorySeparatorChar);
                while (!string.IsNullOrEmpty(cur))
                {
                    if (Directory.Exists(cur) || File.Exists(cur))
                    {
                        var attrs = File.GetAttributes(cur);
                        if ((attrs & FileAttributes.ReparsePoint) != 0) return true;
                    }
                    if (string.Equals(cur, rootFull, StringComparison.OrdinalIgnoreCase)) break;
                    string parent = Path.GetDirectoryName(cur);
                    if (string.IsNullOrEmpty(parent) || string.Equals(parent, cur, StringComparison.OrdinalIgnoreCase)) break;
                    cur = parent.TrimEnd(Path.DirectorySeparatorChar);
                }
            }
            catch
            {
                return true;
            }
            return false;
        }

        private static string ComputeFileSha256Hex(string filePath, CancellationToken ct)
        {
            using (var sha = SHA256.Create())
            using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, false))
            {
                byte[] buf = new byte[1024 * 1024];
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    int n = fs.Read(buf, 0, buf.Length);
                    if (n <= 0) break;
                    sha.TransformBlock(buf, 0, n, null, 0);
                }
                sha.TransformFinalBlock(new byte[0], 0, 0);
                return BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
            }
        }

        private static async Task<string> ReadStringWithLimitAsync(HttpContent content, int maxBytes, CancellationToken ct)
        {
            using (var stream = await content.ReadAsStreamAsync().ConfigureAwait(false))
            using (var ms = new MemoryStream())
            {
                byte[] buf = new byte[16384];
                long total = 0;
                while (true)
                {
                    int n = await stream.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false);
                    if (n <= 0) break;
                    total += n;
                    if (total > maxBytes)
                    {
                        throw new InvalidDataException("响应体超出安全大小上限");
                    }
                    ms.Write(buf, 0, n);
                }
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        public static bool IsValidRepoId(string repoId)
        {
            if (string.IsNullOrWhiteSpace(repoId)) return false;
            string trimmed = repoId.Trim();
            if (trimmed.Contains("..")) return false;
            if (!RepoIdRegex.IsMatch(trimmed)) return false;
            string[] parts = trimmed.Split('/');
            if (parts.Length != 2) return false;
            if (IsReservedWindowsName(parts[0]) || IsReservedWindowsName(parts[1])) return false;
            return true;
        }

        private static string SanitizeSafeSegment(string seg)
        {
            string s = (seg ?? "").Trim();
            if (string.IsNullOrEmpty(s) || s == "." || s == ".." || s.Contains("/") || s.Contains("\\"))
                throw new Exception("非法路径段: " + seg);
            foreach (char ch in Path.GetInvalidFileNameChars())
            {
                if (s.IndexOf(ch) >= 0) throw new Exception("文件名包含非法字符: " + seg);
            }
            return s;
        }

        public async Task<List<Dictionary<string, object>>> SearchReposAsync(string source, string query, CancellationToken ct)
        {
            string src = NormalizeSource(source);
            string q = (query ?? "").Trim();
            if (string.IsNullOrEmpty(q)) q = "GGUF";

            var results = new List<Dictionary<string, object>>();
            var client = GetClientForSource(src);

            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                cts.CancelAfter(15000);
                if (src == "modelscope")
                {
                    string searchTerm = q.IndexOf("gguf", StringComparison.OrdinalIgnoreCase) >= 0 ? q : (q + " GGUF");
                    var bodyObj = new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "PageSize", 15 },
                        { "PageNumber", 1 },
                        { "SortBy", "Default" },
                        { "Name", searchTerm }
                    };
                    string payload = JsonHelper.Serialize(bodyObj);
                    using (var resp = await SendValidatedAsync(
                        client,
                        src,
                        HttpMethod.Put,
                        new Uri("https://modelscope.cn/api/v1/dolphin/models"),
                        payload,
                        null,
                        HttpCompletionOption.ResponseHeadersRead,
                        cts.Token).ConfigureAwait(false))
                    {
                        resp.EnsureSuccessStatusCode();
                        string json = await ReadStringWithLimitAsync(resp.Content, MaxApiResponseBytes, cts.Token).ConfigureAwait(false);
                        var root = JsonHelper.DeserializeDict(json);
                        var data = JsonHelper.GetDict(root, "Data");
                        var modelWrap = JsonHelper.GetDict(data, "Model");
                        var models = JsonHelper.GetList(modelWrap, "Models");
                        if (models != null)
                        {
                            foreach (var mObj in models)
                            {
                                var md = mObj as Dictionary<string, object>;
                                if (md == null) continue;
                                string org = JsonHelper.GetStr(md, "Path").Trim();
                                string name = JsonHelper.GetStr(md, "Name").Trim();
                                if (string.IsNullOrEmpty(org) || string.IsNullOrEmpty(name)) continue;
                                string repoId = org + "/" + name;
                                if (!IsValidRepoId(repoId)) continue;

                                var tags = new List<string>();
                                var rawTags = JsonHelper.GetList(md, "Tags");
                                if (rawTags != null)
                                {
                                    foreach (var t in rawTags)
                                    {
                                        if (t != null && tags.Count < 6) tags.Add(t.ToString());
                                    }
                                }
                                var libs = JsonHelper.GetList(md, "Libraries");
                                bool hasGguf = name.IndexOf("gguf", StringComparison.OrdinalIgnoreCase) >= 0;
                                if (!hasGguf && libs != null)
                                {
                                    foreach (var l in libs)
                                    {
                                        if (l != null && string.Equals(l.ToString(), "gguf", StringComparison.OrdinalIgnoreCase))
                                        {
                                            hasGguf = true;
                                            break;
                                        }
                                    }
                                }
                                if (!hasGguf && tags.Any(t => string.Equals(t, "gguf", StringComparison.OrdinalIgnoreCase))) hasGguf = true;
                                if (!hasGguf) continue;

                                string arch = "";
                                var modelInfos = JsonHelper.GetDict(md, "ModelInfos");
                                var ggufInfo = JsonHelper.GetDict(modelInfos, "gguf");
                                if (ggufInfo != null) arch = JsonHelper.GetStr(ggufInfo, "architecture");

                                results.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                                {
                                    { "source", src },
                                    { "repoId", repoId },
                                    { "org", org },
                                    { "name", name },
                                    { "downloads", JsonHelper.GetLong(md, "Downloads", 0) },
                                    { "likes", JsonHelper.GetLong(md, "Stars", 0) },
                                    { "license", JsonHelper.GetStr(md, "License") },
                                    { "architecture", arch },
                                    { "tags", tags }
                                });
                            }
                        }
                    }
                }
                else
                {
                    string host = src == "hf-mirror" ? "hf-mirror.com" : "huggingface.co";
                    string eq = Uri.EscapeDataString(q);
                    string url = "https://" + host + "/api/models?search=" + eq + "&filter=gguf&sort=downloads&direction=-1&limit=15";
                    using (var resp = await SendValidatedAsync(
                        client,
                        src,
                        HttpMethod.Get,
                        new Uri(url),
                        null,
                        null,
                        HttpCompletionOption.ResponseHeadersRead,
                        cts.Token).ConfigureAwait(false))
                    {
                        resp.EnsureSuccessStatusCode();
                        string json = await ReadStringWithLimitAsync(resp.Content, MaxApiResponseBytes, cts.Token).ConfigureAwait(false);
                        var arr = JsonHelper.Deserialize(json) as object[];
                        if (arr != null)
                        {
                            foreach (var item in arr)
                            {
                                var md = item as Dictionary<string, object>;
                                if (md == null) continue;
                                string repoId = JsonHelper.GetStr(md, "id").Trim();
                                if (!IsValidRepoId(repoId)) continue;
                                string[] parts = repoId.Split('/');
                                var tags = new List<string>();
                                var rawTags = JsonHelper.GetList(md, "tags");
                                if (rawTags != null)
                                {
                                    foreach (var t in rawTags)
                                    {
                                        if (t != null && tags.Count < 6) tags.Add(t.ToString());
                                    }
                                }
                                results.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                                {
                                    { "source", src },
                                    { "repoId", repoId },
                                    { "org", parts[0] },
                                    { "name", parts[1] },
                                    { "downloads", JsonHelper.GetLong(md, "downloads", 0) },
                                    { "likes", JsonHelper.GetLong(md, "likes", 0) },
                                    { "license", "" },
                                    { "architecture", "" },
                                    { "tags", tags }
                                });
                            }
                        }
                    }
                }
            }
            return results;
        }

        private static void ComputeFitRecommendation(long totalBytes, int gpuVramMiB, double ramTotalGB, out string fitTier, out string fitLabel, out int fitScore)
        {
            double vramGB = Math.Max(0, gpuVramMiB) / 1024.0;
            double ramGB = Math.Max(0, ramTotalGB);
            double sizeGB = totalBytes / (1024.0 * 1024.0 * 1024.0);
            double neededVramGB = sizeGB * 1.15 + 1.2;

            if (vramGB > 0 && neededVramGB <= vramGB)
            {
                fitTier = "vram_best";
                fitLabel = "全显存推荐";
                fitScore = 5;
            }
            else if (vramGB > 0 && sizeGB <= vramGB * 0.96)
            {
                fitTier = "vram_tight";
                fitLabel = "显存紧凑可跑";
                fitScore = 4;
            }
            else if (sizeGB <= (vramGB + ramGB) * 0.72)
            {
                fitTier = "hybrid_ok";
                fitLabel = "显存+内存混跑";
                fitScore = 3;
            }
            else if (sizeGB <= (vramGB + ramGB) * 0.90)
            {
                fitTier = "tight";
                fitLabel = "内存偏紧";
                fitScore = 2;
            }
            else
            {
                fitTier = "too_large";
                fitLabel = "超出本机内存";
                fitScore = 1;
            }
        }

        private static int QuantPreferenceRank(string name)
        {
            string u = (name ?? "").ToUpperInvariant();
            if (u.Contains("UD-IQ4_XS")) return 100;
            if (u.Contains("UD-IQ4_NL")) return 98;
            if (u.Contains("IQ4_XS")) return 96;
            if (u.Contains("UD-Q4_K_XL")) return 94;
            if (u.Contains("Q4_K_M")) return 92;
            if (u.Contains("Q4_K_XL")) return 90;
            if (u.Contains("UD-Q5_K_XL") || u.Contains("Q5_K_M")) return 86;
            if (u.Contains("Q6_K")) return 82;
            if (u.Contains("Q8_0") || u.Contains("UD-Q8_K_XL")) return 78;
            if (u.Contains("Q3_K")) return 70;
            if (u.Contains("IQ3")) return 68;
            if (u.Contains("Q2_K") || u.Contains("IQ2")) return 55;
            if (u.Contains("IQ1")) return 40;
            if (u.Contains("BF16") || u.Contains("F16")) return 30;
            return 50;
        }

        private static bool IsIgnoredAuxGguf(string fileName)
        {
            string low = (fileName ?? "").ToLowerInvariant();
            if (!low.EndsWith(".gguf")) return true;
            if (low.Contains("imatrix") || low.Contains("engram")) return true;
            string baseName = Path.GetFileName(low);
            if (baseName.StartsWith("mtp-") ||
                baseName.StartsWith("dflash-") ||
                baseName.StartsWith("dspark-") ||
                baseName.StartsWith("eagle-") ||
                baseName.StartsWith("draft-") ||
                baseName.Contains("-dflash-") ||
                baseName.Contains("-dspark-") ||
                baseName.Contains("-draft.") ||
                low.Contains("/mtp-") ||
                low.Contains("/dflash-") ||
                low.Contains("/dspark-") ||
                low.Contains("/eagle-") ||
                low.Contains("/draft-"))
            {
                return true;
            }
            return false;
        }

        private static string EncodeRepoSubPath(string pathInRepo)
        {
            string[] parts = (pathInRepo ?? "").Replace('\\', '/').Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                parts[i] = Uri.EscapeDataString(parts[i]);
            }
            return string.Join("/", parts);
        }

        private static string ExtractDisplayQuant(string baseName)
        {
            var m = Regex.Match(baseName ?? "", @"((UD[-_])?(IQ\d[_A-Z0-9]*|Q\d[_A-Z0-9]*|BF16|FP16|F16|F32|FP8|INT[48]|MXFP4[_A-Z0-9]*|NVFP4))$", RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value.ToUpperInvariant() : baseName;
        }

        public static Dictionary<string, object> BuildRepoQuantPayload(
            string source,
            string repoId,
            List<HubDownloadFileSpec> rawFiles,
            int gpuVramMiB,
            double ramTotalGB,
            string modelsRoot)
        {
            string src = NormalizeSource(source);
            string[] rp = repoId.Split('/');
            string localDir = string.IsNullOrEmpty(modelsRoot) ? "" : Path.Combine(modelsRoot, rp[0], rp[1]);

            var mmprojList = new List<Dictionary<string, object>>();
            var shardGroups = new Dictionary<string, List<HubDownloadFileSpec>>(StringComparer.OrdinalIgnoreCase);

            foreach (var f in rawFiles)
            {
                if (f == null || string.IsNullOrEmpty(f.Name)) continue;
                string fn = Path.GetFileName(f.Name);
                if (!fn.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)) continue;

                if (Regex.IsMatch(fn, @"^mmproj.*\.gguf$", RegexOptions.IgnoreCase))
                {
                    bool installed = !string.IsNullOrEmpty(localDir) && File.Exists(Path.Combine(localDir, fn));
                    mmprojList.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "name", fn },
                        { "pathInRepo", f.PathInRepo },
                        { "url", f.Url },
                        { "size", f.Size },
                        { "sizeGB", Math.Round(f.Size / (1024.0 * 1024.0 * 1024.0) * 100.0) / 100.0 },
                        { "sha256", f.Sha256 ?? "" },
                        { "installed", installed },
                        { "isMmproj", true }
                    });
                    continue;
                }

                if (IsIgnoredAuxGguf(fn)) continue;

                var sm = ShardRegex.Match(fn);
                string groupKey = sm.Success ? sm.Groups[1].Value : Regex.Replace(fn, @"\.gguf$", "", RegexOptions.IgnoreCase);
                if (!shardGroups.ContainsKey(groupKey)) shardGroups[groupKey] = new List<HubDownloadFileSpec>();
                shardGroups[groupKey].Add(new HubDownloadFileSpec
                {
                    Name = fn,
                    PathInRepo = f.PathInRepo,
                    Url = f.Url,
                    Size = f.Size,
                    Sha256 = f.Sha256 ?? "",
                    IsMmproj = false
                });
            }

            // Pick preferred mmproj ordering (BF16 -> F16 -> others)
            mmprojList.Sort((a, b) =>
            {
                Func<Dictionary<string, object>, int> score = d =>
                {
                    string n = JsonHelper.GetStr(d, "name").ToLowerInvariant();
                    if (n.Contains("bf16")) return 0;
                    if (n.Contains("f16")) return 1;
                    return 2;
                };
                int cmp = score(a).CompareTo(score(b));
                return cmp != 0 ? cmp : JsonHelper.GetLong(a, "size").CompareTo(JsonHelper.GetLong(b, "size"));
            });

            var quants = new List<Dictionary<string, object>>();
            foreach (var kv in shardGroups)
            {
                var files = kv.Value.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToList();
                long totalBytes = 0;
                bool allInstalled = true;
                bool hasPartial = false;
                var fileDtos = new List<object>();

                foreach (var sf in files)
                {
                    totalBytes += Math.Max(0, sf.Size);
                    if (!string.IsNullOrEmpty(localDir))
                    {
                        string finalPath = Path.Combine(localDir, sf.Name);
                        string partPath = finalPath + ".part";
                        bool okFile = File.Exists(finalPath);
                        if (okFile && sf.Size > 0)
                        {
                            try { okFile = new FileInfo(finalPath).Length == sf.Size; } catch { }
                        }
                        if (!okFile) allInstalled = false;
                        if (File.Exists(partPath)) hasPartial = true;
                    }
                    else
                    {
                        allInstalled = false;
                    }

                    fileDtos.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "name", sf.Name },
                        { "pathInRepo", sf.PathInRepo },
                        { "url", sf.Url },
                        { "size", sf.Size },
                        { "sha256", sf.Sha256 ?? "" },
                        { "isMmproj", false }
                    });
                }

                string fitTier, fitLabel;
                int fitScore;
                ComputeFitRecommendation(totalBytes, gpuVramMiB, ramTotalGB, out fitTier, out fitLabel, out fitScore);

                quants.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "key", kv.Key },
                    { "quant", ExtractDisplayQuant(kv.Key) },
                    { "totalBytes", totalBytes },
                    { "sizeGB", Math.Round(totalBytes / (1024.0 * 1024.0 * 1024.0) * 100.0) / 100.0 },
                    { "shardCount", files.Count },
                    { "files", fileDtos },
                    { "fitTier", fitTier },
                    { "fitLabel", fitLabel },
                    { "fitScore", fitScore },
                    { "recommended", false },
                    { "installed", allInstalled && files.Count > 0 },
                    { "hasPartial", hasPartial }
                });
            }

            // Pick best recommended quant for this PC
            Dictionary<string, object> best = null;
            int bestRank = -1;
            foreach (var q in quants)
            {
                int fs = JsonHelper.GetInt(q, "fitScore", 1);
                if (fs < 3) continue;
                int rank = fs * 1000 + QuantPreferenceRank(JsonHelper.GetStr(q, "quant"));
                if (rank > bestRank)
                {
                    bestRank = rank;
                    best = q;
                }
            }
            if (best != null) best["recommended"] = true;

            quants.Sort((a, b) =>
            {
                bool ra = JsonHelper.GetBool(a, "recommended");
                bool rb = JsonHelper.GetBool(b, "recommended");
                if (ra != rb) return ra ? -1 : 1;
                int fa = JsonHelper.GetInt(a, "fitScore", 0);
                int fb = JsonHelper.GetInt(b, "fitScore", 0);
                if (fa != fb) return fb.CompareTo(fa);
                return JsonHelper.GetLong(a, "totalBytes").CompareTo(JsonHelper.GetLong(b, "totalBytes"));
            });

            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "source", src },
                { "repoId", repoId },
                { "localDir", localDir },
                { "gpuVramGB", Math.Round((Math.Max(0, gpuVramMiB) / 1024.0) * 10.0) / 10.0 },
                { "ramTotalGB", Math.Round(ramTotalGB * 10.0) / 10.0 },
                { "quants", quants },
                { "mmprojFiles", mmprojList }
            };
        }

        private async Task<List<HubDownloadFileSpec>> FetchRawRepoFilesAsync(string src, string repoId, CancellationToken ct)
        {
            var rawFiles = new List<HubDownloadFileSpec>();
            var client = GetClientForSource(src);

            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                cts.CancelAfter(20000);
                if (src == "modelscope")
                {
                    string apiUrl = "https://modelscope.cn/api/v1/models/" + repoId + "/repo/files?Recursive=true&PageSize=200";
                    using (var resp = await SendValidatedAsync(client, src, HttpMethod.Get, new Uri(apiUrl), null, null, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false))
                    {
                        resp.EnsureSuccessStatusCode();
                        string json = await ReadStringWithLimitAsync(resp.Content, MaxApiResponseBytes, cts.Token).ConfigureAwait(false);
                        var root = JsonHelper.DeserializeDict(json);
                        var data = JsonHelper.GetDict(root, "Data");
                        var files = JsonHelper.GetList(data, "Files");
                        if (files != null)
                        {
                            foreach (var fObj in files)
                            {
                                var fd = fObj as Dictionary<string, object>;
                                if (fd == null) continue;
                                if (!string.Equals(JsonHelper.GetStr(fd, "Type"), "blob", StringComparison.OrdinalIgnoreCase)) continue;
                                string name = JsonHelper.GetStr(fd, "Name");
                                string pathInRepo = JsonHelper.GetStr(fd, "Path", name);
                                if (string.IsNullOrEmpty(pathInRepo)) continue;
                                long sz = JsonHelper.GetLong(fd, "Size", 0);
                                string sha = JsonHelper.GetStr(fd, "Sha256", "").Trim().ToLowerInvariant();
                                string dlUrl = "https://modelscope.cn/models/" + repoId + "/resolve/master/" + EncodeRepoSubPath(pathInRepo);
                                rawFiles.Add(new HubDownloadFileSpec
                                {
                                    Name = name,
                                    PathInRepo = pathInRepo,
                                    Url = dlUrl,
                                    Size = sz,
                                    Sha256 = sha
                                });
                            }
                        }
                    }
                }
                else
                {
                    string host = src == "hf-mirror" ? "hf-mirror.com" : "huggingface.co";
                    string apiUrl = "https://" + host + "/api/models/" + repoId + "/tree/main?recursive=true";
                    using (var resp = await SendValidatedAsync(client, src, HttpMethod.Get, new Uri(apiUrl), null, null, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false))
                    {
                        resp.EnsureSuccessStatusCode();
                        string json = await ReadStringWithLimitAsync(resp.Content, MaxApiResponseBytes, cts.Token).ConfigureAwait(false);
                        var arr = JsonHelper.Deserialize(json) as object[];
                        if (arr != null)
                        {
                            foreach (var fObj in arr)
                            {
                                var fd = fObj as Dictionary<string, object>;
                                if (fd == null) continue;
                                if (!string.Equals(JsonHelper.GetStr(fd, "type"), "file", StringComparison.OrdinalIgnoreCase)) continue;
                                string pathInRepo = JsonHelper.GetStr(fd, "path");
                                if (string.IsNullOrEmpty(pathInRepo)) continue;
                                string name = Path.GetFileName(pathInRepo);
                                long sz = JsonHelper.GetLong(fd, "size", 0);
                                string sha = "";
                                var lfs = JsonHelper.GetDict(fd, "lfs");
                                if (lfs != null)
                                {
                                    long lfsSz = JsonHelper.GetLong(lfs, "size", 0);
                                    if (lfsSz > 0) sz = lfsSz;
                                    string oid = JsonHelper.GetStr(lfs, "oid").Trim().ToLowerInvariant();
                                    if (oid.StartsWith("sha256:")) oid = oid.Substring(7);
                                    if (oid.Length == 64) sha = oid;
                                }
                                string dlUrl = "https://" + host + "/" + repoId + "/resolve/main/" + EncodeRepoSubPath(pathInRepo);
                                rawFiles.Add(new HubDownloadFileSpec
                                {
                                    Name = name,
                                    PathInRepo = pathInRepo,
                                    Url = dlUrl,
                                    Size = sz,
                                    Sha256 = sha
                                });
                            }
                        }
                    }
                }
            }
            return rawFiles;
        }

        public async Task<Dictionary<string, object>> ListRepoFilesAsync(string source, string repoId, int gpuVramMiB, double ramTotalGB, string modelsRoot, CancellationToken ct)
        {
            string src = NormalizeSource(source);
            if (!IsValidRepoId(repoId)) throw new Exception("无效的模型仓库 ID");
            repoId = repoId.Trim();

            var rawFiles = await FetchRawRepoFilesAsync(src, repoId, ct).ConfigureAwait(false);
            return BuildRepoQuantPayload(src, repoId, rawFiles, gpuVramMiB, ramTotalGB, modelsRoot);
        }

        public bool IsDownloading
        {
            get { lock (dlLock) return isDownloading; }
        }

        private List<Dictionary<string, object>> BuildQueueSnapshotLocked()
        {
            var list = new List<Dictionary<string, object>>(downloadQueue.Count);
            foreach (var item in downloadQueue)
            {
                list.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "id", item.Id },
                    { "source", item.Source },
                    { "repoId", item.RepoId },
                    { "quantName", item.QuantName },
                    { "fileCount", item.Files != null ? item.Files.Count : 0 }
                });
            }
            return list;
        }

        public Dictionary<string, object> GetStatusSnapshot()
        {
            lock (dlLock)
            {
                var snap = JsonHelper.CloneDict(lastStatus);
                snap["queue"] = BuildQueueSnapshotLocked();
                return snap;
            }
        }

        public Dictionary<string, object> EnqueueDownload(string source, string repoId, string quantName, List<HubDownloadFileSpec> requestedFiles, string modelsRoot, out bool shouldStartNow)
        {
            string src = NormalizeSource(source);
            if (!IsValidRepoId(repoId)) throw new Exception("无效的模型仓库 ID");
            if (requestedFiles == null || requestedFiles.Count == 0) throw new Exception("下载文件列表为空");
            if (requestedFiles.Count > MaxDownloadFileCount) throw new Exception("单次下载文件数量超出上限");
            if (string.IsNullOrWhiteSpace(modelsRoot)) throw new Exception("尚未配置本地模型目录");

            var cloned = new List<HubDownloadFileSpec>();
            foreach (var rf in requestedFiles)
            {
                if (rf == null || string.IsNullOrWhiteSpace(rf.Name)) continue;
                cloned.Add(new HubDownloadFileSpec { Name = Path.GetFileName(rf.Name.Trim()), IsMmproj = rf.IsMmproj });
            }
            if (cloned.Count == 0) throw new Exception("下载文件列表为空");

            string cleanRepo = repoId.Trim();
            string cleanQuant = quantName ?? "";
            Dictionary<string, object> broadcastPayload = null;
            List<Dictionary<string, object>> qSnap;
            bool alreadyQueued = false;

            lock (dlLock)
            {
                if (!isDownloading)
                {
                    shouldStartNow = true;
                    return new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "ok", true },
                        { "queued", false },
                        { "queue", BuildQueueSnapshotLocked() }
                    };
                }

                shouldStartNow = false;
                if (string.Equals(lastTaskRepoId, cleanRepo, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(lastTaskQuantName, cleanQuant, StringComparison.OrdinalIgnoreCase))
                {
                    alreadyQueued = true;
                }
                else
                {
                    foreach (var exItem in downloadQueue)
                    {
                        if (string.Equals(exItem.RepoId, cleanRepo, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(exItem.QuantName, cleanQuant, StringComparison.OrdinalIgnoreCase))
                        {
                            alreadyQueued = true;
                            break;
                        }
                    }
                }

                if (!alreadyQueued)
                {
                    if (downloadQueue.Count >= MaxQueueLength)
                    {
                        throw new Exception("下载队列已满（最多 20 项）");
                    }
                    downloadQueue.Add(new QueuedDownloadTask
                    {
                        Id = "q_" + Guid.NewGuid().ToString("N").Substring(0, 8),
                        Source = src,
                        RepoId = cleanRepo,
                        QuantName = cleanQuant,
                        Files = cloned,
                        ModelsRoot = modelsRoot
                    });
                }

                qSnap = BuildQueueSnapshotLocked();
                lastStatus["queue"] = qSnap;
                broadcastPayload = JsonHelper.CloneDict(lastStatus);
            }

            if (broadcastPayload != null)
            {
                broadcastFn("model_download", broadcastPayload);
            }
            if (!alreadyQueued)
            {
                engine.PushLog(string.Format("[ModelHub] 已加入顺序下载队列: {0} ({1})", cleanRepo, cleanQuant), "stdout");
            }
            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "ok", true },
                { "queued", true },
                { "alreadyQueued", alreadyQueued },
                { "queue", qSnap }
            };
        }

        public Dictionary<string, object> RemoveFromQueue(string queueId)
        {
            Dictionary<string, object> broadcastPayload;
            List<Dictionary<string, object>> qSnap;
            lock (dlLock)
            {
                if (string.Equals(queueId, "*", StringComparison.Ordinal))
                {
                    downloadQueue.Clear();
                }
                else if (!string.IsNullOrEmpty(queueId))
                {
                    downloadQueue.RemoveAll(q => string.Equals(q.Id, queueId, StringComparison.Ordinal));
                }
                qSnap = BuildQueueSnapshotLocked();
                lastStatus["queue"] = qSnap;
                broadcastPayload = JsonHelper.CloneDict(lastStatus);
            }
            broadcastFn("model_download", broadcastPayload);
            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "ok", true },
                { "queue", qSnap }
            };
        }

        public bool TryDequeueNextTask(out string source, out string repoId, out string quantName, out List<HubDownloadFileSpec> files, out string modelsRoot)
        {
            lock (dlLock)
            {
                if (isDownloading || downloadQueue.Count == 0)
                {
                    source = "";
                    repoId = "";
                    quantName = "";
                    files = null;
                    modelsRoot = "";
                    return false;
                }
                var next = downloadQueue[0];
                downloadQueue.RemoveAt(0);
                source = next.Source;
                repoId = next.RepoId;
                quantName = next.QuantName;
                files = next.Files;
                modelsRoot = next.ModelsRoot;
                return true;
            }
        }

        private bool HasPartialFilesInDir(string dir, List<HubDownloadFileSpec> reqFiles)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return false;
            try
            {
                if (reqFiles != null && reqFiles.Count > 0)
                {
                    foreach (var rf in reqFiles)
                    {
                        if (rf == null || string.IsNullOrWhiteSpace(rf.Name)) continue;
                        string sn = SanitizeSafeSegment(Path.GetFileName(rf.Name));
                        if (File.Exists(Path.Combine(dir, sn + ".part"))) return true;
                    }
                }
                string[] parts = Directory.GetFiles(dir, "*.gguf.part");
                return parts != null && parts.Length > 0;
            }
            catch { return false; }
        }

        public bool TryGetLastDownloadTask(out string source, out string repoId, out string quantName, out List<HubDownloadFileSpec> files)
        {
            lock (dlLock)
            {
                source = lastTaskSource;
                repoId = lastTaskRepoId;
                quantName = lastTaskQuantName;
                files = new List<HubDownloadFileSpec>();
                if (isDownloading || string.IsNullOrEmpty(lastTaskRepoId) || lastTaskRequestedFiles == null || lastTaskRequestedFiles.Count == 0)
                {
                    return false;
                }
                foreach (var rf in lastTaskRequestedFiles)
                {
                    files.Add(new HubDownloadFileSpec { Name = rf.Name, IsMmproj = rf.IsMmproj });
                }
                return true;
            }
        }

        private static void CleanupEmptyParentDirs(string startDir, string rootDir)
        {
            try
            {
                string rootFull = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar);
                string cur = Path.GetFullPath(startDir).TrimEnd(Path.DirectorySeparatorChar);
                while (!string.IsNullOrEmpty(cur) && !string.Equals(cur, rootFull, StringComparison.OrdinalIgnoreCase))
                {
                    if (!cur.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) break;
                    if (!Directory.Exists(cur)) break;
                    if (Directory.GetFileSystemEntries(cur).Length > 0) break;
                    Directory.Delete(cur, false);
                    string parent = Path.GetDirectoryName(cur);
                    if (string.IsNullOrEmpty(parent) || string.Equals(parent, cur, StringComparison.OrdinalIgnoreCase)) break;
                    cur = parent.TrimEnd(Path.DirectorySeparatorChar);
                }
            }
            catch { }
        }

        public Dictionary<string, object> DiscardPartialFiles(string modelsRoot, string specificPartPath)
        {
            string taskDir;
            List<HubDownloadFileSpec> taskFiles;
            lock (dlLock)
            {
                if (isDownloading) throw new Exception("正在下载中，请先点击暂停后再删除已下载部分");
                taskDir = lastTaskTargetDir;
                taskFiles = lastTaskRequestedFiles;
            }

            if (string.IsNullOrWhiteSpace(modelsRoot) || !Directory.Exists(modelsRoot))
            {
                throw new Exception("模型目录未配置或不存在");
            }

            string resolvedRoot = Path.GetFullPath(modelsRoot.Trim());
            string rootPrefix = resolvedRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            int deletedCount = 0;
            long freedBytes = 0;
            bool resetCard = false;

            if (!string.IsNullOrWhiteSpace(specificPartPath))
            {
                string full = Path.GetFullPath(specificPartPath.Trim());
                if (!full.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) ||
                    !full.EndsWith(".gguf.part", StringComparison.OrdinalIgnoreCase))
                {
                    throw new Exception("仅允许删除模型目录内的 .gguf.part 断点文件");
                }
                string parentDir = Path.GetDirectoryName(full);
                if (ContainsReparsePointInChain(parentDir, resolvedRoot))
                {
                    throw new Exception("目标路径包含不安全的符号链接或联接点");
                }
                if (File.Exists(full))
                {
                    try { freedBytes += new FileInfo(full).Length; } catch { }
                    File.Delete(full);
                    deletedCount++;
                }
                if (!string.IsNullOrEmpty(parentDir))
                {
                    CleanupEmptyParentDirs(parentDir, resolvedRoot);
                    if (!string.IsNullOrEmpty(taskDir) &&
                        string.Equals(parentDir.TrimEnd('\\'), taskDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) &&
                        !HasPartialFilesInDir(taskDir, taskFiles))
                    {
                        resetCard = true;
                    }
                }
            }
            else
            {
                if (!string.IsNullOrEmpty(taskDir))
                {
                    string resolvedTask = Path.GetFullPath(taskDir);
                    if (!resolvedTask.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new Exception("目标模型目录越界");
                    }
                    if (Directory.Exists(resolvedTask))
                    {
                        if (ContainsReparsePointInChain(resolvedTask, resolvedRoot))
                        {
                            throw new Exception("目标目录包含不安全的符号链接或联接点");
                        }
                        var toDelete = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        if (taskFiles != null)
                        {
                            foreach (var rf in taskFiles)
                            {
                                if (rf == null || string.IsNullOrWhiteSpace(rf.Name)) continue;
                                string sn = SanitizeSafeSegment(Path.GetFileName(rf.Name));
                                string pp = Path.Combine(resolvedTask, sn + ".part");
                                if (File.Exists(pp)) toDelete.Add(pp);
                            }
                        }
                        try
                        {
                            foreach (string pf in Directory.GetFiles(resolvedTask, "*.gguf.part"))
                            {
                                toDelete.Add(pf);
                            }
                        }
                        catch { }
                        foreach (string fp in toDelete)
                        {
                            try
                            {
                                freedBytes += new FileInfo(fp).Length;
                                File.Delete(fp);
                                deletedCount++;
                            }
                            catch { }
                        }
                        CleanupEmptyParentDirs(resolvedTask, resolvedRoot);
                    }
                }
                resetCard = true;
            }

            if (resetCard)
            {
                List<Dictionary<string, object>> qSnap;
                Dictionary<string, object> idlePayload;
                lock (dlLock)
                {
                    qSnap = BuildQueueSnapshotLocked();
                    idlePayload = new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "state", "idle" },
                        { "pct", 0 },
                        { "message", "" },
                        { "queue", qSnap }
                    };
                    lastTaskRequestedFiles = null;
                    lastTaskTargetDir = "";
                    lastTaskRepoId = "";
                    lastTaskQuantName = "";
                    lastPct = 0;
                    lastReceivedBytes = 0;
                    lastTotalBytes = 0;
                    lastStatus = idlePayload;
                }
                broadcastFn("model_download", idlePayload);
            }

            engine.PushLog(string.Format("[ModelHub] 已清理 {0} 个未完成断点文件，释放 {1:F2} GB", deletedCount, freedBytes / 1073741824.0), "stdout");
            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "ok", true },
                { "deletedCount", deletedCount },
                { "freedBytes", freedBytes },
                { "freedGB", Math.Round(freedBytes / 1073741824.0 * 100.0) / 100.0 }
            };
        }

        private void EmitStatus(
            string state,
            string message,
            int pct,
            string source,
            string repoId,
            string quantName,
            int fileIndex,
            int fileCount,
            string fileName,
            long receivedBytes,
            long totalBytes,
            double speedMBps,
            int etaSec,
            string targetDir)
        {
            bool canResume;
            bool hasPartial;
            List<Dictionary<string, object>> qSnap;
            lock (dlLock)
            {
                if (state == "downloading")
                {
                    if (pct > 0 || receivedBytes > 0)
                    {
                        lastPct = pct;
                        lastReceivedBytes = receivedBytes;
                        lastTotalBytes = totalBytes;
                    }
                }
                canResume = (state == "cancelled" || state == "error") &&
                            !string.IsNullOrEmpty(repoId) &&
                            lastTaskRequestedFiles != null &&
                            lastTaskRequestedFiles.Count > 0;
                hasPartial = (state == "cancelled" || state == "error") &&
                             HasPartialFilesInDir(targetDir, lastTaskRequestedFiles);
                qSnap = BuildQueueSnapshotLocked();
            }

            var payload = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "state", state },
                { "message", message },
                { "pct", pct },
                { "source", source },
                { "repoId", repoId },
                { "quantName", quantName },
                { "fileIndex", fileIndex },
                { "fileCount", fileCount },
                { "fileName", fileName },
                { "receivedBytes", receivedBytes },
                { "totalBytes", totalBytes },
                { "speedMBps", Math.Round(speedMBps * 100.0) / 100.0 },
                { "etaSec", etaSec },
                { "targetDir", targetDir },
                { "canResume", canResume },
                { "hasPartial", hasPartial },
                { "queue", qSnap }
            };
            lock (dlLock) lastStatus = payload;
            broadcastFn("model_download", payload);
        }

        public void Cancel()
        {
            CancellationTokenSource cts;
            lock (dlLock) cts = activeCts;
            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
            }
        }

        public async Task StartDownloadAsync(string source, string repoId, string quantName, List<HubDownloadFileSpec> requestedFiles, string modelsRoot)
        {
            string src = NormalizeSource(source);
            if (!IsValidRepoId(repoId)) throw new Exception("无效的模型仓库 ID");
            if (requestedFiles == null || requestedFiles.Count == 0) throw new Exception("下载文件列表为空");
            if (requestedFiles.Count > MaxDownloadFileCount) throw new Exception("单次下载文件数量超出上限");
            if (string.IsNullOrWhiteSpace(modelsRoot)) throw new Exception("尚未配置本地模型目录");

            var clonedReq = new List<HubDownloadFileSpec>();
            foreach (var rf in requestedFiles)
            {
                if (rf == null || string.IsNullOrWhiteSpace(rf.Name)) continue;
                clonedReq.Add(new HubDownloadFileSpec { Name = Path.GetFileName(rf.Name.Trim()), IsMmproj = rf.IsMmproj });
            }

            CancellationTokenSource cts;
            lock (dlLock)
            {
                if (isDownloading) throw new Exception("已有模型下载任务正在进行中");
                isDownloading = true;
                activeCts = new CancellationTokenSource();
                cts = activeCts;
                lastTaskSource = src;
                lastTaskRepoId = repoId.Trim();
                lastTaskQuantName = quantName ?? "";
                lastTaskRequestedFiles = clonedReq;
                lastTaskTargetDir = "";
                lastPct = 0;
                lastReceivedBytes = 0;
                lastTotalBytes = 0;
            }

            string targetDir = "";
            int totalFileCount = requestedFiles.Count;
            bool completedNormally = false;

            try
            {
                string[] rp = repoId.Trim().Split('/');
                string safeOrg = SanitizeSafeSegment(rp[0]);
                string safeRepo = SanitizeSafeSegment(rp[1]);
                if (IsReservedWindowsName(safeOrg) || IsReservedWindowsName(safeRepo))
                {
                    throw new Exception("仓库路径包含系统保留名称");
                }
                string resolvedRoot = Path.GetFullPath(modelsRoot.Trim());
                targetDir = Path.GetFullPath(Path.Combine(resolvedRoot, safeOrg, safeRepo));
                string rootPrefix = resolvedRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

                if (!targetDir.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    throw new Exception("目标模型目录越界");
                }
                if (ContainsReparsePointInChain(targetDir, resolvedRoot))
                {
                    throw new Exception("目标模型目录包含不安全的符号链接或联接点");
                }
                lock (dlLock) { lastTaskTargetDir = targetDir; }

                // H1: Re-fetch authoritative repository manifest from upstream; never trust client URL/size/sha256
                EmitStatus("downloading", "正在向模型源核对文件清单与校验信息...", 0, src, repoId, quantName, 0, totalFileCount, "", 0, 0, 0, -1, targetDir);
                var rawManifest = await FetchRawRepoFilesAsync(src, repoId.Trim(), cts.Token).ConfigureAwait(false);
                var manifestByName = new Dictionary<string, HubDownloadFileSpec>(StringComparer.OrdinalIgnoreCase);
                foreach (var mf in rawManifest)
                {
                    if (mf == null || string.IsNullOrEmpty(mf.Name)) continue;
                    string mfn = Path.GetFileName(mf.Name);
                    if (!mfn.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!manifestByName.ContainsKey(mfn)) manifestByName[mfn] = mf;
                }

                var files = new List<HubDownloadFileSpec>();
                var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var rf in requestedFiles)
                {
                    if (rf == null || string.IsNullOrWhiteSpace(rf.Name)) continue;
                    string reqBase = Path.GetFileName(rf.Name.Trim());
                    if (!reqBase.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new Exception("仅允许下载 .gguf 模型文件: " + reqBase);
                    }
                    if (!seenNames.Add(reqBase)) continue;
                    HubDownloadFileSpec authSpec;
                    if (!manifestByName.TryGetValue(reqBase, out authSpec))
                    {
                        throw new Exception("文件不在远端仓库官方清单中，已拒绝下载: " + reqBase);
                    }
                    files.Add(authSpec);
                }

                if (files.Count == 0) throw new Exception("未匹配到有效的 .gguf 下载文件");
                totalFileCount = files.Count;

                long grandTotal = 0;
                long requiredDownloadBytes = 0;
                Directory.CreateDirectory(targetDir);
                if (ContainsReparsePointInChain(targetDir, resolvedRoot))
                {
                    throw new Exception("目标模型目录包含不安全的符号链接或联接点");
                }

                foreach (var f in files)
                {
                    if (f.Size > 0)
                    {
                        grandTotal += f.Size;
                        if (grandTotal > MaxTotalDownloadBytes) throw new Exception("总下载体积超出安全上限 (256 GB)");
                        string safeN = SanitizeSafeSegment(Path.GetFileName(f.Name));
                        string fp = Path.Combine(targetDir, safeN);
                        string pp = fp + ".part";
                        long have = 0;
                        if (File.Exists(fp))
                        {
                            long fl = new FileInfo(fp).Length;
                            if (fl == f.Size) have = f.Size;
                        }
                        else if (File.Exists(pp))
                        {
                            long pl = new FileInfo(pp).Length;
                            if (pl <= f.Size) have = pl;
                        }
                        requiredDownloadBytes += Math.Max(0, f.Size - have);
                    }
                    else
                    {
                        grandTotal += 1;
                    }
                }

                // Pre-check available disk space
                try
                {
                    string driveRoot = Path.GetPathRoot(targetDir);
                    if (!string.IsNullOrEmpty(driveRoot))
                    {
                        long freeBytes = new DriveInfo(driveRoot).AvailableFreeSpace;
                        long needed = requiredDownloadBytes + DiskSpaceReserveBytes;
                        if (freeBytes < needed)
                        {
                            throw new Exception(string.Format("目标磁盘剩余空间不足（可用 {0:F2} GB，至少需要 {1:F2} GB）",
                                freeBytes / (1024.0 * 1024.0 * 1024.0), needed / (1024.0 * 1024.0 * 1024.0)));
                        }
                    }
                }
                catch (Exception ex)
                {
                    if (ex.Message != null && ex.Message.Contains("剩余空间不足")) throw;
                }

                var client = GetClientForSource(src);
                long grandDoneBefore = 0;

                for (int i = 0; i < files.Count; i++)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    var f = files[i];
                    string safeName = SanitizeSafeSegment(Path.GetFileName(f.Name));
                    if (IsReservedWindowsName(safeName)) throw new Exception("非法文件名: " + safeName);
                    string finalPath = Path.Combine(targetDir, safeName);
                    string partPath = finalPath + ".part";
                    bool hasExpectedSha = !string.IsNullOrEmpty(f.Sha256) && f.Sha256.Length == 64;

                    Uri dlUri;
                    if (!Uri.TryCreate(f.Url, UriKind.Absolute, out dlUri) || !IsAllowedModelHost(src, dlUri))
                    {
                        throw new Exception("拒绝从非授权域名下载模型文件: " + safeName);
                    }

                    // H2: Verify existing complete file SHA-256 instead of blindly trusting size
                    if (File.Exists(finalPath))
                    {
                        long existLen = new FileInfo(finalPath).Length;
                        if (f.Size <= 0 || existLen == f.Size)
                        {
                            if (hasExpectedSha)
                            {
                                EmitStatus("downloading", string.Format("正在校验已存在文件 ({0}/{1}) {2}...", i + 1, files.Count, safeName),
                                    (int)Math.Min(99, Math.Round(grandDoneBefore / (double)Math.Max(1, grandTotal) * 100.0)),
                                    src, repoId, quantName, i + 1, files.Count, safeName, grandDoneBefore, grandTotal, 0, -1, targetDir);
                                string existSha = ComputeFileSha256Hex(finalPath, cts.Token);
                                if (string.Equals(existSha, f.Sha256, StringComparison.OrdinalIgnoreCase))
                                {
                                    grandDoneBefore += Math.Max(f.Size, existLen);
                                    engine.PushLog("[ModelHub] 文件已存在且 SHA-256 校验通过，跳过: " + safeName, "stdout");
                                    continue;
                                }
                                engine.PushLog("[ModelHub] 已存在文件 SHA-256 不匹配，删除并重新下载: " + safeName, "warn");
                                File.Delete(finalPath);
                            }
                            else
                            {
                                grandDoneBefore += Math.Max(f.Size, existLen);
                                engine.PushLog("[ModelHub] 文件已存在且大小一致，跳过: " + safeName, "stdout");
                                continue;
                            }
                        }
                    }

                    long resumeOffset = 0;
                    if (File.Exists(partPath))
                    {
                        long partLen = new FileInfo(partPath).Length;
                        if (f.Size > 0 && partLen == f.Size)
                        {
                            bool partOk = true;
                            if (hasExpectedSha)
                            {
                                EmitStatus("downloading", string.Format("正在校验断点文件 ({0}/{1}) {2}...", i + 1, files.Count, safeName),
                                    (int)Math.Min(99, Math.Round((grandDoneBefore + partLen) / (double)Math.Max(1, grandTotal) * 100.0)),
                                    src, repoId, quantName, i + 1, files.Count, safeName, grandDoneBefore + partLen, grandTotal, 0, -1, targetDir);
                                string partSha = ComputeFileSha256Hex(partPath, cts.Token);
                                partOk = string.Equals(partSha, f.Sha256, StringComparison.OrdinalIgnoreCase);
                            }
                            if (partOk)
                            {
                                if (File.Exists(finalPath)) File.Delete(finalPath);
                                File.Move(partPath, finalPath);
                                grandDoneBefore += partLen;
                                engine.PushLog("[ModelHub] 断点文件已完成并通过校验: " + safeName, "stdout");
                                continue;
                            }
                            engine.PushLog("[ModelHub] 断点文件 SHA-256 不匹配，删除并重新下载: " + safeName, "warn");
                            File.Delete(partPath);
                        }
                        else if (partLen > 0 && (f.Size <= 0 || partLen < f.Size))
                        {
                            resumeOffset = partLen;
                        }
                        else if (f.Size > 0 && partLen > f.Size)
                        {
                            File.Delete(partPath);
                        }
                    }

                    engine.PushLog(
                        string.Format("[ModelHub] 开始下载 ({0}/{1}): {2}{3}",
                            i + 1, files.Count, safeName,
                            resumeOffset > 0 ? string.Format(" (从 {0:F1} MB 续传)", resumeOffset / (1024.0 * 1024.0)) : ""),
                        "stdout");

                    EmitStatus(
                        "downloading",
                        string.Format("正在连接 ({0}/{1}) {2}...", i + 1, files.Count, safeName),
                        (int)Math.Min(98, Math.Round((grandDoneBefore + resumeOffset) / (double)Math.Max(1, grandTotal) * 100.0)),
                        src, repoId, quantName, i + 1, files.Count, safeName,
                        grandDoneBefore + resumeOffset, grandTotal, 0, -1, targetDir);

                    using (var resp = await SendValidatedAsync(client, src, HttpMethod.Get, dlUri, null, resumeOffset > 0 ? (long?)resumeOffset : null, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false))
                    {
                        resp.EnsureSuccessStatusCode();
                        bool isAppend = resumeOffset > 0 && resp.StatusCode == HttpStatusCode.PartialContent;
                        if (isAppend)
                        {
                            // H2: Strictly validate Content-Range header before appending to .part
                            var cr = resp.Content.Headers.ContentRange;
                            bool rangeValid = cr != null && cr.HasRange && cr.From.HasValue && cr.From.Value == resumeOffset;
                            if (rangeValid && f.Size > 0 && cr.HasLength && cr.Length.HasValue && cr.Length.Value != f.Size)
                            {
                                rangeValid = false;
                            }
                            if (!rangeValid)
                            {
                                try { File.Delete(partPath); } catch { }
                                throw new Exception("服务器返回的 Content-Range 起始偏移或总长不匹配，已删除异常断点文件: " + safeName);
                            }
                        }
                        else
                        {
                            resumeOffset = 0;
                        }

                        long fileExpected = f.Size;
                        if (fileExpected <= 0 && resp.Content.Headers.ContentLength.HasValue)
                        {
                            fileExpected = resumeOffset + resp.Content.Headers.ContentLength.Value;
                        }
                        long maxAllowedThisFile = fileExpected > 0 ? fileExpected : MaxSingleUnknownFileBytes;
                        if (maxAllowedThisFile > MaxSingleUnknownFileBytes && f.Size <= 0)
                        {
                            throw new Exception("未知大小文件超过单文件安全上限: " + safeName);
                        }
                        if (fileExpected > grandTotal) grandTotal = grandDoneBefore + fileExpected;

                        bool verifyStreamSha = !isAppend && hasExpectedSha;
                        using (var sha = verifyStreamSha ? SHA256.Create() : null)
                        using (var netStream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        using (var fs = new FileStream(partPath, isAppend ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
                        {
                            byte[] buf = new byte[65536];
                            long fileRec = resumeOffset;
                            long sessionBytes = 0;
                            var sw = Stopwatch.StartNew();
                            long lastUiMs = 0;

                            while (true)
                            {
                                int n = await netStream.ReadAsync(buf, 0, buf.Length, cts.Token).ConfigureAwait(false);
                                if (n <= 0) break;
                                if (fileRec + n > maxAllowedThisFile)
                                {
                                    throw new Exception("下载字节数超出预期上限，已中止: " + safeName);
                                }
                                if (sha != null) sha.TransformBlock(buf, 0, n, null, 0);
                                await fs.WriteAsync(buf, 0, n, cts.Token).ConfigureAwait(false);
                                fileRec += n;
                                sessionBytes += n;

                                long elapsedMs = sw.ElapsedMilliseconds;
                                if (elapsedMs - lastUiMs >= 200 || (fileExpected > 0 && fileRec == fileExpected))
                                {
                                    lastUiMs = elapsedMs;
                                    double sec = Math.Max(0.1, elapsedMs / 1000.0);
                                    double mbps = (sessionBytes / (1024.0 * 1024.0)) / sec;
                                    long totalRec = grandDoneBefore + fileRec;
                                    int pct = (int)Math.Min(99, Math.Max(0, Math.Round((double)totalRec / Math.Max(1, grandTotal) * 100.0)));
                                    long remainBytes = Math.Max(0, grandTotal - totalRec);
                                    int etaSec = mbps > 0.05 ? (int)Math.Round((remainBytes / (1024.0 * 1024.0)) / mbps) : -1;

                                    EmitStatus(
                                        "downloading",
                                        string.Format("({0}/{1}) {2} · {3:F1} / {4:F1} MB ({5:F2} MB/s)",
                                            i + 1, files.Count, safeName,
                                            fileRec / (1024.0 * 1024.0),
                                            fileExpected / (1024.0 * 1024.0),
                                            mbps),
                                        pct, src, repoId, quantName, i + 1, files.Count, safeName,
                                        totalRec, grandTotal, mbps, etaSec, targetDir);
                                }
                            }

                            if (f.Size > 0 && fileRec != f.Size)
                            {
                                throw new Exception(string.Format("文件大小不匹配 ({0}: 实收 {1}, 预期 {2})", safeName, fileRec, f.Size));
                            }
                            if (sha != null)
                            {
                                sha.TransformFinalBlock(new byte[0], 0, 0);
                                string actualHex = BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
                                if (!string.Equals(actualHex, f.Sha256, StringComparison.OrdinalIgnoreCase))
                                {
                                    try { fs.Close(); File.Delete(partPath); } catch { }
                                    throw new Exception("SHA-256 校验失败: " + safeName);
                                }
                                engine.PushLog(string.Format("[ModelHub] SHA-256 校验通过: {0} ({1}...)", safeName, actualHex.Substring(0, 12)), "stdout");
                            }
                        }

                        // H2: Always verify full-file SHA-256 after a resumed download completes
                        if (isAppend && hasExpectedSha)
                        {
                            EmitStatus("downloading", string.Format("续传完成，正在校验完整 SHA-256 ({0}/{1}) {2}...", i + 1, files.Count, safeName),
                                99, src, repoId, quantName, i + 1, files.Count, safeName,
                                grandDoneBefore + fileExpected, grandTotal, 0, -1, targetDir);
                            string fullHex = ComputeFileSha256Hex(partPath, cts.Token);
                            if (!string.Equals(fullHex, f.Sha256, StringComparison.OrdinalIgnoreCase))
                            {
                                try { File.Delete(partPath); } catch { }
                                throw new Exception("续传文件完整 SHA-256 校验失败，已清理损坏分片: " + safeName);
                            }
                            engine.PushLog(string.Format("[ModelHub] 续传完整 SHA-256 校验通过: {0} ({1}...)", safeName, fullHex.Substring(0, 12)), "stdout");
                        }

                        if (File.Exists(finalPath)) File.Delete(finalPath);
                        File.Move(partPath, finalPath);
                        grandDoneBefore += fileExpected > 0 ? fileExpected : f.Size;
                    }
                }

                var updatedModels = SystemAndFiles.ScanModels(resolvedRoot);
                broadcastFn("models_updated", new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "models", updatedModels },
                    { "repoId", repoId },
                    { "quantName", quantName }
                });
                engine.PushLog(string.Format("[ModelHub] 模型下载完成: {0} ({1}) -> {2}", repoId, quantName, targetDir), "stdout");
                EmitStatus("done", string.Format("下载完成！已自动识别 {0} · 可直接在输入框左下角切换使用", quantName), 100, src, repoId, quantName, files.Count, files.Count, "", grandTotal, grandTotal, 0, 0, targetDir);
                completedNormally = true;
            }
            catch (OperationCanceledException)
            {
                int savedPct;
                long savedRec, savedTot;
                lock (dlLock) { savedPct = lastPct; savedRec = lastReceivedBytes; savedTot = lastTotalBytes; }
                engine.PushLog("[ModelHub] 已暂停下载（已保留 .part 断点文件，下次可继续下载）", "warn");
                EmitStatus("cancelled", "已暂停下载 · 已保留断点，随时可续传或清理", savedPct, src, repoId, quantName, 0, totalFileCount, "", savedRec, savedTot, 0, -1, targetDir);
            }
            catch (Exception ex)
            {
                int savedPct;
                long savedRec, savedTot;
                lock (dlLock) { savedPct = lastPct; savedRec = lastReceivedBytes; savedTot = lastTotalBytes; }
                engine.PushLog("[ModelHub] 模型下载失败: " + ex.Message, "error");
                EmitStatus("error", "下载失败: " + ex.Message, savedPct, src, repoId, quantName, 0, totalFileCount, "", savedRec, savedTot, 0, -1, targetDir);
            }
            finally
            {
                lock (dlLock)
                {
                    isDownloading = false;
                    if (activeCts == cts) activeCts = null;
                }
                try { cts.Dispose(); } catch { }

                if (completedNormally)
                {
                    string ns, nr, nq, nm;
                    List<HubDownloadFileSpec> nf;
                    if (TryDequeueNextTask(out ns, out nr, out nq, out nf, out nm))
                    {
                        var _next = Task.Run(async () =>
                        {
                            try
                            {
                                await StartDownloadAsync(ns, nr, nq, nf, nm).ConfigureAwait(false);
                            }
                            catch (Exception qex)
                            {
                                engine.PushLog("[ModelHub] 队列续下异常: " + qex.Message, "stderr");
                            }
                        });
                    }
                }
            }
        }

        public void Dispose()
        {
            Cancel();
            try { directHttp.Dispose(); } catch { }
            try { proxyHttp.Dispose(); } catch { }
        }
    }
}
