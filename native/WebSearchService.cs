using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace LlamaPulseNative
{
    internal static class WebSearchService
    {
        private const int MaxSearchResponseBytes = 2 * 1024 * 1024;
        private static readonly HttpClient searchHttp = CreateSearchHttpClient(true, true);
        private static readonly HttpClient directHttp = CreateSearchHttpClient(false, true);
        private static readonly HttpClient scrapeHttp = CreateSearchHttpClient(true, false);

        private static HttpClient CreateSearchHttpClient(bool useProxy, bool allowAutoRedirect)
        {
            var handler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
                AllowAutoRedirect = allowAutoRedirect,
                UseProxy = useProxy
            };
            var c = new HttpClient(handler);
            c.Timeout = Timeout.InfiniteTimeSpan;
            c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
            return c;
        }

        private static async Task<string> ReadStringWithLimitAsync(HttpContent content, int maxBytes, CancellationToken ct)
        {
            Encoding enc = Encoding.UTF8;
            try
            {
                var ctHeader = content.Headers.ContentType;
                if (ctHeader != null && !string.IsNullOrEmpty(ctHeader.CharSet))
                {
                    enc = Encoding.GetEncoding(ctHeader.CharSet.Trim('"', ' '));
                }
            }
            catch { enc = Encoding.UTF8; }

            using (var stream = await content.ReadAsStreamAsync().ConfigureAwait(false))
            using (var ms = new MemoryStream())
            {
                byte[] buf = new byte[16384];
                int remaining = maxBytes;
                while (remaining > 0)
                {
                    int toRead = Math.Min(buf.Length, remaining);
                    int n = await stream.ReadAsync(buf, 0, toRead, ct).ConfigureAwait(false);
                    if (n <= 0) break;
                    ms.Write(buf, 0, n);
                    remaining -= n;
                }
                return enc.GetString(ms.ToArray());
            }
        }

        private static bool IsPrivateOrLocalIp(IPAddress ip)
        {
            if (ip == null) return true;
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();

            if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                byte[] b = ip.GetAddressBytes();
                if (b[0] == 0) return true;                              // 0.0.0.0/8
                if (b[0] == 10) return true;                             // 10.0.0.0/8
                if (b[0] == 100 && b[1] >= 64 && b[1] <= 127) return true; // 100.64.0.0/10
                if (b[0] == 127) return true;                            // 127.0.0.0/8
                if (b[0] == 169 && b[1] == 254) return true;             // 169.254.0.0/16
                if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true; // 172.16.0.0/12
                if (b[0] == 192 && b[1] == 168) return true;             // 192.168.0.0/16
                if (b[0] >= 224) return true;                            // 224.0.0.0/4 multicast + 240.0.0.0/4 reserved
                return false;
            }
            if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.IPv6Any)) return true;
                byte[] b = ip.GetAddressBytes();
                if ((b[0] & 0xFE) == 0xFC) return true;                  // fc00::/7 ULA
                if (b[0] == 0xFE && (b[1] & 0xC0) == 0x80) return true;  // fe80::/10 link-local
                if (b[0] == 0xFF) return true;                           // ff00::/8 multicast
                return false;
            }
            return true;
        }

        public static async Task<bool> IsPublicSafeUrlAsync(Uri uri)
        {
            if (uri == null || !uri.IsAbsoluteUri) return false;
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;

            string host = (uri.DnsSafeHost ?? "").Trim().TrimEnd('.').ToLowerInvariant();
            if (string.IsNullOrEmpty(host)) return false;
            if (host == "localhost" || IsBlockedInternalDomainSuffix(host))
                return false;

            IPAddress literal;
            if (IPAddress.TryParse(host, out literal))
            {
                return !IsPrivateOrLocalIp(literal);
            }

            try
            {
                var addrs = await Dns.GetHostAddressesAsync(host).ConfigureAwait(false);
                if (addrs == null || addrs.Length == 0) return false;
                foreach (var a in addrs)
                {
                    if (IsPrivateOrLocalIp(a)) return false;
                }
                return true;
            }
            catch
            {
                try
                {
                    var proxy = WebRequest.DefaultWebProxy;
                    if (proxy != null && !proxy.IsBypassed(uri))
                    {
                        return IsSafeProxyFallbackUri(uri, host);
                    }
                }
                catch { }
                return false;
            }
        }

        private static readonly TimeSpan HtmlRegexTimeout = TimeSpan.FromMilliseconds(200);

        private static bool IsBlockedInternalDomainSuffix(string host)
        {
            if (string.IsNullOrEmpty(host)) return true;
            return host.EndsWith(".localhost", StringComparison.Ordinal) ||
                   host.EndsWith(".local", StringComparison.Ordinal) ||
                   host.EndsWith(".internal", StringComparison.Ordinal) ||
                   host.EndsWith(".lan", StringComparison.Ordinal) ||
                   host.EndsWith(".home", StringComparison.Ordinal) ||
                   host.EndsWith(".corp", StringComparison.Ordinal) ||
                   host.EndsWith(".arpa", StringComparison.Ordinal) ||
                   host.EndsWith(".intranet", StringComparison.Ordinal) ||
                   host.EndsWith(".localdomain", StringComparison.Ordinal) ||
                   host.EndsWith(".home.arpa", StringComparison.Ordinal);
        }

        private static bool IsSafeProxyFallbackUri(Uri uri, string host)
        {
            if (uri == null || string.IsNullOrEmpty(host)) return false;
            if (uri.Port != 80 && uri.Port != 443) return false;
            if (host.IndexOf('.') < 0) return false;
            if (IsBlockedInternalDomainSuffix(host)) return false;
            int lastDot = host.LastIndexOf('.');
            string tld = host.Substring(lastDot + 1);
            if (tld.Length < 2) return false;
            for (int i = 0; i < tld.Length; i++)
            {
                char ch = tld[i];
                if (ch < 'a' || ch > 'z') return false;
            }
            return true;
        }

        public static bool ContainsSensitiveOrPrivateText(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            try
            {
                if (Regex.IsMatch(text, @"```|###\s*附件|【代码工程目录|【附加文件|###\s*文件:|\b(def|function|class|SELECT|INSERT|DELETE|UPDATE|Bearer|api[_-]?key|password|secret|private[_-]?key)\b", RegexOptions.IgnoreCase, HtmlRegexTimeout))
                    return true;
                if (Regex.IsMatch(text, @"\b(sk-[A-Za-z0-9_-]{12,}|ghp_[A-Za-z0-9]{16,}|gho_[A-Za-z0-9]{16,}|github_pat_[A-Za-z0-9_]{16,}|AKIA[0-9A-Z]{16}|AIza[0-9A-Za-z_-]{20,}|xox[baprs]-[A-Za-z0-9-]{10,})\b", RegexOptions.None, HtmlRegexTimeout))
                    return true;
                if (Regex.IsMatch(text, @"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}|(?<!\d)1[3-9]\d{9}(?!\d)|(?<!\d)\d{17}[\dXx](?!\d)", RegexOptions.None, HtmlRegexTimeout))
                    return true;
                if (Regex.IsMatch(text, @"密码|密钥|私钥|令牌|身份证|银行卡|手机号|合同|薪资|工资|病历|内部资料|机密|保密", RegexOptions.None, HtmlRegexTimeout))
                    return true;
                return false;
            }
            catch (RegexMatchTimeoutException)
            {
                return true;
            }
        }

        private static string DecodeXmlEntities(string str)
        {
            if (string.IsNullOrEmpty(str)) return "";
            try
            {
                string s = Regex.Replace(str, @"<!\[CDATA\[([\s\S]*?)\]\]>", "$1", RegexOptions.IgnoreCase, HtmlRegexTimeout);
                s = WebUtility.HtmlDecode(s);
                s = Regex.Replace(s, "<[^>]+>", " ", RegexOptions.None, HtmlRegexTimeout);
                s = Regex.Replace(s, @"\s+", " ", RegexOptions.None, HtmlRegexTimeout).Trim();
                return s;
            }
            catch (RegexMatchTimeoutException)
            {
                return "";
            }
        }

        public sealed class SearchPlan
        {
            public bool Search;
            public bool IsNews;
            public List<string> Queries = new List<string>();
        }

        private static bool LooksLikeNewsIntent(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            return Regex.IsMatch(text, @"今天|今日|最新|最近|近期|新闻|资讯|动态|热点|快讯|发生|发布|更新|行情|股价|股价|天气|news|latest|today|recent|breaking|update", RegexOptions.IgnoreCase);
        }

        private static bool IsMostlyAscii(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            int asciiLetters = 0, cjk = 0;
            foreach (char ch in text)
            {
                if ((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z')) asciiLetters++;
                else if (ch >= 0x4E00 && ch <= 0x9FFF) cjk++;
            }
            return asciiLetters > 0 && cjk == 0;
        }

        public static Task<SearchPlan> PlanSearchQueriesAsync(string userText, int llamaPort, string modelAlias, string llamaApiKey, CancellationToken ct)
        {
            return PlanSearchQueriesForEndpointAsync(
                userText,
                "http://127.0.0.1:" + llamaPort + "/v1/chat/completions",
                modelAlias,
                llamaApiKey,
                directHttp,
                false,
                ct
            );
        }

        public static async Task<SearchPlan> PlanSearchQueriesForEndpointAsync(string userText, string chatCompletionsUrl, string modelName, string apiKey, HttpClient client, bool isRemote, CancellationToken ct)
        {
            DateTime now = DateTime.Now;
            string dateStr = string.Format("{0}年{1}月{2}日", now.Year, now.Month, now.Day);
            string cleanQ = (userText ?? "").Trim();
            if (cleanQ.Length > 320) cleanQ = cleanQ.Substring(0, 320);
            if (string.IsNullOrEmpty(cleanQ)) return new SearchPlan { Search = false };
            if (isRemote && (cleanQ.Length < 4 || Regex.IsMatch(cleanQ, @"^(你好|您好|hi|hello|hey|谢谢|thanks|ok|好的|在吗)[!！。.\s]*$", RegexOptions.IgnoreCase)))
                return new SearchPlan { Search = false };

            bool heuristicNews = LooksLikeNewsIntent(cleanQ);

            try
            {
                string sysPrompt = string.Format(
                    "今天是 {0}。你是高精度搜索路由与关键词拆分器。" +
                    "判断用户问题是否需要联网搜索：若纯打招呼、闲聊、纯写代码/画SVG、纯数学推理题则无需联网，只输出 {{\"search\":false}}。" +
                    "若需要联网，只输出 JSON：{{\"search\":true,\"isNews\":true或false,\"queries\":[\"关键词1\",\"关键词2\",...]}}。\n" +
                    "严格规则：\n" +
                    "1. 只要用户问“今日/今天/最新/近期/新闻/动态/热点/发布会”，isNews 必须为 true，且绝对不要在关键词里写“2026年12月14日”这类具体日期。\n" +
                    "2. 若用户点名了多个具体品牌或对象（如 Gemini、ChatGPT、Claude），必须**为每个对象各生成 1 条独立短关键词**，不要浪费名额生成泛泛的 \"AI news today\"，最多 4 条。国际科技/AI 品牌优先简洁英文词（如 [\"Google Gemini AI\",\"OpenAI ChatGPT\",\"Anthropic Claude\"]）。\n" +
                    "3. 国内新闻/政策/人物用简洁中文词。\n" +
                    "4. 隐私红线：绝对禁止把任何密码、API Key、令牌、邮箱、手机号、身份证号、银行卡号、私人合同/薪资/病历或源代码放进 queries。\n" +
                    "严禁输出 JSON 以外的任何文字。",
                    dateStr
                );

                var reqBody = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    { "model", string.IsNullOrEmpty(modelName) ? "local-model" : modelName },
                    { "stream", false },
                    { "temperature", 0.1 },
                    { "max_tokens", 140 },
                    {
                        "messages", new object[]
                        {
                            new Dictionary<string, object> { { "role", "system" }, { "content", sysPrompt } },
                            new Dictionary<string, object> { { "role", "user" }, { "content", cleanQ } }
                        }
                    }
                };
                if (!isRemote)
                {
                    reqBody["reasoning_budget"] = 0;
                    reqBody["thinking_budget_tokens"] = 0;
                    reqBody["chat_template_kwargs"] = new Dictionary<string, object> { { "enable_thinking", false } };
                }

                HttpClient useClient = client != null ? client : directHttp;
                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    cts.CancelAfter(8000);
                    using (var req = new HttpRequestMessage(HttpMethod.Post, chatCompletionsUrl))
                    {
                        if (!string.IsNullOrEmpty(apiKey))
                        {
                            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                        }
                        req.Content = new StringContent(JsonHelper.Serialize(reqBody), Encoding.UTF8, "application/json");
                        using (var resp = await useClient.SendAsync(req, cts.Token).ConfigureAwait(false))
                        {
                            if (resp.IsSuccessStatusCode)
                            {
                                string rawJson = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                                var parsed = JsonHelper.DeserializeDict(rawJson);
                                var choices = JsonHelper.GetList(parsed, "choices");
                                if (choices != null && choices.Count > 0)
                                {
                                    var c0 = choices[0] as Dictionary<string, object>;
                                    var msg = JsonHelper.GetDict(c0, "message");
                                    string raw = JsonHelper.GetStr(msg, "content").Trim();
                                    var jm = Regex.Match(raw, @"\{[\s\S]*\}", RegexOptions.None, HtmlRegexTimeout);
                                    if (jm.Success)
                                    {
                                        var obj = JsonHelper.DeserializeDict(jm.Value);
                                        if (obj != null)
                                        {
                                            if (obj.ContainsKey("search") && obj["search"] is bool && !(bool)obj["search"])
                                                return new SearchPlan { Search = false };
                                            bool modelNews = obj.ContainsKey("isNews") && JsonHelper.GetBool(obj, "isNews", false);
                                            var qs = JsonHelper.GetList(obj, "queries");
                                            if (qs != null && qs.Count > 0)
                                            {
                                                var outQ = new List<string>();
                                                bool anyQNews = false;
                                                foreach (var q in qs)
                                                {
                                                    if (q == null) continue;
                                                    string qsClean = q.ToString().Trim();
                                                    if (LooksLikeNewsIntent(qsClean)) anyQNews = true;
                                                    if (heuristicNews || modelNews || anyQNews)
                                                    {
                                                        qsClean = Regex.Replace(qsClean, @"20\d{2}年\d{1,2}月\d{1,2}日", "").Trim();
                                                        qsClean = Regex.Replace(qsClean, @"\s+", " ").Trim();
                                                    }
                                                    if (!string.IsNullOrEmpty(qsClean) && !ContainsSensitiveOrPrivateText(qsClean) && !outQ.Contains(qsClean))
                                                        outQ.Add(qsClean);
                                                    if (outQ.Count >= 4) break;
                                                }
                                                bool finalIsNews = heuristicNews || modelNews || anyQNews;
                                                if (!ContainsSensitiveOrPrivateText(cleanQ))
                                                {
                                                    EnsureMentionedEntities(cleanQ, outQ, finalIsNews);
                                                }
                                                if (outQ.Count > 0)
                                                {
                                                    return new SearchPlan { Search = true, IsNews = finalIsNews, Queries = outQ };
                                                }
                                                return new SearchPlan { Search = false };
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch { }

            // Privacy gate: if LLM query planning failed, only fall back when input is a short, clean query without code, PII, or attachments
            bool safeFallback = !string.IsNullOrWhiteSpace(cleanQ) &&
                                cleanQ.Length >= 4 &&
                                cleanQ.Length <= 80 &&
                                cleanQ.IndexOf('\n') < 0 &&
                                cleanQ.IndexOf('\r') < 0 &&
                                !ContainsSensitiveOrPrivateText(cleanQ) &&
                                !Regex.IsMatch(cleanQ, @"^(你好|您好|hi|hello|hey|谢谢|thanks|ok|好的|在吗)[!！。.\s]*$", RegexOptions.IgnoreCase);
            if (!safeFallback)
            {
                return new SearchPlan
                {
                    Search = false,
                    IsNews = false,
                    Queries = new List<string>()
                };
            }
            string safeShort = cleanQ.Length > 64 ? cleanQ.Substring(0, 64).Trim() : cleanQ;
            var fallbackQs = new List<string> { safeShort };
            EnsureMentionedEntities(safeShort, fallbackQs, heuristicNews);
            return new SearchPlan
            {
                Search = true,
                IsNews = heuristicNews,
                Queries = fallbackQs
            };
        }

        private static void EnsureMentionedEntities(string userText, List<string> queries, bool isNews)
        {
            if (string.IsNullOrEmpty(userText) || queries == null) return;
            var known = new[]
            {
                new[] { "gemini", "Google Gemini AI" },
                new[] { "chatgpt", "OpenAI ChatGPT" },
                new[] { "openai", "OpenAI ChatGPT" },
                new[] { "claude", "Anthropic Claude" },
                new[] { "anthropic", "Anthropic Claude" },
                new[] { "deepseek", "DeepSeek AI" },
                new[] { "qwen", "Alibaba Qwen AI" },
                new[] { "grok", "xAI Grok" }
            };
            string uLow = userText.ToLowerInvariant();
            var missing = new List<string>();
            foreach (var pair in known)
            {
                if (!uLow.Contains(pair[0])) continue;
                bool covered = queries.Any(q => q.IndexOf(pair[0], StringComparison.OrdinalIgnoreCase) >= 0);
                if (!covered && !missing.Contains(pair[1])) missing.Add(pair[1]);
            }
            if (missing.Count == 0) return;

            // Replace generic filler queries like "AI news today" if we are at capacity
            foreach (string m in missing)
            {
                if (queries.Count < 4)
                {
                    queries.Add(m);
                }
                else
                {
                    int fillerIdx = queries.FindIndex(q => Regex.IsMatch(q, @"^(ai\s*news(\s*today)?|今日\s*ai\s*新闻|ai\s*最新新闻)$", RegexOptions.IgnoreCase));
                    if (fillerIdx >= 0) queries[fillerIdx] = m;
                }
            }
            if (isNews && queries.Count > 1 && queries[0] == userText)
            {
                queries.RemoveAt(0);
            }
        }

        private static string DecodeBingCkUrl(string rawUrl)
        {
            try
            {
                var m = Regex.Match(rawUrl, @"[?&]u=a1([^&]+)", RegexOptions.IgnoreCase);
                if (!m.Success) return "";
                string b64 = m.Groups[1].Value.Replace('-', '+').Replace('_', '/');
                int mod = b64.Length % 4;
                if (mod > 0) b64 += new string('=', 4 - mod);
                string decoded = Encoding.UTF8.GetString(Convert.FromBase64String(b64));
                return Regex.IsMatch(decoded, @"^https?://", RegexOptions.IgnoreCase) ? decoded : "";
            }
            catch { return ""; }
        }

        private static string UnwrapSearchUrl(string rawUrl)
        {
            if (string.IsNullOrEmpty(rawUrl)) return "";
            try
            {
                if (rawUrl.IndexOf("bing.com/news/apiclick.aspx", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    var m = Regex.Match(rawUrl, @"[?&]url=([^&]+)", RegexOptions.IgnoreCase);
                    if (m.Success)
                    {
                        string decoded = Uri.UnescapeDataString(m.Groups[1].Value);
                        if (Regex.IsMatch(decoded, @"^https?://", RegexOptions.IgnoreCase)) return decoded;
                    }
                }
            }
            catch { }
            return rawUrl;
        }

        private static bool IsBlockedJunkResult(string url, string title)
        {
            string combined = ((url ?? "") + " " + (title ?? "")).ToLowerInvariant();
            if (Regex.IsMatch(combined, @"\b(pornhub|xvideos|xnxx|xhamster|onlyfans|redtube|youporn)\b", RegexOptions.IgnoreCase))
                return true;
            // Filter audio podcasts, fake AI mirror sites, login pages, and generic directory spam
            if (Regex.IsMatch(url ?? "", @"(ximalaya\.com/audio|qingting\.fm|lizhi\.fm|accounts\.google\.com|google-gemini\.cc|xiaogongchang\.cn|openi\.cn/sites|ai-bot\.cn/sites|ainewstoday\.blog|ainewstodaypodcast\.com)", RegexOptions.IgnoreCase))
                return true;
            return false;
        }

        private static DateTimeOffset? TryParseItemDate(string pubDate, string snippet)
        {
            DateTimeOffset dto;
            if (!string.IsNullOrWhiteSpace(pubDate))
            {
                if (DateTimeOffset.TryParse(pubDate, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out dto))
                    return dto;
            }
            string src = (pubDate ?? "") + " " + (snippet ?? "");
            var cnDate = Regex.Match(src, @"(20\d{2})年(\d{1,2})月(\d{1,2})日");
            if (cnDate.Success)
            {
                int y, mo, d;
                if (int.TryParse(cnDate.Groups[1].Value, out y) && int.TryParse(cnDate.Groups[2].Value, out mo) && int.TryParse(cnDate.Groups[3].Value, out d))
                {
                    try { return new DateTimeOffset(y, mo, d, 12, 0, 0, TimeSpan.FromHours(8)); } catch { }
                }
            }
            var isoDate = Regex.Match(src, @"\b(20\d{2})-(\d{1,2})-(\d{1,2})\b");
            if (isoDate.Success)
            {
                int y, mo, d;
                if (int.TryParse(isoDate.Groups[1].Value, out y) && int.TryParse(isoDate.Groups[2].Value, out mo) && int.TryParse(isoDate.Groups[3].Value, out d))
                {
                    try { return new DateTimeOffset(y, mo, d, 12, 0, 0, TimeSpan.FromHours(8)); } catch { }
                }
            }
            var relDays = Regex.Match(src, @"(\d+)\s*天前");
            if (relDays.Success)
            {
                int days;
                if (int.TryParse(relDays.Groups[1].Value, out days)) return DateTimeOffset.Now.AddDays(-days);
            }
            var relMins = Regex.Match(src, @"(\d+)\s*分钟前");
            if (relMins.Success)
            {
                int mins;
                if (int.TryParse(relMins.Groups[1].Value, out mins)) return DateTimeOffset.Now.AddMinutes(-mins);
            }
            var relHours = Regex.Match(src, @"(\d+)\s*小时前");
            if (relHours.Success)
            {
                int hrs;
                if (int.TryParse(relHours.Groups[1].Value, out hrs)) return DateTimeOffset.Now.AddHours(-hrs);
            }
            if (src.Contains("昨天")) return DateTimeOffset.Now.AddDays(-1);
            return null;
        }

        private sealed class RankedItem
        {
            public Dictionary<string, object> Item;
            public int QueryIndex;
            public double Score;
            public DateTimeOffset? ParsedDate;
            public string SourceEngine;
        }

        private static async Task<List<RankedItem>> FetchRssFeedAsync(string url, string sourceEngine, int queryIdx, double baseWeight, int timeoutMs = 6500, CancellationToken ct = default(CancellationToken))
        {
            var items = new List<RankedItem>();
            try
            {
                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                cts.CancelAfter(timeoutMs);
                using (var req = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    req.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9,en-US;q=0.8,en;q=0.7");
                    using (var resp = await searchHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false))
                    {
                        if (!resp.IsSuccessStatusCode) return items;
                        string xml = await ReadStringWithLimitAsync(resp.Content, MaxSearchResponseBytes, cts.Token).ConfigureAwait(false);
                        if (!xml.Contains("<rss") && !xml.Contains("<feed")) return items;
                        var matches = Regex.Matches(xml, @"<item>([\s\S]*?)</item>", RegexOptions.IgnoreCase);
                        int rank = 0;
                        foreach (Match m in matches)
                        {
                            if (rank >= 12) break;
                            string blk = m.Groups[1].Value;
                            string title = DecodeXmlEntities(Regex.Match(blk, @"<title>([\s\S]*?)</title>", RegexOptions.IgnoreCase).Groups[1].Value);
                            string link = UnwrapSearchUrl(DecodeXmlEntities(Regex.Match(blk, @"<link>([\s\S]*?)</link>", RegexOptions.IgnoreCase).Groups[1].Value));
                            string desc = DecodeXmlEntities(Regex.Match(blk, @"<description>([\s\S]*?)</description>", RegexOptions.IgnoreCase).Groups[1].Value);
                            string pubRaw = DecodeXmlEntities(Regex.Match(blk, @"<pubDate>([\s\S]*?)</pubDate>", RegexOptions.IgnoreCase).Groups[1].Value);
                            string sourceName = DecodeXmlEntities(Regex.Match(blk, @"<source[^>]*>([\s\S]*?)</source>", RegexOptions.IgnoreCase).Groups[1].Value);

                            if (string.IsNullOrEmpty(title) || string.IsNullOrEmpty(link) ||
                                !Regex.IsMatch(link, @"^https?://", RegexOptions.IgnoreCase) ||
                                IsBlockedJunkResult(link, title))
                            {
                                continue;
                            }

                            // Google News RSS description often repeats title + source; clean redundancy
                            if (desc.Length > 280) desc = desc.Substring(0, 280);
                            if (!string.IsNullOrEmpty(sourceName) && string.Equals(desc.Trim(), title.Trim(), StringComparison.OrdinalIgnoreCase))
                            {
                                desc = "来源媒体：" + sourceName;
                            }

                            DateTimeOffset? dt = TryParseItemDate(pubRaw, desc);
                            string prettyDate = dt.HasValue ? dt.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm") : pubRaw;

                            var dict = new Dictionary<string, object>(StringComparer.Ordinal)
                            {
                                { "title", title },
                                { "url", link },
                                { "snippet", desc },
                                { "pubDate", prettyDate },
                                { "source", sourceName }
                            };
                            items.Add(new RankedItem
                            {
                                Item = dict,
                                QueryIndex = queryIdx,
                                ParsedDate = dt,
                                SourceEngine = sourceEngine,
                                Score = baseWeight - rank * 1.4
                            });
                            rank++;
                        }
                    }
                }
                }
            }
            catch { }
            return items;
        }

        private static async Task<List<RankedItem>> FetchBingWebAsync(string query, int queryIdx, double baseWeight, int timeoutMs = 5000, CancellationToken ct = default(CancellationToken))
        {
            var items = new List<RankedItem>();
            try
            {
                string url = "https://cn.bing.com/search?q=" + Uri.EscapeDataString(query) + "&count=8";
                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                cts.CancelAfter(timeoutMs);
                using (var req = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml");
                    req.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9,en;q=0.8");
                    using (var resp = await searchHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false))
                    {
                        if (!resp.IsSuccessStatusCode) return items;
                        string html = await ReadStringWithLimitAsync(resp.Content, MaxSearchResponseBytes, cts.Token).ConfigureAwait(false);
                        var matches = Regex.Matches(html, @"<li[^>]*class=""[^""]*b_algo[^""]*""[^>]*>([\s\S]{80,6000}?)</li>", RegexOptions.IgnoreCase);
                        int rank = 0;
                        foreach (Match m in matches)
                        {
                            if (rank >= 8) break;
                            string blk = m.Groups[1].Value;
                            var linkM = Regex.Match(blk, @"<h2[^>]*>\s*<a[^>]*href=""(https?://[^""]+)""[^>]*>([\s\S]*?)</a>", RegexOptions.IgnoreCase);
                            if (!linkM.Success) continue;
                            string rawUrl = WebUtility.HtmlDecode(linkM.Groups[1].Value);
                            if (rawUrl.IndexOf("bing.com/ck/a", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                rawUrl = DecodeBingCkUrl(rawUrl);
                                if (string.IsNullOrEmpty(rawUrl)) continue;
                            }
                            string title = Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(linkM.Groups[2].Value, "<[^>]+>", "")), @"\s+", " ").Trim();
                            if (string.IsNullOrEmpty(title) || IsBlockedJunkResult(rawUrl, title)) continue;

                            var capM = Regex.Match(blk, @"<p[^>]*>([\s\S]*?)</p>", RegexOptions.IgnoreCase);
                            string snippet = capM.Success
                                ? Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(capM.Groups[1].Value, "<[^>]+>", " ")), @"\s+", " ").Trim()
                                : "";
                            if (snippet.Length > 260) snippet = snippet.Substring(0, 260);

                            DateTimeOffset? dt = TryParseItemDate("", snippet);
                            string prettyDate = dt.HasValue ? dt.Value.ToLocalTime().ToString("yyyy-MM-dd") : "";
                            items.Add(new RankedItem
                            {
                                Item = new Dictionary<string, object>(StringComparer.Ordinal)
                                {
                                    { "title", title },
                                    { "url", rawUrl },
                                    { "snippet", snippet },
                                    { "pubDate", prettyDate }
                                },
                                QueryIndex = queryIdx,
                                ParsedDate = dt,
                                SourceEngine = "bing-web",
                                Score = baseWeight - rank * 1.5
                            });
                            rank++;
                        }
                    }
                }
                }
            }
            catch { }
            return items;
        }

        private static async Task<List<RankedItem>> FetchSo360NewsAsync(string query, int queryIdx, double baseWeight, CancellationToken ct = default(CancellationToken))
        {
            var items = new List<RankedItem>();
            try
            {
                string url = "https://news.so.com/ns?q=" + Uri.EscapeDataString(query) + "&rank=pdate";
                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                cts.CancelAfter(4500);
                using (var req = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml");
                    req.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9,en;q=0.8");
                    using (var resp = await directHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false))
                    {
                        if (!resp.IsSuccessStatusCode) return items;
                        string html = await ReadStringWithLimitAsync(resp.Content, MaxSearchResponseBytes, cts.Token).ConfigureAwait(false);
                        var matches = Regex.Matches(html, @"<li[^>]*class=""[^""]*res-list[^""]*""[^>]*>([\s\S]{50,4500}?)</li>", RegexOptions.IgnoreCase);
                        int rank = 0;
                        foreach (Match m in matches)
                        {
                            if (rank >= 8) break;
                            string fullLi = m.Value;
                            string blk = m.Groups[1].Value;
                            string rawUrl = WebUtility.HtmlDecode(Regex.Match(fullLi, @"data-url=""([^""]+)""", RegexOptions.IgnoreCase).Groups[1].Value);
                            if (string.IsNullOrEmpty(rawUrl))
                            {
                                rawUrl = WebUtility.HtmlDecode(Regex.Match(blk, @"href=""(https?://[^""]+)""", RegexOptions.IgnoreCase).Groups[1].Value);
                            }
                            if (string.IsNullOrEmpty(rawUrl) || !Regex.IsMatch(rawUrl, @"^https?://", RegexOptions.IgnoreCase)) continue;

                            string titleRaw = Regex.Match(blk, @"<h3[^>]*>([\s\S]*?)</h3>", RegexOptions.IgnoreCase).Groups[1].Value;
                            string title = Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(titleRaw, "<[^>]+>", "")), @"\s+", " ").Trim();
                            if (string.IsNullOrEmpty(title) || IsBlockedJunkResult(rawUrl, title)) continue;

                            string snipRaw = Regex.Match(blk, @"<p[^>]*class=""[^""]*summary[^""]*""[^>]*>([\s\S]*?)</p>", RegexOptions.IgnoreCase).Groups[1].Value;
                            string snippet = Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(snipRaw, "<[^>]+>", " ")), @"\s+", " ").Trim();
                            if (snippet.Length > 260) snippet = snippet.Substring(0, 260);

                            string siteName = Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(Regex.Match(blk, @"<cite[^>]*class=""[^""]*sitename[^""]*""[^>]*>([\s\S]*?)</cite>", RegexOptions.IgnoreCase).Groups[1].Value, "<[^>]+>", "")), @"\s+", " ").Trim();
                            string timeTxt = Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(Regex.Match(blk, @"<span[^>]*class=""[^""]*\btime\b[^""]*""[^>]*>([\s\S]*?)</span>", RegexOptions.IgnoreCase).Groups[1].Value, "<[^>]+>", "")), @"\s+", " ").Trim();

                            DateTimeOffset? dt = TryParseItemDate(timeTxt, snippet);
                            string prettyDate = dt.HasValue ? dt.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm") : timeTxt;
                            if (!string.IsNullOrEmpty(siteName) && !title.Contains(siteName))
                            {
                                title = title + " - " + siteName;
                            }

                            items.Add(new RankedItem
                            {
                                Item = new Dictionary<string, object>(StringComparer.Ordinal)
                                {
                                    { "title", title },
                                    { "url", rawUrl },
                                    { "snippet", snippet },
                                    { "pubDate", prettyDate },
                                    { "source", siteName }
                                },
                                QueryIndex = queryIdx,
                                ParsedDate = dt,
                                SourceEngine = "so360-news",
                                Score = baseWeight - rank * 1.5
                            });
                            rank++;
                        }
                    }
                }
                }
            }
            catch { }
            return items;
        }

        private static async Task<List<RankedItem>> FetchSo360WebAsync(string query, int queryIdx, double baseWeight, bool recentWeek = false, CancellationToken ct = default(CancellationToken))
        {
            var items = new List<RankedItem>();
            try
            {
                string url = "https://www.so.com/s?q=" + Uri.EscapeDataString(query) + (recentWeek ? "&adv_t=w" : "");
                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                cts.CancelAfter(4500);
                using (var req = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml");
                    req.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9,en;q=0.8");
                    using (var resp = await directHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false))
                    {
                        if (!resp.IsSuccessStatusCode) return items;
                        string html = await ReadStringWithLimitAsync(resp.Content, MaxSearchResponseBytes, cts.Token).ConfigureAwait(false);
                        var matches = Regex.Matches(html, @"<li[^>]*class=""[^""]*res-list[^""]*""[^>]*>([\s\S]{80,4500}?)</li>", RegexOptions.IgnoreCase);
                        int rank = 0;
                        foreach (Match m in matches)
                        {
                            if (rank >= 6) break;
                            string blk = m.Groups[1].Value;
                            string mdUrl = Regex.Match(blk, @"data-mdurl=""([^""]+)""", RegexOptions.IgnoreCase).Groups[1].Value;
                            string rawUrl = WebUtility.HtmlDecode(mdUrl);
                            if (string.IsNullOrEmpty(rawUrl) || !Regex.IsMatch(rawUrl, @"^https?://", RegexOptions.IgnoreCase)) continue;

                            string titleRaw = Regex.Match(blk, @"<h3[^>]*>([\s\S]*?)</h3>", RegexOptions.IgnoreCase).Groups[1].Value;
                            string title = Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(titleRaw, "<[^>]+>", "")), @"\s+", " ").Trim();
                            if (string.IsNullOrEmpty(title) || IsBlockedJunkResult(rawUrl, title)) continue;

                            string body = Regex.Replace(blk, @"<(script|style|h3)[\s\S]*?</\1>", " ", RegexOptions.IgnoreCase);
                            body = Regex.Replace(body, "<[^>]+>", " ");
                            body = WebUtility.HtmlDecode(body).Replace('\u00A0', ' ');
                            body = Regex.Replace(body, @"\s+", " ").Trim();
                            if (body.Length > 240) body = body.Substring(0, 240);

                            DateTimeOffset? dt = TryParseItemDate("", body);
                            string prettyDate = dt.HasValue ? dt.Value.ToLocalTime().ToString("yyyy-MM-dd") : "";
                            items.Add(new RankedItem
                            {
                                Item = new Dictionary<string, object>(StringComparer.Ordinal)
                                {
                                    { "title", title },
                                    { "url", rawUrl },
                                    { "snippet", body },
                                    { "pubDate", prettyDate }
                                },
                                QueryIndex = queryIdx,
                                ParsedDate = dt,
                                SourceEngine = "so360",
                                Score = baseWeight - rank * 1.6
                            });
                            rank++;
                        }
                    }
                }
                }
            }
            catch { }
            return items;
        }

        private static async Task<string> ExtractReadablePageAsync(string url, int maxChars = 1500, CancellationToken ct = default(CancellationToken))
        {
            try
            {
                if (url.IndexOf("news.google.com/rss/articles/", StringComparison.OrdinalIgnoreCase) >= 0) return "";
                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    cts.CancelAfter(3200);
                    Uri currentUri;
                    if (!Uri.TryCreate(url, UriKind.Absolute, out currentUri)) return "";

                    HttpResponseMessage resp = null;
                    try
                    {
                        for (int hop = 0; hop <= 4; hop++)
                        {
                            if (!await IsPublicSafeUrlAsync(currentUri).ConfigureAwait(false)) return "";
                            using (var req = new HttpRequestMessage(HttpMethod.Get, currentUri))
                            {
                                req.Headers.TryAddWithoutValidation("Accept", "text/html,application/xhtml+xml");
                                req.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9,en;q=0.8");
                                resp = await scrapeHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                            }

                            int code = (int)resp.StatusCode;
                            if (code == 301 || code == 302 || code == 303 || code == 307 || code == 308)
                            {
                                Uri loc = resp.Headers.Location;
                                resp.Dispose();
                                resp = null;
                                if (loc == null || hop == 4) return "";
                                currentUri = loc.IsAbsoluteUri ? loc : new Uri(currentUri, loc);
                                continue;
                            }
                            break;
                        }

                        if (resp == null || !resp.IsSuccessStatusCode) return "";
                        string contentType = resp.Content.Headers.ContentType != null ? resp.Content.Headers.ContentType.MediaType : "";
                        if (!Regex.IsMatch(contentType ?? "", @"text/html|xhtml", RegexOptions.IgnoreCase)) return "";
                        string html = await ReadStringWithLimitAsync(resp.Content, MaxSearchResponseBytes, cts.Token).ConfigureAwait(false);

                        // Prefer <article> or <main> subtree if present to skip site menus
                        string scope = html;
                        try
                        {
                            var artM = Regex.Match(html, @"<article\b[^>]*>([\s\S]{200,80000}?)</article>", RegexOptions.IgnoreCase, HtmlRegexTimeout);
                            if (artM.Success) scope = artM.Groups[1].Value;
                            else
                            {
                                var mainM = Regex.Match(html, @"<main\b[^>]*>([\s\S]{200,80000}?)</main>", RegexOptions.IgnoreCase, HtmlRegexTimeout);
                                if (mainM.Success) scope = mainM.Groups[1].Value;
                            }

                            scope = Regex.Replace(scope, @"<(script|style|noscript|svg|nav|header|footer|aside|form)[\s\S]*?</\1>", " ", RegexOptions.IgnoreCase, HtmlRegexTimeout);

                            // Extract meaningful paragraphs first
                            var pMatches = Regex.Matches(scope, @"<p\b[^>]*>([\s\S]*?)</p>", RegexOptions.IgnoreCase, HtmlRegexTimeout);
                            var pParts = new List<string>();
                            int pTotal = 0;
                            foreach (Match pm in pMatches)
                            {
                                string pt = Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(pm.Groups[1].Value, "<[^>]+>", " ", RegexOptions.None, HtmlRegexTimeout)), @"\s+", " ", RegexOptions.None, HtmlRegexTimeout).Trim();
                                if (pt.Length < 25) continue;
                                pParts.Add(pt);
                                pTotal += pt.Length;
                                if (pTotal >= maxChars + 200) break;
                            }

                            string cleaned;
                            if (pTotal >= 180)
                            {
                                cleaned = string.Join(" ", pParts);
                            }
                            else
                            {
                                cleaned = Regex.Replace(scope, "<[^>]+>", " ", RegexOptions.None, HtmlRegexTimeout);
                                cleaned = WebUtility.HtmlDecode(cleaned);
                                cleaned = Regex.Replace(cleaned, @"\s+", " ", RegexOptions.None, HtmlRegexTimeout).Trim();
                            }
                            return cleaned.Length > maxChars ? cleaned.Substring(0, maxChars) : cleaned;
                        }
                        catch (RegexMatchTimeoutException)
                        {
                            return "";
                        }
                    }
                    finally
                    {
                        if (resp != null) resp.Dispose();
                    }
                }
            }
            catch { return ""; }
        }

        public static async Task<List<Dictionary<string, object>>> PerformSmartWebSearchAsync(List<string> queries, bool isNews = true, CancellationToken ct = default(CancellationToken))
        {
            if (queries == null || queries.Count == 0) return new List<Dictionary<string, object>>();
            ct.ThrowIfCancellationRequested();

            var tasks = new List<Task<List<RankedItem>>>();
            for (int qi = 0; qi < queries.Count; qi++)
            {
                string q = queries[qi];
                bool asciiQ = IsMostlyAscii(q);
                string eq = Uri.EscapeDataString(q);

                if (isNews)
                {
                    string q3d = Uri.EscapeDataString(q + " when:3d");
                    if (asciiQ)
                    {
                        tasks.Add(FetchRssFeedAsync("https://news.google.com/rss/search?q=" + q3d + "&hl=en-US&gl=US&ceid=US:en", "gnews-en", qi, 100.0, 6200, ct));
                        tasks.Add(FetchRssFeedAsync("https://www.bing.com/news/search?q=" + eq + "&format=rss&mkt=en-US&setlang=en-US&qft=interval%3d%227%22", "bing-news-en", qi, 95.0, 4800, ct));
                    }
                    else
                    {
                        tasks.Add(FetchRssFeedAsync("https://news.google.com/rss/search?q=" + q3d + "&hl=zh-CN&gl=CN&ceid=CN:zh-Hans", "gnews-zh", qi, 100.0, 6200, ct));
                        tasks.Add(FetchRssFeedAsync("https://www.bing.com/news/search?q=" + eq + "&format=rss&mkt=zh-CN&setlang=zh-CN&qft=interval%3d%227%22", "bing-news-zh", qi, 96.0, 4800, ct));
                    }
                    // Fast (~500ms) direct domestic China news engine: works seamlessly even with proxy OFF!
                    tasks.Add(FetchSo360NewsAsync(q, qi, 90.0, ct));
                }
                else
                {
                    tasks.Add(FetchBingWebAsync(q, qi, 98.0, 5000, ct));
                    string gLocale = asciiQ ? "&hl=en-US&gl=US&ceid=US:en" : "&hl=zh-CN&gl=CN&ceid=CN:zh-Hans";
                    tasks.Add(FetchRssFeedAsync("https://news.google.com/rss/search?q=" + eq + gLocale, "gnews", qi, 84.0, 5000, ct));
                    tasks.Add(FetchSo360WebAsync(q, qi, 76.0, false, ct));
                }
            }

            var batches = await Task.WhenAll(tasks).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var allCandidates = new List<RankedItem>();
            foreach (var list in batches) allCandidates.AddRange(list);

            // Last-resort fallback: time-filtered 360 web search (past 7 days)
            if (isNews && allCandidates.Count < 3)
            {
                var fbTasks = new List<Task<List<RankedItem>>>();
                for (int qi = 0; qi < queries.Count; qi++) fbTasks.Add(FetchSo360WebAsync(queries[qi], qi, 65.0, true, ct));
                var fbBatches = await Task.WhenAll(fbTasks).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                foreach (var list in fbBatches) allCandidates.AddRange(list);
            }

            DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
            foreach (var ri in allCandidates)
            {
                if (isNews && ri.ParsedDate.HasValue)
                {
                    double ageHours = (nowUtc - ri.ParsedDate.Value.ToUniversalTime()).TotalHours;
                    if (ageHours <= 24) ri.Score += 32.0;
                    else if (ageHours <= 72) ri.Score += 22.0;
                    else if (ageHours <= 168) ri.Score += 8.0;
                    else if (ageHours > 720) ri.Score -= 55.0;
                    else if (ageHours > 336) ri.Score -= 25.0;
                }
                else if (isNews && ri.SourceEngine == "so360")
                {
                    ri.Score -= 15.0;
                }

                string uStr = JsonHelper.GetStr(ri.Item, "url");
                if (uStr.IndexOf("news.google.com/rss/articles/", StringComparison.OrdinalIgnoreCase) < 0)
                {
                    ri.Score += 3.0;
                }
            }

            // Deduplicate by normalized URL and normalized title prefix
            var seenUrl = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenTitle = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var byQuery = new Dictionary<int, List<RankedItem>>();

            foreach (var ri in allCandidates.OrderByDescending(x => x.Score))
            {
                string normUrl = JsonHelper.GetStr(ri.Item, "url").TrimEnd('/');
                string normTitle = Regex.Replace(JsonHelper.GetStr(ri.Item, "title"), @"[\s\p{P}]+", "").ToLowerInvariant();
                if (normTitle.Length > 28) normTitle = normTitle.Substring(0, 28);
                if (seenUrl.Contains(normUrl) || (!string.IsNullOrEmpty(normTitle) && seenTitle.Contains(normTitle))) continue;
                seenUrl.Add(normUrl);
                if (!string.IsNullOrEmpty(normTitle)) seenTitle.Add(normTitle);

                if (!byQuery.ContainsKey(ri.QueryIndex)) byQuery[ri.QueryIndex] = new List<RankedItem>();
                byQuery[ri.QueryIndex].Add(ri);
            }

            // Round-robin pick across sub-queries so every entity (e.g. Gemini, ChatGPT, Claude) gets balanced coverage!
            int maxResults = queries.Count >= 3 ? 9 : 8;
            var merged = new List<Dictionary<string, object>>();
            int round = 0;
            while (merged.Count < maxResults)
            {
                bool addedAny = false;
                for (int qi = 0; qi < queries.Count; qi++)
                {
                    if (byQuery.ContainsKey(qi) && round < byQuery[qi].Count)
                    {
                        merged.Add(byQuery[qi][round].Item);
                        addedAny = true;
                        if (merged.Count >= maxResults) break;
                    }
                }
                if (!addedAny) break;
                round++;
            }

            // Deep-scrape top 4 direct articles in parallel for rich factual grounding
            var deepTasks = new List<Task>();
            int picked = 0;
            foreach (var it in merged)
            {
                if (picked >= 4) break;
                Uri u;
                string urlStr = JsonHelper.GetStr(it, "url");
                if (urlStr.IndexOf("news.google.com/rss/articles/", StringComparison.OrdinalIgnoreCase) < 0 &&
                    Uri.TryCreate(urlStr, UriKind.Absolute, out u) && !string.IsNullOrEmpty(u.AbsolutePath) && u.AbsolutePath != "/" && u.AbsolutePath.Length > 2)
                {
                    picked++;
                    var target = it;
                    deepTasks.Add(Task.Run(async () =>
                    {
                        string ext = await ExtractReadablePageAsync(urlStr, 1500, ct).ConfigureAwait(false);
                        if (!string.IsNullOrEmpty(ext))
                        {
                            lock (target) target["pageExtract"] = ext;
                        }
                    }));
                }
            }
            if (deepTasks.Count > 0)
            {
                try { await Task.WhenAll(deepTasks).ConfigureAwait(false); } catch { }
            }
            ct.ThrowIfCancellationRequested();

            return merged;
        }
    }
}
