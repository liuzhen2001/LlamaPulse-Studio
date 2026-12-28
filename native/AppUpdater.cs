using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace LlamaPulseNative
{
    internal sealed class AppUpdater : IDisposable
    {
        public const string ReleasesApiUrl = "https://api.github.com/repos/liuzhen2001/LlamaPulse-Studio/releases/latest";
        public const string ReleasesListUrl = "https://api.github.com/repos/liuzhen2001/LlamaPulse-Studio/releases?per_page=5";
        public const string ReleasesPageUrl = "https://github.com/liuzhen2001/LlamaPulse-Studio/releases";
#if MACOS
        private static readonly string SetupAssetName = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64
            ? "LlamaPulse-Studio-macos-arm64.dmg"
            : "LlamaPulse-Studio-macos-x64.dmg";
        private static readonly string ShaAssetName = SetupAssetName + ".sha256";
        private const long MaxInstallerBytes = 150L * 1024 * 1024;
#else
        private const string SetupAssetName = "LlamaPulse-Setup.exe";
        private const string ShaAssetName = "LlamaPulse-Setup.exe.sha256";
        private const long MaxInstallerBytes = 50L * 1024 * 1024;
#endif
        private const int MaxApiBytes = 2 * 1024 * 1024;

        private readonly string appDir;
        private readonly LlamaEngine engine;
        private readonly Action<string, object> broadcastFn;
        private readonly HttpClient http;

        private readonly object updateLock = new object();
        private CancellationTokenSource activeCts = null;
        private bool isUpdating = false;
        private const int CheckCacheTtlMinutes = 10;
        private Dictionary<string, object> cachedCheck = null;
        private DateTime cachedCheckUtc = DateTime.MinValue;
        private string cachedAssetUrl = "";
        private long cachedAssetSize = 0;
        private string cachedExpectedSha256 = "";
        private string cachedTag = "";
        private Dictionary<string, object> lastStatus = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "state", "idle" },
            { "pct", 0 },
            { "message", "" }
        };

        public AppUpdater(string appDir, LlamaEngine engine, Action<string, object> broadcastFn)
        {
            this.appDir = appDir;
            this.engine = engine;
            this.broadcastFn = broadcastFn;

            var handler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                AllowAutoRedirect = false,
                UseProxy = true
            };
            http = new HttpClient(handler);
            http.Timeout = Timeout.InfiniteTimeSpan;
            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "LlamaPulse-Studio/" + GetCurrentVersionString());
            http.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/vnd.github+json");
        }

        public static string GetCurrentVersionString()
        {
            try
            {
                Version v = Assembly.GetExecutingAssembly().GetName().Version;
                if (v != null)
                {
                    return string.Format("{0}.{1}.{2}", v.Major, v.Minor, Math.Max(0, v.Build));
                }
            }
            catch { }
            return "1.8.2";
        }

        public bool IsUpdating
        {
            get { lock (updateLock) return isUpdating; }
        }

        public static int CompareSemVer(string a, string b)
        {
            int[] va = ParseSemVerParts(a);
            int[] vb = ParseSemVerParts(b);
            for (int i = 0; i < 3; i++)
            {
                if (va[i] != vb[i]) return va[i].CompareTo(vb[i]);
            }
            return 0;
        }

        private static int[] ParseSemVerParts(string raw)
        {
            int[] parts = new[] { 0, 0, 0 };
            if (string.IsNullOrWhiteSpace(raw)) return parts;
            string s = raw.Trim();
            if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase)) s = s.Substring(1);
            int dashIdx = s.IndexOfAny(new[] { '-', '+' });
            if (dashIdx >= 0) s = s.Substring(0, dashIdx);
            string[] segs = s.Split('.');
            for (int i = 0; i < Math.Min(3, segs.Length); i++)
            {
                int val;
                if (int.TryParse(segs[i].Trim(), out val) && val >= 0) parts[i] = val;
            }
            return parts;
        }

        public static bool IsAllowedGitHubUri(Uri uri)
        {
            if (uri == null || !uri.IsAbsoluteUri) return false;
            if (uri.Scheme != Uri.UriSchemeHttps) return false;
            string host = (uri.DnsSafeHost ?? "").Trim().TrimEnd('.').ToLowerInvariant();
            if (host == "github.com" || host == "api.github.com") return true;
            if (host.EndsWith(".github.com") || host.EndsWith(".githubusercontent.com") || host.EndsWith(".githubassets.com"))
                return true;
            return false;
        }

        private async Task<HttpResponseMessage> SendValidatedAsync(Uri startUri, HttpCompletionOption opt, CancellationToken ct)
        {
            Uri currentUri = startUri;
            for (int hop = 0; hop <= 5; hop++)
            {
                if (!IsAllowedGitHubUri(currentUri))
                {
                    throw new Exception("拒绝访问非官方域名: " + (currentUri != null ? currentUri.Host : "null"));
                }
                HttpResponseMessage resp;
                using (var req = new HttpRequestMessage(HttpMethod.Get, currentUri))
                {
                    resp = await http.SendAsync(req, opt, ct).ConfigureAwait(false);
                }
                int code = (int)resp.StatusCode;
                if (code == 301 || code == 302 || code == 303 || code == 307 || code == 308)
                {
                    Uri loc = resp.Headers.Location;
                    resp.Dispose();
                    if (loc == null || hop == 5) throw new Exception("更新请求重定向次数过多或目标为空");
                    currentUri = loc.IsAbsoluteUri ? loc : new Uri(currentUri, loc);
                    continue;
                }
                return resp;
            }
            throw new Exception("无法完成更新请求");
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
                        throw new InvalidDataException("更新响应体超出安全大小上限");
                    }
                    ms.Write(buf, 0, n);
                }
                return System.Text.Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        public Dictionary<string, object> GetStatusSnapshot()
        {
            lock (updateLock) return JsonHelper.CloneDict(lastStatus);
        }

        private void EmitStatus(string state, string message, int pct, string version, long receivedBytes, long totalBytes, double speedMBps)
        {
            var payload = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "state", state },
                { "message", message },
                { "pct", pct },
                { "version", version ?? "" },
                { "receivedBytes", receivedBytes },
                { "totalBytes", totalBytes },
                { "speedMBps", Math.Round(speedMBps * 100.0) / 100.0 }
            };
            lock (updateLock) lastStatus = payload;
            broadcastFn("app_update", payload);
        }

        public async Task<Dictionary<string, object>> CheckForUpdateAsync(CancellationToken ct)
        {
            string currentVer = GetCurrentVersionString();
            Dictionary<string, object> releaseDict = null;

            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                cts.CancelAfter(15000);
                using (var resp = await SendValidatedAsync(new Uri(ReleasesApiUrl), HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false))
                {
                    if (resp.IsSuccessStatusCode)
                    {
                        string json = await ReadStringWithLimitAsync(resp.Content, MaxApiBytes, cts.Token).ConfigureAwait(false);
                        releaseDict = JsonHelper.DeserializeDict(json);
                    }
                    else if (resp.StatusCode == HttpStatusCode.NotFound)
                    {
                        using (var listResp = await SendValidatedAsync(new Uri(ReleasesListUrl), HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false))
                        {
                            listResp.EnsureSuccessStatusCode();
                            string listJson = await ReadStringWithLimitAsync(listResp.Content, MaxApiBytes, cts.Token).ConfigureAwait(false);
                            var arr = JsonHelper.Deserialize(listJson) as object[];
                            if (arr != null)
                            {
                                foreach (var o in arr)
                                {
                                    var d = o as Dictionary<string, object>;
                                    if (d == null) continue;
                                    if (JsonHelper.GetBool(d, "draft", false) || JsonHelper.GetBool(d, "prerelease", false)) continue;
                                    releaseDict = d;
                                    break;
                                }
                            }
                        }
                    }
                    else
                    {
                        throw new Exception("GitHub API 返回状态 " + (int)resp.StatusCode);
                    }
                }

                if (releaseDict == null)
                {
                    throw new Exception("未在 GitHub Releases 中找到正式发行版本");
                }

                string tag = JsonHelper.GetStr(releaseDict, "tag_name").Trim();
                string latestVer = tag.StartsWith("v", StringComparison.OrdinalIgnoreCase) ? tag.Substring(1) : tag;
                string title = JsonHelper.GetStr(releaseDict, "name", tag);
                string body = JsonHelper.GetStr(releaseDict, "body", "");
                if (body.Length > 2000) body = body.Substring(0, 2000) + "\n...";
                string htmlUrl = JsonHelper.GetStr(releaseDict, "html_url", ReleasesPageUrl);
                string publishedAt = JsonHelper.GetStr(releaseDict, "published_at", "");

                string assetUrl = "";
                long assetSize = 0;
                string expectedSha = "";
                string shaFileUrl = "";

                var assets = JsonHelper.GetList(releaseDict, "assets");
                if (assets != null)
                {
                    foreach (var ao in assets)
                    {
                        var ad = ao as Dictionary<string, object>;
                        if (ad == null) continue;
                        string name = JsonHelper.GetStr(ad, "name");
                        string url = JsonHelper.GetStr(ad, "browser_download_url");
                        if (string.Equals(name, SetupAssetName, StringComparison.OrdinalIgnoreCase))
                        {
                            assetUrl = url;
                            assetSize = JsonHelper.GetLong(ad, "size", 0);
                            string digest = JsonHelper.GetStr(ad, "digest").Trim();
                            if (digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                            {
                                string hex = digest.Substring(7).Trim().ToLowerInvariant();
                                if (Regex.IsMatch(hex, @"^[0-9a-f]{64}$")) expectedSha = hex;
                            }
                        }
                        else if (string.Equals(name, ShaAssetName, StringComparison.OrdinalIgnoreCase))
                        {
                            shaFileUrl = url;
                        }
                    }
                }

                // Fallback: fetch .sha256 asset if GitHub API did not include digest
                if (string.IsNullOrEmpty(expectedSha) && !string.IsNullOrEmpty(shaFileUrl))
                {
                    Uri shaUri;
                    if (Uri.TryCreate(shaFileUrl, UriKind.Absolute, out shaUri) && IsAllowedGitHubUri(shaUri))
                    {
                        try
                        {
                            using (var sr = await SendValidatedAsync(shaUri, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false))
                            {
                                if (sr.IsSuccessStatusCode)
                                {
                                    string shaTxt = await ReadStringWithLimitAsync(sr.Content, 4096, cts.Token).ConfigureAwait(false);
                                    var m = Regex.Match(shaTxt, @"\b([0-9a-fA-F]{64})\b");
                                    if (m.Success) expectedSha = m.Groups[1].Value.ToLowerInvariant();
                                }
                            }
                        }
                        catch { }
                    }
                }

                Uri parsedAssetUri;
                bool hasValidSha = !string.IsNullOrEmpty(expectedSha) && Regex.IsMatch(expectedSha, "^[0-9a-f]{64}$", RegexOptions.IgnoreCase);
                bool canAuto = !string.IsNullOrEmpty(assetUrl) &&
                               hasValidSha &&
                               Uri.TryCreate(assetUrl, UriKind.Absolute, out parsedAssetUri) &&
                               IsAllowedGitHubUri(parsedAssetUri);
                bool hasUpdate = CompareSemVer(latestVer, currentVer) > 0;

                var result = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "ok", true },
                    { "currentVersion", currentVer },
                    { "latestVersion", latestVer },
                    { "tag", tag },
                    { "hasUpdate", hasUpdate },
                    { "title", title },
                    { "releaseNotes", body },
                    { "publishedAt", publishedAt },
                    { "htmlUrl", htmlUrl },
                    { "assetName", SetupAssetName },
                    { "assetSize", assetSize },
                    { "sha256", expectedSha },
                    { "canAutoUpdate", canAuto }
                };

                lock (updateLock)
                {
                    cachedCheck = JsonHelper.CloneDict(result);
                    cachedCheckUtc = DateTime.UtcNow;
                    cachedAssetUrl = assetUrl;
                    cachedAssetSize = assetSize;
                    cachedExpectedSha256 = expectedSha;
                    cachedTag = tag;
                }
                return result;
            }
        }

        public void Cancel()
        {
            CancellationTokenSource cts;
            lock (updateLock) cts = activeCts;
            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
            }
        }

        public async Task StartUpdateAsync(Action onShutdownRequested)
        {
            CancellationTokenSource cts;
            lock (updateLock)
            {
                if (isUpdating) throw new Exception("正在执行更新任务，请稍候");
                isUpdating = true;
                activeCts = new CancellationTokenSource();
                cts = activeCts;
            }

            string tempDir = "";
            string tmpFile = "";
            string finalFile = "";
            string tagLabel = "";

            try
            {
                string assetUrl;
                long expectedSize;
                string expectedSha;
                bool hasUpdate;
                bool cacheExpired;
                lock (updateLock)
                {
                    assetUrl = cachedAssetUrl;
                    expectedSize = cachedAssetSize;
                    expectedSha = cachedExpectedSha256;
                    tagLabel = cachedTag;
                    hasUpdate = cachedCheck != null && JsonHelper.GetBool(cachedCheck, "hasUpdate", false);
                    cacheExpired = cachedCheckUtc == DateTime.MinValue || (DateTime.UtcNow - cachedCheckUtc).TotalMinutes >= CheckCacheTtlMinutes;
                }

                if (string.IsNullOrEmpty(assetUrl) || !hasUpdate || cacheExpired)
                {
                    EmitStatus("checking", "正在检查最新版本信息...", 2, "", 0, 0, 0);
                    var info = await CheckForUpdateAsync(cts.Token).ConfigureAwait(false);
                    hasUpdate = JsonHelper.GetBool(info, "hasUpdate", false);
                    if (!hasUpdate)
                    {
                        EmitStatus("up_to_date", "当前已是最新版本 (v" + GetCurrentVersionString() + ")", 100, GetCurrentVersionString(), 0, 0, 0);
                        return;
                    }
                    lock (updateLock)
                    {
                        assetUrl = cachedAssetUrl;
                        expectedSize = cachedAssetSize;
                        expectedSha = cachedExpectedSha256;
                        tagLabel = cachedTag;
                    }
                }

                // H4: Refuse auto-update without a valid 64-char SHA-256 checksum
                if (string.IsNullOrEmpty(expectedSha) || !Regex.IsMatch(expectedSha, "^[0-9a-f]{64}$", RegexOptions.IgnoreCase))
                {
                    throw new Exception("该版本未提供有效的 SHA-256 校验文件，为保障安全已拒绝自动安装，请前往 GitHub Releases 手动下载更新");
                }

                Uri dlUri;
                if (string.IsNullOrEmpty(assetUrl) || !Uri.TryCreate(assetUrl, UriKind.Absolute, out dlUri) || !IsAllowedGitHubUri(dlUri))
                {
                    throw new Exception("未找到来自官方 GitHub 的安装包下载地址");
                }

                string safeTag = Regex.Replace(string.IsNullOrEmpty(tagLabel) ? "latest" : tagLabel, @"[^A-Za-z0-9._-]", "_");
                // H4: Use an unpredictable per-run temp subdirectory and reject reparse points
                tempDir = Path.Combine(Path.GetTempPath(), "LlamaPulse-Update-" + Guid.NewGuid().ToString("N").Substring(0, 12));
                if (Directory.Exists(tempDir) || File.Exists(tempDir))
                {
                    throw new Exception("更新临时目录冲突，请重试");
                }
                Directory.CreateDirectory(tempDir);
                if ((File.GetAttributes(tempDir) & FileAttributes.ReparsePoint) != 0)
                {
                    throw new Exception("更新临时目录存在不安全的链接点，已中止");
                }
#if MACOS
                string extDmg = ".dmg";
                tmpFile = Path.Combine(tempDir, "LlamaPulse-Studio-" + safeTag + extDmg + ".tmp");
                finalFile = Path.Combine(tempDir, "LlamaPulse-Studio-" + safeTag + extDmg);
#else
                tmpFile = Path.Combine(tempDir, "LlamaPulse-Setup-" + safeTag + ".exe.tmp");
                finalFile = Path.Combine(tempDir, "LlamaPulse-Setup-" + safeTag + ".exe");
#endif
                if (File.Exists(tmpFile)) { try { File.Delete(tmpFile); } catch { } }
                if (File.Exists(finalFile)) { try { File.Delete(finalFile); } catch { } }

                long maxBytes = expectedSize > 0 ? Math.Min(MaxInstallerBytes, expectedSize + 64 * 1024) : MaxInstallerBytes;
                EmitStatus("downloading", "正在连接 GitHub 下载安装包 " + safeTag + "...", 4, safeTag, 0, expectedSize, 0);
                engine.PushLog("[LlamaPulse] 开始下载客户端更新包: " + SetupAssetName + " (" + safeTag + ")", "stdout");

                string actualHex;
                using (var resp = await SendValidatedAsync(dlUri, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false))
                {
                    resp.EnsureSuccessStatusCode();
                    long totalBytes = resp.Content.Headers.ContentLength ?? expectedSize;
                    if (totalBytes > MaxInstallerBytes) throw new Exception("安装包体积异常超出安全上限");

                    using (var sha = SHA256.Create())
                    using (var netStream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    using (var fs = new FileStream(tmpFile, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
                    {
                        byte[] buf = new byte[65536];
                        long rec = 0;
                        var sw = Stopwatch.StartNew();
                        long lastUiMs = 0;

                        while (true)
                        {
                            int n = await netStream.ReadAsync(buf, 0, buf.Length, cts.Token).ConfigureAwait(false);
                            if (n <= 0) break;
                            rec += n;
                            if (rec > maxBytes) throw new Exception("下载安装包体积异常超出预期上限");
                            sha.TransformBlock(buf, 0, n, null, 0);
                            await fs.WriteAsync(buf, 0, n, cts.Token).ConfigureAwait(false);

                            long elapsedMs = sw.ElapsedMilliseconds;
                            if (elapsedMs - lastUiMs >= 160 || (totalBytes > 0 && rec == totalBytes))
                            {
                                lastUiMs = elapsedMs;
                                double sec = Math.Max(0.1, elapsedMs / 1000.0);
                                double mbps = (rec / (1024.0 * 1024.0)) / sec;
                                int pct = totalBytes > 0 ? (int)Math.Min(92, Math.Max(5, Math.Round((double)rec / totalBytes * 88.0) + 4)) : 50;
                                EmitStatus(
                                    "downloading",
                                    string.Format("正在下载更新包 {0} · {1:F2} / {2:F2} MB ({3:F2} MB/s)",
                                        safeTag,
                                        rec / (1024.0 * 1024.0),
                                        totalBytes / (1024.0 * 1024.0),
                                        mbps),
                                    pct, safeTag, rec, totalBytes, mbps);
                            }
                        }

                        if (expectedSize > 0 && rec != expectedSize)
                        {
                            throw new Exception(string.Format("安装包不完整 (实收 {0} 字节, 预期 {1} 字节)", rec, expectedSize));
                        }
                        sha.TransformFinalBlock(new byte[0], 0, 0);
                        actualHex = BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
                    }
                }

                EmitStatus("verifying", "正在校验安装包 SHA-256 完整性...", 95, safeTag, expectedSize, expectedSize, 0);
                if (!string.Equals(expectedSha, actualHex, StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(tmpFile); } catch { }
                    throw new Exception("安装包 SHA-256 校验失败，已中止更新并删除临时文件");
                }
                engine.PushLog("[LlamaPulse] 更新包 SHA-256 校验通过: " + actualHex.Substring(0, 12) + "...", "stdout");

                File.Move(tmpFile, finalFile);

#if MACOS
                string openTarget = finalFile;
                try
                {
                    string dlDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
                    if (Directory.Exists(dlDir))
                    {
                        string dlDest = Path.Combine(dlDir, "LlamaPulse-Studio-" + safeTag + ".dmg");
                        if (File.Exists(dlDest)) File.Delete(dlDest);
                        File.Move(finalFile, dlDest);
                        openTarget = dlDest;
                    }
                }
                catch { }
                try
                {
                    var openPsi = new ProcessStartInfo("/usr/bin/open") { UseShellExecute = false, CreateNoWindow = true };
                    openPsi.ArgumentList.Add(openTarget);
                    Process.Start(openPsi);
                }
                catch { }
                EmitStatus("done", "更新包已校验并在 Finder 中打开，请将 LlamaPulse Studio 拖入 Applications 替换完成更新", 100, safeTag, expectedSize, expectedSize, 0);
                return;
#else
                EmitStatus("installing", "校验通过，正在自动安装并重启新版本...", 100, safeTag, expectedSize, expectedSize, 0);
                await Task.Delay(350).ConfigureAwait(false);

                await engine.StopEngineAsync("update").ConfigureAwait(false);

                int selfPid = Process.GetCurrentProcess().Id;
                string updaterArgs = string.Format(
                    "--update --dir {0} --relaunch --pid {1}",
                    LlamaEngine.QuoteArg(appDir),
                    selfPid
                );
                var psi = new ProcessStartInfo
                {
                    FileName = finalFile,
                    Arguments = updaterArgs,
                    WorkingDirectory = tempDir,
                    UseShellExecute = false
                };
                Process.Start(psi);

                if (onShutdownRequested != null)
                {
                    onShutdownRequested();
                }
#endif
            }
            catch (OperationCanceledException)
            {
                try { if (!string.IsNullOrEmpty(tmpFile) && File.Exists(tmpFile)) File.Delete(tmpFile); } catch { }
                try { if (!string.IsNullOrEmpty(tempDir) && Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
                EmitStatus("cancelled", "已取消更新下载", 0, tagLabel, 0, 0, 0);
            }
            catch (Exception ex)
            {
                try { if (!string.IsNullOrEmpty(tmpFile) && File.Exists(tmpFile)) File.Delete(tmpFile); } catch { }
                try { if (!string.IsNullOrEmpty(tempDir) && Directory.Exists(tempDir)) Directory.Delete(tempDir, true); } catch { }
                engine.PushLog("[LlamaPulse] 检查/下载更新失败: " + ex.Message, "error");
                EmitStatus("error", "更新失败: " + ex.Message, 0, tagLabel, 0, 0, 0);
            }
            finally
            {
                lock (updateLock)
                {
                    isUpdating = false;
                    if (activeCts == cts) activeCts = null;
                }
                try { cts.Dispose(); } catch { }
            }
        }

        public void Dispose()
        {
            Cancel();
            try { http.Dispose(); } catch { }
        }
    }
}
