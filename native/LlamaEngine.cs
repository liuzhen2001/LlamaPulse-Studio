using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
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
    internal sealed class TurnLogStats
    {
        public double? MtpAcceptance;
        public int? MtpAccepted;
        public int? MtpGenerated;
        public double? MtpMeanLen;
        public int? GraphsReused;
        public double? LcpSimilarity;
        public double? LcpKeep;
        public double? PromptEvalMs;
        public int? PromptTokensLog;
        public double? PromptPerSecLog;
        public double? EvalMs;
        public int? EvalTokensLog;
        public double? EvalPerSecLog;
    }

    internal sealed class LlamaEngine : IDisposable
    {
#if MACOS
        public const string PlatformName = "macos";
        public const string LlamaServerExeName = "llama-server";
#else
        public const string PlatformName = "windows";
        public const string LlamaServerExeName = "llama-server.exe";
#endif
        private readonly AppStore store;
        private readonly JobObjectManager jobManager;
        private readonly Action<string, object> broadcastFn;
        private readonly Func<int> getSseClientCount;

        private readonly string sessionApiKey;
        private string activeApiKey;
        private readonly object stateLock = new object();

        public string LlamaApiKey
        {
            get { lock (stateLock) return activeApiKey; }
        }
        private readonly object logLock = new object();
        private readonly List<Dictionary<string, object>> logHistory = new List<Dictionary<string, object>>();
        private int logSeq = 0;
        private const int MaxLogs = 600;

        private Process llamaProc = null;
        private readonly SemaphoreSlim lifecycleGate = new SemaphoreSlim(1, 1);
        private long lifecycleGeneration = 0;
        private string engineState = "stopped";
        private string loadedModelPath = "";
        private string startingModelPath = "";
        private string engineError = "";
        private long loadStartMs = 0;
        private long lastActiveMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        private bool isGenerating = false;
        private Task<bool> startTask = null;
        private CancellationTokenSource startCts = null;
        private CancellationTokenSource activeChatCts = null;

        private TurnLogStats turnLogStats = new TurnLogStats();
        private readonly object statsLock = new object();

        private Dictionary<string, object> lastHwStats;
        private int pollingHw = 0;
        private readonly System.Threading.Timer idleTimer;
        private readonly System.Threading.Timer hwTimer;
        private readonly HttpClient httpClient;

        public LlamaEngine(AppStore store, JobObjectManager jobManager, Action<string, object> broadcastFn, Func<int> getSseClientCount)
        {
            this.store = store;
            this.jobManager = jobManager;
            this.broadcastFn = broadcastFn;
            this.getSseClientCount = getSseClientCount;

            byte[] kb = new byte[24];
            using (var rng = new RNGCryptoServiceProvider()) rng.GetBytes(kb);
            sessionApiKey = BitConverter.ToString(kb).Replace("-", "").ToLowerInvariant();
            activeApiKey = sessionApiKey;

            var handler = new HttpClientHandler();
            handler.UseProxy = false;
            httpClient = new HttpClient(handler);
            httpClient.Timeout = Timeout.InfiniteTimeSpan;

            string cpuName, cpuShort;
            int logCores, physCores;
            SystemAndFiles.DetectCpuInfo(out cpuName, out cpuShort, out logCores, out physCores);
            double ramUsed, ramTotal;
            SystemAndFiles.GetMemoryGB(out ramUsed, out ramTotal);

            lastHwStats = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "platform", PlatformName },
                { "gpuName", "检测中..." },
                { "gpuShortName", "GPU" },
                { "cpuName", cpuName },
                { "cpuShortName", cpuShort },
                { "cpuLogicalCores", logCores },
                { "cpuPhysicalCores", physCores },
                { "vramUsedMiB", 0 },
                { "vramTotalMiB", 0 },
                { "gpuUtil", 0 },
                { "gpuTemp", 0 },
                { "powerDrawW", 0 },
                { "powerLimitW", 0 },
                { "computeCap", 0.0 },
                { "supportsBasalt", false },
                { "supportsNvfp4", false },
                { "recommendedEngine", "llama" },
                { "engineRecommendReason", "推荐使用 llama.cpp (Vulkan / CPU) 运行 GGUF 模型。" },
                { "ramUsedGB", ramUsed },
                { "ramTotalGB", ramTotal },
                { "slots", new List<object>() },
                { "ts", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }
            };

            // Initial GPU probe off UI thread
            Task.Run(() =>
            {
                var gpu = SystemAndFiles.QueryNvidiaSmi();
                if (gpu != null)
                {
                    lock (stateLock)
                    {
                        foreach (var kv in gpu) lastHwStats[kv.Key] = kv.Value;
                    }
                }
            });

            idleTimer = new System.Threading.Timer(_ => CheckIdleSleep(), null, 5000, 5000);
            hwTimer = new System.Threading.Timer(_ => PollHardwareTick(), null, 2500, 2500);
        }

        public string State { get { lock (stateLock) return engineState; } }
        public string LoadedModelPath { get { lock (stateLock) return loadedModelPath; } }
        public bool IsGenerating { get { lock (stateLock) return isGenerating; } }

        public bool TryBeginGenerating(CancellationTokenSource cts)
        {
            lock (stateLock)
            {
                if (isGenerating) return false;
                isGenerating = true;
                activeChatCts = cts;
                lastActiveMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                return true;
            }
        }

        public void EndGenerating(CancellationTokenSource cts)
        {
            lock (stateLock)
            {
                if (cts == null || ReferenceEquals(activeChatCts, cts))
                {
                    isGenerating = false;
                    activeChatCts = null;
                    lastActiveMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                }
            }
        }

        public void TouchActive()
        {
            lock (stateLock) lastActiveMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        public void AbortActiveChat()
        {
            CancellationTokenSource cts;
            lock (stateLock) cts = activeChatCts;
            if (cts != null)
            {
                PushLog("[LlamaPulse] 已触发停止当前生成", "stdout");
                try { cts.Cancel(); } catch { }
            }
        }

        public void ResetTurnLogStats()
        {
            lock (statsLock) turnLogStats = new TurnLogStats();
        }

        public TurnLogStats GetTurnLogStatsSnapshot()
        {
            lock (statsLock)
            {
                return new TurnLogStats
                {
                    MtpAcceptance = turnLogStats.MtpAcceptance,
                    MtpAccepted = turnLogStats.MtpAccepted,
                    MtpGenerated = turnLogStats.MtpGenerated,
                    MtpMeanLen = turnLogStats.MtpMeanLen,
                    GraphsReused = turnLogStats.GraphsReused,
                    LcpSimilarity = turnLogStats.LcpSimilarity,
                    LcpKeep = turnLogStats.LcpKeep,
                    PromptEvalMs = turnLogStats.PromptEvalMs,
                    PromptTokensLog = turnLogStats.PromptTokensLog,
                    PromptPerSecLog = turnLogStats.PromptPerSecLog,
                    EvalMs = turnLogStats.EvalMs,
                    EvalTokensLog = turnLogStats.EvalTokensLog,
                    EvalPerSecLog = turnLogStats.EvalPerSecLog
                };
            }
        }

        public List<Dictionary<string, object>> GetLogsSnapshot(int lastN = 150)
        {
            lock (logLock)
            {
                int skip = Math.Max(0, logHistory.Count - lastN);
                return logHistory.GetRange(skip, logHistory.Count - skip);
            }
        }

        public void ClearLogs()
        {
            lock (logLock) logHistory.Clear();
        }

        private string GetRecentErrorTail(int maxLines = 4)
        {
            var picked = new List<string>();
            lock (logLock)
            {
                for (int i = logHistory.Count - 1; i >= 0 && picked.Count < maxLines; i--)
                {
                    var entry = logHistory[i];
                    string text = JsonHelper.GetStr(entry, "text");
                    if (string.IsNullOrWhiteSpace(text)) continue;
                    if (text.StartsWith("[LlamaPulse]", StringComparison.Ordinal)) continue;
                    string lvl = JsonHelper.GetStr(entry, "level");
                    if (lvl == "error" || lvl == "warn" || picked.Count < 2)
                    {
                        picked.Add(text);
                    }
                }
            }
            if (picked.Count == 0) return "";
            picked.Reverse();
            string joined = string.Join(" | ", picked.ToArray());
            if (joined.Length > 280) joined = joined.Substring(0, 280) + "...";
            return joined;
        }

        public Dictionary<string, object> GetHwStatsSnapshot()
        {
            lock (stateLock) return JsonHelper.CloneDict(lastHwStats);
        }

        public static bool IsBasaltModelPath(string modelPath)
        {
            return !string.IsNullOrEmpty(modelPath) && modelPath.EndsWith(".basalt", StringComparison.OrdinalIgnoreCase);
        }

        public static string ResolveBasaltExe(string basaltDir)
        {
            if (string.IsNullOrWhiteSpace(basaltDir)) return "";
            try
            {
                string p1 = Path.Combine(basaltDir.Trim(), "bin", "basalt.exe");
                if (File.Exists(p1)) return p1;
                string p2 = Path.Combine(basaltDir.Trim(), "basalt.exe");
                if (File.Exists(p2)) return p2;
            }
            catch { }
            return "";
        }

        public static bool IsBasaltVenvReady(string basaltDir)
        {
            if (string.IsNullOrWhiteSpace(basaltDir)) return false;
            try
            {
                return File.Exists(Path.Combine(basaltDir.Trim(), ".venv", "Scripts", "python.exe"));
            }
            catch { return false; }
        }

        public Dictionary<string, object> GetEngineStatus()
        {
            var cfg = store.GetConfigSnapshot();
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            lock (stateLock)
            {
                int? loadElapsedSec = (engineState == "loading" && loadStartMs > 0)
                    ? (int?)((now - loadStartMs) / 1000)
                    : null;
                int? idleSec = engineState == "running"
                    ? (int?)Math.Max(0, (now - lastActiveMs) / 1000)
                    : null;

                string modelPath = JsonHelper.GetStr(cfg, "modelPath");
                string engineMode = string.Equals(JsonHelper.GetStr(cfg, "engineMode", "local"), "remote", StringComparison.OrdinalIgnoreCase) ? "remote" : "local";
                bool isRemote = engineMode == "remote";
                string remoteBaseUrl = JsonHelper.GetStr(cfg, "remoteBaseUrl", "");
                string remoteModel = JsonHelper.GetStr(cfg, "remoteModel", "");
                int remoteCtxSize = JsonHelper.GetInt(cfg, "remoteCtxSize", 65536);
                string activeEngine = isRemote ? "remote" : (IsBasaltModelPath(modelPath) ? "basalt" : "llama");
                string mmprojPath = JsonHelper.GetStr(cfg, "mmprojPath");
                bool enableVision = JsonHelper.GetBool(cfg, "enableVision", true) && !string.IsNullOrEmpty(mmprojPath) && File.Exists(mmprojPath);
                string llamaDir = JsonHelper.GetStr(cfg, "llamaDir");
                bool llamaInstalled = isRemote || (!string.IsNullOrEmpty(llamaDir) && File.Exists(Path.Combine(llamaDir, LlamaServerExeName)));
                string basaltDir = JsonHelper.GetStr(cfg, "basaltDir");
                string basaltExe = ResolveBasaltExe(basaltDir);
                bool basaltExeFound = !string.IsNullOrEmpty(basaltExe);
                bool basaltVenvReady = IsBasaltVenvReady(basaltDir);
                bool basaltInstalled = basaltExeFound && basaltVenvReady;
                bool engineInstalled = isRemote || (activeEngine == "basalt" ? basaltInstalled : llamaInstalled);
                string effState = isRemote ? (string.IsNullOrWhiteSpace(remoteBaseUrl) ? "stopped" : "remote_ready") : engineState;
                string effAlias = isRemote
                    ? (!string.IsNullOrEmpty(remoteModel) ? remoteModel : "remote-model")
                    : JsonHelper.GetStr(cfg, "modelAlias", "local-model");

                return new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "platform", PlatformName },
                    { "state", effState },
                    { "error", isRemote ? "" : engineError },
                    { "pid", (!isRemote && llamaProc != null) ? (object)llamaProc.Id : null },
                    { "activeEngine", activeEngine },
                    { "engineMode", engineMode },
                    { "remoteBaseUrl", remoteBaseUrl },
                    { "remoteModel", remoteModel },
                    { "remoteCtxSize", remoteCtxSize },
                    { "llamaPort", JsonHelper.GetInt(cfg, "llamaPort", 8088) },
                    { "exposeLocalApi", JsonHelper.GetBool(cfg, "exposeLocalApi", false) },
                    { "exposeLanApi", JsonHelper.GetBool(cfg, "exposeLanApi", false) },
                    { "lanIp", SystemAndFiles.GetLocalLanIpv4() },
                    { "llamaDir", llamaDir },
                    { "llamaInstalled", llamaInstalled },
                    { "basaltDir", basaltDir },
                    { "basaltExeFound", basaltExeFound },
                    { "basaltVenvReady", basaltVenvReady },
                    { "basaltInstalled", basaltInstalled },
                    { "engineInstalled", engineInstalled },
                    { "modelPath", modelPath },
                    { "loadedModelPath", isRemote ? "" : loadedModelPath },
                    { "modelAlias", effAlias },
                    { "modelsRoot", JsonHelper.GetStr(cfg, "modelsRoot") },
                    { "ctxSize", isRemote ? remoteCtxSize : JsonHelper.GetInt(cfg, "ctxSize", 65536) },
                    { "enableMtp", JsonHelper.GetBool(cfg, "enableMtp", true) },
                    { "enableVision", enableVision },
                    { "loadElapsedSec", isRemote ? null : loadElapsedSec },
                    { "idleSec", isRemote ? null : idleSec },
                    { "idleSleepMinutes", JsonHelper.GetInt(cfg, "idleSleepMinutes", 10) }
                };
            }
        }

        private void SetEngineState(string newState, string err = "")
        {
            lock (stateLock)
            {
                engineState = newState;
                engineError = err ?? "";
            }
            broadcastFn("engine", GetEngineStatus());
        }

        public void PushLog(string text, string stream = "stderr")
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            string trimmed = text.Trim();
            string level = "info";
            if (Regex.IsMatch(trimmed, @"\bW\b|warn", RegexOptions.IgnoreCase)) level = "warn";
            if (Regex.IsMatch(trimmed, @"\bE\b|error|failed|abort|exception", RegexOptions.IgnoreCase)) level = "error";
            if (Regex.IsMatch(trimmed, @"print_timing|draft acceptance|prompt eval time|eval time", RegexOptions.IgnoreCase)) level = "timing";
            else if (Regex.IsMatch(trimmed, @"\bslot\b|LCP similarity|kv cache", RegexOptions.IgnoreCase)) level = "slot";

            ParseLlamaLogLine(trimmed);

            var entry = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "id", Interlocked.Increment(ref logSeq) },
                { "ts", DateTime.Now.ToString("HH:mm:ss") },
                { "level", level },
                { "text", trimmed }
            };
            lock (logLock)
            {
                logHistory.Add(entry);
                if (logHistory.Count > MaxLogs) logHistory.RemoveAt(0);
            }
            broadcastFn("log", entry);
        }

        private void ParseLlamaLogLine(string line)
        {
            lock (statsLock)
            {
                var lcp = Regex.Match(line, @"f_sim_best\s*=\s*([\d.]+).*?f_keep\s*=\s*([\d.]+)", RegexOptions.IgnoreCase);
                if (lcp.Success)
                {
                    double sim, keep;
                    if (double.TryParse(lcp.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out sim)) turnLogStats.LcpSimilarity = sim;
                    if (double.TryParse(lcp.Groups[2].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out keep)) turnLogStats.LcpKeep = keep;
                }

                var pe = Regex.Match(line, @"prompt eval time\s*=\s*([\d.]+)\s*ms\s*/\s*(\d+)\s*tokens.*?([\d.]+)\s*tokens per second", RegexOptions.IgnoreCase);
                if (pe.Success)
                {
                    double ms, pps;
                    int tok;
                    if (double.TryParse(pe.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out ms)) turnLogStats.PromptEvalMs = ms;
                    if (int.TryParse(pe.Groups[2].Value, out tok)) turnLogStats.PromptTokensLog = tok;
                    if (double.TryParse(pe.Groups[3].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out pps)) turnLogStats.PromptPerSecLog = pps;
                }

                if (!Regex.IsMatch(line, @"prompt eval time", RegexOptions.IgnoreCase))
                {
                    var ev = Regex.Match(line, @"eval time\s*=\s*([\d.]+)\s*ms\s*/\s*(\d+)\s*tokens.*?([\d.]+)\s*tokens per second", RegexOptions.IgnoreCase);
                    if (ev.Success)
                    {
                        double ms, pps;
                        int tok;
                        if (double.TryParse(ev.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out ms)) turnLogStats.EvalMs = ms;
                        if (int.TryParse(ev.Groups[2].Value, out tok)) turnLogStats.EvalTokensLog = tok;
                        if (double.TryParse(ev.Groups[3].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out pps)) turnLogStats.EvalPerSecLog = pps;
                    }
                }

                var gr = Regex.Match(line, @"graphs reused\s*=\s*(\d+)", RegexOptions.IgnoreCase);
                if (gr.Success)
                {
                    int g;
                    if (int.TryParse(gr.Groups[1].Value, out g)) turnLogStats.GraphsReused = g;
                }

                var mtp = Regex.Match(line, @"draft acceptance\s*=\s*([\d.]+)\s*\(\s*(\d+)\s*accepted\s*/\s*(\d+)\s*generated\),\s*mean len\s*=\s*([\d.]+)", RegexOptions.IgnoreCase);
                if (mtp.Success)
                {
                    double acc, mean;
                    int aCnt, gCnt;
                    if (double.TryParse(mtp.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out acc)) turnLogStats.MtpAcceptance = acc;
                    if (int.TryParse(mtp.Groups[2].Value, out aCnt)) turnLogStats.MtpAccepted = aCnt;
                    if (int.TryParse(mtp.Groups[3].Value, out gCnt)) turnLogStats.MtpGenerated = gCnt;
                    if (double.TryParse(mtp.Groups[4].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out mean)) turnLogStats.MtpMeanLen = mean;
                }
            }
        }

        private async Task<string> HttpGetStringWithAuthAsync(string url, int timeoutMs)
        {
            using (var cts = new CancellationTokenSource(timeoutMs))
            using (var req = new HttpRequestMessage(HttpMethod.Get, url))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", LlamaApiKey);
                using (var resp = await httpClient.SendAsync(req, cts.Token).ConfigureAwait(false))
                {
                    resp.EnsureSuccessStatusCode();
                    return await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                }
            }
        }

        private static readonly HashSet<string> BlockedExtraArgFlags = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "--host", "--port", "--api-key", "--api-key-file", "-m", "--model", "--mmproj",
            "-md", "--model-draft", "--model-url", "-mu", "--mmproj-url", "--lora", "--lora-scaled",
            "--lora-init-without-apply",
            "--control-vector", "--control-vector-scaled",
            "--rpc", "--path", "--ssl-key-file", "--ssl-cert-file",
            "--log-file", "-lf", "--log-dir", "--slot-save-path", "--grammar-file", "--chat-template-file",
            "-hf", "--hf-repo", "--hf-file", "--hf-token",
            "--config", "--web-host", "--web-port", "--media-path", "--models-dir", "--models-preset",
            "--api-prefix",
            "--tools", "--tools-runtime", "-ag", "--agent", "-no-ag", "--no-agent",
            "--ui-mcp-proxy", "--webui-mcp-proxy", "--no-ui-mcp-proxy", "--no-webui-mcp-proxy",
            "--ui", "--webui", "--no-ui", "--no-webui",
            "--ui-config", "--webui-config", "--ui-config-file", "--webui-config-file",
            "--cors-origins", "--cors-methods", "--cors-headers", "--cors-credentials", "--no-cors-credentials",
            "-np", "--parallel", "--chat-template", "--chat-template-kwargs",
            "--slots", "--no-slots", "--metrics",
            "--endpoint-slots", "--endpoint-props", "--endpoint-metrics",
            "--embedding", "--embeddings", "--reranking", "--rerank"
        };

        private static readonly HashSet<string> BlockedBooleanFlags = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "-ag", "--agent", "-no-ag", "--no-agent",
            "--ui-mcp-proxy", "--webui-mcp-proxy", "--no-ui-mcp-proxy", "--no-webui-mcp-proxy",
            "--ui", "--webui", "--no-ui", "--no-webui",
            "--cors-credentials", "--no-cors-credentials",
            "--slots", "--no-slots", "--metrics",
            "--endpoint-slots", "--endpoint-props", "--endpoint-metrics",
            "--lora-init-without-apply",
            "--embedding", "--embeddings", "--reranking", "--rerank"
        };

        public static bool ValidateExtraArgs(string raw, out string errorMsg)
        {
            errorMsg = "";
            if (string.IsNullOrWhiteSpace(raw)) return true;
            bool unclosedQuote;
            var tokens = SplitExtraArgs(raw, out unclosedQuote);
            if (unclosedQuote)
            {
                errorMsg = "自定义启动参数包含未闭合的引号，请检查配对后再保存";
                return false;
            }
            var blocked = new List<string>();
            for (int i = 0; i < tokens.Count; i++)
            {
                string t = tokens[i];
                int eqIdx = t.IndexOf('=');
                string flag = eqIdx > 0 ? t.Substring(0, eqIdx) : t;
                if (BlockedExtraArgFlags.Contains(flag))
                {
                    if (!blocked.Contains(flag)) blocked.Add(flag);
                }
            }
            if (blocked.Count > 0)
            {
                errorMsg = "出于安全限制，自定义启动参数禁止覆盖以下参数: " + string.Join(", ", blocked.ToArray());
                return false;
            }
            return true;
        }

        public static List<string> FindBlockedExtraArgs(string raw)
        {
            var blocked = new List<string>();
            if (string.IsNullOrWhiteSpace(raw)) return blocked;
            bool unclosedQuote;
            var tokens = SplitExtraArgs(raw, out unclosedQuote);
            for (int i = 0; i < tokens.Count; i++)
            {
                string t = tokens[i];
                int eqIdx = t.IndexOf('=');
                string flag = eqIdx > 0 ? t.Substring(0, eqIdx) : t;
                if (BlockedExtraArgFlags.Contains(flag))
                {
                    if (!blocked.Contains(flag)) blocked.Add(flag);
                }
            }
            return blocked;
        }

        private static List<string> StripBlockedExtraArgs(List<string> parsedArgs)
        {
            var safe = new List<string>();
            if (parsedArgs == null) return safe;
            for (int i = 0; i < parsedArgs.Count; i++)
            {
                string t = parsedArgs[i];
                int eqIdx = t.IndexOf('=');
                string flag = eqIdx > 0 ? t.Substring(0, eqIdx) : t;
                if (BlockedExtraArgFlags.Contains(flag))
                {
                    // Skip the following value token unconditionally for non-boolean flags written as "--flag value"
                    if (eqIdx < 0 && !BlockedBooleanFlags.Contains(flag) && i + 1 < parsedArgs.Count)
                    {
                        i++;
                    }
                    continue;
                }
                safe.Add(t);
            }
            return safe;
        }

        public static string QuoteArg(string a)
        {
            if (a == null || a.Length == 0) return "\"\"";
            if (a.IndexOfAny(new[] { ' ', '\t', '\n', '\v', '"' }) < 0) return a;

            var sb = new StringBuilder();
            sb.Append('"');
            for (int i = 0; i < a.Length; i++)
            {
                int backslashes = 0;
                while (i < a.Length && a[i] == '\\')
                {
                    backslashes++;
                    i++;
                }

                if (i == a.Length)
                {
                    sb.Append('\\', backslashes * 2);
                    break;
                }
                else if (a[i] == '"')
                {
                    sb.Append('\\', backslashes * 2 + 1);
                    sb.Append('"');
                }
                else
                {
                    sb.Append('\\', backslashes);
                    sb.Append(a[i]);
                }
            }
            sb.Append('"');
            return sb.ToString();
        }

        private static List<string> SplitExtraArgs(string raw)
        {
            bool unclosed;
            return SplitExtraArgs(raw, out unclosed);
        }

        private static List<string> SplitExtraArgs(string raw, out bool unclosedQuote)
        {
            unclosedQuote = false;
            var res = new List<string>();
            if (string.IsNullOrWhiteSpace(raw)) return res;
            var cur = new StringBuilder();
            char quote = '\0';
            for (int i = 0; i < raw.Length; i++)
            {
                char ch = raw[i];
                if (quote != '\0')
                {
                    if (ch == quote) { quote = '\0'; }
                    else { cur.Append(ch); }
                }
                else if (ch == '"' || ch == '\'')
                {
                    quote = ch;
                }
                else if (char.IsWhiteSpace(ch))
                {
                    if (cur.Length > 0) { res.Add(cur.ToString()); cur.Clear(); }
                }
                else
                {
                    cur.Append(ch);
                }
            }
            if (quote != '\0')
            {
                unclosedQuote = true;
            }
            if (cur.Length > 0) res.Add(cur.ToString());
            return res;
        }

        private string ResolveDesiredApiKey(Dictionary<string, object> cfg)
        {
            if (JsonHelper.GetBool(cfg, "exposeLocalApi", false))
            {
                string customKey = JsonHelper.GetStr(cfg, "localApiKey").Trim();
                if (!string.IsNullOrEmpty(customKey)) return customKey;
            }
            return sessionApiKey;
        }

        private List<string> BuildBasaltArgs(Dictionary<string, object> cfg, string kvOverride, string visionOverride, string apiKeyOverride)
        {
            var args = new List<string>
            {
                "serve",
                JsonHelper.GetStr(cfg, "modelPath"),
                "--alias", JsonHelper.GetStr(cfg, "modelAlias", "local-model"),
                "--gpu", "0",
                "--max-context", JsonHelper.GetInt(cfg, "ctxSize", 131072).ToString(CultureInfo.InvariantCulture),
                "--health-loading", "503",
                "--fit-max-tokens"
            };
            if (!string.IsNullOrEmpty(kvOverride))
            {
                args.Add("--kv");
                args.Add(kvOverride);
            }
            if (!string.IsNullOrEmpty(visionOverride))
            {
                args.Add("--vision");
                args.Add(visionOverride);
            }
            int specTokens = JsonHelper.GetInt(cfg, "basaltSpecTokens", -1);
            if (specTokens >= 0)
            {
                args.Add("--spec");
                args.Add(specTokens.ToString(CultureInfo.InvariantCulture));
            }
            string effectiveKey = !string.IsNullOrEmpty(apiKeyOverride) ? apiKeyOverride : LlamaApiKey;
            bool lanBind = JsonHelper.GetBool(cfg, "exposeLocalApi", false) && JsonHelper.GetBool(cfg, "exposeLanApi", false);
            if (lanBind)
            {
                args.Add("--cors-origin");
                args.Add("http://127.0.0.1");
            }
            args.AddRange(new[]
            {
                "--api-key", effectiveKey,
                "--host", lanBind ? "0.0.0.0" : "127.0.0.1",
                "--port", JsonHelper.GetInt(cfg, "llamaPort", 8088).ToString(CultureInfo.InvariantCulture)
            });
            return args;
        }

        private List<string> BuildLlamaArgs(Dictionary<string, object> cfg, bool enableMtp, bool flashAttn, string cacheTypeV, string apiKeyOverride, bool enableVision)
        {
            var samp = JsonHelper.GetDict(cfg, "sampling");
            int batchSize = Math.Max(64, JsonHelper.GetInt(cfg, "batchSize", 2048));
            int ubatchReq = JsonHelper.GetInt(cfg, "ubatchSize", 512);
            int ubatchSize = Math.Max(64, Math.Min(ubatchReq, batchSize));
            int threads = Math.Max(1, JsonHelper.GetInt(cfg, "threads", 8));
            int threadsBatch = JsonHelper.GetInt(cfg, "threadsBatch", 0);
            string fitMode = JsonHelper.GetStr(cfg, "fitMode", "auto");

            var args = new List<string>
            {
                "-m", JsonHelper.GetStr(cfg, "modelPath"),
                "--alias", JsonHelper.GetStr(cfg, "modelAlias", "local-model")
            };

            if (string.Equals(fitMode, "manual", StringComparison.OrdinalIgnoreCase))
            {
                string ngl = JsonHelper.GetStr(cfg, "nGpuLayers", "all").Trim();
                if (string.IsNullOrEmpty(ngl)) ngl = "all";
                args.Add("--fit");
                args.Add("off");
                args.Add("-ngl");
                args.Add(ngl);
            }
            else
            {
                args.Add("--fit");
                args.Add("on");
                args.Add("--fit-target");
                args.Add(JsonHelper.GetInt(cfg, "fitTargetMiB", 1024).ToString(CultureInfo.InvariantCulture));
            }

            args.AddRange(new[]
            {
                "--load-mode", "mmap",
                "--lazy-mode", "auto",
                "-c", JsonHelper.GetInt(cfg, "ctxSize", 65536).ToString(CultureInfo.InvariantCulture),
                "-np", "1",
                "-t", threads.ToString(CultureInfo.InvariantCulture)
            });

            if (threadsBatch > 0)
            {
                args.Add("-tb");
                args.Add(threadsBatch.ToString(CultureInfo.InvariantCulture));
            }

            bool lanBind = JsonHelper.GetBool(cfg, "exposeLocalApi", false) && JsonHelper.GetBool(cfg, "exposeLanApi", false);
            args.AddRange(new[]
            {
                "-b", batchSize.ToString(CultureInfo.InvariantCulture),
                "-ub", ubatchSize.ToString(CultureInfo.InvariantCulture),
                "-fa", flashAttn ? "on" : "off",
                "--cache-type-k", JsonHelper.GetStr(cfg, "cacheTypeK", "q8_0"),
                "--cache-type-v", string.IsNullOrEmpty(cacheTypeV) ? "q8_0" : cacheTypeV,
                "--temp", JsonHelper.GetDouble(samp, "temperature", 1.0).ToString(CultureInfo.InvariantCulture),
                "--top-p", JsonHelper.GetDouble(samp, "topP", 0.95).ToString(CultureInfo.InvariantCulture),
                "--top-k", JsonHelper.GetInt(samp, "topK", 20).ToString(CultureInfo.InvariantCulture),
                "--min-p", JsonHelper.GetDouble(samp, "minP", 0.0).ToString(CultureInfo.InvariantCulture)
            });
            if (!lanBind)
            {
                args.Add("--metrics");
                args.Add("--slots");
            }

            int nCpuMoe = JsonHelper.GetInt(cfg, "nCpuMoe", -1);
            if (nCpuMoe > 0)
            {
                args.Add("-ncmoe");
                args.Add(nCpuMoe.ToString(CultureInfo.InvariantCulture));
            }
            int moeCacheMiB = JsonHelper.GetInt(cfg, "moeCacheMiB", 0);
            if (moeCacheMiB > 0)
            {
                args.Add("--moe-cache-mib");
                args.Add(moeCacheMiB.ToString(CultureInfo.InvariantCulture));
            }
            if (!JsonHelper.GetBool(cfg, "kvOffload", true))
            {
                args.Add("--no-kv-offload");
            }

            string mmprojPath = JsonHelper.GetStr(cfg, "mmprojPath");
            if (enableVision && !string.IsNullOrEmpty(mmprojPath) && File.Exists(mmprojPath))
            {
                args.Add("--mmproj");
                args.Add(mmprojPath);
            }
            if (enableMtp)
            {
                args.Add("--spec-type");
                args.Add("draft-mtp");
                args.Add("--spec-draft-n-max");
                args.Add(JsonHelper.GetInt(cfg, "mtpDraftMax", 1).ToString(CultureInfo.InvariantCulture));
            }
            if (JsonHelper.GetBool(cfg, "contextShift", false))
            {
                args.Add("--context-shift");
            }
            string extraArgs = JsonHelper.GetStr(cfg, "extraArgs");
            if (!string.IsNullOrWhiteSpace(extraArgs))
            {
                bool unclosedExtra;
                var parsedExtra = SplitExtraArgs(extraArgs, out unclosedExtra);
                if (unclosedExtra)
                {
                    PushLog("[LlamaPulse] 已忽略包含未闭合引号的自定义启动参数", "stderr");
                }
                else
                {
                    args.AddRange(StripBlockedExtraArgs(parsedExtra));
                }
            }

            // Security order defense: always bind host/port/LAN hardening last so nothing can override them
            // Note: llama-server API key is passed via LLAMA_API_KEY env var in TrySpawnAndWaitAsync
            if (lanBind)
            {
                args.Add("--no-webui");
                args.Add("--no-slots");
                args.Add("--cors-origins");
                args.Add("http://127.0.0.1");
            }
            args.AddRange(new[]
            {
                "--host", lanBind ? "0.0.0.0" : "127.0.0.1",
                "--port", JsonHelper.GetInt(cfg, "llamaPort", 8088).ToString(CultureInfo.InvariantCulture)
            });
            return args;
        }

        private sealed class AttemptResult
        {
            public bool Ok;
            public bool EarlyExit;
            public bool TimedOut;
            public string Error;
        }

        public Task<bool> StartEngineAsync(bool allowInRemoteMode = false)
        {
            var cfg = store.GetConfigSnapshot();
            if (!allowInRemoteMode && string.Equals(JsonHelper.GetStr(cfg, "engineMode", "local"), "remote", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(false);
            }
            string wantModel = JsonHelper.GetStr(cfg, "modelPath");
            CancellationTokenSource prevCtsToCancel = null;
            Task<bool> newStartTask;
            lock (stateLock)
            {
                if (engineState == "running" && llamaProc != null && !llamaProc.HasExited &&
                    string.Equals(loadedModelPath, wantModel, StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(true);
                }
                if (startTask != null && !startTask.IsCompleted && startCts != null && !startCts.IsCancellationRequested &&
                    string.Equals(startingModelPath, wantModel, StringComparison.OrdinalIgnoreCase))
                {
                    return startTask;
                }
                prevCtsToCancel = startCts;
                long myGen = Interlocked.Increment(ref lifecycleGeneration);
                var myCts = new CancellationTokenSource();
                startCts = myCts;
                startingModelPath = wantModel;
                startTask = StartEngineCoreAsync(myCts, myGen, allowInRemoteMode, false, "restart");
                newStartTask = startTask;
            }
            if (prevCtsToCancel != null)
            {
                try { prevCtsToCancel.Cancel(); } catch { }
            }
            return newStartTask;
        }

        public Task<bool> RestartEngineAsync(string reason = "restart")
        {
            var cfg = store.GetConfigSnapshot();
            string wantModel = JsonHelper.GetStr(cfg, "modelPath");
            CancellationTokenSource prevCtsToCancel = null;
            Task<bool> newRestartTask;
            lock (stateLock)
            {
                prevCtsToCancel = startCts;
                long myGen = Interlocked.Increment(ref lifecycleGeneration);
                var myCts = new CancellationTokenSource();
                startCts = myCts;
                startingModelPath = wantModel;
                startTask = StartEngineCoreAsync(myCts, myGen, false, true, reason);
                newRestartTask = startTask;
            }
            if (prevCtsToCancel != null)
            {
                try { prevCtsToCancel.Cancel(); } catch { }
            }
            return newRestartTask;
        }

        private async Task<bool> StartEngineCoreAsync(CancellationTokenSource myCts, long myGen, bool allowInRemoteMode, bool forceRestartStop, string stopReason)
        {
            bool gateAcquired = false;
            try
            {
                await lifecycleGate.WaitAsync().ConfigureAwait(false);
                gateAcquired = true;

                if (Interlocked.Read(ref lifecycleGeneration) != myGen || myCts.IsCancellationRequested)
                {
                    return false;
                }

                if (forceRestartStop)
                {
                    await StopEngineUnlockedAsync(stopReason, true).ConfigureAwait(false);
                    if (Interlocked.Read(ref lifecycleGeneration) != myGen || myCts.IsCancellationRequested)
                    {
                        return false;
                    }
                }

                var cfg = store.GetConfigSnapshot();
                if (!allowInRemoteMode && string.Equals(JsonHelper.GetStr(cfg, "engineMode", "local"), "remote", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                string modelPath = JsonHelper.GetStr(cfg, "modelPath");
                bool useBasalt = IsBasaltModelPath(modelPath);

                if (string.IsNullOrEmpty(modelPath) || !File.Exists(modelPath))
                {
                    string msg = "未找到模型文件: " + modelPath;
                    SetEngineState("error", msg);
                    throw new Exception(msg);
                }

                if (useBasalt)
                {
                    string basaltDir = JsonHelper.GetStr(cfg, "basaltDir");
                    string basaltExe = ResolveBasaltExe(basaltDir);
                    if (string.IsNullOrEmpty(basaltExe))
                    {
                        string msg = "未找到 basalt.exe：请在「设置 → 模型与引擎」中一键下载 Basalt 引擎，或选择已有安装目录。";
                        SetEngineState("error", msg);
                        throw new Exception(msg);
                    }
                    if (!IsBasaltVenvReady(basaltDir))
                    {
                        string msg = "Basalt 目录缺少 Python 运行环境 (.venv)：请在「设置 → 模型与引擎」中重新点击一键安装 Basalt。";
                        SetEngineState("error", msg);
                        throw new Exception(msg);
                    }
                }
                else
                {
                    string llamaDir = JsonHelper.GetStr(cfg, "llamaDir");
                    string exePath = Path.Combine(llamaDir, LlamaServerExeName);
                    if (!File.Exists(exePath))
                    {
                        string msg = "未找到 " + LlamaServerExeName + ": " + exePath;
                        SetEngineState("error", msg);
                        throw new Exception(msg);
                    }
                }

                if (llamaProc != null)
                {
                    await StopEngineUnlockedAsync("restart", false).ConfigureAwait(false);
                }
                if (Interlocked.Read(ref lifecycleGeneration) != myGen || myCts.IsCancellationRequested) return false;

                lock (stateLock)
                {
                    loadStartMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    lastActiveMs = loadStartMs;
                }
                SetEngineState("loading");

                AttemptResult attempt;
                if (useBasalt)
                {
                    string baseKv = JsonHelper.GetStr(cfg, "basaltKvType", "int8").Trim().ToLowerInvariant();
                    string baseVis = JsonHelper.GetStr(cfg, "basaltVisionMode", "dynamic").Trim().ToLowerInvariant();
                    attempt = await TrySpawnBasaltAndWaitAsync(cfg, baseKv, baseVis, "", myCts.Token).ConfigureAwait(false);
                    if (!attempt.Ok && attempt.EarlyExit && State == "loading" && !myCts.IsCancellationRequested)
                    {
                        string errLow = (attempt.Error ?? "").ToLowerInvariant();
                        if (!string.Equals(baseVis, "off", StringComparison.OrdinalIgnoreCase) &&
                            (errLow.Contains("vision") || errLow.Contains("projector") || errLow.Contains("video") || errLow.Contains("pillow")))
                        {
                            PushLog("[LlamaPulse] Basalt 视觉模块启动失败，自动降级为 --vision off 重试...", "stderr");
                            baseVis = "off";
                            attempt = await TrySpawnBasaltAndWaitAsync(cfg, baseKv, "off", "降级: 关闭视觉模块", myCts.Token).ConfigureAwait(false);
                        }
                        if (!attempt.Ok && attempt.EarlyExit && State == "loading" && !myCts.IsCancellationRequested && !string.IsNullOrEmpty(baseKv))
                        {
                            PushLog("[LlamaPulse] Basalt 指定 --kv 失败，自动回退为模型默认 KV 精度重试...", "stderr");
                            attempt = await TrySpawnBasaltAndWaitAsync(cfg, "", baseVis, "降级: 默认 KV", myCts.Token).ConfigureAwait(false);
                        }
                    }
                    if (myCts.IsCancellationRequested) return false;
                    if (attempt.Ok) return true;
                    string bErr = !string.IsNullOrEmpty(attempt.Error) ? attempt.Error : "Basalt 引擎启动失败";
                    SetEngineState("error", bErr);
                    throw new Exception(bErr);
                }

                bool baseMtp = JsonHelper.GetBool(cfg, "enableMtp", true);
                bool baseFa = JsonHelper.GetBool(cfg, "flashAttn", true);
                string baseCacheV = JsonHelper.GetStr(cfg, "cacheTypeV", "q8_0");
                string mmprojPath = JsonHelper.GetStr(cfg, "mmprojPath");
                bool curVision = JsonHelper.GetBool(cfg, "enableVision", true) && !string.IsNullOrEmpty(mmprojPath) && File.Exists(mmprojPath);

                attempt = await TrySpawnAndWaitAsync(cfg, baseMtp, baseFa, baseCacheV, "", curVision, myCts.Token).ConfigureAwait(false);
                if (!attempt.Ok && attempt.EarlyExit && State == "loading" && !myCts.IsCancellationRequested)
                {
                    string errLow = (attempt.Error ?? "").ToLowerInvariant();
                    bool isMmprojFailure = curVision && (errLow.Contains("multimodal") || errLow.Contains("mmproj") || errLow.Contains("clip") || errLow.Contains("projector"));
                    if (isMmprojFailure)
                    {
                        PushLog("[LlamaPulse] 视觉投影文件 (mmproj) 加载失败（常见原因：当前 llama.cpp 引擎版本较旧暂不支持该新视觉架构，或显存不足），正在自动降级为纯文本模式启动；如需识图请在「设置 → 模型与引擎」中一键更新 llama.cpp 引擎", "stderr");
                        curVision = false;
                        attempt = await TrySpawnAndWaitAsync(cfg, baseMtp, baseFa, baseCacheV, "降级: 纯文本模式 (跳过 mmproj)", false, myCts.Token).ConfigureAwait(false);
                    }
                    if (!attempt.Ok && attempt.EarlyExit && State == "loading" && !myCts.IsCancellationRequested && baseMtp)
                    {
                        PushLog("[LlamaPulse] 完整参数启动失败，正在降级关闭 MTP 投机解码重试...", "stderr");
                        attempt = await TrySpawnAndWaitAsync(cfg, false, baseFa, baseCacheV, "降级: 关闭 MTP", curVision, myCts.Token).ConfigureAwait(false);
                    }
                    if (!attempt.Ok && attempt.EarlyExit && State == "loading" && !myCts.IsCancellationRequested && !string.Equals(baseCacheV, "f16", StringComparison.OrdinalIgnoreCase))
                    {
                        PushLog("[LlamaPulse] 正在降级 KV-V 精度至 f16 重试...", "stderr");
                        attempt = await TrySpawnAndWaitAsync(cfg, false, baseFa, "f16", "降级: KV-V f16", curVision, myCts.Token).ConfigureAwait(false);
                    }
                }

                if (myCts.IsCancellationRequested) return false;
                if (attempt.Ok) return true;
                string err = !string.IsNullOrEmpty(attempt.Error) ? attempt.Error : "引擎启动失败";
                SetEngineState("error", err);
                throw new Exception(err);
            }
            finally
            {
                if (gateAcquired)
                {
                    lifecycleGate.Release();
                }
                lock (stateLock)
                {
                    if (ReferenceEquals(startCts, myCts))
                    {
                        startCts = null;
                        startTask = null;
                        startingModelPath = "";
                    }
                }
                try { myCts.Dispose(); } catch { }
            }
        }

        private async Task<AttemptResult> TrySpawnBasaltAndWaitAsync(Dictionary<string, object> cfg, string kvOverride, string visionOverride, string label, CancellationToken startToken)
        {
            string basaltDir = JsonHelper.GetStr(cfg, "basaltDir");
            string llamaDir = JsonHelper.GetStr(cfg, "llamaDir");
            string exePath = ResolveBasaltExe(basaltDir);
            string modelPath = JsonHelper.GetStr(cfg, "modelPath");
            string modelAlias = JsonHelper.GetStr(cfg, "modelAlias", "local-model");
            int llamaPort = JsonHelper.GetInt(cfg, "llamaPort", 8088);

            string desiredKey = ResolveDesiredApiKey(cfg);
            lock (stateLock) activeApiKey = desiredKey;
            var args = BuildBasaltArgs(cfg, kvOverride, visionOverride, desiredKey);
            var masked = new List<string>(args.Count);
            for (int i = 0; i < args.Count; i++)
            {
                if (i > 0 && args[i - 1] == "--api-key") masked.Add("***");
                else masked.Add(QuoteArg(args[i]));
            }
            PushLog(string.Format("[LlamaPulse] 启动 Basalt 引擎{0}: basalt.exe {1}", string.IsNullOrEmpty(label) ? "" : " (" + label + ")", string.Join(" ", masked)), "stdout");

            var argStrBuilder = new StringBuilder();
            for (int i = 0; i < args.Count; i++)
            {
                if (i > 0) argStrBuilder.Append(' ');
                argStrBuilder.Append(QuoteArg(args[i]));
            }

            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = argStrBuilder.ToString(),
                WorkingDirectory = basaltDir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };

            // Help Basalt locate bundled / llama.cpp CUDA 13 cuBLAS DLLs automatically
            var extraPaths = new List<string>();
            if (!string.IsNullOrEmpty(basaltDir))
            {
                extraPaths.Add(Path.Combine(basaltDir, "bin"));
                extraPaths.Add(basaltDir);
            }
            if (!string.IsNullOrEmpty(llamaDir) && File.Exists(Path.Combine(llamaDir, "cublas64_13.dll")))
            {
                extraPaths.Add(llamaDir);
            }
            if (extraPaths.Count > 0)
            {
                string curPath = psi.EnvironmentVariables.ContainsKey("PATH") ? psi.EnvironmentVariables["PATH"] : Environment.GetEnvironmentVariable("PATH") ?? "";
                psi.EnvironmentVariables["PATH"] = string.Join(";", extraPaths.ToArray()) + ";" + curPath;
            }

            return await SpawnAndWaitProcessAsync(psi, modelPath, modelAlias, llamaPort, "Basalt", 150000, startToken).ConfigureAwait(false);
        }

        private async Task<AttemptResult> SpawnAndWaitProcessAsync(ProcessStartInfo psi, string modelPath, string modelAlias, int llamaPort, string engineLabel, int timeoutMs, CancellationToken startToken)
        {
            var child = new Process();
            child.StartInfo = psi;
            child.EnableRaisingEvents = true;

            string earlyExitMsg = "";
            child.OutputDataReceived += (s, e) => { if (!string.IsNullOrEmpty(e.Data)) PushLog(e.Data, "stdout"); };
            child.ErrorDataReceived += (s, e) => { if (!string.IsNullOrEmpty(e.Data)) PushLog(e.Data, "stderr"); };
            child.Exited += (s, e) =>
            {
                bool crashedWhileRunning = false;
                bool ownsProc = false;
                string crashMsg = "";
                lock (stateLock)
                {
                    if (llamaProc == child)
                    {
                        ownsProc = true;
                        llamaProc = null;
                        loadedModelPath = "";
                        int code = 0;
                        try { code = child.ExitCode; } catch { }
                        if (engineState == "running")
                        {
                            crashedWhileRunning = true;
                            crashMsg = engineLabel + " 意外退出 (code=" + code + ")";
                        }
                        else
                        {
                            earlyExitMsg = engineLabel + " 进程退出 (code=" + code + ")";
                        }
                    }
                }
                if (crashedWhileRunning)
                {
                    string tail = GetRecentErrorTail(3);
                    string fullMsg = string.IsNullOrEmpty(tail) ? crashMsg : (crashMsg + "：" + tail);
                    PushLog("[LlamaPulse] " + fullMsg + "，发送消息时将自动重新加载", "error");
                    SetEngineState("error", fullMsg);
                }
                if (ownsProc)
                {
                    try { child.Dispose(); } catch { }
                }
            };

            if (!child.Start())
            {
                try { child.Dispose(); } catch { }
                return new AttemptResult { Ok = false, EarlyExit = true, Error = "无法创建 " + engineLabel + " 进程" };
            }

            jobManager.Assign(child);
            lock (stateLock) llamaProc = child;
            child.BeginOutputReadLine();
            child.BeginErrorReadLine();

            Action killChild = () =>
            {
                bool shouldKill = false;
                lock (stateLock)
                {
                    if (llamaProc == child)
                    {
                        llamaProc = null;
                        loadedModelPath = "";
                        shouldKill = true;
                    }
                }
                if (!shouldKill)
                {
                    try { if (!child.HasExited) shouldKill = true; } catch { }
                }
                if (shouldKill)
                {
                    try
                    {
                        if (!child.HasExited)
                        {
#if MACOS
                            try { child.Kill(true); } catch { }
                            try { child.WaitForExit(4000); } catch { }
#else
                            using (var kp = Process.Start(new ProcessStartInfo("taskkill", "/PID " + child.Id + " /T /F")
                            {
                                CreateNoWindow = true,
                                UseShellExecute = false
                            }))
                            {
                                if (kp != null) kp.WaitForExit(3000);
                            }
                            if (!child.HasExited)
                            {
                                try { child.Kill(); } catch { }
                                try { child.WaitForExit(3000); } catch { }
                            }
#endif
                        }
                    }
                    catch
                    {
                        try
                        {
                            if (!child.HasExited)
                            {
                                child.Kill();
                                child.WaitForExit(3000);
                            }
                        }
                        catch { }
                    }
                    try { child.Dispose(); } catch { }
                }
            };

            string healthUrl = "http://127.0.0.1:" + llamaPort + "/health";
            var sw = Stopwatch.StartNew();

            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                if (startToken.IsCancellationRequested)
                {
                    killChild();
                    return new AttemptResult { Ok = false, EarlyExit = false, Error = "" };
                }
                bool isAlive = false;
                try { isAlive = !child.HasExited; } catch { }
                bool isCurrent;
                lock (stateLock)
                {
                    isCurrent = (llamaProc == child);
                }
                if (!isCurrent || !isAlive)
                {
                    killChild();
                    string baseErr = !string.IsNullOrEmpty(earlyExitMsg) ? earlyExitMsg : (!string.IsNullOrEmpty(engineError) ? engineError : "引擎启动意外中断");
                    string tail = GetRecentErrorTail(3);
                    string fullErr = string.IsNullOrEmpty(tail) ? baseErr : (baseErr + "：" + tail);
                    return new AttemptResult { Ok = false, EarlyExit = true, Error = fullErr };
                }

                try
                {
                    string body = await HttpGetStringWithAuthAsync(healthUrl, 1200).ConfigureAwait(false);
                    var d = JsonHelper.DeserializeDict(body);
                    bool ready = d != null && (JsonHelper.GetStr(d, "status") == "ok" || JsonHelper.GetBool(d, "loaded", false));
                    if (ready)
                    {
                        if (startToken.IsCancellationRequested)
                        {
                            killChild();
                            return new AttemptResult { Ok = false, EarlyExit = false, Error = "" };
                        }
                        bool stillAlive = false;
                        try { stillAlive = !child.HasExited; } catch { }
                        bool stillCurrent;
                        lock (stateLock) { stillCurrent = (llamaProc == child); }
                        if (!stillCurrent || !stillAlive)
                        {
                            killChild();
                            string baseErr = !string.IsNullOrEmpty(earlyExitMsg) ? earlyExitMsg : "引擎进程已退出，端口可能被旧进程占用";
                            string tail = GetRecentErrorTail(3);
                            return new AttemptResult { Ok = false, EarlyExit = true, Error = string.IsNullOrEmpty(tail) ? baseErr : (baseErr + "：" + tail) };
                        }
                        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        double sec;
                        lock (stateLock)
                        {
                            lastActiveMs = now;
                            loadedModelPath = modelPath;
                            sec = Math.Round((now - loadStartMs) / 100.0) / 10.0;
                        }
                        PushLog(string.Format("[LlamaPulse] {0} 引擎就绪！耗时 {1:F1} 秒 (模型: {2}, 端口 {3})", engineLabel, sec, modelAlias, llamaPort), "stdout");
                        SetEngineState("running");
                        return new AttemptResult { Ok = true };
                    }
                }
                catch { }

                if (startToken.IsCancellationRequested)
                {
                    killChild();
                    return new AttemptResult { Ok = false, EarlyExit = false, Error = "" };
                }
                broadcastFn("engine", GetEngineStatus());
                try { await Task.Delay(500, startToken).ConfigureAwait(false); }
                catch (OperationCanceledException)
                {
                    killChild();
                    return new AttemptResult { Ok = false, EarlyExit = false, Error = "" };
                }
            }

            await StopEngineUnlockedAsync("timeout", false).ConfigureAwait(false);
            string timeoutTail = GetRecentErrorTail(3);
            string timeoutErr = string.IsNullOrEmpty(timeoutTail)
                ? string.Format("{0} 引擎启动超时 (超过 {1} 秒)", engineLabel, timeoutMs / 1000)
                : string.Format("{0} 引擎启动超时 (超过 {1} 秒)：{2}", engineLabel, timeoutMs / 1000, timeoutTail);
            return new AttemptResult { Ok = false, TimedOut = true, Error = timeoutErr };
        }

        private async Task<AttemptResult> TrySpawnAndWaitAsync(Dictionary<string, object> cfg, bool enableMtp, bool flashAttn, string cacheTypeV, string label, bool enableVision, CancellationToken startToken)
        {
            string llamaDir = JsonHelper.GetStr(cfg, "llamaDir");
            string exePath = Path.Combine(llamaDir, LlamaServerExeName);
            string modelPath = JsonHelper.GetStr(cfg, "modelPath");
            string modelAlias = JsonHelper.GetStr(cfg, "modelAlias", "local-model");
            int llamaPort = JsonHelper.GetInt(cfg, "llamaPort", 8088);

            string desiredKey = ResolveDesiredApiKey(cfg);
            lock (stateLock) activeApiKey = desiredKey;
            var args = BuildLlamaArgs(cfg, enableMtp, flashAttn, cacheTypeV, desiredKey, enableVision);
            var masked = new List<string>(args.Count);
            for (int i = 0; i < args.Count; i++)
            {
                if (i > 0 && args[i - 1] == "--api-key") masked.Add("***");
                else masked.Add(QuoteArg(args[i]));
            }
            PushLog(string.Format("[LlamaPulse] 启动引擎{0}: {1} {2}", string.IsNullOrEmpty(label) ? "" : " (" + label + ")", LlamaServerExeName, string.Join(" ", masked)), "stdout");

#if MACOS
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                WorkingDirectory = llamaDir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            for (int i = 0; i < args.Count; i++)
            {
                psi.ArgumentList.Add(args[i]);
            }
#else
            var argStrBuilder = new StringBuilder();
            for (int i = 0; i < args.Count; i++)
            {
                if (i > 0) argStrBuilder.Append(' ');
                argStrBuilder.Append(QuoteArg(args[i]));
            }

            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = argStrBuilder.ToString(),
                WorkingDirectory = llamaDir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
#endif
            // Pass API key via environment variable instead of CLI args
            psi.EnvironmentVariables["LLAMA_API_KEY"] = desiredKey;
#if MACOS
            if (!string.IsNullOrEmpty(llamaDir))
            {
                string prevDyld = psi.EnvironmentVariables.ContainsKey("DYLD_LIBRARY_PATH") ? psi.EnvironmentVariables["DYLD_LIBRARY_PATH"] : "";
                psi.EnvironmentVariables["DYLD_LIBRARY_PATH"] = string.IsNullOrEmpty(prevDyld) ? llamaDir : (llamaDir + ":" + prevDyld);
            }
#endif

            return await SpawnAndWaitProcessAsync(psi, modelPath, modelAlias, llamaPort, "llama-server", 90000, startToken).ConfigureAwait(false);
        }

        private static void KillProcessTreeSync(Process proc, int waitMs)
        {
            if (proc == null) return;
            try
            {
                if (!proc.HasExited)
                {
#if MACOS
                    try { proc.Kill(true); } catch { }
                    try { proc.WaitForExit(waitMs); } catch { }
#else
                    using (var kp = Process.Start(new ProcessStartInfo("taskkill", "/PID " + proc.Id + " /T /F")
                    {
                        CreateNoWindow = true,
                        UseShellExecute = false
                    }))
                    {
                        if (kp != null) kp.WaitForExit(waitMs);
                    }
                    if (!proc.HasExited)
                    {
                        try { proc.Kill(); } catch { }
                        try { proc.WaitForExit(waitMs); } catch { }
                    }
#endif
                }
            }
            catch
            {
                try
                {
                    if (!proc.HasExited)
                    {
                        proc.Kill();
                        proc.WaitForExit(waitMs);
                    }
                }
                catch { }
            }
            try { proc.Dispose(); } catch { }
        }

        public void ForceStopSync(string reason = "exit")
        {
            CancellationTokenSource pendingStartCts = null;
            Process proc;
            AbortActiveChat();
            lock (stateLock)
            {
                Interlocked.Increment(ref lifecycleGeneration);
                pendingStartCts = startCts;
                proc = llamaProc;
                llamaProc = null;
                loadedModelPath = "";
            }
            if (pendingStartCts != null)
            {
                try { pendingStartCts.Cancel(); } catch { }
            }
            SetEngineState("stopped");
            KillProcessTreeSync(proc, 2500);
        }

        public async Task StopEngineAsync(string reason = "manual", bool abortActiveChat = true, bool cancelPendingStart = true)
        {
            CancellationTokenSource pendingStartCts = null;
            if (cancelPendingStart)
            {
                lock (stateLock)
                {
                    Interlocked.Increment(ref lifecycleGeneration);
                    pendingStartCts = startCts;
                }
                if (pendingStartCts != null)
                {
                    try { pendingStartCts.Cancel(); } catch { }
                }
            }

            await lifecycleGate.WaitAsync().ConfigureAwait(false);
            try
            {
                await StopEngineUnlockedAsync(reason, abortActiveChat).ConfigureAwait(false);
            }
            finally
            {
                lifecycleGate.Release();
            }
        }

        private async Task StopEngineUnlockedAsync(string reason, bool abortActiveChat)
        {
            if (abortActiveChat)
            {
                AbortActiveChat();
            }
            Process proc;
            lock (stateLock)
            {
                proc = llamaProc;
                llamaProc = null;
                loadedModelPath = "";
            }

            string targetState = reason == "idle" ? "sleeping" : "stopped";
            SetEngineState(targetState);

            if (proc != null)
            {
                var cfg = store.GetConfigSnapshot();
                int mins = JsonHelper.GetInt(cfg, "idleSleepMinutes", 10);
                PushLog(
                    reason == "idle"
                        ? string.Format("[LlamaPulse] 已闲置 {0} 分钟，自动进入休眠并释放全部显存/内存", mins)
                        : string.Format("[LlamaPulse] 正在停止引擎并释放显存 ({0})...", reason),
                    "stdout"
                );

                await Task.Run(() => KillProcessTreeSync(proc, 4000)).ConfigureAwait(false);
            }
        }

        private void CheckIdleSleep()
        {
            try
            {
                var cfg = store.GetConfigSnapshot();
                int mins = JsonHelper.GetInt(cfg, "idleSleepMinutes", 10);
                if (mins <= 0) return;
                bool shouldSleep;
                lock (stateLock)
                {
                    long idleMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - lastActiveMs;
                    shouldSleep = engineState == "running" && !isGenerating && idleMs >= mins * 60L * 1000L;
                }
                if (shouldSleep)
                {
                    StopEngineAsync("idle").ContinueWith(t => { var _ = t.Exception; });
                }
            }
            catch { }
        }

        private async void PollHardwareTick()
        {
            if (getSseClientCount() <= 0) return;
            if (Interlocked.CompareExchange(ref pollingHw, 1, 0) != 0) return;
            try
            {
                var gpu = SystemAndFiles.QueryNvidiaSmi();
                double ramUsed, ramTotal;
                SystemAndFiles.GetMemoryGB(out ramUsed, out ramTotal);

                var slots = new List<object>();
                var cfg = store.GetConfigSnapshot();
                if (State == "running")
                {
                    try
                    {
                        int llamaPort = JsonHelper.GetInt(cfg, "llamaPort", 8088);
                        string body = await HttpGetStringWithAuthAsync("http://127.0.0.1:" + llamaPort + "/slots", 1000).ConfigureAwait(false);
                        var raw = JsonHelper.Deserialize(body);
                        var arr = raw as object[];
                        if (arr != null)
                        {
                            int defaultCtx = JsonHelper.GetInt(cfg, "ctxSize", 65536);
                            foreach (var item in arr)
                            {
                                var s = item as Dictionary<string, object>;
                                if (s == null) continue;
                                int nPast = JsonHelper.GetInt(s, "n_past", 0);
                                var ntList = JsonHelper.GetList(s, "next_token");
                                if (ntList != null && ntList.Count > 0)
                                {
                                    var nt0 = ntList[0] as Dictionary<string, object>;
                                    if (nt0 != null && nt0.ContainsKey("n_decoded"))
                                        nPast = JsonHelper.GetInt(nt0, "n_decoded", nPast);
                                }
                                slots.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                                {
                                    { "id", JsonHelper.GetInt(s, "id", 0) },
                                    { "isProcessing", JsonHelper.GetBool(s, "is_processing", false) },
                                    { "nCtx", JsonHelper.GetInt(s, "n_ctx", defaultCtx) },
                                    { "nPast", nPast },
                                    { "hasNextToken", JsonHelper.GetBool(s, "has_next_token", false) }
                                });
                            }
                        }
                    }
                    catch { }
                }

                Dictionary<string, object> hwSnap;
                lock (stateLock)
                {
                    if (gpu != null)
                    {
                        foreach (var kv in gpu) lastHwStats[kv.Key] = kv.Value;
                    }
                    lastHwStats["ramUsedGB"] = ramUsed;
                    lastHwStats["ramTotalGB"] = ramTotal;
                    lastHwStats["slots"] = slots;
                    lastHwStats["ts"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    hwSnap = JsonHelper.CloneDict(lastHwStats);
                }

                broadcastFn("hardware", new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "hardware", hwSnap },
                    { "engine", GetEngineStatus() }
                });
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref pollingHw, 0);
            }
        }

        public void Dispose()
        {
            try { idleTimer.Dispose(); } catch { }
            try { hwTimer.Dispose(); } catch { }
            try { httpClient.Dispose(); } catch { }
        }
    }
}
