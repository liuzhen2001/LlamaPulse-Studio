using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace LlamaPulseNative
{
    internal sealed class BackendServer : IDisposable
    {
        private readonly string appDir;
        private readonly string resolvedPublicDir;
        private readonly int appPort;
        private readonly string authToken;
        private readonly AppStore store;
        private readonly LlamaEngine engine;
        private readonly EngineDownloader downloader;
        private readonly ModelHubService modelHub;
        private readonly AppUpdater appUpdater;
        private readonly Action onShutdownRequested;
        private readonly Func<Form> getOwnerForm;

        private readonly HttpListener listener = new HttpListener();
        private readonly HttpClient chatHttp;
        private readonly CancellationTokenSource serverCts = new CancellationTokenSource();

        private readonly object sseLock = new object();
        private readonly List<SseClient> sseClients = new List<SseClient>();
        private readonly System.Threading.Timer pingTimer;

        private sealed class SseClient
        {
            public HttpListenerResponse Response;
            public TaskCompletionSource<bool> Done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            public readonly object WriteLock = new object();
        }

        private static readonly Dictionary<string, string> MimeTypes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { ".html", "text/html; charset=utf-8" },
            { ".css", "text/css; charset=utf-8" },
            { ".js", "application/javascript; charset=utf-8" },
            { ".svg", "image/svg+xml" },
            { ".png", "image/png" },
            { ".ico", "image/x-icon" }
        };

        public BackendServer(string appDir, int appPort, string authToken, AppStore store, JobObjectManager jobManager, Action onShutdownRequested, Func<Form> getOwnerForm)
        {
            this.appDir = appDir;
            this.resolvedPublicDir = Path.GetFullPath(Path.Combine(appDir, "public"));
            this.appPort = appPort;
            this.authToken = authToken;
            this.store = store;
            this.onShutdownRequested = onShutdownRequested;
            this.getOwnerForm = getOwnerForm;

            var handler = new HttpClientHandler { UseProxy = false };
            chatHttp = new HttpClient(handler);
            chatHttp.Timeout = Timeout.InfiniteTimeSpan;

            engine = new LlamaEngine(store, jobManager, BroadcastSse, GetSseClientCount);
            downloader = new EngineDownloader(appDir, store, engine, BroadcastSse);
            modelHub = new ModelHubService(store, engine, BroadcastSse);
            appUpdater = new AppUpdater(appDir, engine, BroadcastSse);
            pingTimer = new System.Threading.Timer(_ => BroadcastRaw(": ping\n\n"), null, 20000, 20000);
        }

        public LlamaEngine Engine { get { return engine; } }

        public int GetSseClientCount()
        {
            lock (sseLock) return sseClients.Count;
        }

        public void Start()
        {
            listener.Prefixes.Add("http://127.0.0.1:" + appPort + "/");
            listener.Start();
            Task.Run(() => AcceptLoopAsync());
            var cfg = store.GetConfigSnapshot();
            if (JsonHelper.GetBool(cfg, "autoStartEngine", false))
            {
                engine.StartEngineAsync().ContinueWith(t => { var _ = t.Exception; });
            }
        }

        private async Task AcceptLoopAsync()
        {
            while (!serverCts.IsCancellationRequested && listener.IsListening)
            {
                try
                {
                    var ctx = await listener.GetContextAsync().ConfigureAwait(false);
                    var _ = Task.Run(() => HandleContextAsync(ctx));
                }
                catch
                {
                    if (serverCts.IsCancellationRequested) break;
                }
            }
        }

        public void BroadcastSse(string ev, object payload)
        {
            string msg = "event: " + ev + "\ndata: " + JsonHelper.Serialize(payload) + "\n\n";
            BroadcastRaw(msg);
        }

        private void BroadcastRaw(string raw)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(raw);
            List<SseClient> snap;
            lock (sseLock) snap = new List<SseClient>(sseClients);
            foreach (var cli in snap)
            {
                bool dead = false;
                lock (cli.WriteLock)
                {
                    try
                    {
                        cli.Response.OutputStream.Write(bytes, 0, bytes.Length);
                        cli.Response.OutputStream.Flush();
                    }
                    catch
                    {
                        dead = true;
                    }
                }
                if (dead) RemoveSseClient(cli);
            }
        }

        private void RemoveSseClient(SseClient cli)
        {
            lock (sseLock) sseClients.Remove(cli);
            cli.Done.TrySetResult(true);
            try { cli.Response.Close(); } catch { }
        }

        private static bool TimingSafeEqual(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b) || a.Length != b.Length) return false;
            byte[] ba = Encoding.UTF8.GetBytes(a);
            byte[] bb = Encoding.UTF8.GetBytes(b);
            int diff = 0;
            for (int i = 0; i < ba.Length; i++) diff |= (ba[i] ^ bb[i]);
            return diff == 0;
        }

        private bool IsRequestAllowedOriginAndHost(HttpListenerRequest req)
        {
            string host = (req.Headers["Host"] ?? "").ToLowerInvariant();
            if (host != "127.0.0.1:" + appPort && host != "localhost:" + appPort) return false;

            string secSite = (req.Headers["Sec-Fetch-Site"] ?? "").ToLowerInvariant();
            if (secSite == "cross-site") return false;

            string origin = req.Headers["Origin"];
            if (origin != null)
            {
                string oLow = origin.ToLowerInvariant();
                if (oLow != "http://127.0.0.1:" + appPort && oLow != "http://localhost:" + appPort) return false;
            }
            return true;
        }

        private bool HasValidAuth(HttpListenerRequest req)
        {
            if (string.IsNullOrEmpty(authToken)) return false;
            string hdr = req.Headers["X-LP-Token"] ?? "";
            if (TimingSafeEqual(hdr, authToken)) return true;
            var cookie = req.Cookies["lp_sid"];
            if (cookie != null && TimingSafeEqual(cookie.Value ?? "", authToken)) return true;
            return false;
        }

        private static void SendJson(HttpListenerResponse resp, int status, object obj)
        {
            byte[] data = Encoding.UTF8.GetBytes(JsonHelper.Serialize(obj));
            resp.StatusCode = status;
            resp.ContentType = "application/json; charset=utf-8";
            resp.Headers["Cache-Control"] = "no-store";
            resp.ContentLength64 = data.Length;
            resp.OutputStream.Write(data, 0, data.Length);
            resp.Close();
        }

        private static void SendText(HttpListenerResponse resp, int status, string text)
        {
            byte[] data = Encoding.UTF8.GetBytes(text ?? "");
            resp.StatusCode = status;
            resp.ContentType = "text/plain; charset=utf-8";
            resp.ContentLength64 = data.Length;
            resp.OutputStream.Write(data, 0, data.Length);
            resp.Close();
        }

        private static Dictionary<string, object> ReadJsonBody(HttpListenerRequest req, int maxBytes = 35 * 1024 * 1024)
        {
            using (var ms = new MemoryStream())
            {
                byte[] buf = new byte[16384];
                int read;
                while ((read = req.InputStream.Read(buf, 0, buf.Length)) > 0)
                {
                    if (ms.Length + read > maxBytes) throw new Exception("Payload too large");
                    ms.Write(buf, 0, read);
                }
                string raw = Encoding.UTF8.GetString(ms.ToArray());
                return string.IsNullOrWhiteSpace(raw)
                    ? new Dictionary<string, object>(StringComparer.Ordinal)
                    : (JsonHelper.DeserializeDict(raw) ?? new Dictionary<string, object>(StringComparer.Ordinal));
            }
        }

        private async Task HandleContextAsync(HttpListenerContext ctx)
        {
            var req = ctx.Request;
            var resp = ctx.Response;
            string path = req.Url != null ? req.Url.AbsolutePath : "/";
            string method = req.HttpMethod ?? "GET";

            try
            {
                if (!IsRequestAllowedOriginAndHost(req))
                {
                    SendJson(resp, 403, new Dictionary<string, object> { { "error", "Forbidden host or origin" } });
                    return;
                }

                if (method == "GET" && path == "/auth")
                {
                    string qTok = req.QueryString["token"] ?? "";
                    if (!TimingSafeEqual(qTok, authToken))
                    {
                        SendText(resp, 401, "Unauthorized");
                        return;
                    }
                    resp.StatusCode = 302;
                    resp.Headers["Set-Cookie"] = "lp_sid=" + authToken + "; HttpOnly; SameSite=Strict; Path=/";
                    resp.Headers["Cache-Control"] = "no-store";
                    resp.Headers["Location"] = "/";
                    resp.Close();
                    return;
                }

                if (!HasValidAuth(req))
                {
                    if (path.StartsWith("/api/"))
                        SendJson(resp, 401, new Dictionary<string, object> { { "error", "Unauthorized" } });
                    else
                        SendText(resp, 401, "Unauthorized");
                    return;
                }

                if (method == "GET" && path == "/api/health")
                {
                    SendJson(resp, 200, new Dictionary<string, object> { { "ok", true } });
                    return;
                }

                if (method == "GET" && path == "/api/events")
                {
                    resp.StatusCode = 200;
                    resp.ContentType = "text/event-stream; charset=utf-8";
                    resp.Headers["Cache-Control"] = "no-cache, no-transform";
                    resp.SendChunked = true;

                    var cli = new SseClient { Response = resp };
                    lock (sseLock) sseClients.Add(cli);

                    var initPayload = new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "config", store.GetConfigSnapshot() },
                        { "engine", engine.GetEngineStatus() },
                        { "hardware", engine.GetHwStatsSnapshot() },
                        { "logs", engine.GetLogsSnapshot(150) }
                    };
                    byte[] initBytes = Encoding.UTF8.GetBytes("event: init\ndata: " + JsonHelper.Serialize(initPayload) + "\n\n");
                    lock (cli.WriteLock)
                    {
                        resp.OutputStream.Write(initBytes, 0, initBytes.Length);
                        resp.OutputStream.Flush();
                    }

                    using (serverCts.Token.Register(() => RemoveSseClient(cli)))
                    {
                        await cli.Done.Task.ConfigureAwait(false);
                    }
                    return;
                }

                if (method == "GET" && path == "/api/state")
                {
                    var cfg = store.GetConfigSnapshot();
                    SendJson(resp, 200, new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "config", cfg },
                        { "engine", engine.GetEngineStatus() },
                        { "hardware", engine.GetHwStatsSnapshot() },
                        { "models", SystemAndFiles.ScanModels(JsonHelper.GetStr(cfg, "modelsRoot")) }
                    });
                    return;
                }

                if (method == "GET" && path == "/api/models")
                {
                    var cfg = store.GetConfigSnapshot();
                    string customRoot = req.QueryString["root"];
                    string root = !string.IsNullOrWhiteSpace(customRoot) ? customRoot : JsonHelper.GetStr(cfg, "modelsRoot");
                    SendJson(resp, 200, new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "models", SystemAndFiles.ScanModels(root) },
                        { "modelsRoot", root }
                    });
                    return;
                }

                if (method == "POST" && path == "/api/select-model")
                {
                    var body = ReadJsonBody(req);
                    string mp = JsonHelper.GetStr(body, "modelPath");
                    bool createdDefault = false;
                    string profileSummary = "";
                    if (!string.IsNullOrEmpty(mp))
                    {
                        string alias = JsonHelper.GetStr(body, "modelAlias");
                        if (string.IsNullOrEmpty(alias)) alias = Path.GetFileNameWithoutExtension(mp);
                        string mmproj = body.ContainsKey("mmprojPath") ? JsonHelper.GetStr(body, "mmprojPath") : null;
                        var hw = engine.GetHwStatsSnapshot();
                        int vramMiB = JsonHelper.GetInt(hw, "vramTotalMiB", 16384);
                        int physCores = JsonHelper.GetInt(hw, "cpuPhysicalCores", 8);
                        store.SelectModelWithProfile(mp, alias, mmproj, vramMiB, physCores, out createdDefault, out profileSummary);
                    }
                    var cfgNow = store.GetConfigSnapshot();
                    var engNow = engine.GetEngineStatus();
                    BroadcastSse("config", new Dictionary<string, object> { { "config", cfgNow }, { "needsRestart", false } });
                    BroadcastSse("engine", engNow);
                    SendJson(resp, 200, new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "config", cfgNow },
                        { "engine", engNow },
                        { "createdDefault", createdDefault },
                        { "profileSummary", profileSummary }
                    });
                    return;
                }

                if (method == "POST" && path == "/api/model/reset-profile")
                {
                    var body = ReadJsonBody(req);
                    string scope = JsonHelper.GetStr(body, "scope", "all");
                    var prevCfg = store.GetConfigSnapshot();
                    string prevKeys = EngineKeySignature(prevCfg);
                    var hw = engine.GetHwStatsSnapshot();
                    int vramMiB = JsonHelper.GetInt(hw, "vramTotalMiB", 16384);
                    int physCores = JsonHelper.GetInt(hw, "cpuPhysicalCores", 8);
                    string summary;
                    store.ResetCurrentModelProfile(scope, vramMiB, physCores, out summary);
                    var nextCfg = store.GetConfigSnapshot();
                    string nextKeys = EngineKeySignature(nextCfg);
                    bool needsRestart = prevKeys != nextKeys && (engine.State == "running" || engine.State == "loading");
                    if (needsRestart)
                    {
                        engine.StopEngineAsync("restart").ContinueWith(_ => engine.StartEngineAsync()).ContinueWith(t => { var __ = t.Exception; });
                    }
                    BroadcastSse("config", new Dictionary<string, object> { { "config", nextCfg }, { "needsRestart", needsRestart } });
                    SendJson(resp, 200, new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "config", nextCfg },
                        { "summary", summary },
                        { "needsRestart", needsRestart }
                    });
                    return;
                }

                if (method == "POST" && path == "/api/browse-folder")
                {
                    var body = ReadJsonBody(req);
                    bool isProject = JsonHelper.GetStr(body, "purpose") == "project";
                    var cfg = store.GetConfigSnapshot();
                    string initDir = JsonHelper.GetStr(body, "initialDir");
                    if (string.IsNullOrEmpty(initDir) || !Directory.Exists(initDir))
                    {
                        initDir = isProject
                            ? (!string.IsNullOrEmpty(JsonHelper.GetStr(cfg, "lastProjectDir")) ? JsonHelper.GetStr(cfg, "lastProjectDir") : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))
                            : JsonHelper.GetStr(cfg, "modelsRoot", @"D:\");
                    }

                    string picked = PickFolderNative(isProject, initDir);
                    if (string.IsNullOrEmpty(picked))
                    {
                        SendJson(resp, 200, new Dictionary<string, object> { { "cancelled", true } });
                        return;
                    }
                    if (isProject)
                    {
                        store.SetConfigKey("lastProjectDir", picked);
                        var proj = SystemAndFiles.ScanCodeProject(picked, JsonHelper.GetInt(cfg, "ctxSize", 65536));
                        SendJson(resp, 200, new Dictionary<string, object> { { "cancelled", false }, { "project", proj } });
                    }
                    else
                    {
                        SendJson(resp, 200, new Dictionary<string, object> { { "cancelled", false }, { "path", picked }, { "models", SystemAndFiles.ScanModels(picked) } });
                    }
                    return;
                }

                if (method == "POST" && path == "/api/scan-project")
                {
                    var body = ReadJsonBody(req);
                    var cfg = store.GetConfigSnapshot();
                    string fp = JsonHelper.GetStr(body, "folderPath");
                    var proj = SystemAndFiles.ScanCodeProject(fp, JsonHelper.GetInt(cfg, "ctxSize", 65536));
                    store.SetConfigKey("lastProjectDir", fp);
                    SendJson(resp, 200, new Dictionary<string, object> { { "ok", true }, { "project", proj } });
                    return;
                }

                if (method == "POST" && path == "/api/parse-file")
                {
                    var body = ReadJsonBody(req, 20 * 1024 * 1024);
                    string fileName = JsonHelper.GetStr(body, "name", "file.txt");
                    string ext = Path.GetExtension(fileName).ToLowerInvariant();
                    byte[] rawBytes = Convert.FromBase64String(JsonHelper.GetStr(body, "base64"));

                    string extracted;
                    if (ext == ".docx" || ext == ".xlsx")
                    {
                        extracted = SystemAndFiles.ExtractOfficeXmlNative(rawBytes, ext);
                        if (string.IsNullOrEmpty(extracted))
                        {
                            SendJson(resp, 200, new Dictionary<string, object> { { "ok", false }, { "error", "未能从 " + fileName + " 中提取到可读文本" } });
                            return;
                        }
                    }
                    else if (SystemAndFiles.IsBinaryExt(ext))
                    {
                        SendJson(resp, 200, new Dictionary<string, object> { { "ok", false }, { "error", "暂不支持直接解析 " + (string.IsNullOrEmpty(ext) ? "二进制" : ext) + " 文件（支持代码、文本、Markdown、JSON、CSV、Word .docx、Excel .xlsx 及图片）" } });
                        return;
                    }
                    else
                    {
                        extracted = SystemAndFiles.DecodeSmartBuffer(rawBytes);
                        if (extracted == null)
                        {
                            SendJson(resp, 200, new Dictionary<string, object> { { "ok", false }, { "error", fileName + " 似乎是二进制文件，无法作为文本读取" } });
                            return;
                        }
                    }

                    var cfg = store.GetConfigSnapshot();
                    int maxChars = Math.Min(48000, Math.Max(12000, (int)Math.Floor(JsonHelper.GetInt(cfg, "ctxSize", 65536) * 0.8)));
                    bool truncated = false;
                    if (extracted.Length > maxChars)
                    {
                        extracted = extracted.Substring(0, maxChars) + string.Format("\n... [文件内容过长已截断，原长 {0} 字符]", extracted.Length);
                        truncated = true;
                    }

                    string lang = ext.TrimStart('.');
                    if (string.IsNullOrEmpty(lang)) lang = "text";
                    string formatted = string.Format("### 附件文件: {0}\n```{1}\n{2}\n```", fileName, lang, extracted);

                    SendJson(resp, 200, new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "ok", true },
                        {
                            "file", new Dictionary<string, object>(StringComparer.Ordinal)
                            {
                                { "kind", "file" },
                                { "name", fileName },
                                { "ext", lang },
                                { "chars", extracted.Length },
                                { "truncated", truncated },
                                { "text", formatted },
                                { "estTokens", SystemAndFiles.EstimateTokens(formatted) }
                            }
                        }
                    });
                    return;
                }

                if (method == "POST" && path == "/api/config")
                {
                    var body = ReadJsonBody(req);
                    if (body.ContainsKey("extraArgs"))
                    {
                        var blocked = LlamaEngine.FindBlockedExtraArgs(JsonHelper.GetStr(body, "extraArgs"));
                        if (blocked.Count > 0)
                        {
                            SendJson(resp, 400, new Dictionary<string, object>
                            {
                                { "ok", false },
                                { "error", "出于安全限制，自定义启动参数禁止覆盖以下参数: " + string.Join(", ", blocked.ToArray()) }
                            });
                            return;
                        }
                    }
                    var prevCfg = store.GetConfigSnapshot();
                    string prevKeys = EngineKeySignature(prevCfg);
                    store.UpdateConfig(body);
                    var nextCfg = store.GetConfigSnapshot();
                    string nextKeys = EngineKeySignature(nextCfg);

                    bool needsRestart = prevKeys != nextKeys && (engine.State == "running" || engine.State == "loading");
                    if (needsRestart)
                    {
                        engine.StopEngineAsync("restart").ContinueWith(_ => engine.StartEngineAsync()).ContinueWith(t => { var __ = t.Exception; });
                    }
                    BroadcastSse("config", new Dictionary<string, object> { { "config", nextCfg }, { "needsRestart", needsRestart } });
                    SendJson(resp, 200, new Dictionary<string, object> { { "ok", true }, { "config", nextCfg }, { "needsRestart", needsRestart } });
                    return;
                }

                if (method == "GET" && path == "/api/engine/check")
                {
                    var cfg = store.GetConfigSnapshot();
                    string dir = req.QueryString["dir"];
                    if (string.IsNullOrWhiteSpace(dir)) dir = JsonHelper.GetStr(cfg, "llamaDir");
                    SendJson(resp, 200, EngineDownloader.CheckEngineDir(dir));
                    return;
                }

                if (method == "GET" && path == "/api/engine/download/status")
                {
                    SendJson(resp, 200, downloader.GetStatusSnapshot());
                    return;
                }

                if (method == "POST" && path == "/api/engine/download")
                {
                    var body = ReadJsonBody(req);
                    var cfg = store.GetConfigSnapshot();
                    string targetDir = JsonHelper.GetStr(body, "targetDir");
                    if (string.IsNullOrWhiteSpace(targetDir)) targetDir = JsonHelper.GetStr(cfg, "llamaDir");
                    string backend = JsonHelper.GetStr(body, "backend", "cuda13");
                    var _ = Task.Run(() => downloader.StartDownloadAsync(targetDir, backend));
                    SendJson(resp, 200, new Dictionary<string, object> { { "ok", true } });
                    return;
                }

                if (method == "POST" && path == "/api/engine/download/cancel")
                {
                    downloader.Cancel();
                    SendJson(resp, 200, new Dictionary<string, object> { { "ok", true } });
                    return;
                }

                if (method == "POST" && path == "/api/local-api/rotate-key")
                {
                    string nextKey = store.RotateLocalApiKey();
                    var nextCfg = store.GetConfigSnapshot();
                    bool needsRestart = JsonHelper.GetBool(nextCfg, "exposeLocalApi", false) && (engine.State == "running" || engine.State == "loading");
                    if (needsRestart)
                    {
                        engine.StopEngineAsync("restart").ContinueWith(_ => engine.StartEngineAsync()).ContinueWith(t => { var __ = t.Exception; });
                    }
                    BroadcastSse("config", new Dictionary<string, object> { { "config", nextCfg }, { "needsRestart", needsRestart } });
                    SendJson(resp, 200, new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "localApiKey", nextKey },
                        { "config", nextCfg },
                        { "needsRestart", needsRestart }
                    });
                    return;
                }

                if (method == "GET" && path == "/api/hub/search")
                {
                    string source = req.QueryString["source"] ?? "modelscope";
                    string q = req.QueryString["q"] ?? "";
                    var list = await modelHub.SearchReposAsync(source, q, serverCts.Token).ConfigureAwait(false);
                    SendJson(resp, 200, new Dictionary<string, object> { { "ok", true }, { "source", source }, { "models", list } });
                    return;
                }

                if (method == "GET" && path == "/api/hub/files")
                {
                    string source = req.QueryString["source"] ?? "modelscope";
                    string repo = req.QueryString["repo"] ?? "";
                    var cfg = store.GetConfigSnapshot();
                    var hw = engine.GetHwStatsSnapshot();
                    int vramMiB = (int)Math.Round(JsonHelper.GetDouble(hw, "vramTotalMiB", 0));
                    double ramGB = JsonHelper.GetDouble(hw, "ramTotalGB", 0);
                    string modelsRoot = JsonHelper.GetStr(cfg, "modelsRoot");
                    var data = await modelHub.ListRepoFilesAsync(source, repo, vramMiB, ramGB, modelsRoot, serverCts.Token).ConfigureAwait(false);
                    SendJson(resp, 200, new Dictionary<string, object> { { "ok", true }, { "data", data } });
                    return;
                }

                if (method == "GET" && path == "/api/hub/download/status")
                {
                    SendJson(resp, 200, modelHub.GetStatusSnapshot());
                    return;
                }

                if (method == "POST" && path == "/api/hub/download")
                {
                    var body = ReadJsonBody(req);
                    string source = JsonHelper.GetStr(body, "source", "modelscope");
                    string repoId = JsonHelper.GetStr(body, "repoId", "");
                    string quantName = JsonHelper.GetStr(body, "quantName", "");
                    var fileObjs = JsonHelper.GetList(body, "files");
                    var specs = new List<HubDownloadFileSpec>();
                    if (fileObjs != null)
                    {
                        foreach (var fo in fileObjs)
                        {
                            var fd = fo as Dictionary<string, object>;
                            if (fd == null) continue;
                            string reqName = JsonHelper.GetStr(fd, "name");
                            if (string.IsNullOrWhiteSpace(reqName)) continue;
                            // H1: Only accept filename from client; URL, size, and SHA-256 are always fetched server-side
                            specs.Add(new HubDownloadFileSpec
                            {
                                Name = Path.GetFileName(reqName.Trim()),
                                IsMmproj = JsonHelper.GetBool(fd, "isMmproj", false)
                            });
                        }
                    }
                    var cfg = store.GetConfigSnapshot();
                    string modelsRoot = JsonHelper.GetStr(cfg, "modelsRoot");
                    if (!ModelHubService.IsValidRepoId(repoId) || specs.Count == 0)
                    {
                        SendJson(resp, 400, new Dictionary<string, object> { { "ok", false }, { "error", "参数无效：仓库 ID 或文件列表为空" } });
                        return;
                    }
                    try
                    {
                        bool shouldStartNow;
                        var enqRes = modelHub.EnqueueDownload(source, repoId, quantName, specs, modelsRoot, out shouldStartNow);
                        if (shouldStartNow)
                        {
                            var _ = Task.Run(async () =>
                            {
                                try
                                {
                                    await modelHub.StartDownloadAsync(source, repoId, quantName, specs, modelsRoot).ConfigureAwait(false);
                                }
                                catch (Exception ex)
                                {
                                    engine.PushLog("[ModelHub] 下载任务异常: " + ex.Message, "stderr");
                                }
                            });
                        }
                        SendJson(resp, 200, enqRes);
                    }
                    catch (Exception ex)
                    {
                        SendJson(resp, 400, new Dictionary<string, object> { { "ok", false }, { "error", ex.Message } });
                    }
                    return;
                }

                if (method == "POST" && path == "/api/hub/queue/remove")
                {
                    var body = ReadJsonBody(req);
                    string qId = JsonHelper.GetStr(body, "id", "");
                    var res = modelHub.RemoveFromQueue(qId);
                    SendJson(resp, 200, res);
                    return;
                }

                if (method == "POST" && path == "/api/hub/download/cancel")
                {
                    modelHub.Cancel();
                    SendJson(resp, 200, new Dictionary<string, object> { { "ok", true } });
                    return;
                }

                if (method == "POST" && path == "/api/hub/download/resume")
                {
                    if (modelHub.IsDownloading)
                    {
                        SendJson(resp, 409, new Dictionary<string, object> { { "ok", false }, { "error", "已有模型正在下载中" } });
                        return;
                    }
                    string rSrc, rRepo, rQuant;
                    List<HubDownloadFileSpec> rFiles;
                    if (!modelHub.TryGetLastDownloadTask(out rSrc, out rRepo, out rQuant, out rFiles))
                    {
                        SendJson(resp, 400, new Dictionary<string, object> { { "ok", false }, { "error", "没有可继续的暂停下载任务" } });
                        return;
                    }
                    var cfg = store.GetConfigSnapshot();
                    string modelsRoot = JsonHelper.GetStr(cfg, "modelsRoot");
                    var _ = Task.Run(async () =>
                    {
                        try
                        {
                            await modelHub.StartDownloadAsync(rSrc, rRepo, rQuant, rFiles, modelsRoot).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            engine.PushLog("[ModelHub] 恢复下载异常: " + ex.Message, "stderr");
                        }
                    });
                    SendJson(resp, 200, new Dictionary<string, object> { { "ok", true } });
                    return;
                }

                if (method == "POST" && path == "/api/hub/download/discard")
                {
                    var body = ReadJsonBody(req);
                    string partPath = JsonHelper.GetStr(body, "path", "");
                    var cfg = store.GetConfigSnapshot();
                    string modelsRoot = JsonHelper.GetStr(cfg, "modelsRoot");
                    try
                    {
                        var res = modelHub.DiscardPartialFiles(modelsRoot, partPath);
                        if (string.IsNullOrWhiteSpace(partPath))
                        {
                            string ns, nr, nq, nm;
                            List<HubDownloadFileSpec> nf;
                            if (modelHub.TryDequeueNextTask(out ns, out nr, out nq, out nf, out nm))
                            {
                                var _next = Task.Run(async () =>
                                {
                                    try
                                    {
                                        await modelHub.StartDownloadAsync(ns, nr, nq, nf, nm).ConfigureAwait(false);
                                    }
                                    catch (Exception qex)
                                    {
                                        engine.PushLog("[ModelHub] 队列续下异常: " + qex.Message, "stderr");
                                    }
                                });
                            }
                        }
                        res["models"] = SystemAndFiles.ScanModels(modelsRoot);
                        res["partials"] = SystemAndFiles.ScanPartialDownloads(modelsRoot);
                        SendJson(resp, 200, res);
                    }
                    catch (Exception ex)
                    {
                        SendJson(resp, 400, new Dictionary<string, object> { { "ok", false }, { "error", ex.Message } });
                    }
                    return;
                }

                if (method == "GET" && path == "/api/models/local")
                {
                    var cfg = store.GetConfigSnapshot();
                    string modelsRoot = JsonHelper.GetStr(cfg, "modelsRoot");
                    SendJson(resp, 200, new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "ok", true },
                        { "modelsRoot", modelsRoot },
                        { "models", SystemAndFiles.ScanModels(modelsRoot) },
                        { "partials", SystemAndFiles.ScanPartialDownloads(modelsRoot) },
                        { "loadedModelPath", engine.LoadedModelPath ?? "" },
                        { "selectedModelPath", JsonHelper.GetStr(cfg, "modelPath", "") },
                        { "engineState", engine.State ?? "stopped" }
                    });
                    return;
                }

                if (method == "POST" && path == "/api/models/delete")
                {
                    if (modelHub.IsDownloading)
                    {
                        SendJson(resp, 409, new Dictionary<string, object> { { "ok", false }, { "error", "当前正在下载模型，请先暂停下载后再删除本地模型" } });
                        return;
                    }
                    var body = ReadJsonBody(req);
                    string targetPath = JsonHelper.GetStr(body, "path", "").Trim();
                    bool deleteMmproj = JsonHelper.GetBool(body, "deleteMmproj", true);
                    var cfg = store.GetConfigSnapshot();
                    string modelsRoot = JsonHelper.GetStr(cfg, "modelsRoot");
                    if (string.IsNullOrEmpty(targetPath) || string.IsNullOrEmpty(modelsRoot))
                    {
                        SendJson(resp, 400, new Dictionary<string, object> { { "ok", false }, { "error", "参数无效：模型路径或目录为空" } });
                        return;
                    }

                    string fullTarget = Path.GetFullPath(targetPath);
                    string resolvedRoot = Path.GetFullPath(modelsRoot.Trim());
                    string rootPrefix = resolvedRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    if (!fullTarget.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        SendJson(resp, 400, new Dictionary<string, object> { { "ok", false }, { "error", "目标模型不在当前模型根目录内" } });
                        return;
                    }

                    string loadedPath = engine.LoadedModelPath ?? "";
                    if ((engine.State == "running" || engine.State == "loading") &&
                        !string.IsNullOrEmpty(loadedPath) &&
                        string.Equals(Path.GetFullPath(loadedPath), fullTarget, StringComparison.OrdinalIgnoreCase))
                    {
                        await engine.StopEngineAsync("delete_model").ConfigureAwait(false);
                    }

                    int deletedFiles;
                    long freedBytes;
                    try
                    {
                        SystemAndFiles.DeleteLocalModel(modelsRoot, fullTarget, deleteMmproj, out deletedFiles, out freedBytes);
                    }
                    catch (Exception ex)
                    {
                        SendJson(resp, 400, new Dictionary<string, object> { { "ok", false }, { "error", ex.Message } });
                        return;
                    }

                    var remainingModels = SystemAndFiles.ScanModels(modelsRoot);
                    var remainingPartials = SystemAndFiles.ScanPartialDownloads(modelsRoot);
                    string curSelected = JsonHelper.GetStr(cfg, "modelPath", "");
                    bool deletedSelected = !string.IsNullOrEmpty(curSelected) &&
                                           string.Equals(Path.GetFullPath(curSelected), fullTarget, StringComparison.OrdinalIgnoreCase);
                    if (deletedSelected)
                    {
                        var patch = new Dictionary<string, object>(StringComparer.Ordinal);
                        if (remainingModels.Count > 0)
                        {
                            var m0 = remainingModels[0];
                            patch["modelPath"] = JsonHelper.GetStr(m0, "path", "");
                            patch["mmprojPath"] = JsonHelper.GetStr(m0, "mmprojPath", "");
                            patch["modelAlias"] = JsonHelper.GetStr(m0, "name", "local-model");
                        }
                        else
                        {
                            patch["modelPath"] = "";
                            patch["mmprojPath"] = "";
                            patch["modelAlias"] = "未选择模型";
                        }
                        store.UpdateConfig(patch);
                        var nextCfg = store.GetConfigSnapshot();
                        BroadcastSse("config", new Dictionary<string, object> { { "config", nextCfg } });
                    }

                    BroadcastSse("models_updated", new Dictionary<string, object> { { "models", remainingModels } });
                    engine.PushLog(string.Format("[ModelHub] 已删除本地模型 {0}（{1} 个文件，释放 {2:F2} GB）", Path.GetFileName(fullTarget), deletedFiles, freedBytes / 1073741824.0), "stdout");
                    SendJson(resp, 200, new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "ok", true },
                        { "deletedFiles", deletedFiles },
                        { "freedBytes", freedBytes },
                        { "freedGB", Math.Round(freedBytes / 1073741824.0 * 100.0) / 100.0 },
                        { "models", remainingModels },
                        { "partials", remainingPartials }
                    });
                    return;
                }

                if (method == "GET" && path == "/api/app/version")
                {
                    SendJson(resp, 200, new Dictionary<string, object> { { "ok", true }, { "version", AppUpdater.GetCurrentVersionString() } });
                    return;
                }

                if (method == "GET" && path == "/api/app/update/check")
                {
                    var info = await appUpdater.CheckForUpdateAsync(serverCts.Token).ConfigureAwait(false);
                    SendJson(resp, 200, info);
                    return;
                }

                if (method == "GET" && path == "/api/app/update/status")
                {
                    SendJson(resp, 200, appUpdater.GetStatusSnapshot());
                    return;
                }

                if (method == "POST" && path == "/api/app/update/apply")
                {
                    if (appUpdater.IsUpdating)
                    {
                        SendJson(resp, 409, new Dictionary<string, object> { { "ok", false }, { "error", "正在执行更新任务，请稍候" } });
                        return;
                    }
                    var _ = Task.Run(async () =>
                    {
                        try
                        {
                            await appUpdater.StartUpdateAsync(onShutdownRequested).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            engine.PushLog("[AppUpdater] 更新任务异常: " + ex.Message, "stderr");
                        }
                    });
                    SendJson(resp, 200, new Dictionary<string, object> { { "ok", true } });
                    return;
                }

                if (method == "POST" && path == "/api/app/update/cancel")
                {
                    appUpdater.Cancel();
                    SendJson(resp, 200, new Dictionary<string, object> { { "ok", true } });
                    return;
                }

                if (method == "POST" && path == "/api/engine/start")
                {
                    var _ = engine.StartEngineAsync().ContinueWith(t => { var __ = t.Exception; });
                    SendJson(resp, 200, new Dictionary<string, object> { { "ok", true }, { "engine", engine.GetEngineStatus() } });
                    return;
                }

                if (method == "POST" && path == "/api/engine/stop")
                {
                    var body = ReadJsonBody(req);
                    string reason = JsonHelper.GetStr(body, "reason", "manual");
                    await engine.StopEngineAsync(reason).ConfigureAwait(false);
                    SendJson(resp, 200, new Dictionary<string, object> { { "ok", true }, { "engine", engine.GetEngineStatus() } });
                    return;
                }

                if (method == "POST" && path == "/api/engine/restart")
                {
                    await engine.StopEngineAsync("restart").ConfigureAwait(false);
                    var _ = engine.StartEngineAsync().ContinueWith(t => { var __ = t.Exception; });
                    SendJson(resp, 200, new Dictionary<string, object> { { "ok", true }, { "engine", engine.GetEngineStatus() } });
                    return;
                }

                if (method == "POST" && path == "/api/chat")
                {
                    await HandleChatStreamAsync(req, resp).ConfigureAwait(false);
                    return;
                }

                if (method == "POST" && path == "/api/chat/compact")
                {
                    await HandleChatCompactAsync(req, resp).ConfigureAwait(false);
                    return;
                }

                if (method == "POST" && path == "/api/chat/abort")
                {
                    engine.AbortActiveChat();
                    SendJson(resp, 200, new Dictionary<string, object> { { "ok", true } });
                    return;
                }

                if (method == "GET" && path == "/api/chats")
                {
                    SendJson(resp, 200, new Dictionary<string, object> { { "chats", store.GetChatsSnapshot() } });
                    return;
                }

                if (method == "POST" && path == "/api/chats")
                {
                    var body = ReadJsonBody(req);
                    var list = JsonHelper.GetList(body, "chats");
                    if (list != null) store.ReplaceChats(list);
                    SendJson(resp, 200, new Dictionary<string, object> { { "ok", true } });
                    return;
                }

                if (method == "POST" && path == "/api/logs/clear")
                {
                    engine.ClearLogs();
                    SendJson(resp, 200, new Dictionary<string, object> { { "ok", true } });
                    return;
                }

                if (method == "POST" && path == "/api/app/shutdown")
                {
                    SendJson(resp, 200, new Dictionary<string, object> { { "ok", true } });
                    var _ = Task.Run(async () =>
                    {
                        await engine.StopEngineAsync("shutdown").ConfigureAwait(false);
                        onShutdownRequested();
                    });
                    return;
                }

                ServeStaticFile(path, resp);
            }
            catch (Exception ex)
            {
                engine.PushLog("[HTTP] 请求处理异常: " + ex.Message, "stderr");
                try { SendJson(resp, 500, new Dictionary<string, object> { { "error", "服务器内部处理失败，详情请查看底层日志" } }); } catch { }
            }
        }

        private string PickFolderNative(bool isProject, string initialDir)
        {
            string picked = "";
            var owner = getOwnerForm != null ? getOwnerForm() : null;
            Func<string> showDlg = () =>
            {
                using (var dlg = new FolderBrowserDialog())
                {
                    dlg.Description = isProject ? "选择要添加到对话的代码工程或文件夹" : "选择存放 GGUF 模型的根目录 (支持自动扫描子文件夹)";
                    dlg.ShowNewFolderButton = true;
                    if (!string.IsNullOrEmpty(initialDir) && Directory.Exists(initialDir)) dlg.SelectedPath = initialDir;
                    var res = owner != null && !owner.IsDisposed ? dlg.ShowDialog(owner) : dlg.ShowDialog();
                    return res == DialogResult.OK ? (dlg.SelectedPath ?? "") : "";
                }
            };

            if (owner != null && !owner.IsDisposed && owner.IsHandleCreated)
            {
                picked = (string)owner.Invoke(showDlg);
            }
            else
            {
                var t = new Thread(() => { picked = showDlg(); });
                t.SetApartmentState(ApartmentState.STA);
                t.Start();
                t.Join();
            }
            return picked;
        }

        private static string EngineKeySignature(Dictionary<string, object> cfg)
        {
            return string.Join("|", new[]
            {
                JsonHelper.GetStr(cfg, "llamaDir"),
                JsonHelper.GetStr(cfg, "modelPath"),
                JsonHelper.GetStr(cfg, "mmprojPath"),
                JsonHelper.GetBool(cfg, "enableVision").ToString(),
                JsonHelper.GetInt(cfg, "ctxSize").ToString(),
                JsonHelper.GetStr(cfg, "fitMode", "auto"),
                JsonHelper.GetInt(cfg, "fitTargetMiB").ToString(),
                JsonHelper.GetStr(cfg, "nGpuLayers", "all"),
                JsonHelper.GetInt(cfg, "nCpuMoe", -1).ToString(),
                JsonHelper.GetInt(cfg, "moeCacheMiB", 0).ToString(),
                JsonHelper.GetBool(cfg, "kvOffload", true).ToString(),
                JsonHelper.GetInt(cfg, "threads").ToString(),
                JsonHelper.GetInt(cfg, "threadsBatch", 0).ToString(),
                JsonHelper.GetBool(cfg, "flashAttn").ToString(),
                JsonHelper.GetStr(cfg, "cacheTypeK"),
                JsonHelper.GetStr(cfg, "cacheTypeV"),
                JsonHelper.GetBool(cfg, "enableMtp").ToString(),
                JsonHelper.GetInt(cfg, "mtpDraftMax").ToString(),
                JsonHelper.GetInt(cfg, "batchSize", 2048).ToString(),
                JsonHelper.GetInt(cfg, "ubatchSize", 512).ToString(),
                JsonHelper.GetBool(cfg, "contextShift", false).ToString(),
                JsonHelper.GetStr(cfg, "extraArgs", ""),
                JsonHelper.GetInt(cfg, "llamaPort").ToString(),
                JsonHelper.GetBool(cfg, "exposeLocalApi", false).ToString(),
                JsonHelper.GetStr(cfg, "localApiKey", "")
            });
        }

        private void ServeStaticFile(string pathname, HttpListenerResponse resp)
        {
            string rel = pathname == "/" ? "index.html" : pathname.TrimStart('/');
            string decoded;
            try { decoded = Uri.UnescapeDataString(rel).TrimStart('/', '\\'); }
            catch
            {
                SendText(resp, 400, "Bad request");
                return;
            }

            string ext = Path.GetExtension(decoded).ToLowerInvariant();
            string contentType = MimeTypes.ContainsKey(ext) ? MimeTypes[ext] : "application/octet-stream";

            // Prefer disk public/ folder if present (and strictly inside resolvedPublicDir + non-symlink)
            try
            {
                string safePath = Path.GetFullPath(Path.Combine(resolvedPublicDir, decoded));
                string prefix = resolvedPublicDir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (safePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && File.Exists(safePath))
                {
                    var fi = new FileInfo(safePath);
                    if ((fi.Attributes & FileAttributes.ReparsePoint) == 0 && (fi.Attributes & FileAttributes.Directory) == 0)
                    {
                        byte[] diskBytes = File.ReadAllBytes(safePath);
                        resp.StatusCode = 200;
                        resp.ContentType = contentType;
                        resp.Headers["Cache-Control"] = "no-cache";
                        resp.ContentLength64 = diskBytes.Length;
                        resp.OutputStream.Write(diskBytes, 0, diskBytes.Length);
                        resp.Close();
                        return;
                    }
                }
            }
            catch { }

            // Fallback: embedded assembly manifest resources (portable single-exe mode)
            string resName = Path.GetFileName(decoded);
            var asm = Assembly.GetExecutingAssembly();
            using (var stream = asm.GetManifestResourceStream(resName))
            {
                if (stream != null)
                {
                    using (var ms = new MemoryStream())
                    {
                        stream.CopyTo(ms);
                        byte[] resBytes = ms.ToArray();
                        resp.StatusCode = 200;
                        resp.ContentType = contentType;
                        resp.Headers["Cache-Control"] = "no-cache";
                        resp.ContentLength64 = resBytes.Length;
                        resp.OutputStream.Write(resBytes, 0, resBytes.Length);
                        resp.Close();
                        return;
                    }
                }
            }

            SendText(resp, 404, "Not found");
        }

        private static Dictionary<string, int> ComputeDynamicThinkingBudgets(int ctxSize, int maxTokens)
        {
            int ctx = Math.Max(4096, ctxSize > 0 ? ctxSize : 65536);
            int maxOut = Math.Max(1024, maxTokens > 0 ? maxTokens : 16384);
            int effectivePool = Math.Min(maxOut, (int)Math.Floor(ctx * 0.45));
            int answerReserve = Math.Max(512, Math.Min(2048, (int)Math.Round(maxOut * 0.25)));
            int maxAllowed = Math.Max(512, maxOut - answerReserve);

            Func<int, int, int, int> curve = (bMin, bMax, k) =>
            {
                double raw = bMin + (bMax - bMin) * ((double)effectivePool / (effectivePool + k));
                int snapped = (int)(Math.Round(raw / 256.0) * 256.0);
                return Math.Min(maxAllowed, Math.Max(256, snapped));
            };

            return new Dictionary<string, int>(StringComparer.Ordinal)
            {
                { "off", 0 },
                { "low", curve(512, 2048, 12000) },
                { "medium", curve(1536, 6144, 16000) },
                { "high", curve(3072, 14336, 24000) }
            };
        }

        private static void ResolveThinkingParams(Dictionary<string, object> samp, int ctxSize, out string level, out bool enable, out int budget, out string effort)
        {
            level = JsonHelper.GetStr(samp, "thinkingLevel");
            if (string.IsNullOrEmpty(level))
            {
                level = JsonHelper.GetBool(samp, "enableThinking", true) ? "medium" : "off";
            }
            var budgets = ComputeDynamicThinkingBudgets(ctxSize, JsonHelper.GetInt(samp, "maxTokens", 16384));
            if (level == "off") { enable = false; budget = 0; effort = null; }
            else if (level == "low") { enable = true; budget = budgets["low"]; effort = "low"; }
            else if (level == "high") { enable = true; budget = budgets["high"]; effort = "xhigh"; }
            else { level = "medium"; enable = true; budget = budgets["medium"]; effort = "high"; }
        }

        private async Task HandleChatStreamAsync(HttpListenerRequest req, HttpListenerResponse resp)
        {
            Dictionary<string, object> payload;
            try { payload = ReadJsonBody(req); }
            catch (Exception ex)
            {
                engine.PushLog("[Chat] 请求体解析失败: " + ex.Message, "stderr");
                SendJson(resp, 400, new Dictionary<string, object> { { "error", "请求体 JSON 格式无效" } });
                return;
            }

            resp.StatusCode = 200;
            resp.ContentType = "text/event-stream; charset=utf-8";
            resp.Headers["Cache-Control"] = "no-cache, no-transform";
            resp.Headers["X-Accel-Buffering"] = "no";
            resp.SendChunked = true;

            var reqAbort = new CancellationTokenSource();
            var sseWriteLock = new object();
            Action<string, object> writeSse = (ev, data) =>
            {
                byte[] bytes = Encoding.UTF8.GetBytes("event: " + ev + "\ndata: " + JsonHelper.Serialize(data) + "\n\n");
                lock (sseWriteLock)
                {
                    try
                    {
                        resp.OutputStream.Write(bytes, 0, bytes.Length);
                        resp.OutputStream.Flush();
                    }
                    catch (Exception sseEx)
                    {
                        engine.PushLog("[Chat] SSE 输出流写入中断，已取消本次生成: " + sseEx.Message, "warn");
                        try { reqAbort.Cancel(); } catch { }
                    }
                }
            };

            if (!engine.TryBeginGenerating(reqAbort))
            {
                writeSse("error", new Dictionary<string, object> { { "message", "当前已有对话正在生成中，请先等待完成或点击停止" } });
                try { resp.Close(); } catch { }
                try { reqAbort.Dispose(); } catch { }
                return;
            }

            string chatId = JsonHelper.GetStr(payload, "chatId");
            string chatTitle = JsonHelper.GetStr(payload, "chatTitle");
            string pendingTurnId = "turn_" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Dictionary<string, object> searchRecord = null;
            string fullReasoning = "";
            string fullContent = "";
            bool continueMode = JsonHelper.GetBool(payload, "continueMode", false);

            try
            {
                var cfg = store.GetConfigSnapshot();
                string wantModel = JsonHelper.GetStr(cfg, "modelPath");
                string loaded = engine.LoadedModelPath;
                bool needSwitch = engine.State == "running" && !string.IsNullOrEmpty(loaded) && !string.IsNullOrEmpty(wantModel) && !string.Equals(loaded, wantModel, StringComparison.OrdinalIgnoreCase);

                if (engine.State != "running" || needSwitch)
                {
                    var hw = engine.GetHwStatsSnapshot();
                    string gpuLabel = JsonHelper.GetStr(hw, "gpuShortName", "GPU");
                    string alias = JsonHelper.GetStr(cfg, "modelAlias", "local-model");
                    string msg = needSwitch
                        ? "正在切换并加载模型 " + alias + " (约 7~10 秒)..."
                        : "正在按需加载模型 " + alias + " 到 " + gpuLabel + " (约 7~10 秒)...";
                    writeSse("status", new Dictionary<string, object> { { "phase", "waking" }, { "message", msg } });
                    await engine.StartEngineAsync().ConfigureAwait(false);
                    if (reqAbort.IsCancellationRequested) throw new OperationCanceledException();
                }

                engine.ResetTurnLogStats();

                cfg = store.GetConfigSnapshot();
                var baseSamp = JsonHelper.GetDict(cfg, "sampling");
                var paySamp = JsonHelper.GetDict(payload, "sampling");
                var samp = JsonHelper.DeepMergeDefaults(baseSamp, paySamp);

                bool useWebSearch = payload.ContainsKey("enableWebSearch")
                    ? JsonHelper.GetBool(payload, "enableWebSearch", false)
                    : JsonHelper.GetBool(cfg, "enableWebSearch", false);

                string contextSummary = JsonHelper.GetStr(payload, "contextSummary").Trim();

                var userMsg = JsonHelper.GetDict(payload, "userMessage");
                if (!continueMode && !string.IsNullOrEmpty(chatId) && userMsg != null)
                {
                    var baseMsgs = JsonHelper.GetList(payload, "baseMessages");
                    if (baseMsgs != null) store.ResetChatBaseMessages(chatId, baseMsgs);
                    store.UpsertChatTurn(chatId, chatTitle, userMsg, null);
                }

                var rawMessages = new List<Dictionary<string, object>>();
                var msgList = JsonHelper.GetList(payload, "messages");
                if (msgList != null)
                {
                    foreach (var m in msgList)
                    {
                        var md = m as Dictionary<string, object>;
                        if (md != null) rawMessages.Add(JsonHelper.CloneDict(md));
                    }
                }

                int llamaPort = JsonHelper.GetInt(cfg, "llamaPort", 8088);
                string modelAlias = JsonHelper.GetStr(cfg, "modelAlias", "local-model");

                if (useWebSearch && rawMessages.Count > 0)
                {
                    var lastMsg = rawMessages[rawMessages.Count - 1];
                    string userPlain = "";
                    if (lastMsg.ContainsKey("content"))
                    {
                        var strC = lastMsg["content"] as string;
                        if (strC != null) userPlain = strC;
                        else
                        {
                            var arrC = JsonHelper.GetList(lastMsg, "content");
                            if (arrC != null)
                            {
                                foreach (var part in arrC)
                                {
                                    var pd = part as Dictionary<string, object>;
                                    if (pd != null && JsonHelper.GetStr(pd, "type") == "text")
                                    {
                                        userPlain = JsonHelper.GetStr(pd, "text");
                                        break;
                                    }
                                }
                            }
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(userPlain))
                    {
                        writeSse("status", new Dictionary<string, object> { { "phase", "searching" }, { "message", "🌐 正在分析问题并提炼搜索关键词..." } });
                        var plan = await WebSearchService.PlanSearchQueriesAsync(userPlain, llamaPort, modelAlias, engine.LlamaApiKey, reqAbort.Token).ConfigureAwait(false);
                        if (plan.Search && plan.Queries.Count > 0)
                        {
                            writeSse("status", new Dictionary<string, object> { { "phase", "searching" }, { "message", "🌐 正在联网检索: " + string.Join(" / ", plan.Queries) + " ..." } });
                            engine.PushLog(string.Format("[WebSearch] 模式={0} 检索关键词: {1}", plan.IsNews ? "news" : "web", string.Join(" | ", plan.Queries)), "stdout");
                            var results = await WebSearchService.PerformSmartWebSearchAsync(plan.Queries, plan.IsNews, reqAbort.Token).ConfigureAwait(false);
                            engine.PushLog("[WebSearch] 抓取完成，共获得 " + results.Count + " 条实时网页结果", "stdout");

                            var cleanResults = new List<Dictionary<string, object>>();
                            foreach (var r in results)
                            {
                                cleanResults.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                                {
                                    { "title", JsonHelper.GetStr(r, "title") },
                                    { "url", JsonHelper.GetStr(r, "url") },
                                    { "snippet", JsonHelper.GetStr(r, "snippet") },
                                    { "pubDate", JsonHelper.GetStr(r, "pubDate") }
                                });
                            }
                            searchRecord = new Dictionary<string, object>(StringComparer.Ordinal)
                            {
                                { "queries", plan.Queries },
                                { "results", cleanResults }
                            };
                            writeSse("search", searchRecord);

                            if (results.Count > 0)
                            {
                                string nowStr = DateTime.Now.ToString("yyyy/M/d HH:mm:ss");
                                var blocks = new List<string>();
                                for (int i = 0; i < results.Count; i++)
                                {
                                    var r = results[i];
                                    var sb = new StringBuilder();
                                    sb.AppendLine(string.Format("[来源 {0}] 标题: {1}", i + 1, JsonHelper.GetStr(r, "title")));
                                    sb.Append("链接: ").Append(JsonHelper.GetStr(r, "url"));
                                    string pub = JsonHelper.GetStr(r, "pubDate");
                                    if (!string.IsNullOrEmpty(pub)) sb.Append("\n时间: ").Append(pub);
                                    string snip = JsonHelper.GetStr(r, "snippet");
                                    if (!string.IsNullOrEmpty(snip)) sb.Append("\n摘要: ").Append(snip);
                                    string extText = JsonHelper.GetStr(r, "pageExtract");
                                    if (!string.IsNullOrEmpty(extText)) sb.Append("\n正文摘录: ").Append(extText);
                                    blocks.Add(sb.ToString());
                                }
                                string injectedNote = string.Format("\n\n---\n【系统实时联网检索资料（当前本地时间：{0}）】\n以下是刚刚从互联网实时检索到的最新网页信息，请优先依据这些事实准确回答我的问题，并在相关要点后标注来源编号或链接：\n\n{1}\n---", nowStr, string.Join("\n\n", blocks));

                                if (lastMsg["content"] is string)
                                {
                                    lastMsg["content"] = ((string)lastMsg["content"]) + injectedNote;
                                }
                                else
                                {
                                    var arrC = JsonHelper.GetList(lastMsg, "content");
                                    if (arrC != null)
                                    {
                                        foreach (var part in arrC)
                                        {
                                            var pd = part as Dictionary<string, object>;
                                            if (pd != null && JsonHelper.GetStr(pd, "type") == "text")
                                            {
                                                pd["text"] = JsonHelper.GetStr(pd, "text") + injectedNote;
                                                break;
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }

                var messages = new List<Dictionary<string, object>>();
                string sysPrompt = JsonHelper.GetStr(samp, "systemPrompt").Trim();
                string mergedSys = BuildMergedSystemPrompt(sysPrompt, contextSummary);
                if (!string.IsNullOrEmpty(mergedSys))
                {
                    messages.Add(new Dictionary<string, object>(StringComparer.Ordinal) { { "role", "system" }, { "content", mergedSys } });
                }
                messages.AddRange(rawMessages);

                int ctxSize = JsonHelper.GetInt(cfg, "ctxSize", 65536);
                string thinkLevel, thinkEffort;
                bool thinkEnable;
                int thinkBudget;
                ResolveThinkingParams(samp, ctxSize, out thinkLevel, out thinkEnable, out thinkBudget, out thinkEffort);

                int maxOutTokens = JsonHelper.GetInt(samp, "maxTokens", 16384);
                int safeGuardCeiling = Math.Max(1024, maxOutTokens - Math.Max(1024, (int)Math.Round(maxOutTokens * 0.25)));

                Func<bool, string> buildPayload = (includeEffort) =>
                {
                    var chatKwargs = new Dictionary<string, object>(StringComparer.Ordinal) { { "enable_thinking", thinkEnable } };
                    int effectiveBudget = !thinkEnable ? 0 : Math.Min(thinkBudget, safeGuardCeiling);
                    var obj = new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "model", modelAlias },
                        { "messages", messages },
                        { "stream", true },
                        { "stream_options", new Dictionary<string, object> { { "include_usage", true } } },
                        { "timings_per_token", true },
                        { "cache_prompt", true },
                        { "temperature", JsonHelper.GetDouble(samp, "temperature", 1.0) },
                        { "top_p", JsonHelper.GetDouble(samp, "topP", 0.95) },
                        { "top_k", JsonHelper.GetInt(samp, "topK", 20) },
                        { "min_p", JsonHelper.GetDouble(samp, "minP", 0.0) },
                        { "repeat_penalty", JsonHelper.GetDouble(samp, "repeatPenalty", 1.0) },
                        { "max_tokens", maxOutTokens },
                        { "reasoning_budget", effectiveBudget },
                        { "thinking_budget_tokens", effectiveBudget },
                        { "chat_template_kwargs", chatKwargs }
                    };
                    int seedVal = JsonHelper.GetInt(samp, "seed", -1);
                    if (seedVal >= 0) obj["seed"] = seedVal;
                    double presPen = JsonHelper.GetDouble(samp, "presencePenalty", 0.0);
                    if (presPen > 0.0) obj["presence_penalty"] = presPen;
                    double freqPen = JsonHelper.GetDouble(samp, "frequencyPenalty", 0.0);
                    if (freqPen > 0.0) obj["frequency_penalty"] = freqPen;
                    double dryMult = JsonHelper.GetDouble(samp, "dryMultiplier", 0.0);
                    if (dryMult > 0.0) obj["dry_multiplier"] = dryMult;
                    string stopRaw = JsonHelper.GetStr(samp, "stopSequences", "");
                    if (!string.IsNullOrWhiteSpace(stopRaw))
                    {
                        var stops = new List<string>();
                        foreach (var sPart in stopRaw.Split(new[] { '\r', '\n', ',' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            string st = sPart.Trim();
                            if (!string.IsNullOrEmpty(st)) stops.Add(st);
                        }
                        if (stops.Count > 0) obj["stop"] = stops;
                    }
                    if (includeEffort && thinkEnable && !string.IsNullOrEmpty(thinkEffort))
                    {
                        obj["reasoning_effort"] = thinkEffort;
                        chatKwargs["reasoning_effort"] = thinkEffort;
                    }
                    return JsonHelper.Serialize(obj);
                };

                var promptStrBuilder = new StringBuilder();
                foreach (var m in messages)
                {
                    object cObj = m.ContainsKey("content") ? m["content"] : "";
                    promptStrBuilder.AppendLine(cObj is string ? (string)cObj : JsonHelper.Serialize(cObj));
                }
                int estPromptBase = SystemAndFiles.EstimateTokens(promptStrBuilder.ToString());

                var reqSw = Stopwatch.StartNew();
                double? firstTokenMs = null;
                double? thinkStartMs = null;
                double? thinkEndMs = null;
                int reasoningChars = 0;
                int contentChars = 0;
                int rawChunkCount = 0;
                Dictionary<string, object> finalTimings = null;
                Dictionary<string, object> finalUsage = null;
                string finishReason = "";
                bool insideInlineThink = false;

                Func<Dictionary<string, object>, Dictionary<string, object>> buildLiveTelemetry = (parsed) =>
                {
                    var timings = (parsed != null ? JsonHelper.GetDict(parsed, "timings") : null) ?? finalTimings;
                    var usage = (parsed != null ? JsonHelper.GetDict(parsed, "usage") : null) ?? finalUsage;
                    int tPrompt = timings != null ? (JsonHelper.GetInt(timings, "cache_n") + JsonHelper.GetInt(timings, "prompt_n")) : 0;
                    var tStats = engine.GetTurnLogStatsSnapshot();
                    int promptFromLog = (int)Math.Round(tStats.LcpKeep ?? 0) + (tStats.PromptTokensLog ?? 0);
                    int usagePrompt = usage != null ? JsonHelper.GetInt(usage, "prompt_tokens") : 0;
                    int livePrompt = tPrompt > 0 ? tPrompt : (usagePrompt > 0 ? usagePrompt : (promptFromLog > 0 ? promptFromLog : estPromptBase));
                    int liveComp = timings != null && timings.ContainsKey("predicted_n")
                        ? JsonHelper.GetInt(timings, "predicted_n", rawChunkCount)
                        : (usage != null && usage.ContainsKey("completion_tokens") ? JsonHelper.GetInt(usage, "completion_tokens", rawChunkCount) : rawChunkCount);
                    double? liveTps = (timings != null && timings.ContainsKey("predicted_per_second"))
                        ? (double?)(Math.Round(JsonHelper.GetDouble(timings, "predicted_per_second") * 10.0) / 10.0)
                        : null;
                    return new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "liveTokPerSec", liveTps },
                        { "livePromptTokens", livePrompt },
                        { "liveCompletionTokens", liveComp },
                        { "liveCtxUsed", livePrompt + liveComp }
                    };
                };

                writeSse("status", new Dictionary<string, object>
                {
                    { "phase", "prefill" },
                    { "message", "正在预填充上下文与匹配 KV 缓存..." },
                    { "estPromptTokens", estPromptBase }
                });

                string upstreamUrl = "http://127.0.0.1:" + llamaPort + "/v1/chat/completions";
                Func<bool, Task<HttpResponseMessage>> sendUpstream = (includeEffort) =>
                {
                    var m = new HttpRequestMessage(HttpMethod.Post, upstreamUrl);
                    m.Headers.Authorization = new AuthenticationHeaderValue("Bearer", engine.LlamaApiKey);
                    m.Content = new StringContent(buildPayload(includeEffort), Encoding.UTF8, "application/json");
                    return chatHttp.SendAsync(m, HttpCompletionOption.ResponseHeadersRead, reqAbort.Token);
                };

                HttpResponseMessage upstream = null;
                for (int initAttempt = 0; initAttempt < 3; initAttempt++)
                {
                    if (reqAbort.IsCancellationRequested) throw new OperationCanceledException();
                    bool retryAfterDelay = false;
                    try
                    {
                        upstream = await sendUpstream(true).ConfigureAwait(false);
                        if ((int)upstream.StatusCode == 503 && initAttempt < 2 && !reqAbort.IsCancellationRequested)
                        {
                            upstream.Dispose();
                            upstream = null;
                            retryAfterDelay = true;
                        }
                        else
                        {
                            break;
                        }
                    }
                    catch (HttpRequestException)
                    {
                        if (initAttempt >= 2 || reqAbort.IsCancellationRequested) throw;
                        retryAfterDelay = true;
                    }
                    catch (TaskCanceledException)
                    {
                        if (reqAbort.IsCancellationRequested || initAttempt >= 2) throw;
                        retryAfterDelay = true;
                    }
                    if (retryAfterDelay)
                    {
                        await Task.Delay(450, reqAbort.Token).ConfigureAwait(false);
                    }
                }
                if (upstream == null) throw new Exception("无法连接到本地推理引擎");
                if ((int)upstream.StatusCode == 400)
                {
                    string errPreview = await upstream.Content.ReadAsStringAsync().ConfigureAwait(false);
                    upstream.Dispose();
                    if (Regex.IsMatch(errPreview, "reasoning_effort", RegexOptions.IgnoreCase))
                    {
                        engine.PushLog(string.Format("[LlamaPulse] 当前模型模板不支持 reasoning_effort=\"{0}\"，已自动降级为非线性动态配额 ({1} tok)", thinkEffort, thinkBudget), "stdout");
                        upstream = await sendUpstream(false).ConfigureAwait(false);
                    }
                    else if (Regex.IsMatch(errPreview, @"exceed_context_size|context size|n_ctx|too long", RegexOptions.IgnoreCase) && rawMessages.Count > 2)
                    {
                        writeSse("status", new Dictionary<string, object> { { "phase", "compacting" }, { "message", "🗜️ 上下文超出窗口，正在自动压缩早期对话并重新计算上下文..." } });
                        engine.PushLog("[LlamaPulse] 检测到上下文超出窗口限制，正在自动压缩早期对话并重试...", "warn");

                        int keepCount = Math.Min(3, rawMessages.Count - 1);
                        int splitIdx = rawMessages.Count - keepCount;
                        var older = rawMessages.GetRange(0, splitIdx);
                        var recent = rawMessages.GetRange(splitIdx, keepCount);

                        string newSummary = await SummarizeMessagesAsync(older, contextSummary, llamaPort, modelAlias, ctxSize, reqAbort.Token).ConfigureAwait(false);
                        int sumTok = SystemAndFiles.EstimateTokens(newSummary);
                        contextSummary = newSummary;

                        messages.Clear();
                        string reSys = BuildMergedSystemPrompt(sysPrompt, contextSummary);
                        if (!string.IsNullOrEmpty(reSys))
                        {
                            messages.Add(new Dictionary<string, object>(StringComparer.Ordinal) { { "role", "system" }, { "content", reSys } });
                        }
                        messages.AddRange(recent);

                        writeSse("compacted", new Dictionary<string, object>(StringComparer.Ordinal)
                        {
                            { "summary", newSummary },
                            { "summaryTokens", sumTok },
                            { "keptRecentCount", keepCount },
                            { "auto", true }
                        });
                        engine.ResetTurnLogStats();
                        upstream = await sendUpstream(true).ConfigureAwait(false);
                    }
                    else
                    {
                        throw new Exception("引擎返回错误 (400): " + errPreview);
                    }
                }

                if (!upstream.IsSuccessStatusCode)
                {
                    string errTxt = await upstream.Content.ReadAsStringAsync().ConfigureAwait(false);
                    upstream.Dispose();
                    throw new Exception(string.Format("引擎返回错误 ({0}): {1}", (int)upstream.StatusCode, errTxt));
                }

                using (upstream)
                using (var stream = await upstream.Content.ReadAsStreamAsync().ConfigureAwait(false))
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                using (reqAbort.Token.Register(() => { try { stream.Dispose(); } catch { } }))
                {
                    string line;
                    while (!reqAbort.IsCancellationRequested && (line = await reader.ReadLineAsync().ConfigureAwait(false)) != null)
                    {
                        engine.TouchActive();
                        string trimmed = line.Trim();
                        if (!trimmed.StartsWith("data:")) continue;
                        string dataStr = trimmed.Substring(5).Trim();
                        if (dataStr == "[DONE]") break;

                        Dictionary<string, object> parsed;
                        try { parsed = JsonHelper.DeserializeDict(dataStr); }
                        catch { continue; }
                        if (parsed == null) continue;

                        var pTimings = JsonHelper.GetDict(parsed, "timings");
                        if (pTimings != null) finalTimings = pTimings;
                        var pUsage = JsonHelper.GetDict(parsed, "usage");
                        if (pUsage != null) finalUsage = pUsage;

                        var choices = JsonHelper.GetList(parsed, "choices");
                        if (choices == null || choices.Count == 0) continue;
                        var c0 = choices[0] as Dictionary<string, object>;
                        string fr = JsonHelper.GetStr(c0, "finish_reason");
                        if (!string.IsNullOrEmpty(fr)) finishReason = fr;
                        var delta = JsonHelper.GetDict(c0, "delta");
                        if (delta == null) continue;

                        string rPiece = JsonHelper.GetStr(delta, "reasoning_content");
                        string cPiece = JsonHelper.GetStr(delta, "content");

                        if ((!string.IsNullOrEmpty(rPiece) || !string.IsNullOrEmpty(cPiece)) && !firstTokenMs.HasValue)
                        {
                            firstTokenMs = reqSw.Elapsed.TotalMilliseconds;
                        }

                        if (!string.IsNullOrEmpty(rPiece))
                        {
                            if (!thinkStartMs.HasValue) thinkStartMs = reqSw.Elapsed.TotalMilliseconds;
                            thinkEndMs = reqSw.Elapsed.TotalMilliseconds;
                            fullReasoning += rPiece;
                            reasoningChars += rPiece.Length;
                            rawChunkCount++;
                            var d = buildLiveTelemetry(parsed);
                            d["reasoning"] = rPiece;
                            writeSse("delta", d);
                        }

                        if (!string.IsNullOrEmpty(cPiece))
                        {
                            if (cPiece.Contains("<think>"))
                            {
                                insideInlineThink = true;
                                if (!thinkStartMs.HasValue) thinkStartMs = reqSw.Elapsed.TotalMilliseconds;
                                cPiece = cPiece.Replace("<think>", "");
                            }
                            if (insideInlineThink)
                            {
                                int closeIdx = cPiece.IndexOf("</think>", StringComparison.Ordinal);
                                if (closeIdx >= 0)
                                {
                                    string before = cPiece.Substring(0, closeIdx);
                                    string after = cPiece.Substring(closeIdx + 8);
                                    insideInlineThink = false;
                                    thinkEndMs = reqSw.Elapsed.TotalMilliseconds;
                                    if (!string.IsNullOrEmpty(before))
                                    {
                                        fullReasoning += before;
                                        reasoningChars += before.Length;
                                        rawChunkCount++;
                                        var dBefore = buildLiveTelemetry(parsed);
                                        dBefore["reasoning"] = before;
                                        writeSse("delta", dBefore);
                                    }
                                    cPiece = after;
                                }
                                else
                                {
                                    thinkEndMs = reqSw.Elapsed.TotalMilliseconds;
                                    fullReasoning += cPiece;
                                    reasoningChars += cPiece.Length;
                                    rawChunkCount++;
                                    var dThink = buildLiveTelemetry(parsed);
                                    dThink["reasoning"] = cPiece;
                                    writeSse("delta", dThink);
                                    cPiece = "";
                                }
                            }

                            if (!string.IsNullOrEmpty(cPiece))
                            {
                                if (thinkStartMs.HasValue && !thinkEndMs.HasValue)
                                    thinkEndMs = reqSw.Elapsed.TotalMilliseconds;
                                fullContent += cPiece;
                                contentChars += cPiece.Length;
                                rawChunkCount++;
                                var dCont = buildLiveTelemetry(parsed);
                                dCont["content"] = cPiece;
                                writeSse("delta", dCont);
                            }
                        }
                    }
                }

                reqAbort.Token.ThrowIfCancellationRequested();

                double totalMs = reqSw.Elapsed.TotalMilliseconds;
                await Task.Delay(80).ConfigureAwait(false);

                var logStats = engine.GetTurnLogStatsSnapshot();
                int cacheN = finalTimings != null ? JsonHelper.GetInt(finalTimings, "cache_n") : 0;
                int promptNewN = (finalTimings != null && finalTimings.ContainsKey("prompt_n"))
                    ? JsonHelper.GetInt(finalTimings, "prompt_n")
                    : (logStats.PromptTokensLog ?? (finalUsage != null ? JsonHelper.GetInt(finalUsage, "prompt_tokens") : 0));
                int totalCtxPrompt = cacheN + promptNewN;
                double cacheHitRate = totalCtxPrompt > 0 ? Math.Round(((double)cacheN / totalCtxPrompt) * 1000.0) / 10.0 : 0.0;

                int predictedTokens = (finalTimings != null && finalTimings.ContainsKey("predicted_n"))
                    ? JsonHelper.GetInt(finalTimings, "predicted_n")
                    : (logStats.EvalTokensLog ?? (finalUsage != null && finalUsage.ContainsKey("completion_tokens") ? JsonHelper.GetInt(finalUsage, "completion_tokens") : rawChunkCount));
                double predictedPerSec = (finalTimings != null && finalTimings.ContainsKey("predicted_per_second"))
                    ? JsonHelper.GetDouble(finalTimings, "predicted_per_second")
                    : (logStats.EvalPerSecLog ?? (totalMs > 0 ? predictedTokens / Math.Max(0.01, (totalMs - (firstTokenMs ?? 0)) / 1000.0) : 0));
                double promptPerSec = (finalTimings != null && finalTimings.ContainsKey("prompt_per_second"))
                    ? JsonHelper.GetDouble(finalTimings, "prompt_per_second")
                    : (logStats.PromptPerSecLog ?? 0);

                int totalChars = reasoningChars + contentChars;
                int estReasoningTok = totalChars > 0 ? (int)Math.Round(predictedTokens * ((double)reasoningChars / totalChars)) : 0;

                int usagePromptTot = finalUsage != null ? JsonHelper.GetInt(finalUsage, "prompt_tokens") : 0;
                int promptTotal = totalCtxPrompt > 0 ? totalCtxPrompt : usagePromptTot;
                int ctxUsedTokens = promptTotal + predictedTokens;
                int ctxRemaining = Math.Max(0, ctxSize - ctxUsedTokens);
                double ctxRemainingPct = Math.Max(0.0, Math.Round(((double)ctxRemaining / Math.Max(1, ctxSize)) * 1000.0) / 10.0);

                var telemetry = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "ts", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() },
                    { "thinkLevel", thinkLevel },
                    { "promptTokensTotal", promptTotal },
                    { "cacheHitTokens", cacheN },
                    { "promptNewTokens", promptNewN },
                    { "cacheHitRate", cacheHitRate },
                    { "lcpSimilarity", logStats.LcpSimilarity },
                    { "completionTokens", predictedTokens },
                    { "reasoningTokens", estReasoningTok },
                    { "answerTokens", Math.Max(0, predictedTokens - estReasoningTok) },
                    { "ctxLimit", ctxSize },
                    { "ctxUsedTokens", ctxUsedTokens },
                    { "ctxRemainingTokens", ctxRemaining },
                    { "ctxRemainingPct", ctxRemainingPct },
                    { "promptPerSec", Math.Round(promptPerSec * 10.0) / 10.0 },
                    { "predictedPerSec", Math.Round(predictedPerSec * 10.0) / 10.0 },
                    { "ttftMs", (int)Math.Round(firstTokenMs ?? 0) },
                    { "thinkMs", thinkStartMs.HasValue ? (int)Math.Round((thinkEndMs ?? reqSw.Elapsed.TotalMilliseconds) - thinkStartMs.Value) : 0 },
                    { "totalMs", (int)Math.Round(totalMs) },
                    { "mtpAcceptance", logStats.MtpAcceptance.HasValue ? (object)(Math.Round(logStats.MtpAcceptance.Value * 1000.0) / 10.0) : null },
                    { "mtpAccepted", logStats.MtpAccepted },
                    { "mtpGenerated", logStats.MtpGenerated },
                    { "mtpMeanLen", logStats.MtpMeanLen },
                    { "graphsReused", logStats.GraphsReused },
                    { "finishReason", finishReason },
                    { "maxTokensLimit", maxOutTokens }
                };

                if (!continueMode && !string.IsNullOrEmpty(chatId))
                {
                    store.UpsertChatTurn(chatId, chatTitle, null, new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "_pendingId", pendingTurnId },
                        { "role", "assistant" },
                        { "model", modelAlias },
                        { "search", searchRecord },
                        { "reasoning", fullReasoning },
                        { "text", fullContent },
                        { "telemetry", telemetry }
                    });
                }

                writeSse("done", new Dictionary<string, object> { { "telemetry", telemetry } });
            }
            catch (OperationCanceledException ex)
            {
                if (!reqAbort.IsCancellationRequested)
                {
                    engine.PushLog("[Chat] 上游推理连接意外取消: " + ex.Message, "stderr");
                    writeSse("error", new Dictionary<string, object> { { "message", "推理连接被意外中断，请重试（若刚加载完模型请稍候片刻再发）" } });
                }
                else
                {
                    if (!continueMode && !string.IsNullOrEmpty(chatId) && (!string.IsNullOrEmpty(fullContent) || !string.IsNullOrEmpty(fullReasoning)))
                    {
                        store.UpsertChatTurn(chatId, chatTitle, null, new Dictionary<string, object>(StringComparer.Ordinal)
                        {
                            { "_pendingId", pendingTurnId },
                            { "role", "assistant" },
                            { "model", JsonHelper.GetStr(store.GetConfigSnapshot(), "modelAlias", "local-model") },
                            { "search", searchRecord },
                            { "reasoning", fullReasoning },
                            { "text", !string.IsNullOrEmpty(fullContent) ? fullContent : "*[已手动停止生成]*" },
                            { "telemetry", null }
                        });
                    }
                    writeSse("aborted", new Dictionary<string, object> { { "message", "已手动停止生成" } });
                }
            }
            catch (Exception ex)
            {
                engine.PushLog("[Chat] 生成异常: " + ex.Message, "stderr");
                string safeMsg = (ex.Message ?? "推理请求失败").Split('\r', '\n')[0];
                if (safeMsg.Length > 200) safeMsg = safeMsg.Substring(0, 200) + "...";
                writeSse("error", new Dictionary<string, object> { { "message", safeMsg } });
            }
            finally
            {
                engine.EndGenerating(reqAbort);
                try { reqAbort.Dispose(); } catch { }
                try { resp.Close(); } catch { }
            }
        }

        private static string BuildMergedSystemPrompt(string sysPrompt, string contextSummary)
        {
            string s = (sysPrompt ?? "").Trim();
            string sum = (contextSummary ?? "").Trim();
            if (string.IsNullOrEmpty(sum)) return s;
            string block = "【以下是更早对话的压缩上下文摘要，请结合摘要与后续最新消息保持连贯理解】\n" + sum;
            return string.IsNullOrEmpty(s) ? block : (s + "\n\n" + block);
        }

        private static string ExtractPlainMessageText(Dictionary<string, object> msg)
        {
            if (msg == null) return "";
            if (msg.ContainsKey("content"))
            {
                var strC = msg["content"] as string;
                if (strC != null) return strC;
                var arrC = JsonHelper.GetList(msg, "content");
                if (arrC != null)
                {
                    var parts = new List<string>();
                    foreach (var part in arrC)
                    {
                        var pd = part as Dictionary<string, object>;
                        if (pd == null) continue;
                        string type = JsonHelper.GetStr(pd, "type");
                        if (type == "text") parts.Add(JsonHelper.GetStr(pd, "text"));
                        else if (type == "image_url") parts.Add("[图片附件]");
                    }
                    return string.Join("\n", parts.ToArray());
                }
            }
            return JsonHelper.GetStr(msg, "text");
        }

        private async Task<string> SummarizeMessagesAsync(
            List<Dictionary<string, object>> oldMessages,
            string existingSummary,
            int llamaPort,
            string modelAlias,
            int ctxSize,
            CancellationToken ct)
        {
            int maxChars = Math.Min(120000, Math.Max(8000, (int)Math.Floor(ctxSize * 0.65 * 2.2)));
            var sb = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(existingSummary))
            {
                sb.AppendLine("[已有早期摘要]");
                sb.AppendLine(existingSummary.Trim());
                sb.AppendLine();
            }

            var lines = new List<string>();
            if (oldMessages != null)
            {
                foreach (var m in oldMessages)
                {
                    string role = JsonHelper.GetStr(m, "role", "user");
                    string roleLabel = role == "assistant" ? "助手" : (role == "system" ? "系统" : "用户");
                    string txt = ExtractPlainMessageText(m).Trim();
                    if (txt.Length > 4000) txt = txt.Substring(0, 4000) + "...[已截断]";
                    if (string.IsNullOrEmpty(txt)) continue;
                    lines.Add(roleLabel + ": " + txt);
                }
            }

            // Keep newer portion of oldMessages if combined transcript exceeds maxChars
            var keptLines = new List<string>();
            int used = sb.Length;
            for (int i = lines.Count - 1; i >= 0; i--)
            {
                int need = lines[i].Length + 2;
                if (used + need > maxChars && keptLines.Count > 0) break;
                keptLines.Add(lines[i]);
                used += need;
            }
            keptLines.Reverse();
            foreach (var l in keptLines) sb.AppendLine(l);

            string sysInstruction =
                "你是对话上下文压缩助手。请将下面的历史对话（及已有摘要）压缩为简洁、准确、信息密度高的结构化中文摘要，供后续对话无缝衔接。\n" +
                "必须包含三部分：\n" +
                "1. 用户核心目标与约束偏好\n" +
                "2. 已确认的关键结论、事实、文件路径/代码要点或参数\n" +
                "3. 当前进展与待继续事项\n" +
                "只输出摘要正文，不要寒暄，尽量控制在 800~1200 字以内。";

            var reqObj = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "model", string.IsNullOrEmpty(modelAlias) ? "local-model" : modelAlias },
                { "stream", false },
                { "temperature", 0.2 },
                { "max_tokens", 1800 },
                { "reasoning_budget", 0 },
                { "thinking_budget_tokens", 0 },
                { "chat_template_kwargs", new Dictionary<string, object> { { "enable_thinking", false } } },
                {
                    "messages", new object[]
                    {
                        new Dictionary<string, object> { { "role", "system" }, { "content", sysInstruction } },
                        new Dictionary<string, object> { { "role", "user" }, { "content", sb.ToString() } }
                    }
                }
            };

            string upstreamUrl = "http://127.0.0.1:" + llamaPort + "/v1/chat/completions";
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                cts.CancelAfter(60000);
                using (var m = new HttpRequestMessage(HttpMethod.Post, upstreamUrl))
                {
                    m.Headers.Authorization = new AuthenticationHeaderValue("Bearer", engine.LlamaApiKey);
                    m.Content = new StringContent(JsonHelper.Serialize(reqObj), Encoding.UTF8, "application/json");
                    using (var resp = await chatHttp.SendAsync(m, HttpCompletionOption.ResponseContentRead, cts.Token).ConfigureAwait(false))
                    {
                        if (!resp.IsSuccessStatusCode)
                        {
                            string err = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                            throw new Exception("上下文压缩摘要请求失败 (" + (int)resp.StatusCode + "): " + err);
                        }
                        string rawJson = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                        var parsed = JsonHelper.DeserializeDict(rawJson);
                        var choices = JsonHelper.GetList(parsed, "choices");
                        if (choices != null && choices.Count > 0)
                        {
                            var c0 = choices[0] as Dictionary<string, object>;
                            var msg = JsonHelper.GetDict(c0, "message");
                            string summary = JsonHelper.GetStr(msg, "content").Trim();
                            if (!string.IsNullOrEmpty(summary)) return summary;
                        }
                    }
                }
            }
            return !string.IsNullOrWhiteSpace(existingSummary) ? existingSummary.Trim() : "（早期对话已自动折叠压缩）";
        }

        private async Task HandleChatCompactAsync(HttpListenerRequest req, HttpListenerResponse resp)
        {
            var payload = ReadJsonBody(req);
            var msgList = JsonHelper.GetList(payload, "messages");
            string existingSummary = JsonHelper.GetStr(payload, "existingSummary").Trim();
            if (msgList == null || msgList.Count == 0)
            {
                SendJson(resp, 400, new Dictionary<string, object> { { "ok", false }, { "error", "没有可压缩的历史消息" } });
                return;
            }

            var oldMessages = new List<Dictionary<string, object>>();
            foreach (var item in msgList)
            {
                var d = item as Dictionary<string, object>;
                if (d != null) oldMessages.Add(d);
            }

            using (var compactCts = CancellationTokenSource.CreateLinkedTokenSource(serverCts.Token))
            {
                if (!engine.TryBeginGenerating(compactCts))
                {
                    SendJson(resp, 409, new Dictionary<string, object> { { "ok", false }, { "error", "当前已有对话正在生成中，请稍候再压缩上下文" } });
                    return;
                }
                try
                {
                    var cfg = store.GetConfigSnapshot();
                    string wantModel = JsonHelper.GetStr(cfg, "modelPath");
                    string loaded = engine.LoadedModelPath;
                    bool needSwitch = engine.State == "running" && !string.IsNullOrEmpty(loaded) && !string.IsNullOrEmpty(wantModel) && !string.Equals(loaded, wantModel, StringComparison.OrdinalIgnoreCase);
                    if (engine.State != "running" || needSwitch)
                    {
                        await engine.StartEngineAsync().ConfigureAwait(false);
                        cfg = store.GetConfigSnapshot();
                    }

                    int llamaPort = JsonHelper.GetInt(cfg, "llamaPort", 8088);
                    string modelAlias = JsonHelper.GetStr(cfg, "modelAlias", "local-model");
                    int ctxSize = JsonHelper.GetInt(cfg, "ctxSize", 65536);

                    string summary = await SummarizeMessagesAsync(oldMessages, existingSummary, llamaPort, modelAlias, ctxSize, compactCts.Token).ConfigureAwait(false);
                    int sumTokens = SystemAndFiles.EstimateTokens(summary);

                    engine.PushLog(string.Format("[LlamaPulse] 上下文已压缩 ({0} 条消息 -> ~{1} tok 摘要)", oldMessages.Count, sumTokens), "stdout");
                    SendJson(resp, 200, new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "ok", true },
                        { "summary", summary },
                        { "summaryTokens", sumTokens },
                        { "model", modelAlias }
                    });
                }
                finally
                {
                    engine.EndGenerating(compactCts);
                }
            }
        }

        public void Dispose()
        {
            serverCts.Cancel();
            try { pingTimer.Dispose(); } catch { }
            try { listener.Stop(); listener.Close(); } catch { }
            try { downloader.Dispose(); } catch { }
            try { modelHub.Dispose(); } catch { }
            try { appUpdater.Dispose(); } catch { }
            try { engine.Dispose(); } catch { }
            try { chatHttp.Dispose(); } catch { }
        }
    }
}
