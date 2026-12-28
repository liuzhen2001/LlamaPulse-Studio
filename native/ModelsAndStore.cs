using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
#if !NET
using System.Web.Script.Serialization;
#else
using System.Text.Encodings.Web;
using System.Text.Json;
#endif

namespace LlamaPulseNative
{
    internal static class JsonHelper
    {
#if !NET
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
#else
        private static readonly JsonSerializerOptions SerializerOpts = new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            MaxDepth = 256
        };

        public static string Serialize(object obj)
        {
            return JsonSerializer.Serialize(obj, SerializerOpts);
        }

        public static object Deserialize(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            using (var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 256 }))
            {
                return ConvertJsonElement(doc.RootElement);
            }
        }

        private static object ConvertJsonElement(JsonElement el)
        {
            switch (el.ValueKind)
            {
                case JsonValueKind.Object:
                    {
                        var dict = new Dictionary<string, object>(StringComparer.Ordinal);
                        foreach (var prop in el.EnumerateObject())
                        {
                            dict[prop.Name] = ConvertJsonElement(prop.Value);
                        }
                        return dict;
                    }
                case JsonValueKind.Array:
                    {
                        var list = new List<object>();
                        foreach (var item in el.EnumerateArray())
                        {
                            list.Add(ConvertJsonElement(item));
                        }
                        return list.ToArray();
                    }
                case JsonValueKind.String:
                    return el.GetString();
                case JsonValueKind.Number:
                    long lv;
                    if (el.TryGetInt64(out lv))
                    {
                        if (lv >= int.MinValue && lv <= int.MaxValue) return (int)lv;
                        return lv;
                    }
                    return el.GetDouble();
                case JsonValueKind.True:
                    return true;
                case JsonValueKind.False:
                    return false;
                default:
                    return null;
            }
        }
#endif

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

        public bool ConfigResetFromCorrupt { get; private set; }

        public static string ResolveBaseDataDir(string appDir)
        {
#if MACOS
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(home))
            {
                return Path.Combine(home, "Library", "Application Support", "LlamaPulse");
            }
#endif
            return appDir;
        }

        public AppStore(string appDir)
        {
            DataDir = Path.Combine(ResolveBaseDataDir(appDir), "data");
            Directory.CreateDirectory(DataDir);
            ConfigFile = Path.Combine(DataDir, "config.json");
            ChatsFile = Path.Combine(DataDir, "chats.json");

            bool recoveredFromBackup;
            bool resetFromCorrupt;
            Config = LoadConfig(appDir, out recoveredFromBackup, out resetFromCorrupt);
            if (resetFromCorrupt)
            {
                ConfigResetFromCorrupt = true;
                string ts = DateTime.Now.ToString("yyyyMMddHHmmss");
                try
                {
                    if (File.Exists(ConfigFile))
                    {
                        File.Move(ConfigFile, ConfigFile + ".corrupt." + ts);
                    }
                }
                catch { }
                try
                {
                    string bakFile = ConfigFile + ".bak";
                    if (File.Exists(bakFile))
                    {
                        File.Move(bakFile, bakFile + ".corrupt." + ts);
                    }
                }
                catch { }
                SaveJsonWithoutOverwritingBak(ConfigFile, Config);
            }
            else if (recoveredFromBackup)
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
            bool chatsRecoveredFromBackup;
            Chats = LoadChats(out chatsRecoveredFromBackup);
            if (chatsRecoveredFromBackup)
            {
                // Preserve intact chats.json.bak instead of overwriting it with the corrupt primary file
                try
                {
                    if (File.Exists(ChatsFile))
                    {
                        string corruptCopy = ChatsFile + ".corrupt";
                        if (File.Exists(corruptCopy)) File.Delete(corruptCopy);
                        File.Move(ChatsFile, corruptCopy);
                    }
                    SaveJsonWithoutOverwritingBak(ChatsFile, Chats);
                }
                catch { }
            }
        }

        public static List<object> CreateDefaultPromptPresets()
        {
            return new List<object>
            {
                new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "id", "default" },
                    { "name", "默认助手" },
                    { "prompt", "" },
                    { "builtin", true }
                },
                new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "id", "code_review" },
                    { "name", "代码审查专家" },
                    { "prompt", "你是一名资深软件工程师。请以结构化、务实的方式审查代码：优先指出真实 Bug、安全隐患、并发/边界条件问题与性能瓶颈，给出最小可落地的修复代码；不要吹毛求疵或泛泛而谈。" },
                    { "builtin", true }
                },
                new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "id", "translator" },
                    { "name", "精准中英互译" },
                    { "prompt", "你是专业技术与日常双语译员。若输入为中文则译为地道自然的英文；若为英文则译为流畅准确的简体中文。保留代码块、标识符、命令、专有名词及 Markdown 格式，不要额外解释。" },
                    { "builtin", true }
                },
                new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "id", "concise" },
                    { "name", "极简直答" },
                    { "prompt", "请用尽量简洁、直接的语言回答问题：先给结论，必要时用简短要点补充关键细节，去掉寒暄和废话。" },
                    { "builtin", true }
                },
                new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "id", "tech_writer" },
                    { "name", "技术文档总结" },
                    { "prompt", "请将提供的材料整理为清晰、易读的技术文档或摘要：按核心结论、关键变更/机制、使用方法与注意事项分节输出，语言克制准确。" },
                    { "builtin", true }
                },
                new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "id", "tutor" },
                    { "name", "逻辑拆解导师" },
                    { "prompt", "请作为耐心且严谨的导师，用循序渐进的方式拆解复杂概念或难题：先用生活化类比建立直觉，再给出准确原理、步骤推导与常见误区。" },
                    { "builtin", true }
                }
            };
        }

        private static List<object> SanitizePromptPresets(IList incoming)
        {
            var result = new List<object>();
            var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            result.Add(new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "id", "default" },
                { "name", "默认助手" },
                { "prompt", "" },
                { "builtin", true }
            });
            seenIds.Add("default");

            if (incoming == null) return result;
            for (int i = 0; i < incoming.Count && result.Count < 50; i++)
            {
                var d = incoming[i] as Dictionary<string, object>;
                if (d == null) continue;
                string id = JsonHelper.GetStr(d, "id", "").Trim();
                if (id.Length > 64) id = id.Substring(0, 64);
                if (string.Equals(id, "default", StringComparison.OrdinalIgnoreCase)) continue;
                if (string.IsNullOrEmpty(id))
                {
                    id = "preset_" + Guid.NewGuid().ToString("N").Substring(0, 8);
                }
                if (!seenIds.Add(id)) continue;

                string name = JsonHelper.GetStr(d, "name", "").Trim();
                if (string.IsNullOrEmpty(name)) continue;
                if (name.Length > 60) name = name.Substring(0, 60);

                string prompt = JsonHelper.GetStr(d, "prompt", "");
                if (prompt.Length > 8000) prompt = prompt.Substring(0, 8000);

                bool builtin = JsonHelper.GetBool(d, "builtin", false);
                result.Add(new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "id", id },
                    { "name", name },
                    { "prompt", prompt },
                    { "builtin", builtin }
                });
            }
            return result;
        }

        public static Dictionary<string, object> CreateDefaultConfig()
        {
            return new Dictionary<string, object>(StringComparer.Ordinal)
            {
                { "llamaDir", @"D:\LLM\llama-cpp" },
                { "basaltDir", @"D:\LLM\basalt" },
                { "basaltKvType", "int8" },
                { "basaltVisionMode", "dynamic" },
                { "basaltSpecTokens", -1 },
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
                { "exposeLanApi", false },
                { "localApiKey", "" },
                { "engineMode", "local" },
                { "remoteBaseUrl", "" },
                { "remoteApiKey", "" },
                { "remoteModel", "" },
                { "remoteCtxSize", 65536 },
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
                { "electricityRate", 0.60 },
                { "activePromptPresetId", "default" },
                { "promptPresets", CreateDefaultPromptPresets() },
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
            "llamaDir", "basaltDir", "basaltKvType", "basaltVisionMode", "basaltSpecTokens", "modelsRoot", "modelPath", "mmprojPath", "modelAlias",
            "enableVision", "ctxSize", "fitMode", "fitTargetMiB", "nGpuLayers",
            "nCpuMoe", "moeCacheMiB", "kvOffload", "threads", "threadsBatch",
            "flashAttn", "cacheTypeK", "cacheTypeV", "enableMtp", "mtpDraftMax",
            "batchSize", "ubatchSize", "contextShift", "extraArgs", "llamaPort",
            "exposeLocalApi", "exposeLanApi", "localApiKey",
            "engineMode", "remoteBaseUrl", "remoteApiKey", "remoteModel", "remoteCtxSize",
            "autoStartEngine", "idleSleepMinutes", "closeAction", "autoCollapseCodeLines",
            "sendShortcut", "uiLang", "uiLayout", "historyRoundsLimit", "autoCompactContext", "enableWebSearch", "lastProjectDir",
            "electricityRate", "activePromptPresetId", "promptPresets",
            "sampling"
        };

        private static readonly HashSet<string> AllowedSamplingKeys = new HashSet<string>(StringComparer.Ordinal)
        {
            "temperature", "topP", "topK", "minP", "repeatPenalty", "presencePenalty",
            "frequencyPenalty", "dryMultiplier", "maxTokens", "seed", "stopSequences",
            "enableThinking", "thinkingLevel", "thinkingBudget", "reasoningBudget",
            "systemPrompt"
        };

        private static readonly HashSet<string> AllowedBasaltKvTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "fp16", "int8", "nvfp4", "fp8", "k8v4", "k8v5"
        };

        private static readonly HashSet<string> AllowedBasaltVisionModes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "off", "dynamic", "cpu", "0"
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
                    case "basaltKvType":
                        {
                            string bkv = kv.Value.ToString().Trim().ToLowerInvariant();
                            clean[kv.Key] = AllowedBasaltKvTypes.Contains(bkv) ? bkv : "int8";
                            break;
                        }
                    case "basaltVisionMode":
                        {
                            string bvm = kv.Value.ToString().Trim().ToLowerInvariant();
                            clean[kv.Key] = AllowedBasaltVisionModes.Contains(bvm) ? bvm : "dynamic";
                            break;
                        }
                    case "basaltSpecTokens":
                        {
                            int bspec = JsonHelper.GetInt(incoming, kv.Key, -1);
                            if (bspec < -1) bspec = -1;
                            if (bspec > 16) bspec = 16;
                            clean[kv.Key] = bspec;
                            break;
                        }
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
                    case "electricityRate":
                        {
                            double rate = JsonHelper.GetDouble(incoming, kv.Key, 0.60);
                            if (double.IsNaN(rate) || double.IsInfinity(rate)) rate = 0.60;
                            rate = Math.Max(0.01, Math.Min(50.0, rate));
                            clean[kv.Key] = Math.Round(rate, 3);
                            break;
                        }
                    case "activePromptPresetId":
                        {
                            string pid = kv.Value.ToString().Trim();
                            if (pid.Length > 64) pid = pid.Substring(0, 64);
                            clean[kv.Key] = string.IsNullOrEmpty(pid) ? "default" : pid;
                            break;
                        }
                    case "promptPresets":
                        {
                            var listIn = kv.Value as IList;
                            if (listIn != null) clean[kv.Key] = SanitizePromptPresets(listIn);
                            break;
                        }
                    case "exposeLanApi":
                        clean[kv.Key] = JsonHelper.GetBool(incoming, kv.Key, false);
                        break;
                    case "engineMode":
                        {
                            string em = kv.Value.ToString().Trim().ToLowerInvariant();
                            clean[kv.Key] = (em == "remote") ? "remote" : "local";
                            break;
                        }
                    case "remoteBaseUrl":
                        {
                            string ru = kv.Value.ToString().Trim().TrimEnd('/');
                            Uri parsedUri;
                            if (!string.IsNullOrEmpty(ru) &&
                                Uri.TryCreate(ru, UriKind.Absolute, out parsedUri) &&
                                (parsedUri.Scheme == Uri.UriSchemeHttp || parsedUri.Scheme == Uri.UriSchemeHttps) &&
                                !string.IsNullOrEmpty(parsedUri.Host) &&
                                string.IsNullOrEmpty(parsedUri.Query) &&
                                string.IsNullOrEmpty(parsedUri.Fragment) &&
                                string.IsNullOrEmpty(parsedUri.UserInfo))
                            {
                                clean[kv.Key] = ru;
                            }
                            else
                            {
                                clean[kv.Key] = "";
                            }
                            break;
                        }
                    case "remoteApiKey":
                        {
                            string rk = kv.Value.ToString().Trim();
                            if (rk.Length > 256) rk = rk.Substring(0, 256);
                            if (!string.IsNullOrEmpty(rk) && !Regex.IsMatch(rk, @"^[\x21-\x7E]+$"))
                            {
                                rk = "";
                            }
                            clean[kv.Key] = rk;
                            break;
                        }
                    case "remoteModel":
                        {
                            string rm = kv.Value.ToString().Trim();
                            if (rm.Length > 160) rm = rm.Substring(0, 160);
                            clean[kv.Key] = rm;
                            break;
                        }
                    case "remoteCtxSize":
                        clean[kv.Key] = Math.Max(2048, JsonHelper.GetInt(incoming, kv.Key, 65536));
                        break;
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

        private Dictionary<string, object> LoadConfig(string appDir, out bool recoveredFromBackup, out bool resetFromCorrupt)
        {
            recoveredFromBackup = false;
            resetFromCorrupt = false;
            bool primaryExisted = File.Exists(ConfigFile);
            var defaults = CreateDefaultConfig();
            try
            {
                var parsed = TryReadConfigFile(ConfigFile);
                if (parsed != null)
                {
                    var merged = JsonHelper.DeepMergeDefaults(defaults, parsed);
                    if (JsonHelper.GetBool(merged, "exposeLocalApi", false) && string.IsNullOrWhiteSpace(JsonHelper.GetStr(merged, "localApiKey")))
                    {
                        merged["localApiKey"] = GenerateLocalApiKey();
                    }
                    return merged;
                }
            }
            catch { }

            try
            {
                var bakParsed = TryReadConfigFile(ConfigFile + ".bak");
                if (bakParsed != null)
                {
                    recoveredFromBackup = true;
                    var mergedBak = JsonHelper.DeepMergeDefaults(defaults, bakParsed);
                    if (JsonHelper.GetBool(mergedBak, "exposeLocalApi", false) && string.IsNullOrWhiteSpace(JsonHelper.GetStr(mergedBak, "localApiKey")))
                    {
                        mergedBak["localApiKey"] = GenerateLocalApiKey();
                    }
                    return mergedBak;
                }
            }
            catch { }

            if (primaryExisted)
            {
                resetFromCorrupt = true;
            }

            // Fresh installation without pre-existing config.json: adapt paths to this PC cleanly
#if MACOS
            string macBase = ResolveBaseDataDir(appDir);
            string macHome = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            defaults["llamaDir"] = Path.Combine(macBase, "llama-cpp");
            defaults["basaltDir"] = "";
            defaults["modelsRoot"] = !string.IsNullOrEmpty(macHome)
                ? Path.Combine(macHome, "LlamaPulse", "models")
                : Path.Combine(macBase, "models");
            defaults["modelPath"] = "";
            defaults["mmprojPath"] = "";
            defaults["modelAlias"] = "未选择模型";
            defaults["enableMtp"] = false;
#else
            if (!File.Exists(@"D:\LLM\llama-cpp\llama-server.exe"))
            {
                defaults["llamaDir"] = Path.Combine(appDir, "llama-cpp");
            }
            if (!File.Exists(@"D:\LLM\basalt\bin\basalt.exe") && !File.Exists(@"D:\LLM\basalt\basalt.exe"))
            {
                defaults["basaltDir"] = Path.Combine(appDir, "basalt");
            }
            if (!Directory.Exists(@"D:\LLM\models"))
            {
                defaults["modelsRoot"] = Path.Combine(appDir, "models");
                defaults["modelPath"] = "";
                defaults["mmprojPath"] = "";
                defaults["modelAlias"] = "未选择模型";
            }
#endif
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

        private List<object> LoadChats(out bool recoveredFromBackup)
        {
            recoveredFromBackup = false;
            try
            {
                var primary = TryReadChatsFile(ChatsFile);
                if (primary != null) return primary;
            }
            catch { }

            try
            {
                var backup = TryReadChatsFile(ChatsFile + ".bak");
                if (backup != null)
                {
                    recoveredFromBackup = true;
                    return backup;
                }
            }
            catch { }

            return new List<object>();
        }

        private static void SaveJsonWithoutOverwritingBak(string filePath, object data)
        {
            string json = JsonHelper.Serialize(data);
            string tmp = filePath + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";
            var utf8NoBom = new UTF8Encoding(false);
            string dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            try
            {
                File.WriteAllText(tmp, json, utf8NoBom);
                if (File.Exists(filePath))
                {
                    try { File.Replace(tmp, filePath, null, true); }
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
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }

        public static void SaveJson(string filePath, object data)
        {
            string json = JsonHelper.Serialize(data);
            string tmp = filePath + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";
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
                // Never truncate/overwrite the intact primary file on write failure (e.g. disk full)
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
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
            "basaltKvType", "basaltVisionMode", "basaltSpecTokens",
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
            if (!string.IsNullOrEmpty(modelPath) && modelPath.EndsWith(".basalt", StringComparison.OrdinalIgnoreCase))
            {
                string bNameLow = Path.GetFileName(modelPath).ToLowerInvariant();
                double bVramGiB = gpuVramMiB > 0 ? (gpuVramMiB / 1024.0) : 16.0;
                int bCtx = bVramGiB >= 15.0 ? 131072 : 65536;
                string bKv = (bNameLow.Contains("deepseek") || bNameLow.Contains("ernie") || bNameLow.Contains("mistral")) ? "fp8" : "int8";
                string bTag = bNameLow.Contains("nvfp4") ? "NVFP4" : "Pack";
                summary = string.Format("Basalt 原生 {0} (Blackwell 加速 · 上下文 {1}K · KV {2} · 动态视觉)", bTag, bCtx / 1024, bKv);
                return new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "enableVision", true },
                    { "ctxSize", bCtx },
                    { "basaltKvType", bKv },
                    { "basaltVisionMode", "dynamic" },
                    { "basaltSpecTokens", -1 },
                    { "extraArgs", "" },
                    { "historyRoundsLimit", 0 },
                    { "autoCompactContext", true },
                    {
                        "sampling", new Dictionary<string, object>(StringComparer.Ordinal)
                        {
                            { "temperature", bNameLow.Contains("deepseek") ? 0.6 : 1.0 },
                            { "topP", 0.95 },
                            { "topK", bNameLow.Contains("qwen") ? 20 : 40 },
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

        private static bool PatchTouchesPerModelConfig(Dictionary<string, object> sanitized)
        {
            if (sanitized == null) return false;
            if (sanitized.ContainsKey("sampling") || sanitized.ContainsKey("modelPath")) return true;
            for (int i = 0; i < PerModelEngineKeys.Length; i++)
            {
                if (sanitized.ContainsKey(PerModelEngineKeys[i])) return true;
            }
            return false;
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
                if (PatchTouchesPerModelConfig(sanitized))
                {
                    string curKey = NormalizeModelKey(JsonHelper.GetStr(Config, "modelPath"));
                    if (!string.IsNullOrEmpty(curKey))
                    {
                        var profiles = EnsureModelProfilesDict(Config);
                        profiles[curKey] = SnapshotPerModelConfig(Config);
                    }
                }
                SaveJson(ConfigFile, Config);
#if MACOS
                try { File.SetUnixFileMode(ConfigFile, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
#endif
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
