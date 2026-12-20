using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace LlamaPulseNative
{
    internal static class JsonHelper
    {
        public static JavaScriptSerializer CreateSerializer()
        {
            var jss = new JavaScriptSerializer();
            jss.MaxJsonLength = int.MaxValue;
            jss.RecursionLimit = 256;
            return jss;
        }

        public static string Serialize(object obj)
        {
            return CreateSerializer().Serialize(obj);
        }

        public static object Deserialize(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            return CreateSerializer().DeserializeObject(json);
        }

        public static Dictionary<string, object> DeserializeDict(string json)
        {
            return Deserialize(json) as Dictionary<string, object>;
        }

        public static Dictionary<string, object> CloneDict(Dictionary<string, object> src)
        {
            if (src == null) return new Dictionary<string, object>(StringComparer.Ordinal);
            var copy = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var kv in src)
            {
                copy[kv.Key] = CloneValue(kv.Value);
            }
            return copy;
        }

        public static object CloneValue(object val)
        {
            var d = val as Dictionary<string, object>;
            if (d != null) return CloneDict(d);
            var arr = val as object[];
            if (arr != null)
            {
                var list = new List<object>(arr.Length);
                foreach (var item in arr) list.Add(CloneValue(item));
                return list;
            }
            var il = val as IList;
            if (il != null)
            {
                var list = new List<object>(il.Count);
                foreach (var item in il) list.Add(CloneValue(item));
                return list;
            }
            return val;
        }

        public static Dictionary<string, object> DeepMergeDefaults(Dictionary<string, object> defaults, Dictionary<string, object> overrides)
        {
            var result = CloneDict(defaults);
            if (overrides == null) return result;
            foreach (var kv in overrides)
            {
                if (kv.Key == "__proto__" || kv.Key == "constructor" || kv.Key == "prototype") continue;
                var existingDict = result.ContainsKey(kv.Key) ? result[kv.Key] as Dictionary<string, object> : null;
                var incomingDict = kv.Value as Dictionary<string, object>;
                if (existingDict != null && incomingDict != null)
                {
                    result[kv.Key] = DeepMergeDefaults(existingDict, incomingDict);
                }
                else if (kv.Value != null)
                {
                    result[kv.Key] = CloneValue(kv.Value);
                }
            }
            return result;
        }

        public static string GetStr(Dictionary<string, object> d, string key, string fallback = "")
        {
            if (d == null || !d.ContainsKey(key) || d[key] == null) return fallback;
            return d[key].ToString();
        }

        public static bool GetBool(Dictionary<string, object> d, string key, bool fallback = false)
        {
            if (d == null || !d.ContainsKey(key) || d[key] == null) return fallback;
            if (d[key] is bool) return (bool)d[key];
            bool parsed;
            return bool.TryParse(d[key].ToString(), out parsed) ? parsed : fallback;
        }

        public static int GetInt(Dictionary<string, object> d, string key, int fallback = 0)
        {
            if (d == null || !d.ContainsKey(key) || d[key] == null) return fallback;
            try { return Convert.ToInt32(d[key]); }
            catch { return fallback; }
        }

        public static long GetLong(Dictionary<string, object> d, string key, long fallback = 0)
        {
            if (d == null || !d.ContainsKey(key) || d[key] == null) return fallback;
            try { return Convert.ToInt64(d[key]); }
            catch { return fallback; }
        }

        public static double GetDouble(Dictionary<string, object> d, string key, double fallback = 0)
        {
            if (d == null || !d.ContainsKey(key) || d[key] == null) return fallback;
            try { return Convert.ToDouble(d[key]); }
            catch { return fallback; }
        }

        public static Dictionary<string, object> GetDict(Dictionary<string, object> d, string key)
        {
            if (d == null || !d.ContainsKey(key)) return null;
            return d[key] as Dictionary<string, object>;
        }

        public static List<object> GetList(Dictionary<string, object> d, string key)
        {
            if (d == null || !d.ContainsKey(key) || d[key] == null) return null;
            var l = d[key] as List<object>;
            if (l != null) return l;
            var arr = d[key] as object[];
            if (arr != null) return new List<object>(arr);
            var il = d[key] as IList;
            if (il != null)
            {
                var outList = new List<object>(il.Count);
                foreach (var x in il) outList.Add(x);
                return outList;
            }
            return null;
        }
    }

    internal sealed class AppStore
    {
        public readonly string DataDir;
        public readonly string ConfigFile;
        public readonly string ChatsFile;
        private readonly object storeLock = new object();

        public Dictionary<string, object> Config { get; private set; }
        public List<object> Chats { get; private set; }

        public AppStore(string appDir)
        {
            DataDir = Path.Combine(appDir, "data");
            Directory.CreateDirectory(DataDir);
            ConfigFile = Path.Combine(DataDir, "config.json");
            ChatsFile = Path.Combine(DataDir, "chats.json");

            bool recoveredFromBackup;
            Config = LoadConfig(appDir, out recoveredFromBackup);
            if (recoveredFromBackup)
            {
                // Preserve intact .bak file instead of overwriting it with the corrupt primary config
                try
                {
                    if (File.Exists(ConfigFile))
                    {
                        string corruptCopy = ConfigFile + ".corrupt";
                        if (File.Exists(corruptCopy)) File.Delete(corruptCopy);
                        File.Move(ConfigFile, corruptCopy);
                    }
                    SaveJsonWithoutOverwritingBak(ConfigFile, Config);
                }
                catch { }
            }
            else
            {
                SaveJson(ConfigFile, Config);
            }
            Chats = LoadChats();
        }

        public static Dictionary<string, object> CreateDefaultConfig()
        {
            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "llamaDir", @"D:\LLM\llama-cpp" },
                { "modelsRoot", @"D:\LLM\models" },
                { "modelPath", @"D:\LLM\models\unsloth\Qwen4-35B-A3B-GGUF\Qwen4-35B-A3B-UD-IQ4_XS-00001-of-00002.gguf" },
                { "mmprojPath", @"D:\LLM\models\unsloth\Qwen4-35B-A3B-GGUF\mmproj-BF16.gguf" },
                { "modelAlias", "Qwen4-35B-A3B" },
                { "enableVision", true },
                { "ctxSize", 65536 },
                { "fitMode", "auto" },
                { "fitTargetMiB", 1024 },
                { "nGpuLayers", "all" },
                { "nCpuMoe", -1 },
                { "moeCacheMiB", 0 },
                { "kvOffload", true },
                { "threads", 8 },
                { "threadsBatch", 0 },
                { "flashAttn", true },
                { "cacheTypeK", "q8_0" },
                { "cacheTypeV", "q8_0" },
                { "enableMtp", true },
                { "mtpDraftMax", 1 },
                { "batchSize", 2048 },
                { "ubatchSize", 512 },
                { "contextShift", false },
                { "extraArgs", "" },
                { "llamaPort", 8088 },
                { "exposeLocalApi", false },
                { "localApiKey", "" },
                { "autoStartEngine", false },
                { "idleSleepMinutes", 10 },
                { "closeAction", "exit" },
                { "autoCollapseCodeLines", 18 },
                { "sendShortcut", "enter" },
                { "uiLang", "zh" },
                { "uiLayout", CreateDefaultUiLayout() },
                { "historyRoundsLimit", 0 },
                { "autoCompactContext", true },
                { "enableWebSearch", false },
                { "lastProjectDir", "" },
                { "modelProfiles", new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase) },
                {
                    "sampling", new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "temperature", 1.0 },
                        { "topP", 0.95 },
                        { "topK", 20 },
                        { "minP", 0.0 },
                        { "repeatPenalty", 1.0 },
                        { "presencePenalty", 0.0 },
                        { "frequencyPenalty", 0.0 },
                        { "dryMultiplier", 0.0 },
                        { "maxTokens", 32768 },
                        { "seed", -1 },
                        { "stopSequences", "" },
                        { "enableThinking", true },
                        { "thinkingLevel", "medium" },
                        { "thinkingBudget", 6144 },
                        { "systemPrompt", "" }
                    }
                }
            };
        }

        private static readonly HashSet<string> AllowedTopLevelConfigKeys = new HashSet<string>(StringComparer.Ordinal)
        {
            "llamaDir", "modelsRoot", "modelPath", "mmprojPath", "modelAlias",
            "enableVision", "ctxSize", "fitMode", "fitTargetMiB", "nGpuLayers",
            "nCpuMoe", "moeCacheMiB", "kvOffload", "threads", "threadsBatch",
            "flashAttn", "cacheTypeK", "cacheTypeV", "enableMtp", "mtpDraftMax",
            "batchSize", "ubatchSize", "contextShift", "extraArgs", "llamaPort",
            "exposeLocalApi", "localApiKey",
            "autoStartEngine", "idleSleepMinutes", "closeAction", "autoCollapseCodeLines",
            "sendShortcut", "uiLang", "uiLayout", "historyRoundsLimit", "autoCompactContext", "enableWebSearch", "lastProjectDir",
            "sampling"
        };

        private static readonly HashSet<string> AllowedSamplingKeys = new HashSet<string>(StringComparer.Ordinal)
        {
            "temperature", "topP", "topK", "minP", "repeatPenalty", "presencePenalty",
            "frequencyPenalty", "dryMultiplier", "maxTokens", "seed", "stopSequences",
            "enableThinking", "thinkingLevel", "thinkingBudget", "reasoningBudget",
            "systemPrompt"
        };

        private static readonly HashSet<string> AllowedKvCacheTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "f32", "f16", "bf16", "q8_0", "q5_1", "q5_0", "q4_1", "q4_0", "iq4_nl"
        };

        private static readonly HashSet<string> AllowedThinkingLevels = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "off", "low", "medium", "high", "xhigh"
        };

        public static string GenerateLocalApiKey()
        {
            byte[] buf = new byte[24];
            using (var rng = new RNGCryptoServiceProvider()) rng.GetBytes(buf);
            return "lp-sk-" + BitConverter.ToString(buf).Replace("-", "").ToLowerInvariant();
        }

        private static string SanitizeLocalApiKey(string raw)
        {
            string s = (raw ?? "").Trim();
            if (s.Length >= 12 && s.Length <= 128 && Regex.IsMatch(s, @"^[\x21-\x7E]+$"))
            {
                return s;
            }
            return GenerateLocalApiKey();
        }

        public string RotateLocalApiKey()
        {
            lock (storeLock)
            {
                string next = GenerateLocalApiKey();
                Config["localApiKey"] = next;
                SaveJson(ConfigFile, Config);
                return next;
            }
        }

        private static readonly string[] ValidTelemetryCards = new string[]
        {
            "quota", "lastTurn", "speedChart", "gpuChart", "engineInfo"
        };

        private static readonly HashSet<string> AllowedSidebarPos = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "left", "right", "hidden" };
        private static readonly HashSet<string> AllowedInspectorPos = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "right", "left", "hidden" };
        private static readonly HashSet<string> AllowedHwMonitorPos = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "topbar", "bottom", "hidden" };
        private static readonly HashSet<string> AllowedEngineBadgePos = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "topbar-left", "topbar-right", "hidden" };
        private static readonly HashSet<string> AllowedQuotaPos = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "both", "composer", "inspector", "hidden" };
        private static readonly HashSet<string> AllowedSubbarMode = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "both", "hint", "hidden" };

        public static Dictionary<string, object> CreateDefaultUiLayout()
        {
            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "sidebarPos", "left" },
                { "inspectorPos", "right" },
                { "hwMonitorPos", "topbar" },
                { "engineBadgePos", "topbar-left" },
                { "quotaPos", "both" },
                { "subbarMode", "both" },
                { "hwShowVram", true },
                { "hwShowGpu", true },
                { "hwShowRam", true },
                { "hwShowKv", true },
                { "showTopThemeBtn", true },
                { "showTokenStatsNav", true },
                { "showModelHubNav", true },
                { "showStarterChips", true },
                { "showThinkToggle", true },
                { "showWebToggle", true },
                { "showMsgTelemetry", true },
                { "telemetryOrder", new List<object> { "quota", "lastTurn", "speedChart", "gpuChart", "engineInfo" } },
                {
                    "telemetryVisible", new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "quota", true },
                        { "lastTurn", true },
                        { "speedChart", true },
                        { "gpuChart", true },
                        { "engineInfo", true }
                    }
                }
            };
        }

        private static string PickAllowedEnum(Dictionary<string, object> src, string key, HashSet<string> allowed, string fallback)
        {
            if (src == null || !src.ContainsKey(key) || src[key] == null) return fallback;
            string v = src[key].ToString().Trim().ToLowerInvariant();
            return allowed.Contains(v) ? v : fallback;
        }

        private static Dictionary<string, object> SanitizeUiLayout(Dictionary<string, object> incoming)
        {
            var result = CreateDefaultUiLayout();
            if (incoming == null) return result;

            if (incoming.ContainsKey("sidebarPos")) result["sidebarPos"] = PickAllowedEnum(incoming, "sidebarPos", AllowedSidebarPos, "left");
            if (incoming.ContainsKey("inspectorPos")) result["inspectorPos"] = PickAllowedEnum(incoming, "inspectorPos", AllowedInspectorPos, "right");
            if (incoming.ContainsKey("hwMonitorPos")) result["hwMonitorPos"] = PickAllowedEnum(incoming, "hwMonitorPos", AllowedHwMonitorPos, "topbar");
            if (incoming.ContainsKey("engineBadgePos")) result["engineBadgePos"] = PickAllowedEnum(incoming, "engineBadgePos", AllowedEngineBadgePos, "topbar-left");
            if (incoming.ContainsKey("quotaPos")) result["quotaPos"] = PickAllowedEnum(incoming, "quotaPos", AllowedQuotaPos, "both");
            if (incoming.ContainsKey("subbarMode")) result["subbarMode"] = PickAllowedEnum(incoming, "subbarMode", AllowedSubbarMode, "both");

            string[] boolKeys = new string[]
            {
                "hwShowVram", "hwShowGpu", "hwShowRam", "hwShowKv",
                "showTopThemeBtn", "showTokenStatsNav", "showModelHubNav",
                "showStarterChips", "showThinkToggle", "showWebToggle", "showMsgTelemetry"
            };
            for (int i = 0; i < boolKeys.Length; i++)
            {
                string bk = boolKeys[i];
                if (incoming.ContainsKey(bk) && incoming[bk] != null)
                {
                    result[bk] = JsonHelper.GetBool(incoming, bk, true);
                }
            }

            if (incoming.ContainsKey("telemetryOrder"))
            {
                var rawList = JsonHelper.GetList(incoming, "telemetryOrder");
                var order = new List<object>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var validSet = new HashSet<string>(ValidTelemetryCards, StringComparer.Ordinal);
                if (rawList != null)
                {
                    for (int i = 0; i < rawList.Count; i++)
                    {
                        if (rawList[i] == null) continue;
                        string id = rawList[i].ToString().Trim();
                        if (validSet.Contains(id) && seen.Add(id)) order.Add(id);
                    }
                }
                for (int i = 0; i < ValidTelemetryCards.Length; i++)
                {
                    string id = ValidTelemetryCards[i];
                    if (seen.Add(id)) order.Add(id);
                }
                result["telemetryOrder"] = order;
            }

            if (incoming.ContainsKey("telemetryVisible"))
            {
                var visIn = JsonHelper.GetDict(incoming, "telemetryVisible");
                var visOut = new Dictionary<string, object>(StringComparer.Ordinal);
                for (int i = 0; i < ValidTelemetryCards.Length; i++)
                {
                    string id = ValidTelemetryCards[i];
                    visOut[id] = (visIn != null && visIn.ContainsKey(id)) ? JsonHelper.GetBool(visIn, id, true) : true;
                }
                result["telemetryVisible"] = visOut;
            }

            return result;
        }

        private static Dictionary<string, object> SanitizeConfigPatch(Dictionary<string, object> incoming)
        {
            var clean = new Dictionary<string, object>(StringComparer.Ordinal);
            if (incoming == null) return clean;

            foreach (var kv in incoming)
            {
                if (!AllowedTopLevelConfigKeys.Contains(kv.Key) || kv.Value == null) continue;

                if (kv.Key == "uiLayout")
                {
                    var layoutIn = kv.Value as Dictionary<string, object>;
                    if (layoutIn != null) clean["uiLayout"] = SanitizeUiLayout(layoutIn);
                    continue;
                }

                if (kv.Key == "sampling")
                {
                    var sampIn = kv.Value as Dictionary<string, object>;
                    if (sampIn == null) continue;
                    var sampClean = new Dictionary<string, object>(StringComparer.Ordinal);
                    foreach (var skv in sampIn)
                    {
                        if (!AllowedSamplingKeys.Contains(skv.Key) || skv.Value == null) continue;
                        if (skv.Key == "thinkingLevel")
                        {
                            string lvl = skv.Value.ToString().Trim().ToLowerInvariant();
                            if (AllowedThinkingLevels.Contains(lvl)) sampClean[skv.Key] = lvl;
                        }
                        else if (skv.Key == "maxTokens")
                        {
                            int v = JsonHelper.GetInt(sampIn, skv.Key, 32768);
                            sampClean[skv.Key] = Math.Max(64, v);
                        }
                        else if (skv.Key == "topK")
                        {
                            int v = JsonHelper.GetInt(sampIn, skv.Key, 20);
                            sampClean[skv.Key] = Math.Max(0, v);
                        }
                        else if (skv.Key == "seed")
                        {
                            int v = JsonHelper.GetInt(sampIn, skv.Key, -1);
                            sampClean[skv.Key] = v < -1 ? -1 : v;
                        }
                        else if (skv.Key == "thinkingBudget" || skv.Key == "reasoningBudget")
                        {
                            int v = JsonHelper.GetInt(sampIn, skv.Key, 0);
                            sampClean[skv.Key] = Math.Max(0, v);
                        }
                        else
                        {
                            sampClean[skv.Key] = JsonHelper.CloneValue(skv.Value);
                        }
                    }
                    if (sampClean.Count > 0) clean["sampling"] = sampClean;
                    continue;
                }

                switch (kv.Key)
                {
                    case "llamaPort":
                        {
                            int port = JsonHelper.GetInt(incoming, kv.Key, 8088);
                            clean[kv.Key] = (port >= 1024 && port <= 65535) ? port : 8088;
                            break;
                        }
                    case "ctxSize":
                        clean[kv.Key] = Math.Max(512, JsonHelper.GetInt(incoming, kv.Key, 65536));
                        break;
                    case "batchSize":
                        clean[kv.Key] = Math.Max(64, JsonHelper.GetInt(incoming, kv.Key, 2048));
                        break;
                    case "ubatchSize":
                        clean[kv.Key] = Math.Max(64, JsonHelper.GetInt(incoming, kv.Key, 512));
                        break;
                    case "threads":
                        clean[kv.Key] = Math.Max(1, JsonHelper.GetInt(incoming, kv.Key, 8));
                        break;
                    case "threadsBatch":
                        clean[kv.Key] = Math.Max(0, JsonHelper.GetInt(incoming, kv.Key, 0));
                        break;
                    case "fitMode":
                        {
                            string fm = kv.Value.ToString().Trim().ToLowerInvariant();
                            clean[kv.Key] = (fm == "manual") ? "manual" : "auto";
                            break;
                        }
                    case "fitTargetMiB":
                        clean[kv.Key] = Math.Max(0, JsonHelper.GetInt(incoming, kv.Key, 1024));
                        break;
                    case "nGpuLayers":
                        {
                            string ngl = kv.Value.ToString().Trim().ToLowerInvariant();
                            if (ngl == "all" || ngl == "auto" || Regex.IsMatch(ngl, @"^\d+$"))
                                clean[kv.Key] = ngl;
                            else
                                clean[kv.Key] = "all";
                            break;
                        }
                    case "nCpuMoe":
                        clean[kv.Key] = Math.Max(-1, JsonHelper.GetInt(incoming, kv.Key, -1));
                        break;
                    case "moeCacheMiB":
                        clean[kv.Key] = Math.Max(0, JsonHelper.GetInt(incoming, kv.Key, 0));
                        break;
                    case "cacheTypeK":
                    case "cacheTypeV":
                        {
                            string ct = kv.Value.ToString().Trim().ToLowerInvariant();
                            clean[kv.Key] = AllowedKvCacheTypes.Contains(ct) ? ct : "q8_0";
                            break;
                        }
                    case "mtpDraftMax":
                        {
                            int dm = JsonHelper.GetInt(incoming, kv.Key, 1);
                            clean[kv.Key] = Math.Max(1, Math.Min(16, dm));
                            break;
                        }
                    case "idleSleepMinutes":
                        clean[kv.Key] = Math.Max(0, JsonHelper.GetInt(incoming, kv.Key, 10));
                        break;
                    case "autoCollapseCodeLines":
                        clean[kv.Key] = Math.Max(0, JsonHelper.GetInt(incoming, kv.Key, 18));
                        break;
                    case "historyRoundsLimit":
                        clean[kv.Key] = Math.Max(0, JsonHelper.GetInt(incoming, kv.Key, 0));
                        break;
                    case "closeAction":
                        {
                            string ca = kv.Value.ToString().Trim().ToLowerInvariant();
                            clean[kv.Key] = (ca == "tray") ? "tray" : "exit";
                            break;
                        }
                    case "sendShortcut":
                        {
                            string sc = kv.Value.ToString().Trim().ToLowerInvariant();
                            clean[kv.Key] = (sc == "shift_enter") ? "shift_enter" : "enter";
                            break;
                        }
                    case "uiLang":
                        {
                            string lang = kv.Value.ToString().Trim().ToLowerInvariant();
                            clean[kv.Key] = (lang == "en") ? "en" : "zh";
                            break;
                        }
                    case "localApiKey":
                        {
                            string k = kv.Value.ToString().Trim();
                            if (string.IsNullOrEmpty(k)) clean[kv.Key] = "";
                            else clean[kv.Key] = SanitizeLocalApiKey(k);
                            break;
                        }
                    default:
                        clean[kv.Key] = JsonHelper.CloneValue(kv.Value);
                        break;
                }
            }
            return clean;
        }

        private Dictionary<string, object> TryReadConfigFile(string path)
        {
            if (!File.Exists(path)) return null;
            string raw = File.ReadAllText(path, Encoding.UTF8);
            return JsonHelper.DeserializeDict(raw);
        }

        private Dictionary<string, object> LoadConfig(string appDir, out bool recoveredFromBackup)
        {
            recoveredFromBackup = false;
            var defaults = CreateDefaultConfig();
            try
            {
                var parsed = TryReadConfigFile(ConfigFile);
                if (parsed != null) return JsonHelper.DeepMergeDefaults(defaults, parsed);
            }
            catch { }

            try
            {
                var bakParsed = TryReadConfigFile(ConfigFile + ".bak");
                if (bakParsed != null)
                {
                    recoveredFromBackup = true;
                    return JsonHelper.DeepMergeDefaults(defaults, bakParsed);
                }
            }
            catch { }

            // Fresh installation without pre-existing config.json: adapt paths to this PC cleanly
            if (!File.Exists(@"D:\LLM\llama-cpp\llama-server.exe"))
            {
                defaults["llamaDir"] = Path.Combine(appDir, "llama-cpp");
            }
            if (!Directory.Exists(@"D:\LLM\models"))
            {
                defaults["modelsRoot"] = Path.Combine(appDir, "models");
                defaults["modelPath"] = "";
                defaults["mmprojPath"] = "";
                defaults["modelAlias"] = "未选择模型";
            }
            return defaults;
        }

        private List<object> TryReadChatsFile(string path)
        {
            if (!File.Exists(path)) return null;
            string raw = File.ReadAllText(path, Encoding.UTF8);
            var obj = JsonHelper.Deserialize(raw);
            var arr = obj as object[];
            if (arr != null) return new List<object>(arr);
            var list = obj as List<object>;
            if (list != null) return list;
            return null;
        }

        private List<object> LoadChats()
        {
            try
            {
                var primary = TryReadChatsFile(ChatsFile);
                if (primary != null) return primary;
            }
            catch { }

            try
            {
                var backup = TryReadChatsFile(ChatsFile + ".bak");
                if (backup != null) return backup;
            }
            catch { }

            return new List<object>();
        }

        private static void SaveJsonWithoutOverwritingBak(string filePath, object data)
        {
            string json = JsonHelper.Serialize(data);
            string tmp = filePath + ".tmp";
            var utf8NoBom = new UTF8Encoding(false);
            string dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(tmp, json, utf8NoBom);
            if (File.Exists(filePath)) File.Delete(filePath);
            File.Move(tmp, filePath);
        }

        public static void SaveJson(string filePath, object data)
        {
            string json = JsonHelper.Serialize(data);
            string tmp = filePath + ".tmp";
            string bak = filePath + ".bak";
            var utf8NoBom = new UTF8Encoding(false);
            try
            {
                string dir = Path.GetDirectoryName(filePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(tmp, json, utf8NoBom);
                if (File.Exists(filePath))
                {
                    try
                    {
                        File.Replace(tmp, filePath, bak, true);
                    }
                    catch
                    {
                        File.Delete(filePath);
                        File.Move(tmp, filePath);
                    }
                }
                else
                {
                    File.Move(tmp, filePath);
                }
            }
            catch
            {
                try { File.WriteAllText(filePath, json, utf8NoBom); } catch { }
            }
        }

        public Dictionary<string, object> GetConfigSnapshot()
        {
            lock (storeLock) return JsonHelper.CloneDict(Config);
        }

        private static readonly string[] PerModelEngineKeys = new[]
        {
            "enableVision", "ctxSize", "fitMode", "fitTargetMiB", "nGpuLayers",
            "nCpuMoe", "moeCacheMiB", "kvOffload", "threads", "threadsBatch",
            "flashAttn", "cacheTypeK", "cacheTypeV", "enableMtp", "mtpDraftMax",
            "batchSize", "ubatchSize", "contextShift", "extraArgs", "historyRoundsLimit", "autoCompactContext"
        };

        public static string NormalizeModelKey(string modelPath)
        {
            if (string.IsNullOrWhiteSpace(modelPath)) return "";
            try { return Path.GetFullPath(modelPath.Trim()).ToLowerInvariant(); }
            catch { return modelPath.Trim().ToLowerInvariant(); }
        }

        private static Dictionary<string, object> EnsureModelProfilesDict(Dictionary<string, object> cfg)
        {
            var mp = JsonHelper.GetDict(cfg, "modelProfiles");
            if (mp == null)
            {
                mp = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                cfg["modelProfiles"] = mp;
            }
            return mp;
        }

        private static Dictionary<string, object> SnapshotPerModelConfig(Dictionary<string, object> cfg)
        {
            var prof = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (string k in PerModelEngineKeys)
            {
                if (cfg.ContainsKey(k)) prof[k] = JsonHelper.CloneValue(cfg[k]);
            }
            var samp = JsonHelper.GetDict(cfg, "sampling");
            if (samp != null) prof["sampling"] = JsonHelper.CloneDict(samp);
            return prof;
        }

        private static void ApplyPerModelProfile(Dictionary<string, object> cfg, Dictionary<string, object> profile, string scope = "all")
        {
            if (profile == null) return;
            if (scope == "all" || scope == "engine")
            {
                foreach (string k in PerModelEngineKeys)
                {
                    if (profile.ContainsKey(k)) cfg[k] = JsonHelper.CloneValue(profile[k]);
                }
            }
            if (scope == "all" || scope == "sampling")
            {
                var pSamp = JsonHelper.GetDict(profile, "sampling");
                if (pSamp != null)
                {
                    var curSamp = JsonHelper.GetDict(cfg, "sampling") ?? new Dictionary<string, object>(StringComparer.Ordinal);
                    cfg["sampling"] = JsonHelper.DeepMergeDefaults(curSamp, pSamp);
                }
            }
        }

        public static Dictionary<string, object> BuildRecommendedModelProfile(string modelPath, string mmprojPath, int gpuVramMiB, int cpuPhysicalCores, out string summary)
        {
            var meta = SystemAndFiles.ReadGgufMetadata(modelPath);
            string archLow = (meta.Arch ?? "").ToLowerInvariant();
            string nameLow = ((meta.Name ?? "") + " " + Path.GetFileName(modelPath ?? "")).ToLowerInvariant();

            int physCores = Math.Max(4, cpuPhysicalCores > 0 ? cpuPhysicalCores : Math.Max(4, Environment.ProcessorCount / 2));
            double vramGiB = gpuVramMiB > 0 ? (gpuVramMiB / 1024.0) : 16.0;
            double modelGiB = meta.TotalModelBytes > 0 ? (meta.TotalModelBytes / (1024.0 * 1024.0 * 1024.0)) : 0.0;
            bool hasMmproj = !string.IsNullOrEmpty(mmprojPath) && File.Exists(mmprojPath);
            double mmprojGiB = hasMmproj ? (new FileInfo(mmprojPath).Length / (1024.0 * 1024.0 * 1024.0)) : 0.0;
            // Reserve ~1.35 GiB for Windows desktop + WebView2 overhead
            double usableVramGiB = Math.Max(0.0, vramGiB - 1.35);
            double headroomTextGiB = usableVramGiB - modelGiB;
            double headroomGiB = usableVramGiB - modelGiB - mmprojGiB;

            bool isMoE = meta.ExpertCount > 0 || nameLow.Contains("-a3b") || nameLow.Contains("-a4b") || nameLow.Contains("moe");
            bool isDeltaNetMoE = isMoE && (archLow.Contains("qwen4") || nameLow.Contains("qwen4") || archLow.Contains("qwen35") || archLow.Contains("jamba") || archLow.Contains("mamba"));
            int nativeCtx = meta.ContextLength > 0 ? meta.ContextLength : 131072;

            // Smart VRAM & architecture aware context recommendation (strictly separates Dense vs MoE)
            int recCtx;
            if (isDeltaNetMoE)
            {
                // Qwen4 / DeltaNet hybrid MoE: ultra-small KV growth, scales great on 16GB+ VRAM
                if (vramGiB >= 15.0 && nativeCtx >= 393216) recCtx = 393216;
                else if (vramGiB >= 15.0) recCtx = Math.Min(nativeCtx, 262144);
                else if (vramGiB >= 10.0) recCtx = Math.Min(nativeCtx, 131072);
                else recCtx = Math.Min(nativeCtx, 65536);
            }
            else if (isMoE && meta.IsHybridKv)
            {
                // SWA MoE (e.g. Gemma 4 5:1 SWA): keep 100% GPU fit with generous context
                if (headroomTextGiB >= 5.0) recCtx = Math.Min(nativeCtx, 262144);
                else if (headroomTextGiB >= 2.2) recCtx = Math.Min(nativeCtx, 131072);
                else if (headroomTextGiB >= 1.2) recCtx = Math.Min(nativeCtx, 65536);
                else recCtx = Math.Min(nativeCtx, 32768);
            }
            else if (!isMoE && meta.IsHybridKv)
            {
                // SWA Dense (e.g. Muse-Glimmer / Gemma 3 / Mistral SWA): must stay 100% in VRAM to avoid 10x decode slowdown
                if (headroomTextGiB >= 6.0) recCtx = Math.Min(nativeCtx, 131072);
                else if (headroomTextGiB >= 3.5) recCtx = Math.Min(nativeCtx, 65536);
                else if (headroomTextGiB >= 2.6) recCtx = Math.Min(nativeCtx, 32768);
                else if (headroomTextGiB >= 1.2) recCtx = Math.Min(nativeCtx, 16384);
                else recCtx = Math.Min(nativeCtx, 8192);
            }
            else
            {
                // Standard full-attention Dense or non-hybrid MoE
                if (headroomTextGiB >= 8.0) recCtx = Math.Min(nativeCtx, 131072);
                else if (headroomTextGiB >= 4.5) recCtx = Math.Min(nativeCtx, 65536);
                else if (headroomTextGiB >= 2.2) recCtx = Math.Min(nativeCtx, 32768);
                else if (headroomTextGiB >= 1.0) recCtx = Math.Min(nativeCtx, 16384);
                else recCtx = Math.Min(nativeCtx, 8192);
            }
            recCtx = Math.Max(4096, recCtx);

            string recCacheV = (!isMoE && headroomTextGiB < 2.6) ? "q4_0" : "q8_0";
            int recFitTarget = (!isMoE && headroomTextGiB < 2.6) ? 256 : ((!isMoE && headroomTextGiB < 3.5) ? 512 : (vramGiB >= 14.0 ? 768 : 512));
            int recMaxTok = Math.Min(32768, Math.Max(4096, (recCtx / 4 / 1024) * 1024));

            // Family-accurate official sampling defaults
            double temp = 0.7, topP = 0.9, minP = 0.05, repPen = 1.05;
            int topK = 40;
            string familyLabel = "通用模型";

            if (archLow.Contains("gemma4") || nameLow.Contains("gemma-4") || nameLow.Contains("gemma4"))
            {
                familyLabel = "Gemma 4";
                temp = 0.8; topP = 0.92; topK = 64; minP = 0.03; repPen = 1.05;
            }
            else if (archLow.Contains("qwen4") || nameLow.Contains("qwen4") || archLow.Contains("qwen3") || nameLow.Contains("qwen3"))
            {
                familyLabel = archLow.Contains("qwen4") || nameLow.Contains("qwen4") ? "Qwen 4" : "Qwen 3";
                temp = 1.0; topP = 0.95; topK = 20; minP = 0.0; repPen = 1.0;
            }
            else if (archLow.Contains("deepseek") || nameLow.Contains("deepseek"))
            {
                familyLabel = "DeepSeek";
                temp = 0.6; topP = 0.95; topK = 40; minP = 0.0; repPen = 1.0;
            }
            else if (archLow.Contains("gptoss") || nameLow.Contains("gpt-oss"))
            {
                familyLabel = "GPT-OSS";
                temp = 1.0; topP = 1.0; topK = 0; minP = 0.0; repPen = 1.0;
            }
            else if (nameLow.Contains("mistral") || nameLow.Contains("llama"))
            {
                familyLabel = nameLow.Contains("mistral") ? "Mistral" : "Llama";
                temp = 0.7; topP = 0.9; topK = 40; minP = 0.05; repPen = 1.05;
            }

            bool thinkOn = meta.HasThinkingTemplate || familyLabel == "Qwen 4" || familyLabel == "Gemma 4" || familyLabel == "DeepSeek" || familyLabel == "GPT-OSS";
            string thinkLvl = thinkOn ? "medium" : "off";

            summary = string.Format(
                "{0} ({1}{2} · 上下文 {3}K · MTP {4})",
                familyLabel,
                isMoE ? "MoE" : "Dense",
                meta.IsHybridKv ? "+混合KV" : "",
                recCtx / 1024,
                meta.HasMtp ? "开" : "关"
            );

            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "enableVision", hasMmproj },
                { "ctxSize", recCtx },
                { "fitMode", "auto" },
                { "fitTargetMiB", recFitTarget },
                { "nGpuLayers", "all" },
                { "nCpuMoe", -1 },
                { "moeCacheMiB", 0 },
                { "kvOffload", true },
                { "threads", physCores },
                { "threadsBatch", physCores },
                { "flashAttn", true },
                { "cacheTypeK", "q8_0" },
                { "cacheTypeV", recCacheV },
                { "enableMtp", meta.HasMtp },
                { "mtpDraftMax", 1 },
                { "batchSize", 2048 },
                { "ubatchSize", 512 },
                { "contextShift", true },
                { "extraArgs", "" },
                { "historyRoundsLimit", 0 },
                { "autoCompactContext", true },
                {
                    "sampling", new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "temperature", temp },
                        { "topP", topP },
                        { "topK", topK },
                        { "minP", minP },
                        { "repeatPenalty", repPen },
                        { "presencePenalty", 0.0 },
                        { "frequencyPenalty", 0.0 },
                        { "dryMultiplier", 0.0 },
                        { "maxTokens", recMaxTok },
                        { "seed", -1 },
                        { "stopSequences", "" },
                        { "enableThinking", thinkOn },
                        { "thinkingLevel", thinkLvl },
                        { "thinkingBudget", 6144 },
                        { "systemPrompt", "" }
                    }
                }
            };
        }

        public void UpdateConfig(Dictionary<string, object> incoming)
        {
            var sanitized = SanitizeConfigPatch(incoming);
            lock (storeLock)
            {
                Config = JsonHelper.DeepMergeDefaults(Config, sanitized);
                if (JsonHelper.GetBool(Config, "exposeLocalApi", false) && string.IsNullOrWhiteSpace(JsonHelper.GetStr(Config, "localApiKey")))
                {
                    Config["localApiKey"] = GenerateLocalApiKey();
                }
                string curKey = NormalizeModelKey(JsonHelper.GetStr(Config, "modelPath"));
                if (!string.IsNullOrEmpty(curKey))
                {
                    var profiles = EnsureModelProfilesDict(Config);
                    profiles[curKey] = SnapshotPerModelConfig(Config);
                }
                SaveJson(ConfigFile, Config);
            }
        }

        public void SelectModelWithProfile(string modelPath, string modelAlias, string mmprojPath, int gpuVramMiB, int cpuPhysicalCores, out bool createdDefault, out string summary)
        {
            createdDefault = false;
            summary = "";
            lock (storeLock)
            {
                var profiles = EnsureModelProfilesDict(Config);
                string oldKey = NormalizeModelKey(JsonHelper.GetStr(Config, "modelPath"));
                if (!string.IsNullOrEmpty(oldKey))
                {
                    profiles[oldKey] = SnapshotPerModelConfig(Config);
                }

                Config["modelPath"] = modelPath ?? "";
                Config["modelAlias"] = string.IsNullOrEmpty(modelAlias) ? Path.GetFileNameWithoutExtension(modelPath ?? "") : modelAlias;
                if (mmprojPath != null) Config["mmprojPath"] = mmprojPath;

                string newKey = NormalizeModelKey(modelPath);
                if (!string.IsNullOrEmpty(newKey))
                {
                    var existing = JsonHelper.GetDict(profiles, newKey);
                    if (existing != null)
                    {
                        ApplyPerModelProfile(Config, existing, "all");
                        summary = string.Format("已载入专属配置 ({0}K)", JsonHelper.GetInt(Config, "ctxSize", 65536) / 1024);
                    }
                    else
                    {
                        string recSummary;
                        var rec = BuildRecommendedModelProfile(modelPath, mmprojPath ?? JsonHelper.GetStr(Config, "mmprojPath"), gpuVramMiB, cpuPhysicalCores, out recSummary);
                        ApplyPerModelProfile(Config, rec, "all");
                        profiles[newKey] = SnapshotPerModelConfig(Config);
                        createdDefault = true;
                        summary = "首次切换 · 已智能适配 " + recSummary;
                    }
                }
                SaveJson(ConfigFile, Config);
            }
        }

        public void ResetCurrentModelProfile(string scope, int gpuVramMiB, int cpuPhysicalCores, out string summary)
        {
            summary = "";
            lock (storeLock)
            {
                string mp = JsonHelper.GetStr(Config, "modelPath");
                string mm = JsonHelper.GetStr(Config, "mmprojPath");
                var rec = BuildRecommendedModelProfile(mp, mm, gpuVramMiB, cpuPhysicalCores, out summary);
                ApplyPerModelProfile(Config, rec, string.IsNullOrEmpty(scope) ? "all" : scope);
                string curKey = NormalizeModelKey(mp);
                if (!string.IsNullOrEmpty(curKey))
                {
                    var profiles = EnsureModelProfilesDict(Config);
                    profiles[curKey] = SnapshotPerModelConfig(Config);
                }
                SaveJson(ConfigFile, Config);
            }
        }

        public void SetConfigKey(string key, object val)
        {
            lock (storeLock)
            {
                Config[key] = val;
                SaveJson(ConfigFile, Config);
            }
        }

        public List<object> GetChatsSnapshot()
        {
            lock (storeLock)
            {
                var copy = new List<object>(Chats.Count);
                foreach (var c in Chats) copy.Add(JsonHelper.CloneValue(c));
                return copy;
            }
        }

        public void ReplaceChats(List<object> newChats)
        {
            lock (storeLock)
            {
                Chats = newChats ?? new List<object>();
                SaveJson(ChatsFile, Chats);
            }
        }

        public void ResetChatBaseMessages(string chatId, List<object> baseMessages)
        {
            if (string.IsNullOrEmpty(chatId) || baseMessages == null) return;
            lock (storeLock)
            {
                foreach (var item in Chats)
                {
                    var d = item as Dictionary<string, object>;
                    if (d != null && JsonHelper.GetStr(d, "id") == chatId)
                    {
                        d["messages"] = baseMessages;
                        break;
                    }
                }
            }
        }

        public void UpsertChatTurn(string chatId, string chatTitle, Dictionary<string, object> userMsg, Dictionary<string, object> assistantMsg)
        {
            if (string.IsNullOrEmpty(chatId)) return;
            lock (storeLock)
            {
                Dictionary<string, object> chat = null;
                foreach (var item in Chats)
                {
                    var d = item as Dictionary<string, object>;
                    if (d != null && JsonHelper.GetStr(d, "id") == chatId)
                    {
                        chat = d;
                        break;
                    }
                }

                if (chat == null)
                {
                    string fallbackTitle = "新对话";
                    string uText = userMsg != null ? JsonHelper.GetStr(userMsg, "text") : "";
                    if (!string.IsNullOrEmpty(uText))
                    {
                        fallbackTitle = uText.Length > 24 ? uText.Substring(0, 24) : uText;
                    }
                    chat = new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        { "id", chatId },
                        { "title", !string.IsNullOrEmpty(chatTitle) ? chatTitle : fallbackTitle },
                        { "createdAt", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() },
                        { "messages", new List<object>() }
                    };
                    Chats.Insert(0, chat);
                }

                var msgs = JsonHelper.GetList(chat, "messages");
                if (msgs == null)
                {
                    msgs = new List<object>();
                    chat["messages"] = msgs;
                }

                if (userMsg != null)
                {
                    var last = msgs.Count > 0 ? msgs[msgs.Count - 1] as Dictionary<string, object> : null;
                    if (last == null || JsonHelper.GetStr(last, "role") != "user" || JsonHelper.GetStr(last, "text") != JsonHelper.GetStr(userMsg, "text"))
                    {
                        msgs.Add(JsonHelper.CloneDict(userMsg));
                    }
                }

                if (assistantMsg != null)
                {
                    string pendingId = JsonHelper.GetStr(assistantMsg, "_pendingId");
                    var last = msgs.Count > 0 ? msgs[msgs.Count - 1] as Dictionary<string, object> : null;
                    var clean = JsonHelper.CloneDict(assistantMsg);
                    clean.Remove("_pendingId");
                    if (last != null && JsonHelper.GetStr(last, "role") == "assistant" && !string.IsNullOrEmpty(pendingId) && JsonHelper.GetStr(last, "_pendingId") == pendingId)
                    {
                        msgs[msgs.Count - 1] = clean;
                    }
                    else
                    {
                        msgs.Add(clean);
                    }
                }

                chat["messages"] = msgs;
                SaveJson(ChatsFile, Chats);
            }
        }
    }
}
