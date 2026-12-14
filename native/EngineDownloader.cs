using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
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
                AllowAutoRedirect = true
            };
            http = new HttpClient(handler);
            http.Timeout = Timeout.InfiniteTimeSpan;
            http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "LlamaPulse-Studio/1.0");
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

            try
            {
                Directory.CreateDirectory(targetDir);
                EmitStatus("fetching", "正在连接 GitHub 获取最新 llama.cpp 发行版列表...", 2, chosenBackend, "", 0, 0, "", 0, 0, 0, targetDir);
                engine.PushLog("[LlamaPulse] 正在查询官方 ggml-org/llama.cpp 最新 Windows 构建版本...", "stdout");

                string relJson;
                using (var req = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/repos/ggml-org/llama.cpp/releases?per_page=10"))
                using (var metaCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token))
                {
                    metaCts.CancelAfter(20000);
                    using (var resp = await http.SendAsync(req, metaCts.Token).ConfigureAwait(false))
                    {
                        resp.EnsureSuccessStatusCode();
                        relJson = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    }
                }

                var relArray = JsonHelper.Deserialize(relJson) as object[];
                if (relArray == null || relArray.Length == 0) throw new Exception("未能获取到 llama.cpp 发布版本列表");

                string tag = "";
                var winAssets = new List<ReleaseAsset>();
                foreach (var relObj in relArray)
                {
                    var relDict = relObj as Dictionary<string, object>;
                    if (relDict == null) continue;
                    var assetsList = JsonHelper.GetList(relDict, "assets");
                    if (assetsList == null || assetsList.Count == 0) continue;

                    var matched = new List<ReleaseAsset>();
                    foreach (var aObj in assetsList)
                    {
                        var ad = aObj as Dictionary<string, object>;
                        if (ad == null) continue;
                        string name = JsonHelper.GetStr(ad, "name");
                        string url = JsonHelper.GetStr(ad, "browser_download_url");
                        long sz = JsonHelper.GetLong(ad, "size", 0);
                        if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(url) &&
                            Regex.IsMatch(name, @"bin-win-.*-x64\.zip$", RegexOptions.IgnoreCase))
                        {
                            matched.Add(new ReleaseAsset { Name = name, Url = url, Size = sz });
                        }
                    }

                    if (matched.Count > 0)
                    {
                        tag = JsonHelper.GetStr(relDict, "tag_name");
                        winAssets = matched;
                        break;
                    }
                }

                if (winAssets.Count == 0) throw new Exception("未在最近发行版中找到适用于 Windows x64 的压缩包");

                var downloadQueue = SelectAssetsForBackend(winAssets, chosenBackend);
                if (downloadQueue.Count == 0) throw new Exception("当前版本中未找到对应后端 (" + chosenBackend + ") 的 Windows 安装包");

                await engine.StopEngineAsync("update").ConfigureAwait(false);

                long grandTotal = 0;
                foreach (var a in downloadQueue) grandTotal += Math.Max(1, a.Size);
                long grandDownloadedBefore = 0;

                for (int i = 0; i < downloadQueue.Count; i++)
                {
                    var asset = downloadQueue[i];
                    string tmpZip = Path.Combine(targetDir, ".dl_" + asset.Name + ".tmp");
                    tempZips.Add(tmpZip);
                    if (File.Exists(tmpZip)) { try { File.Delete(tmpZip); } catch { } }

                    engine.PushLog(string.Format("[LlamaPulse] 开始下载 ({0}/{1}): {2}", i + 1, downloadQueue.Count, asset.Name), "stdout");

                    using (var req = new HttpRequestMessage(HttpMethod.Get, asset.Url))
                    using (var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false))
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
                                await fs.WriteAsync(buf, 0, n, cts.Token).ConfigureAwait(false);
                                fileRec += n;

                                long elapsedMs = sw.ElapsedMilliseconds;
                                if (elapsedMs - lastUiMs >= 160 || fileRec == contentLen)
                                {
                                    lastUiMs = elapsedMs;
                                    double sec = Math.Max(0.1, elapsedMs / 1000.0);
                                    double mbps = (fileRec / (1024.0 * 1024.0)) / sec;
                                    long totalRec = grandDownloadedBefore + fileRec;
                                    int pct = (int)Math.Min(88, Math.Max(3, Math.Round((double)totalRec / Math.Max(1, grandTotal) * 85.0) + 3));
                                    EmitStatus(
                                        "downloading",
                                        string.Format("正在下载 ({0}/{1}) {2} · {3:F1} / {4:F1} MB ({5:F1} MB/s)", i + 1, downloadQueue.Count, asset.Name, fileRec / (1024.0 * 1024.0), contentLen / (1024.0 * 1024.0), mbps),
                                        pct, chosenBackend, tag, i + 1, downloadQueue.Count, asset.Name, fileRec, contentLen, mbps, targetDir
                                    );
                                }
                            }
                        }
                        grandDownloadedBefore += Math.Max(asset.Size, contentLen);
                    }
                }

                // Extract all zips cleanly with Zip-Slip guard
                string resolvedRoot = Path.GetFullPath(targetDir);
                string rootPrefix = resolvedRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

                for (int i = 0; i < tempZips.Count; i++)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    EmitStatus("extracting", string.Format("正在解压安装 ({0}/{1}) {2}...", i + 1, tempZips.Count, downloadQueue[i].Name), 90 + (int)Math.Round(((i + 1.0) / tempZips.Count) * 8.0), chosenBackend, tag, i + 1, tempZips.Count, downloadQueue[i].Name, 0, 0, 0, targetDir);

                    using (var zip = ZipFile.OpenRead(tempZips[i]))
                    {
                        foreach (var entry in zip.Entries)
                        {
                            cts.Token.ThrowIfCancellationRequested();
                            if (string.IsNullOrEmpty(entry.Name)) continue; // directory entry
                            string destPath = Path.GetFullPath(Path.Combine(resolvedRoot, entry.FullName));
                            if (!destPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                            Directory.CreateDirectory(Path.GetDirectoryName(destPath));
                            entry.ExtractToFile(destPath, true);
                        }
                    }
                }

                // Locate llama-server.exe inside targetDir (handles flat or nested archive layout)
                string detectedDir = targetDir;
                if (!File.Exists(Path.Combine(targetDir, "llama-server.exe")))
                {
                    string[] found = Directory.GetFiles(targetDir, "llama-server.exe", SearchOption.AllDirectories);
                    if (found.Length > 0) detectedDir = Path.GetDirectoryName(found[0]);
                }

                if (!File.Exists(Path.Combine(detectedDir, "llama-server.exe")))
                {
                    throw new Exception("解压完成但未在压缩包中找到 llama-server.exe");
                }

                store.SetConfigKey("llamaDir", detectedDir);
                var cfgNow = store.GetConfigSnapshot();
                broadcastFn("config", new Dictionary<string, object> { { "config", cfgNow }, { "needsRestart", false } });
                broadcastFn("engine", engine.GetEngineStatus());

                engine.PushLog(string.Format("[LlamaPulse] llama.cpp ({0}) 下载并安装成功 -> {1}", tag, detectedDir), "stdout");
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
