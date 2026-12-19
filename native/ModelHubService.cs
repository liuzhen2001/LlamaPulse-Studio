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

        private readonly object dlLock = new object();
        private CancellationTokenSource activeCts = null;
        private bool isDownloading = false;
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

        private static async Task<string> ReadStringWithLimitAsync(HttpContent content, int maxBytes, CancellationToken ct)
        {
            using (var stream = await content.ReadAsStreamAsync().ConfigureAwait(false))
            using (var ms = new MemoryStream())
            {
                byte[] buf = new byte[16384];
                int remaining = maxBytes;
                while (remaining > 0)
                {
                    int n = await stream.ReadAsync(buf, 0, Math.Min(buf.Length, remaining), ct).ConfigureAwait(false);
                    if (n <= 0) break;
                    ms.Write(buf, 0, n);
                    remaining -= n;
                }
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        public static bool IsValidRepoId(string repoId)
        {
            if (string.IsNullOrWhiteSpace(repoId)) return false;
            if (repoId.Contains("..")) return false;
            return RepoIdRegex.IsMatch(repoId.Trim());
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
            if (low.StartsWith("imatrix") || low.Contains("imatrix")) return true;
            if (low.Contains("engram")) return true;
            if (low.StartsWith("mtp-") || low.Contains("/mtp-")) return true;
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

        public async Task<Dictionary<string, object>> ListRepoFilesAsync(string source, string repoId, int gpuVramMiB, double ramTotalGB, string modelsRoot, CancellationToken ct)
        {
            string src = NormalizeSource(source);
            if (!IsValidRepoId(repoId)) throw new Exception("无效的模型仓库 ID");
            repoId = repoId.Trim();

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

            return BuildRepoQuantPayload(src, repoId, rawFiles, gpuVramMiB, ramTotalGB, modelsRoot);
        }

        public Dictionary<string, object> GetStatusSnapshot()
        {
            lock (dlLock) return JsonHelper.CloneDict(lastStatus);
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
                { "targetDir", targetDir }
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

        public async Task StartDownloadAsync(string source, string repoId, string quantName, List<HubDownloadFileSpec> files, string modelsRoot)
        {
            string src = NormalizeSource(source);
            if (!IsValidRepoId(repoId)) throw new Exception("无效的模型仓库 ID");
            if (files == null || files.Count == 0) throw new Exception("下载文件列表为空");
            if (string.IsNullOrWhiteSpace(modelsRoot)) throw new Exception("尚未配置本地模型目录");

            CancellationTokenSource cts;
            lock (dlLock)
            {
                if (isDownloading) throw new Exception("已有模型下载任务正在进行中");
                isDownloading = true;
                activeCts = new CancellationTokenSource();
                cts = activeCts;
            }

            string[] rp = repoId.Trim().Split('/');
            string safeOrg = SanitizeSafeSegment(rp[0]);
            string safeRepo = SanitizeSafeSegment(rp[1]);
            string resolvedRoot = Path.GetFullPath(modelsRoot.Trim());
            string targetDir = Path.GetFullPath(Path.Combine(resolvedRoot, safeOrg, safeRepo));
            string rootPrefix = resolvedRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

            if (!targetDir.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            {
                lock (dlLock) { isDownloading = false; activeCts = null; }
                cts.Dispose();
                throw new Exception("目标模型目录越界");
            }

            try
            {
                Directory.CreateDirectory(targetDir);
                var client = GetClientForSource(src);

                long grandTotal = 0;
                foreach (var f in files) grandTotal += Math.Max(1, f.Size);
                long grandDoneBefore = 0;

                for (int i = 0; i < files.Count; i++)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    var f = files[i];
                    string safeName = SanitizeSafeSegment(Path.GetFileName(f.Name));
                    string finalPath = Path.Combine(targetDir, safeName);
                    string partPath = finalPath + ".part";

                    Uri dlUri;
                    if (!Uri.TryCreate(f.Url, UriKind.Absolute, out dlUri) || !IsAllowedModelHost(src, dlUri))
                    {
                        throw new Exception("拒绝从非授权域名下载模型文件: " + safeName);
                    }

                    // Skip already completed file
                    if (File.Exists(finalPath))
                    {
                        long existLen = new FileInfo(finalPath).Length;
                        if (f.Size <= 0 || existLen == f.Size)
                        {
                            grandDoneBefore += Math.Max(f.Size, existLen);
                            engine.PushLog("[ModelHub] 文件已存在且完整，跳过: " + safeName, "stdout");
                            continue;
                        }
                    }

                    long resumeOffset = 0;
                    if (File.Exists(partPath))
                    {
                        long partLen = new FileInfo(partPath).Length;
                        if (f.Size > 0 && partLen == f.Size)
                        {
                            File.Move(partPath, finalPath);
                            grandDoneBefore += partLen;
                            continue;
                        }
                        if (partLen > 0 && (f.Size <= 0 || partLen < f.Size))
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
                        if (!isAppend) resumeOffset = 0;

                        long fileExpected = f.Size;
                        if (fileExpected <= 0 && resp.Content.Headers.ContentLength.HasValue)
                        {
                            fileExpected = resumeOffset + resp.Content.Headers.ContentLength.Value;
                        }
                        if (fileExpected > grandTotal) grandTotal = grandDoneBefore + fileExpected;

                        bool verifyStreamSha = !isAppend && !string.IsNullOrEmpty(f.Sha256) && f.Sha256.Length == 64;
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
            }
            catch (OperationCanceledException)
            {
                engine.PushLog("[ModelHub] 已暂停下载（已保留 .part 断点文件，下次可继续下载）", "warn");
                EmitStatus("cancelled", "已暂停下载 · 已保留断点，随时可续传", 0, src, repoId, quantName, 0, files.Count, "", 0, 0, 0, -1, targetDir);
            }
            catch (Exception ex)
            {
                engine.PushLog("[ModelHub] 模型下载失败: " + ex.Message, "error");
                EmitStatus("error", "下载失败: " + ex.Message, 0, src, repoId, quantName, 0, files.Count, "", 0, 0, 0, -1, targetDir);
            }
            finally
            {
                lock (dlLock)
                {
                    isDownloading = false;
                    if (activeCts == cts) activeCts = null;
                }
                try { cts.Dispose(); } catch { }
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
