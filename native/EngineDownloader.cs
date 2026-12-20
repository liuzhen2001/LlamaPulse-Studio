using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace LlamaPulseNative
{
    internal sealed class EngineDownloader : IDisposable
    {
        private readonly string appDir;
        private readonly AppStore store;
        private readonly LlamaEngine engine;
        private readonly Action<string, object> broadcastFn;
        private readonly HttpClient http;

        private readonly object dlLock = new object();
        private CancellationTokenSource activeCts = null;
        private bool isDownloading = false;
        private Dictionary<string, object> lastStatus = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            { "state", "idle" },
            { "pct", 0 },
            { "message", "" }
        };

        public EngineDownloader(string appDir, AppStore store, LlamaEngine engine, Action<string, object> broadcastFn)
        {
            this.appDir = appDir;
            this.store = store;
            this.engine = engine;
            this.broadcastFn = broadcastFn;

            var handler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                AllowAutoRedirect = false
            };
            http = new HttpClient(handler);
            http.Timeout = Timeout.InfiniteTimeSpan;
            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "LlamaPulse-Studio/1.1");
        }

        private const int MaxZipEntries = 2000;
        private const long MaxTotalExtractedBytes = 4L * 1024 * 1024 * 1024;
        private const long MaxFallbackDownloadBytes = 2L * 1024 * 1024 * 1024;

        private static bool IsAllowedGitHubUri(Uri uri)
        {
            if (uri == null || !uri.IsAbsoluteUri) return false;
            if (uri.Scheme != Uri.UriSchemeHttps) return false;
            string host = (uri.DnsSafeHost ?? "").Trim().TrimEnd('.').ToLowerInvariant();
            if (host == "github.com" || host == "api.github.com") return true;
            if (host.EndsWith(".github.com") || host.EndsWith(".githubusercontent.com") || host.EndsWith(".githubassets.com"))
                return true;
            return false;
        }

        private async Task<HttpResponseMessage> SendWithValidatedRedirectsAsync(Uri startUri, HttpCompletionOption opt, CancellationToken ct)
        {
            Uri currentUri = startUri;
            for (int hop = 0; hop <= 5; hop++)
            {
                if (!IsAllowedGitHubUri(currentUri))
                {
                    throw new Exception("拒绝从非官方域名下载: " + (currentUri != null ? currentUri.Host : "null"));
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
                    if (loc == null || hop == 5) throw new Exception("下载重定向次数过多或目标为空");
                    currentUri = loc.IsAbsoluteUri ? loc : new Uri(currentUri, loc);
                    continue;
                }
                return resp;
            }
            throw new Exception("无法完成下载请求");
        }

        public Dictionary<string, object> GetStatusSnapshot()
        {
            lock (dlLock) return JsonHelper.CloneDict(lastStatus);
        }

        private void EmitStatus(string state, string message, int pct = 0, string backend = "", string tag = "", int fileIndex = 0, int fileCount = 0, string fileName = "", long receivedBytes = 0, long totalBytes = 0, double speedMBps = 0, string targetDir = "")
        {
            var payload = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "state", state },
                { "message", message },
                { "pct", pct },
                { "backend", backend },
                { "tag", tag },
                { "fileIndex", fileIndex },
                { "fileCount", fileCount },
                { "fileName", fileName },
                { "receivedBytes", receivedBytes },
                { "totalBytes", totalBytes },
                { "speedMBps", Math.Round(speedMBps * 100.0) / 100.0 },
                { "targetDir", targetDir }
            };
            lock (dlLock) lastStatus = payload;
            broadcastFn("engine_download", payload);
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

        public static Dictionary<string, object> CheckEngineDir(string dir)
        {
            bool exists = false;
            bool hasCuda = false;
            bool hasVulkan = false;
            string exePath = "";
            string normalized = (dir ?? "").Trim();

            if (!string.IsNullOrEmpty(normalized))
            {
                try
                {
                    exePath = Path.Combine(normalized, "llama-server.exe");
                    exists = File.Exists(exePath);
                    if (exists)
                    {
                        hasCuda = File.Exists(Path.Combine(normalized, "ggml-cuda.dll"));
                        hasVulkan = File.Exists(Path.Combine(normalized, "ggml-vulkan.dll"));
                    }
                }
                catch { }
            }

            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "dir", normalized },
                { "exists", exists },
                { "exePath", exists ? exePath : "" },
                { "hasCuda", hasCuda },
                { "hasVulkan", hasVulkan }
            };
        }

        private sealed class ReleaseAsset
        {
            public string Name;
            public string Url;
            public long Size;
            public string Digest;
        }

        private static bool TryExtractMatchingAssets(Dictionary<string, object> relDict, out List<ReleaseAsset> matched)
        {
            matched = new List<ReleaseAsset>();
            var assetsList = JsonHelper.GetList(relDict, "assets");
            if (assetsList == null || assetsList.Count == 0) return false;
            foreach (var aObj in assetsList)
            {
                var ad = aObj as Dictionary<string, object>;
                if (ad == null) continue;
                string name = JsonHelper.GetStr(ad, "name");
                string url = JsonHelper.GetStr(ad, "browser_download_url");
                long sz = JsonHelper.GetLong(ad, "size", 0);
                string digest = JsonHelper.GetStr(ad, "digest", "").Trim();
                if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(url) &&
                    Regex.IsMatch(name, @"bin-win-.*-x64\.zip$", RegexOptions.IgnoreCase))
                {
                    matched.Add(new ReleaseAsset { Name = name, Url = url, Size = sz, Digest = digest });
                }
            }
            return matched.Count > 0;
        }

        private static string ComputeFileSha256Hex(string filePath)
        {
            using (var sha = SHA256.Create())
            using (var fs = File.OpenRead(filePath))
            {
                byte[] hash = sha.ComputeHash(fs);
                return BitConverter.ToString(hash).Replace("-", "").ToLowerInvariant();
            }
        }

        private static void MoveDirectoryContents(string srcDir, string dstDir, string backupDir, List<string> movedEntries, List<string> backedUpEntries)
        {
            Directory.CreateDirectory(dstDir);
            string srcRoot = Path.GetFullPath(srcDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string[] files = Directory.GetFiles(srcDir, "*", SearchOption.AllDirectories);
            foreach (string srcFile in files)
            {
                string rel = srcFile.Substring(srcRoot.Length);
                string dstFile = Path.Combine(dstDir, rel);
                string dstParent = Path.GetDirectoryName(dstFile);
                if (!string.IsNullOrEmpty(dstParent)) Directory.CreateDirectory(dstParent);

                if (File.Exists(dstFile))
                {
                    string bakFile = Path.Combine(backupDir, rel);
                    string bakParent = Path.GetDirectoryName(bakFile);
                    if (!string.IsNullOrEmpty(bakParent)) Directory.CreateDirectory(bakParent);
                    if (File.Exists(bakFile)) File.Delete(bakFile);
                    File.Move(dstFile, bakFile);
                    backedUpEntries.Add(rel);
                }

                File.Move(srcFile, dstFile);
                movedEntries.Add(rel);
            }
        }

        private static void RollbackMove(string dstDir, string backupDir, List<string> movedEntries, List<string> backedUpEntries)
        {
            for (int i = movedEntries.Count - 1; i >= 0; i--)
            {
                try
                {
                    string dstFile = Path.Combine(dstDir, movedEntries[i]);
                    if (File.Exists(dstFile)) File.Delete(dstFile);
                }
                catch { }
            }
            for (int i = backedUpEntries.Count - 1; i >= 0; i--)
            {
                try
                {
                    string bakFile = Path.Combine(backupDir, backedUpEntries[i]);
                    string dstFile = Path.Combine(dstDir, backedUpEntries[i]);
                    if (File.Exists(bakFile))
                    {
                        string dstParent = Path.GetDirectoryName(dstFile);
                        if (!string.IsNullOrEmpty(dstParent)) Directory.CreateDirectory(dstParent);
                        if (File.Exists(dstFile)) File.Delete(dstFile);
                        File.Move(bakFile, dstFile);
                    }
                }
                catch { }
            }
        }

        public async Task StartDownloadAsync(string requestedDir, string backend)
        {
            CancellationTokenSource cts;
            lock (dlLock)
            {
                if (isDownloading) throw new Exception("已有引擎下载任务正在进行中");
                isDownloading = true;
                activeCts = new CancellationTokenSource();
                cts = activeCts;
            }

            string targetDir = (requestedDir ?? "").Trim();
            if (string.IsNullOrEmpty(targetDir))
            {
                targetDir = Path.Combine(appDir, "llama-cpp");
            }
            string chosenBackend = string.IsNullOrEmpty(backend) ? "cuda13" : backend.Trim().ToLowerInvariant();
            var tempZips = new List<string>();
            string runId = Guid.NewGuid().ToString("N").Substring(0, 8);
            string stagingDir = Path.Combine(targetDir, ".staging_" + runId);
            string backupDir = Path.Combine(targetDir, ".bak_" + runId);

            try
            {
                Directory.CreateDirectory(targetDir);
                EmitStatus("fetching", "正在连接 GitHub 获取最新 llama.cpp 发行版列表...", 2, chosenBackend, "", 0, 0, "", 0, 0, 0, targetDir);
                engine.PushLog("[LlamaPulse] 正在查询官方 ggml-org/llama.cpp 最新 Windows 构建版本...", "stdout");

                string relJson;
                using (var metaCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token))
                {
                    metaCts.CancelAfter(20000);
                    using (var resp = await SendWithValidatedRedirectsAsync(new Uri("https://api.github.com/repos/ggml-org/llama.cpp/releases?per_page=10"), HttpCompletionOption.ResponseContentRead, metaCts.Token).ConfigureAwait(false))
                    {
                        resp.EnsureSuccessStatusCode();
                        relJson = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    }
                }

                var relArray = JsonHelper.Deserialize(relJson) as object[];
                if (relArray == null || relArray.Length == 0) throw new Exception("未能获取到 llama.cpp 发布版本列表");

                string tag = "";
                var winAssets = new List<ReleaseAsset>();
                string fallbackTag = "";
                var fallbackAssets = new List<ReleaseAsset>();

                foreach (var relObj in relArray)
                {
                    var relDict = relObj as Dictionary<string, object>;
                    if (relDict == null) continue;
                    bool isDraft = JsonHelper.GetBool(relDict, "draft", false);
                    if (isDraft) continue;
                    bool isPrerelease = JsonHelper.GetBool(relDict, "prerelease", false);

                    List<ReleaseAsset> matched;
                    if (!TryExtractMatchingAssets(relDict, out matched)) continue;

                    if (!isPrerelease)
                    {
                        tag = JsonHelper.GetStr(relDict, "tag_name");
                        winAssets = matched;
                        break;
                    }
                    else if (fallbackAssets.Count == 0)
                    {
                        fallbackTag = JsonHelper.GetStr(relDict, "tag_name");
                        fallbackAssets = matched;
                    }
                }

                if (winAssets.Count == 0 && fallbackAssets.Count > 0)
                {
                    tag = fallbackTag;
                    winAssets = fallbackAssets;
                }

                if (winAssets.Count == 0) throw new Exception("未在最近发行版中找到适用于 Windows x64 的压缩包");

                var downloadQueue = SelectAssetsForBackend(winAssets, chosenBackend);
                if (downloadQueue.Count == 0) throw new Exception("当前版本中未找到对应后端 (" + chosenBackend + ") 的 Windows 安装包");

                long grandTotal = 0;
                foreach (var a in downloadQueue) grandTotal += Math.Max(1, a.Size);
                long grandDownloadedBefore = 0;

                for (int i = 0; i < downloadQueue.Count; i++)
                {
                    var asset = downloadQueue[i];
                    Uri assetUri;
                    if (!Uri.TryCreate(asset.Url, UriKind.Absolute, out assetUri) || !IsAllowedGitHubUri(assetUri))
                    {
                        throw new Exception("拒绝下载非官方来源的文件: " + asset.Name);
                    }

                    string tmpZip = Path.Combine(targetDir, ".dl_" + runId + "_" + i + ".tmp");
                    tempZips.Add(tmpZip);
                    if (File.Exists(tmpZip)) { try { File.Delete(tmpZip); } catch { } }

                    engine.PushLog(string.Format("[LlamaPulse] 开始下载 ({0}/{1}): {2}", i + 1, downloadQueue.Count, asset.Name), "stdout");

                    long maxAllowedBytes = asset.Size > 0 ? (asset.Size + 64 * 1024) : MaxFallbackDownloadBytes;
                    using (var resp = await SendWithValidatedRedirectsAsync(assetUri, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false))
                    {
                        resp.EnsureSuccessStatusCode();
                        long contentLen = resp.Content.Headers.ContentLength ?? asset.Size;
                        using (var netStream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        using (var fs = new FileStream(tmpZip, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
                        {
                            byte[] buf = new byte[65536];
                            long fileRec = 0;
                            var sw = System.Diagnostics.Stopwatch.StartNew();
                            long lastUiMs = 0;

                            while (true)
                            {
                                int n = await netStream.ReadAsync(buf, 0, buf.Length, cts.Token).ConfigureAwait(false);
                                if (n <= 0) break;
                                fileRec += n;
                                if (fileRec > maxAllowedBytes)
                                    throw new Exception("下载文件体积异常超出预期上限: " + asset.Name);
                                await fs.WriteAsync(buf, 0, n, cts.Token).ConfigureAwait(false);

                                long elapsedMs = sw.ElapsedMilliseconds;
                                if (elapsedMs - lastUiMs >= 160 || fileRec == contentLen)
                                {
                                    lastUiMs = elapsedMs;
                                    double sec = Math.Max(0.1, elapsedMs / 1000.0);
                                    double mbps = (fileRec / (1024.0 * 1024.0)) / sec;
                                    long totalRec = grandDownloadedBefore + fileRec;
                                    int pct = (int)Math.Min(85, Math.Max(3, Math.Round((double)totalRec / Math.Max(1, grandTotal) * 82.0) + 3));
                                    EmitStatus(
                                        "downloading",
                                        string.Format("正在下载 ({0}/{1}) {2} · {3:F1} / {4:F1} MB ({5:F1} MB/s)", i + 1, downloadQueue.Count, asset.Name, fileRec / (1024.0 * 1024.0), contentLen / (1024.0 * 1024.0), mbps),
                                        pct, chosenBackend, tag, i + 1, downloadQueue.Count, asset.Name, fileRec, contentLen, mbps, targetDir
                                    );
                                }
                            }

                            if (asset.Size > 0 && fileRec != asset.Size)
                            {
                                throw new Exception(string.Format("下载文件不完整 ({0}: 实收 {1} 字节, 预期 {2} 字节)", asset.Name, fileRec, asset.Size));
                            }
                        }

                        // Verify official GitHub API SHA-256 digest before extracting anything (fail closed if missing)
                        if (string.IsNullOrEmpty(asset.Digest) || !asset.Digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                        {
                            throw new Exception(string.Format("官方发行版缺少 SHA-256 校验摘要 ({0})，已拒绝自动解压安装", asset.Name));
                        }
                        string expectedHex = asset.Digest.Substring(7).Trim().ToLowerInvariant();
                        if (!Regex.IsMatch(expectedHex, "^[0-9a-f]{64}$"))
                        {
                            throw new Exception(string.Format("官方发行版 SHA-256 校验摘要格式无效 ({0})，已拒绝自动解压安装", asset.Name));
                        }
                        EmitStatus("verifying", string.Format("正在校验 ({0}/{1}) {2} 的 SHA-256 签名...", i + 1, downloadQueue.Count, asset.Name), 86, chosenBackend, tag, i + 1, downloadQueue.Count, asset.Name, 0, 0, 0, targetDir);
                        string actualHex = ComputeFileSha256Hex(tmpZip);
                        if (!string.Equals(expectedHex, actualHex, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new Exception(string.Format("SHA-256 校验失败 ({0})，文件可能已损坏或被篡改", asset.Name));
                        }
                        engine.PushLog(string.Format("[LlamaPulse] SHA-256 校验通过: {0} ({1}...)", asset.Name, actualHex.Substring(0, 12)), "stdout");

                        grandDownloadedBefore += Math.Max(asset.Size, contentLen);
                    }
                }

                // Extract into isolated staging directory first so existing working engine stays untouched on cancel/error
                if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, true);
                Directory.CreateDirectory(stagingDir);
                string resolvedStaging = Path.GetFullPath(stagingDir);
                string stagingPrefix = resolvedStaging.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                long cumulativeExtracted = 0;
                int totalEntries = 0;

                for (int i = 0; i < tempZips.Count; i++)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    EmitStatus("extracting", string.Format("正在安全解压 ({0}/{1}) {2}...", i + 1, tempZips.Count, downloadQueue[i].Name), 88 + (int)Math.Round(((i + 1.0) / tempZips.Count) * 7.0), chosenBackend, tag, i + 1, tempZips.Count, downloadQueue[i].Name, 0, 0, 0, targetDir);

                    using (var zip = ZipFile.OpenRead(tempZips[i]))
                    {
                        foreach (var entry in zip.Entries)
                        {
                            cts.Token.ThrowIfCancellationRequested();
                            totalEntries++;
                            if (totalEntries > MaxZipEntries)
                                throw new Exception("压缩包条目数量异常超出上限");
                            if (string.IsNullOrEmpty(entry.Name)) continue; // directory entry
                            string destPath = Path.GetFullPath(Path.Combine(resolvedStaging, entry.FullName));
                            if (!destPath.StartsWith(stagingPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                            Directory.CreateDirectory(Path.GetDirectoryName(destPath));
                            using (var es = entry.Open())
                            using (var dfs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None))
                            {
                                byte[] ebuf = new byte[65536];
                                int er;
                                while ((er = es.Read(ebuf, 0, ebuf.Length)) > 0)
                                {
                                    cts.Token.ThrowIfCancellationRequested();
                                    cumulativeExtracted += er;
                                    if (cumulativeExtracted > MaxTotalExtractedBytes)
                                        throw new Exception("解压总大小异常超出 4GB 上限");
                                    dfs.Write(ebuf, 0, er);
                                }
                            }
                        }
                    }
                }

                // Locate llama-server.exe inside stagingDir (handles flat or nested archive layout)
                string stagingContentDir = stagingDir;
                if (!File.Exists(Path.Combine(stagingDir, "llama-server.exe")))
                {
                    string[] found = Directory.GetFiles(stagingDir, "llama-server.exe", SearchOption.AllDirectories);
                    if (found.Length > 0) stagingContentDir = Path.GetDirectoryName(found[0]);
                }
                string stagedExe = Path.Combine(stagingContentDir, "llama-server.exe");
                if (!File.Exists(stagedExe) || new FileInfo(stagedExe).Length <= 0)
                {
                    throw new Exception("解压完成但未在压缩包中找到有效的 llama-server.exe");
                }

                // Only stop the currently running engine right before swapping verified files in
                EmitStatus("extracting", "正在切换新版引擎文件...", 97, chosenBackend, tag, downloadQueue.Count, downloadQueue.Count, "", 0, 0, 0, targetDir);
                await engine.StopEngineAsync("update").ConfigureAwait(false);
                await Task.Delay(250).ConfigureAwait(false);

                Directory.CreateDirectory(backupDir);
                var movedEntries = new List<string>();
                var backedUpEntries = new List<string>();
                try
                {
                    MoveDirectoryContents(stagingContentDir, targetDir, backupDir, movedEntries, backedUpEntries);
                }
                catch
                {
                    RollbackMove(targetDir, backupDir, movedEntries, backedUpEntries);
                    throw;
                }
                finally
                {
                    try { if (Directory.Exists(backupDir)) Directory.Delete(backupDir, true); } catch { }
                }

                string detectedDir = targetDir;
                if (!File.Exists(Path.Combine(detectedDir, "llama-server.exe")))
                {
                    throw new Exception("引擎文件切换失败，未找到 llama-server.exe");
                }

                store.SetConfigKey("llamaDir", detectedDir);
                var cfgNow = store.GetConfigSnapshot();
                broadcastFn("config", new Dictionary<string, object> { { "config", cfgNow }, { "needsRestart", false } });
                broadcastFn("engine", engine.GetEngineStatus());

                engine.PushLog(string.Format("[LlamaPulse] llama.cpp ({0}) 下载、校验并安装成功 -> {1}", tag, detectedDir), "stdout");
                EmitStatus("done", string.Format("已就绪 ({0})：{1}", tag, detectedDir), 100, chosenBackend, tag, downloadQueue.Count, downloadQueue.Count, "", 0, 0, 0, detectedDir);
            }
            catch (OperationCanceledException)
            {
                engine.PushLog("[LlamaPulse] 已取消下载 llama.cpp 引擎", "warn");
                EmitStatus("cancelled", "已取消下载", 0, chosenBackend, "", 0, 0, "", 0, 0, 0, targetDir);
            }
            catch (Exception ex)
            {
                engine.PushLog("[LlamaPulse] 下载 llama.cpp 失败: " + ex.Message, "error");
                EmitStatus("error", "下载失败: " + ex.Message, 0, chosenBackend, "", 0, 0, "", 0, 0, 0, targetDir);
            }
            finally
            {
                foreach (var z in tempZips)
                {
                    try { if (File.Exists(z)) File.Delete(z); } catch { }
                }
                try { if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, true); } catch { }
                lock (dlLock)
                {
                    isDownloading = false;
                    if (activeCts == cts) activeCts = null;
                }
                try { cts.Dispose(); } catch { }
            }
        }

        private static List<ReleaseAsset> SelectAssetsForBackend(List<ReleaseAsset> assets, string backend)
        {
            var result = new List<ReleaseAsset>();
            if (backend == "cuda13" || backend == "cuda12")
            {
                string verPrefix = backend == "cuda13" ? "cuda-13" : "cuda-12";
                ReleaseAsset mainPkg = null;
                ReleaseAsset cudartPkg = null;

                foreach (var a in assets)
                {
                    if (a.Name.StartsWith("llama-", StringComparison.OrdinalIgnoreCase) &&
                        a.Name.IndexOf("-bin-win-" + verPrefix, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        mainPkg = a;
                    }
                    else if (a.Name.StartsWith("cudart-", StringComparison.OrdinalIgnoreCase) &&
                             a.Name.IndexOf("-bin-win-" + verPrefix, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        cudartPkg = a;
                    }
                }
                // Fallback to any win-cuda x64 if exact 13/12 major version wasn't matched
                if (mainPkg == null)
                {
                    foreach (var a in assets)
                    {
                        if (a.Name.StartsWith("llama-", StringComparison.OrdinalIgnoreCase) &&
                            a.Name.IndexOf("-bin-win-cuda-", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            mainPkg = a;
                            break;
                        }
                    }
                }
                if (mainPkg != null) result.Add(mainPkg);
                if (cudartPkg != null) result.Add(cudartPkg);
            }
            else if (backend == "vulkan")
            {
                foreach (var a in assets)
                {
                    if (a.Name.IndexOf("-bin-win-vulkan-x64.zip", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        result.Add(a);
                        break;
                    }
                }
            }
            else if (backend == "cpu")
            {
                foreach (var a in assets)
                {
                    if (a.Name.IndexOf("-bin-win-cpu-x64.zip", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        result.Add(a);
                        break;
                    }
                }
            }
            return result;
        }

        public void Dispose()
        {
            Cancel();
            try { http.Dispose(); } catch { }
        }
    }
}
