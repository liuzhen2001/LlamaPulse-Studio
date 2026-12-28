using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
#if NET
using System.Formats.Tar;
using System.Runtime.InteropServices;
#endif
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

        public static Dictionary<string, object> CheckBasaltDir(string dir, string llamaDir = "")
        {
            string normalized = (dir ?? "").Trim();
            string exePath = LlamaEngine.ResolveBasaltExe(normalized);
            bool exeFound = !string.IsNullOrEmpty(exePath);
            bool venvReady = LlamaEngine.IsBasaltVenvReady(normalized);
            bool hasCublas13 = false;
            try
            {
                if (!string.IsNullOrEmpty(normalized))
                {
                    if (File.Exists(Path.Combine(normalized, "bin", "cublas64_13.dll")) ||
                        File.Exists(Path.Combine(normalized, "cublas64_13.dll")))
                    {
                        hasCublas13 = true;
                    }
                }
                if (!hasCublas13 && !string.IsNullOrEmpty(llamaDir) && File.Exists(Path.Combine(llamaDir, "cublas64_13.dll")))
                {
                    hasCublas13 = true;
                }
                if (!hasCublas13)
                {
                    string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
                    foreach (string seg in pathEnv.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        try
                        {
                            if (File.Exists(Path.Combine(seg.Trim(), "cublas64_13.dll")))
                            {
                                hasCublas13 = true;
                                break;
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }

            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "dir", normalized },
                { "exists", exeFound && venvReady },
                { "exeFound", exeFound },
                { "exePath", exePath },
                { "venvReady", venvReady },
                { "hasCublas13", hasCublas13 }
            };
        }

        private static string FindUvExe(string basaltDir)
        {
            string localUv = Path.Combine(basaltDir, "tools", "uv.exe");
            if (File.Exists(localUv)) return localUv;
            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (string seg in pathEnv.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    string cand = Path.Combine(seg.Trim(), "uv.exe");
                    if (File.Exists(cand)) return cand;
                }
                catch { }
            }
            return "";
        }

        private string ValidateEngineTargetDir(string targetDir)
        {
            if (string.IsNullOrWhiteSpace(targetDir))
            {
                throw new Exception("引擎安装目录不能为空");
            }
            string full = Path.GetFullPath(targetDir.Trim());
#if MACOS
            char sep = Path.DirectorySeparatorChar;
            string trimFull = full.TrimEnd(sep);
            if (string.IsNullOrEmpty(trimFull) || trimFull == "/")
            {
                throw new Exception("禁止将根目录作为引擎安装目录，请选择独立子文件夹");
            }
            string normAppMac = Path.GetFullPath(appDir).TrimEnd(sep);
            if (string.Equals(trimFull, normAppMac, StringComparison.OrdinalIgnoreCase))
            {
                throw new Exception("禁止将软件主目录直接作为引擎覆盖目录，请选择 llama-cpp 子目录");
            }
            string homeMac = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string[] blockedMacExact = new[]
            {
                "/System", "/Library", "/Applications", "/usr", "/bin", "/sbin", "/etc", "/var", "/Users",
                homeMac,
                !string.IsNullOrEmpty(homeMac) ? Path.Combine(homeMac, "Desktop") : "",
                !string.IsNullOrEmpty(homeMac) ? Path.Combine(homeMac, "Documents") : "",
                !string.IsNullOrEmpty(homeMac) ? Path.Combine(homeMac, "Downloads") : ""
            };
            for (int i = 0; i < blockedMacExact.Length; i++)
            {
                string bd = blockedMacExact[i];
                if (string.IsNullOrWhiteSpace(bd)) continue;
                string normBd = Path.GetFullPath(bd).TrimEnd(sep);
                if (string.Equals(trimFull, normBd, StringComparison.OrdinalIgnoreCase))
                {
                    throw new Exception("为防止误删文件，禁止直接使用系统或用户主目录作为引擎目录: " + normBd);
                }
                if (i <= 7 && trimFull.StartsWith(normBd + sep, StringComparison.OrdinalIgnoreCase))
                {
                    throw new Exception("为保障系统安全，禁止将引擎下载到系统保护目录: " + normBd);
                }
            }
            string curMac = trimFull;
            while (!string.IsNullOrEmpty(curMac) && curMac != "/")
            {
                if (Directory.Exists(curMac) && (File.GetAttributes(curMac) & FileAttributes.ReparsePoint) != 0)
                {
                    throw new Exception("引擎安装目录路径包含符号链接，已拒绝写入");
                }
                string parent = Path.GetDirectoryName(curMac);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, curMac, StringComparison.Ordinal)) break;
                curMac = parent.TrimEnd(sep);
            }
            return full;
#else
            string root = Path.GetPathRoot(full);
            if (!string.IsNullOrEmpty(root) && string.Equals(full.TrimEnd('\\'), root.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                throw new Exception("禁止将磁盘根目录作为引擎安装目录，请选择独立子文件夹");
            }
            string normFull = full.TrimEnd('\\') + "\\";
            string normApp = Path.GetFullPath(appDir).TrimEnd('\\') + "\\";
            if (string.Equals(normFull, normApp, StringComparison.OrdinalIgnoreCase))
            {
                throw new Exception("禁止将软件主目录直接作为引擎覆盖目录，请选择 llama-cpp 或 basalt 子目录");
            }
            string[] blockedDirs = new[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")
            };
            for (int i = 0; i < blockedDirs.Length; i++)
            {
                string bd = blockedDirs[i];
                if (string.IsNullOrWhiteSpace(bd)) continue;
                string normBd = Path.GetFullPath(bd).TrimEnd('\\');
                if (string.Equals(full.TrimEnd('\\'), normBd, StringComparison.OrdinalIgnoreCase))
                {
                    throw new Exception("为防止误删文件，禁止直接使用系统或用户主目录作为引擎目录: " + normBd);
                }
                if (i <= 3 && normFull.StartsWith(normBd + "\\", StringComparison.OrdinalIgnoreCase))
                {
                    throw new Exception("为保障系统安全，禁止将引擎下载到系统保护目录: " + normBd);
                }
            }
            string cur = full.TrimEnd('\\');
            while (!string.IsNullOrEmpty(cur))
            {
                if (Directory.Exists(cur) && (File.GetAttributes(cur) & FileAttributes.ReparsePoint) != 0)
                {
                    throw new Exception("引擎安装目录路径包含符号链接或联接点，已拒绝写入");
                }
                string parent = Path.GetDirectoryName(cur);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, cur, StringComparison.OrdinalIgnoreCase)) break;
                cur = parent.TrimEnd('\\');
            }
            return full;
#endif
        }

        private static void KillProcessTree(Process proc)
        {
#if MACOS
            try { if (!proc.HasExited) proc.Kill(true); } catch { }
#else
            try
            {
                if (proc.HasExited) return;
                using (var kp = Process.Start(new ProcessStartInfo("taskkill", "/PID " + proc.Id + " /T /F")
                {
                    CreateNoWindow = true,
                    UseShellExecute = false
                }))
                {
                    if (kp != null) kp.WaitForExit(2000);
                }
            }
            catch { }
            try { if (!proc.HasExited) proc.Kill(); } catch { }
#endif
        }

        private async Task<bool> RunToolProcessAsync(string exePath, string args, string workDir, int timeoutMs, CancellationToken ct)
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = args,
                WorkingDirectory = workDir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            using (var proc = new Process())
            {
                proc.StartInfo = psi;
                proc.OutputDataReceived += (s, e) => { if (!string.IsNullOrEmpty(e.Data)) engine.PushLog("[BasaltSetup] " + e.Data, "stdout"); };
                proc.ErrorDataReceived += (s, e) => { if (!string.IsNullOrEmpty(e.Data)) engine.PushLog("[BasaltSetup] " + e.Data, "warn"); };
                if (!proc.Start()) return false;
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();
                var sw = Stopwatch.StartNew();
                while (!proc.HasExited)
                {
                    if (ct.IsCancellationRequested || sw.ElapsedMilliseconds > timeoutMs)
                    {
                        KillProcessTree(proc);
                        return false;
                    }
                    await Task.Delay(300).ConfigureAwait(false);
                }
                return proc.ExitCode == 0;
            }
        }

        private async Task StartBasaltDownloadAsync(string requestedDir)
        {
#if MACOS
            EmitStatus("error", "Basalt NVFP4 引擎仅支持 Windows NVIDIA RTX 50 系显卡，macOS 请下载 Metal 版 llama.cpp", 0, "metal", "", 0, 0, "", 0, 0, 0, "");
            await Task.CompletedTask.ConfigureAwait(false);
            return;
#else
            string targetDir = (requestedDir ?? "").Trim();
            if (string.IsNullOrEmpty(targetDir)) targetDir = Path.Combine(appDir, "basalt");
            targetDir = ValidateEngineTargetDir(targetDir);

            CancellationTokenSource cts;
            lock (dlLock)
            {
                if (isDownloading) return;
                isDownloading = true;
                activeCts = new CancellationTokenSource();
                cts = activeCts;
            }

            string runId = Guid.NewGuid().ToString("N").Substring(0, 8);
            string stagingDir = Path.Combine(targetDir, ".staging_" + runId);
            string backupDir = Path.Combine(targetDir, ".bak_" + runId);
            string tempZip = Path.Combine(Path.GetTempPath(), "lp-basalt-" + runId + ".zip");
            string tempUvZip = Path.Combine(Path.GetTempPath(), "lp-uv-" + runId + ".zip");
            bool swapDone = false;
            bool installCommitted = false;
            var moved = new List<string>();
            var backed = new List<string>();

            try
            {
                Directory.CreateDirectory(targetDir);
                EmitStatus("fetching", "正在连接 GitHub 获取最新 Basalt (Blackwell NVFP4) 发行版...", 2, "basalt", "", 0, 1, "", 0, 0, 0, targetDir);
                engine.PushLog("[LlamaPulse] 正在查询官方 jesdga95/basalt 最新 Windows x64 构建版本...", "stdout");

                string relJson;
                using (var metaCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token))
                {
                    metaCts.CancelAfter(20000);
                    using (var resp = await SendWithValidatedRedirectsAsync(new Uri("https://api.github.com/repos/jesdga95/basalt/releases?per_page=5"), HttpCompletionOption.ResponseContentRead, metaCts.Token).ConfigureAwait(false))
                    {
                        resp.EnsureSuccessStatusCode();
                        relJson = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    }
                }

                var relArray = JsonHelper.Deserialize(relJson) as object[];
                if (relArray == null || relArray.Length == 0) throw new Exception("未能获取到 Basalt 发布版本列表");

                string tag = "";
                ReleaseAsset winAsset = null;
                foreach (var relObj in relArray)
                {
                    var rd = relObj as Dictionary<string, object>;
                    if (rd == null || JsonHelper.GetBool(rd, "draft", false) || JsonHelper.GetBool(rd, "prerelease", false)) continue;
                    var assets = JsonHelper.GetList(rd, "assets");
                    if (assets == null) continue;
                    foreach (var aObj in assets)
                    {
                        var ad = aObj as Dictionary<string, object>;
                        if (ad == null) continue;
                        string name = JsonHelper.GetStr(ad, "name");
                        if (Regex.IsMatch(name, @"^basalt-.*-windows-x64\.zip$", RegexOptions.IgnoreCase))
                        {
                            winAsset = new ReleaseAsset
                            {
                                Name = name,
                                Url = JsonHelper.GetStr(ad, "browser_download_url"),
                                Size = JsonHelper.GetLong(ad, "size", 0),
                                Digest = JsonHelper.GetStr(ad, "digest", "").Trim()
                            };
                            tag = JsonHelper.GetStr(rd, "tag_name");
                            break;
                        }
                    }
                    if (winAsset != null) break;
                }
                if (winAsset == null) throw new Exception("未在最近发行版中找到 basalt-windows-x64.zip");
                if (string.IsNullOrEmpty(winAsset.Digest) || !winAsset.Digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                {
                    throw new Exception("安全校验失败：官方发行版缺少 SHA-256 摘要");
                }
                const long maxBasaltZipBytes = 2L * 1024 * 1024 * 1024;
                if (winAsset.Size > maxBasaltZipBytes)
                {
                    throw new Exception("Basalt 下载包体积超出安全上限 (2 GB)");
                }
                try
                {
                    string rootDrive = Path.GetPathRoot(Path.GetFullPath(targetDir));
                    if (!string.IsNullOrEmpty(rootDrive))
                    {
                        var di = new DriveInfo(rootDrive);
                        long minFree = Math.Max(winAsset.Size * 3, 2L * 1024 * 1024 * 1024);
                        if (di.AvailableFreeSpace < minFree)
                        {
                            throw new Exception(string.Format("目标磁盘可用空间不足（需至少 {0:F1} GB，当前仅 {1:F1} GB）",
                                minFree / 1073741824.0, di.AvailableFreeSpace / 1073741824.0));
                        }
                    }
                }
                catch (IOException) { }
                catch (ArgumentException) { }
                string expectedSha = winAsset.Digest.Substring(7).Trim().ToLowerInvariant();

                EmitStatus("downloading", "正在下载 " + winAsset.Name + "...", 6, "basalt", tag, 1, 1, winAsset.Name, 0, winAsset.Size, 0, targetDir);
                using (var resp = await SendWithValidatedRedirectsAsync(new Uri(winAsset.Url), HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false))
                {
                    resp.EnsureSuccessStatusCode();
                    long total = winAsset.Size > 0 ? winAsset.Size : (resp.Content.Headers.ContentLength ?? 0);
                    if (total > maxBasaltZipBytes)
                    {
                        throw new Exception("Basalt 下载包响应体积超出安全上限 (2 GB)");
                    }
                    long rec = 0;
                    var sw = Stopwatch.StartNew();
                    long lastUi = 0;
                    using (var net = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    using (var fs = new FileStream(tempZip, FileMode.Create, FileAccess.Write, FileShare.None, 65536, true))
                    {
                        byte[] buf = new byte[65536];
                        int n;
                        while ((n = await net.ReadAsync(buf, 0, buf.Length, cts.Token).ConfigureAwait(false)) > 0)
                        {
                            rec += n;
                            if (rec > maxBasaltZipBytes)
                            {
                                throw new Exception("Basalt 下载数据超出安全上限 (2 GB)");
                            }
                            await fs.WriteAsync(buf, 0, n, cts.Token).ConfigureAwait(false);
                            if (sw.ElapsedMilliseconds - lastUi >= 200)
                            {
                                lastUi = sw.ElapsedMilliseconds;
                                double mbps = (rec / 1048576.0) / Math.Max(0.1, sw.ElapsedMilliseconds / 1000.0);
                                int pct = total > 0 ? (int)Math.Min(68, 6 + Math.Round((rec / (double)total) * 62.0)) : 35;
                                EmitStatus("downloading", string.Format("正在下载 Basalt ({0:F1}/{1:F1} MB · {2:F2} MB/s)", rec / 1048576.0, total / 1048576.0, mbps), pct, "basalt", tag, 1, 1, winAsset.Name, rec, total, mbps, targetDir);
                            }
                        }
                    }
                }

                EmitStatus("extracting", "正在校验 SHA-256 并解压 Basalt...", 70, "basalt", tag, 1, 1, winAsset.Name, 0, 0, 0, targetDir);
                string actualSha = ComputeFileSha256Hex(tempZip);
                if (!string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase))
                {
                    throw new Exception("Basalt 下载包 SHA-256 校验不匹配");
                }

                Directory.CreateDirectory(stagingDir);
                string stagingPrefix = Path.GetFullPath(stagingDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                long cumulative = 0;
                const long maxBytes = 4L * 1024 * 1024 * 1024;
                using (var zip = ZipFile.OpenRead(tempZip))
                {
                    foreach (var entry in zip.Entries)
                    {
                        cts.Token.ThrowIfCancellationRequested();
                        if (string.IsNullOrEmpty(entry.Name)) continue;
                        string dest = Path.GetFullPath(Path.Combine(stagingDir, entry.FullName));
                        if (!dest.StartsWith(stagingPrefix, StringComparison.OrdinalIgnoreCase)) continue;
                        Directory.CreateDirectory(Path.GetDirectoryName(dest));
                        using (var es = entry.Open())
                        using (var dfs = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None))
                        {
                            byte[] ebuf = new byte[65536];
                            int er;
                            while ((er = es.Read(ebuf, 0, ebuf.Length)) > 0)
                            {
                                cumulative += er;
                                if (cumulative > maxBytes) throw new Exception("Basalt 解压大小超出上限");
                                dfs.Write(ebuf, 0, er);
                            }
                        }
                    }
                }

                string contentDir = stagingDir;
                if (!File.Exists(Path.Combine(contentDir, "pyproject.toml")))
                {
                    string[] foundToml = Directory.GetFiles(stagingDir, "pyproject.toml", SearchOption.AllDirectories);
                    if (foundToml.Length > 0) contentDir = Path.GetDirectoryName(foundToml[0]);
                }

                await engine.StopEngineAsync("update").ConfigureAwait(false);
                await Task.Delay(250).ConfigureAwait(false);

                Directory.CreateDirectory(backupDir);
                MoveDirectoryContents(contentDir, targetDir, backupDir, moved, backed);
                swapDone = true;

                // Auto-copy CUDA 13 cuBLAS DLLs from existing llama.cpp dir if missing in Basalt bin\
                var curCfg = store.GetConfigSnapshot();
                string llamaDir = JsonHelper.GetStr(curCfg, "llamaDir");
                string basaltBinDir = Path.Combine(targetDir, "bin");
                if (Directory.Exists(basaltBinDir) && !string.IsNullOrEmpty(llamaDir))
                {
                    foreach (var dll in new[] { "cublas64_13.dll", "cublasLt64_13.dll" })
                    {
                        string srcDll = Path.Combine(llamaDir, dll);
                        string dstDll = Path.Combine(basaltBinDir, dll);
                        if (File.Exists(srcDll) && !File.Exists(dstDll))
                        {
                            try
                            {
                                File.Copy(srcDll, dstDll, false);
                                engine.PushLog("[BasaltSetup] 已自动复用 CUDA 13 运行库: " + dll, "stdout");
                            }
                            catch { }
                        }
                    }
                }

                // Bootstrap Python .venv via uv sync
                string uvExe = FindUvExe(targetDir);
                if (string.IsNullOrEmpty(uvExe))
                {
                    EmitStatus("extracting", "正在获取 uv 工具以配置 Basalt Python 环境...", 80, "basalt", tag, 1, 1, "uv.exe", 0, 0, 0, targetDir);
                    using (var uvMeta = await SendWithValidatedRedirectsAsync(new Uri("https://api.github.com/repos/astral-sh/uv/releases/latest"), HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false))
                    {
                        uvMeta.EnsureSuccessStatusCode();
                        var uvRel = JsonHelper.DeserializeDict(await uvMeta.Content.ReadAsStringAsync().ConfigureAwait(false));
                        var uvAssets = JsonHelper.GetList(uvRel, "assets");
                        string uvUrl = "";
                        string uvDigest = "";
                        if (uvAssets != null)
                        {
                            foreach (var aObj in uvAssets)
                            {
                                var ad = aObj as Dictionary<string, object>;
                                if (ad == null) continue;
                                if (string.Equals(JsonHelper.GetStr(ad, "name"), "uv-x86_64-pc-windows-msvc.zip", StringComparison.OrdinalIgnoreCase))
                                {
                                    uvUrl = JsonHelper.GetStr(ad, "browser_download_url");
                                    uvDigest = JsonHelper.GetStr(ad, "digest", "").Trim();
                                    break;
                                }
                            }
                        }
                        if (string.IsNullOrEmpty(uvUrl) || !uvDigest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                        {
                            throw new Exception("未能获取经校验的 uv Windows 下载包");
                        }
                        const long maxUvZipBytes = 200L * 1024 * 1024;
                        using (var uResp = await SendWithValidatedRedirectsAsync(new Uri(uvUrl), HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false))
                        {
                            uResp.EnsureSuccessStatusCode();
                            if ((uResp.Content.Headers.ContentLength ?? 0) > maxUvZipBytes)
                            {
                                throw new Exception("uv 下载包体积超出安全上限 (200 MB)");
                            }
                            long uvRec = 0;
                            using (var net = await uResp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                            using (var fs = new FileStream(tempUvZip, FileMode.Create, FileAccess.Write, FileShare.None))
                            {
                                byte[] ubuf = new byte[65536];
                                int un;
                                while ((un = await net.ReadAsync(ubuf, 0, ubuf.Length, cts.Token).ConfigureAwait(false)) > 0)
                                {
                                    uvRec += un;
                                    if (uvRec > maxUvZipBytes)
                                    {
                                        throw new Exception("uv 下载数据超出安全上限 (200 MB)");
                                    }
                                    await fs.WriteAsync(ubuf, 0, un, cts.Token).ConfigureAwait(false);
                                }
                            }
                        }
                        string uvActual = ComputeFileSha256Hex(tempUvZip);
                        if (!string.Equals(uvActual, uvDigest.Substring(7).Trim(), StringComparison.OrdinalIgnoreCase))
                        {
                            throw new Exception("uv 下载包 SHA-256 校验失败");
                        }
                        string toolsDir = Path.Combine(targetDir, "tools");
                        Directory.CreateDirectory(toolsDir);
                        using (var uzip = ZipFile.OpenRead(tempUvZip))
                        {
                            foreach (var e in uzip.Entries)
                            {
                                if (string.Equals(e.Name, "uv.exe", StringComparison.OrdinalIgnoreCase))
                                {
                                    e.ExtractToFile(Path.Combine(toolsDir, "uv.exe"), true);
                                    uvExe = Path.Combine(toolsDir, "uv.exe");
                                    break;
                                }
                            }
                        }
                    }
                }

                string pyprojectPath = Path.Combine(targetDir, "pyproject.toml");
                if (string.IsNullOrEmpty(uvExe))
                {
                    throw new Exception("未能找到或下载 uv 工具，已回滚旧版本");
                }
                if (!File.Exists(pyprojectPath))
                {
                    throw new Exception("Basalt 目录缺少 pyproject.toml，安装包不完整，已回滚旧版本");
                }
                bool hasUvLock = File.Exists(Path.Combine(targetDir, "uv.lock"));
                string syncArgs = hasUvLock ? "sync --frozen" : "sync";
                EmitStatus("extracting", "正在初始化 Basalt 运行环境 (uv " + syncArgs + "，首次约 20~60 秒)...", 88, "basalt", tag, 1, 1, ".venv", 0, 0, 0, targetDir);
                bool syncOk = await RunToolProcessAsync(uvExe, syncArgs, targetDir, 300000, cts.Token).ConfigureAwait(false);
                if (!syncOk)
                {
                    throw new Exception("uv " + syncArgs + " 配置 Basalt Python 环境失败，已回滚旧版本，请查看右侧「底层日志」");
                }

                string bExe = LlamaEngine.ResolveBasaltExe(targetDir);
                if (string.IsNullOrEmpty(bExe))
                {
                    throw new Exception("Basalt 安装包缺少 basalt.exe，已回滚旧版本");
                }
                EmitStatus("extracting", "正在运行 basalt.exe doctor 自检...", 96, "basalt", tag, 1, 1, "doctor", 0, 0, 0, targetDir);
                bool doctorOk = await RunToolProcessAsync(bExe, "doctor", targetDir, 30000, cts.Token).ConfigureAwait(false);
                if (!doctorOk)
                {
                    throw new Exception("Basalt 自检 (doctor) 未通过，已回滚旧版本，请查看右侧「底层日志」");
                }

                installCommitted = true;
                store.SetConfigKey("basaltDir", targetDir);
                var cfgNow = store.GetConfigSnapshot();
                broadcastFn("config", new Dictionary<string, object> { { "config", cfgNow }, { "needsRestart", false } });
                broadcastFn("engine", engine.GetEngineStatus());
                EmitStatus("done", string.Format("Basalt ({0}) 已就绪！可前往模型中心下载 .basalt NVFP4 模型包", tag), 100, "basalt", tag, 1, 1, "", 0, 0, 0, targetDir);
                engine.PushLog(string.Format("[LlamaPulse] Basalt ({0}) 安装与环境配置完成 -> {1}", tag, targetDir), "stdout");
            }
            catch (OperationCanceledException)
            {
                if (swapDone && !installCommitted)
                {
                    try { RollbackMove(targetDir, backupDir, moved, backed); } catch { }
                }
                EmitStatus("cancelled", "已取消 Basalt 下载", 0, "basalt", "", 0, 0, "", 0, 0, 0, targetDir);
            }
            catch (Exception ex)
            {
                if (swapDone && !installCommitted)
                {
                    try { RollbackMove(targetDir, backupDir, moved, backed); } catch { }
                }
                engine.PushLog("[LlamaPulse] 安装 Basalt 失败: " + ex.Message, "error");
                EmitStatus("error", "Basalt 安装失败: " + ex.Message, 0, "basalt", "", 0, 0, "", 0, 0, 0, targetDir);
            }
            finally
            {
                try { if (Directory.Exists(backupDir)) Directory.Delete(backupDir, true); } catch { }
                try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
                try { if (File.Exists(tempUvZip)) File.Delete(tempUvZip); } catch { }
                try { if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, true); } catch { }
                lock (dlLock)
                {
                    isDownloading = false;
                    if (activeCts == cts) activeCts = null;
                }
                try { cts.Dispose(); } catch { }
            }
#endif
        }

        public static Dictionary<string, object> CheckEngineDir(string dir)
        {
            bool exists = false;
            bool hasCuda = false;
            bool hasVulkan = false;
            bool hasMetal = false;
            string exePath = "";
            string normalized = (dir ?? "").Trim();

            if (!string.IsNullOrEmpty(normalized))
            {
                try
                {
                    exePath = Path.Combine(normalized, LlamaEngine.LlamaServerExeName);
                    exists = File.Exists(exePath);
                    if (exists)
                    {
#if MACOS
                        hasMetal = File.Exists(Path.Combine(normalized, "libggml-metal.dylib")) ||
                                   File.Exists(Path.Combine(normalized, "ggml-metal.metal")) ||
                                   RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
#else
                        hasCuda = File.Exists(Path.Combine(normalized, "ggml-cuda.dll"));
                        hasVulkan = File.Exists(Path.Combine(normalized, "ggml-vulkan.dll"));
#endif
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
                { "hasVulkan", hasVulkan },
                { "hasMetal", hasMetal }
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
#if MACOS
                    Regex.IsMatch(name, @"bin-macos-(arm64|x64)\.(tar\.gz|zip)$", RegexOptions.IgnoreCase)
#else
                    Regex.IsMatch(name, @"bin-win-.*-x64\.zip$", RegexOptions.IgnoreCase)
#endif
                )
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

        private static readonly HashSet<string> EngineBackupExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".exe", ".dll", ".dylib", ".so", ".metal", ".pdb", ".txt", ".md", ".json", ".bin"
        };

        private static void BackupExistingEngineFiles(string dstDir, string backupDir, List<string> backedUpEntries)
        {
            if (!Directory.Exists(dstDir)) return;
            string[] existingFiles = Directory.GetFiles(dstDir, "*", SearchOption.TopDirectoryOnly);
            foreach (string existing in existingFiles)
            {
                string name = Path.GetFileName(existing);
                if (string.IsNullOrEmpty(name)) continue;
                if (name.StartsWith(".staging_", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith(".bak_", StringComparison.OrdinalIgnoreCase)) continue;
                string ext = Path.GetExtension(name);
                if (string.Equals(ext, ".zip", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(ext, ".gz", StringComparison.OrdinalIgnoreCase)) continue;
#if MACOS
                if (!EngineBackupExts.Contains(ext) && !name.StartsWith("llama-", StringComparison.OrdinalIgnoreCase)) continue;
#else
                if (!EngineBackupExts.Contains(ext)) continue;
#endif

                string bakFile = Path.Combine(backupDir, name);
                if (File.Exists(bakFile)) File.Delete(bakFile);
                File.Move(existing, bakFile);
                if (!backedUpEntries.Contains(name)) backedUpEntries.Add(name);
            }
        }

        private static bool VerifyEngineSmokeTest(string exePath, out string detail)
        {
            detail = "";
            if (!File.Exists(exePath))
            {
                detail = "未找到 " + LlamaEngine.LlamaServerExeName;
                return false;
            }
            try
            {
                string workDir = Path.GetDirectoryName(exePath);
                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = "--version",
                    WorkingDirectory = workDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
#if MACOS
                if (!string.IsNullOrEmpty(workDir))
                {
                    psi.EnvironmentVariables["DYLD_LIBRARY_PATH"] = workDir;
                }
#endif
                using (var proc = Process.Start(psi))
                {
                    if (proc == null)
                    {
                        detail = "无法启动进程进行验证";
                        return false;
                    }
                    var outTask = Task.Run(() => { try { return proc.StandardOutput.ReadToEnd(); } catch { return ""; } });
                    var errTask = Task.Run(() => { try { return proc.StandardError.ReadToEnd(); } catch { return ""; } });
                    if (!proc.WaitForExit(6000))
                    {
                        try { proc.Kill(); } catch { }
                        detail = "引擎 --version 响应超时";
                        return false;
                    }
                    Task.WaitAll(new Task[] { outTask, errTask }, 1000);
                    if (proc.ExitCode == 0) return true;
                    string combined = ((errTask.IsCompleted ? errTask.Result : "") + " " + (outTask.IsCompleted ? outTask.Result : "")).Trim();
                    if (combined.Length > 180) combined = combined.Substring(0, 180) + "...";
                    detail = string.Format("退出码 {0}{1}", proc.ExitCode, string.IsNullOrEmpty(combined) ? "" : (": " + combined));
                    return false;
                }
            }
            catch (Exception ex)
            {
                detail = ex.Message;
                return false;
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
#if MACOS
            string defaultBackend = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "metal" : "macos-x64";
            string chosenBackendPre = string.IsNullOrEmpty(backend) ? defaultBackend : backend.Trim().ToLowerInvariant();
            if (chosenBackendPre == "basalt")
            {
                EmitStatus("error", "Basalt NVFP4 引擎仅支持 Windows NVIDIA RTX 50 系显卡，macOS 请下载 Metal 版 llama.cpp", 0, defaultBackend, "", 0, 0, "", 0, 0, 0, "");
                return;
            }
            string targetDir = (requestedDir ?? "").Trim();
            if (string.IsNullOrEmpty(targetDir))
            {
                targetDir = Path.Combine(AppStore.ResolveBaseDataDir(appDir), "llama-cpp");
            }
            targetDir = ValidateEngineTargetDir(targetDir);
            string chosenBackend = chosenBackendPre;
#else
            string chosenBackendPre = string.IsNullOrEmpty(backend) ? "cuda13" : backend.Trim().ToLowerInvariant();
            if (chosenBackendPre == "basalt")
            {
                await StartBasaltDownloadAsync(requestedDir).ConfigureAwait(false);
                return;
            }
            string targetDir = (requestedDir ?? "").Trim();
            if (string.IsNullOrEmpty(targetDir))
            {
                targetDir = Path.Combine(appDir, "llama-cpp");
            }
            targetDir = ValidateEngineTargetDir(targetDir);
            string chosenBackend = string.IsNullOrEmpty(backend) ? "cuda13" : backend.Trim().ToLowerInvariant();
#endif

            CancellationTokenSource cts;
            lock (dlLock)
            {
                if (isDownloading) return;
                isDownloading = true;
                activeCts = new CancellationTokenSource();
                cts = activeCts;
            }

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
                    string pkgName = downloadQueue[i].Name;
                    EmitStatus("extracting", string.Format("正在安全解压 ({0}/{1}) {2}...", i + 1, tempZips.Count, pkgName), 88 + (int)Math.Round(((i + 1.0) / tempZips.Count) * 7.0), chosenBackend, tag, i + 1, tempZips.Count, pkgName, 0, 0, 0, targetDir);

#if MACOS
                    if (pkgName.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
                    {
                        // Pre-validate tar archive entries before extracting with /usr/bin/tar (preserves mode & dylib symlinks)
                        using (var fsTar = File.OpenRead(tempZips[i]))
                        using (var gz = new GZipStream(fsTar, CompressionMode.Decompress))
                        using (var tr = new TarReader(gz))
                        {
                            TarEntry entry;
                            while ((entry = tr.GetNextEntry(false)) != null)
                            {
                                cts.Token.ThrowIfCancellationRequested();
                                totalEntries++;
                                if (totalEntries > MaxZipEntries)
                                    throw new Exception("压缩包条目数量异常超出上限");
                                string entryName = (entry.Name ?? "").Replace('\\', '/');
                                if (entryName.StartsWith("/") || entryName.Contains(".."))
                                    throw new Exception("压缩包包含非法路径: " + entryName);
                                if (entry.EntryType == TarEntryType.RegularFile)
                                {
                                    cumulativeExtracted += Math.Max(0, entry.Length);
                                    if (cumulativeExtracted > MaxTotalExtractedBytes)
                                        throw new Exception("解压总大小异常超出 4GB 上限");
                                }
                                else if (entry.EntryType == TarEntryType.SymbolicLink || entry.EntryType == TarEntryType.HardLink)
                                {
                                    string linkTarget = (entry.LinkName ?? "").Replace('\\', '/');
                                    if (linkTarget.StartsWith("/"))
                                        throw new Exception("压缩包包含绝对路径链接: " + entryName);
                                    string entryDir = Path.GetDirectoryName(Path.GetFullPath(Path.Combine(resolvedStaging, entryName))) ?? resolvedStaging;
                                    string resolvedLink = Path.GetFullPath(Path.Combine(entryDir, linkTarget));
                                    if (!resolvedLink.StartsWith(stagingPrefix, StringComparison.Ordinal))
                                        throw new Exception("压缩包包含越界链接: " + entryName);
                                }
                            }
                        }

                        var tarPsi = new ProcessStartInfo
                        {
                            FileName = "/usr/bin/tar",
                            UseShellExecute = false,
                            CreateNoWindow = true,
                            RedirectStandardError = true
                        };
                        tarPsi.ArgumentList.Add("-xzf");
                        tarPsi.ArgumentList.Add(tempZips[i]);
                        tarPsi.ArgumentList.Add("-C");
                        tarPsi.ArgumentList.Add(resolvedStaging);
                        using (var tp = Process.Start(tarPsi))
                        {
                            if (tp == null) throw new Exception("无法启动 /usr/bin/tar");
                            if (!tp.WaitForExit(120000))
                            {
                                try { tp.Kill(true); } catch { try { tp.Kill(); } catch { } }
                                try { tp.WaitForExit(3000); } catch { }
                                throw new Exception("解压 tar.gz 超时");
                            }
                            if (tp.ExitCode != 0)
                            {
                                throw new Exception("解压 tar.gz 失败");
                            }
                        }
                        continue;
                    }
#endif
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

                // Locate llama-server binary inside stagingDir (handles flat or nested archive layout)
                string stagingContentDir = stagingDir;
                if (!File.Exists(Path.Combine(stagingDir, LlamaEngine.LlamaServerExeName)))
                {
                    string[] found = Directory.GetFiles(stagingDir, LlamaEngine.LlamaServerExeName, SearchOption.AllDirectories);
                    if (found.Length > 0) stagingContentDir = Path.GetDirectoryName(found[0]);
                }
                string stagedExe = Path.Combine(stagingContentDir, LlamaEngine.LlamaServerExeName);
                if (!File.Exists(stagedExe) || new FileInfo(stagedExe).Length <= 0)
                {
                    throw new Exception("解压完成但未在压缩包中找到有效的 " + LlamaEngine.LlamaServerExeName);
                }
#if MACOS
                try
                {
                    var chmodPsi = new ProcessStartInfo("/bin/chmod") { UseShellExecute = false, CreateNoWindow = true };
                    chmodPsi.ArgumentList.Add("+x");
                    chmodPsi.ArgumentList.Add(stagedExe);
                    using (var cp = Process.Start(chmodPsi))
                    {
                        if (cp != null) cp.WaitForExit(5000);
                    }
                }
                catch { }
#endif

                // Only stop the currently running engine right before swapping verified files in
                EmitStatus("extracting", "正在切换新版引擎文件...", 97, chosenBackend, tag, downloadQueue.Count, downloadQueue.Count, "", 0, 0, 0, targetDir);
                await engine.StopEngineAsync("update").ConfigureAwait(false);
                await Task.Delay(250).ConfigureAwait(false);

                Directory.CreateDirectory(backupDir);
                var movedEntries = new List<string>();
                var backedUpEntries = new List<string>();
                try
                {
                    BackupExistingEngineFiles(targetDir, backupDir, backedUpEntries);
                    MoveDirectoryContents(stagingContentDir, targetDir, backupDir, movedEntries, backedUpEntries);

                    string swappedExe = Path.Combine(targetDir, LlamaEngine.LlamaServerExeName);
                    string smokeDetail;
                    if (!VerifyEngineSmokeTest(swappedExe, out smokeDetail))
                    {
                        throw new Exception("新版引擎冒烟验证失败（已自动回滚至原引擎）: " + smokeDetail);
                    }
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
                if (!File.Exists(Path.Combine(detectedDir, LlamaEngine.LlamaServerExeName)))
                {
                    throw new Exception("引擎文件切换失败，未找到 " + LlamaEngine.LlamaServerExeName);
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
#if MACOS
            string wantArch = (backend == "macos-x64") ? "x64" : "arm64";
            foreach (var a in assets)
            {
                if (a.Name.StartsWith("llama-", StringComparison.OrdinalIgnoreCase) &&
                    a.Name.IndexOf("-bin-macos-" + wantArch, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    result.Add(a);
                    break;
                }
            }
            if (result.Count == 0)
            {
                foreach (var a in assets)
                {
                    if (a.Name.StartsWith("llama-", StringComparison.OrdinalIgnoreCase) &&
                        a.Name.IndexOf("-bin-macos-", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        result.Add(a);
                        break;
                    }
                }
            }
            return result;
#else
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
#endif
        }

        public void Dispose()
        {
            Cancel();
            try { http.Dispose(); } catch { }
        }
    }
}
