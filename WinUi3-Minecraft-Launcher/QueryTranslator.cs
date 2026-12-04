using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace WinUi3_Minecraft_Launcher
{
    /// <summary>
    /// 中文关键词 → 英文。Modrinth 只认英文，PCL 也是先翻译再搜。
    /// 兜底链：缓存 → Edge → 腾讯交互翻译 → 有道 → MyMemory → 内置词典 → 原文。
    /// 每层独立超时、独立失败，前一层挂了立刻换下一层，不会卡住搜索。
    /// </summary>
    public static class QueryTranslator
    {
        // 两个客户端：慢接口走长超时，快接口用短超时，别让一个卡住整条链
        private static readonly HttpClient Http = CreateClient(TimeSpan.FromSeconds(5));
        private static readonly HttpClient FastHttp = CreateClient(TimeSpan.FromSeconds(3));

        private static HttpClient CreateClient(TimeSpan timeout)
        {
            var c = new HttpClient { Timeout = timeout };
            c.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
            return c;
        }

        // 同一个词翻一次就存着，翻页、切筛选、重复搜索都命中缓存
        private static readonly Dictionary<string, string> Cache = new(StringComparer.OrdinalIgnoreCase);
        private static readonly object CacheLock = new();

        // Edge 临时令牌：官方 10 分钟有效，这里只用 5 分钟，到点主动换
        private static string _edgeToken = "";
        private static DateTime _edgeTokenExpire = DateTime.MinValue;

        /// <summary>最后一次成功的翻译来源，界面上可以提示。</summary>
        public static string LastProvider { get; private set; } = "";

        private static bool HasChinese(string s) => s.Any(c => c >= 0x4E00 && c <= 0x9FFF);

        public static async Task<string> ToEnglishAsync(string query, CancellationToken ct = default)
        {
            query = (query ?? "").Trim();
            if (query.Length == 0 || !HasChinese(query)) return query;

            lock (CacheLock)
            {
                if (Cache.TryGetValue(query, out var cached)) return cached;
            }

            var chain = new (string Name, Func<string, CancellationToken, Task<string>> Run)[]
            {
                ("Edge", TranslateByEdgeAsync),
                ("腾讯", TranslateByTencentAsync),
                ("有道", TranslateByYoudaoAsync),
                ("MyMemory", TranslateByMyMemoryAsync)
            };

            foreach (var (name, run) in chain)
            {
                ct.ThrowIfCancellationRequested();

                string result;
                try { result = await run(query, ct); }
                catch (OperationCanceledException) { throw; }
                catch { continue; }

                result = Clean(result, query);
                if (string.IsNullOrWhiteSpace(result)) continue;

                LastProvider = name;
                lock (CacheLock) { Cache[query] = result; }
                return result;
            }

            // 在线接口全挂才用离线词典
            var dict = TranslateByDict(query);
            if (!string.IsNullOrWhiteSpace(dict))
            {
                LastProvider = "内置词典";
                return dict;
            }

            LastProvider = "原文";
            return query;
        }

        /// <summary>过滤不靠谱的返回：空、原样吐回、带错误提示。</summary>
        private static string Clean(string result, string original)
        {
            if (string.IsNullOrWhiteSpace(result)) return "";
            result = result.Trim().Trim('"');

            if (result == original) return "";
            if (result.Contains("MYMEMORY WARNING", StringComparison.OrdinalIgnoreCase)) return "";
            if (result.Contains("error", StringComparison.OrdinalIgnoreCase) && result.Length < 40) return "";

            return result;
        }

        // ---------------- 1. Edge 翻译（免 Key） ----------------

        private static async Task<string> TranslateByEdgeAsync(string text, CancellationToken ct)
        {
            if (DateTime.UtcNow >= _edgeTokenExpire)
            {
                var tokenResp = await FastHttp.GetStringAsync("https://edge.microsoft.com/translate/auth", ct);
                if (string.IsNullOrWhiteSpace(tokenResp)) return "";
                _edgeToken = tokenResp.Trim();
                _edgeTokenExpire = DateTime.UtcNow.AddMinutes(5);
            }

            var url = "https://api-edge.cognitive.microsofttranslator.com/translate" +
                      "?from=zh-Hans&to=en&api-version=3.0&includeSentenceLength=false";

            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _edgeToken);
            req.Content = new StringContent(
                JsonSerializer.Serialize(new[] { new { Text = text } }),
                Encoding.UTF8, "application/json");

            using var resp = await Http.SendAsync(req, ct);
            if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized)
            {
                _edgeTokenExpire = DateTime.MinValue;
                return "";
            }
            if (!resp.IsSuccessStatusCode) return "";

            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);

            if (doc.RootElement.ValueKind == JsonValueKind.Array &&
                doc.RootElement.GetArrayLength() > 0 &&
                doc.RootElement[0].TryGetProperty("translations", out var translations) &&
                translations.GetArrayLength() > 0)
            {
                return translations[0].GetProperty("text").GetString() ?? "";
            }

            return "";
        }

        // ---------------- 2. 腾讯交互翻译（transmart，免 Key） ----------------

        private static async Task<string> TranslateByTencentAsync(string text, CancellationToken ct)
        {
            var payload = new
            {
                header = new
                {
                    fn = "auto_translation",
                    client_key = "browser-chrome-120.0.0-Windows-10-" + Guid.NewGuid().ToString()
                },
                type = "plain",
                model_category = "normal",
                source = new { lang = "zh", text_list = new[] { text } },
                target = new { lang = "en" }
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, "https://transmart.qq.com/api/imt");
            req.Headers.Referrer = new Uri("https://transmart.qq.com/zh-CN/index");
            req.Headers.TryAddWithoutValidation("Origin", "https://transmart.qq.com");
            req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

            using var resp = await FastHttp.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return "";

            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);

            if (doc.RootElement.TryGetProperty("auto_translation", out var arr) &&
                arr.ValueKind == JsonValueKind.Array && arr.GetArrayLength() > 0)
            {
                return arr[0].GetString() ?? "";
            }

            return "";
        }

        // ---------------- 3. 有道演示接口 ----------------

        private static async Task<string> TranslateByYoudaoAsync(string text, CancellationToken ct)
        {
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["q"] = text,
                ["from"] = "zh-CHS",
                ["to"] = "en"
            });

            using var resp = await FastHttp.PostAsync("https://aidemo.youdao.com/trans", content, ct);
            if (!resp.IsSuccessStatusCode) return "";

            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);

            if (doc.RootElement.TryGetProperty("translation", out var tr) &&
                tr.ValueKind == JsonValueKind.Array && tr.GetArrayLength() > 0)
            {
                return tr[0].GetString() ?? "";
            }

            return "";
        }

        // ---------------- 4. MyMemory ----------------

        private static async Task<string> TranslateByMyMemoryAsync(string text, CancellationToken ct)
        {
            var url = $"https://api.mymemory.translated.net/get?q={Uri.EscapeDataString(text)}&langpair=zh-CN|en-US";
            using var resp = await FastHttp.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return "";

            var body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);

            if (doc.RootElement.TryGetProperty("responseData", out var data) &&
                data.TryGetProperty("translatedText", out var translated))
            {
                return translated.GetString() ?? "";
            }

            return "";
        }

        // ---------------- 5. 离线词典（最后兜底） ----------------

        private static readonly Dictionary<string, string> Dict = new()
        {
            ["整合包"] = "modpack",
            ["资源包"] = "resourcepack",
            ["光影包"] = "shaderpack",
            ["光影"] = "shader",
            ["模组"] = "mod",
            ["材质包"] = "resourcepack",
            ["材质"] = "texture",
            ["地图"] = "map",
            ["存档"] = "world",
            ["插件"] = "plugin",
            ["数据包"] = "datapack",

            ["钠"] = "sodium",
            ["锂"] = "lithium",
            ["机械动力"] = "create",
            ["工业"] = "industrial",
            ["匠魂"] = "tinkers",
            ["植物魔法"] = "botania",
            ["神秘时代"] = "thaumcraft",
            ["暮色森林"] = "twilight forest",
            ["虚无世界"] = "nevermine",
            ["等价交换"] = "projecte",
            ["幸运方块"] = "lucky block",
            ["连锁挖矿"] = "vein mining",
            ["小地图"] = "minimap",
            ["旅行地图"] = "journeymap",
            ["苹果皮"] = "appleskin",
            ["更多箱子"] = "iron chests",
            ["应用能源"] = "applied energistics",
            ["热力膨胀"] = "thermal expansion",
            ["格雷科技"] = "gregtech",
            ["沉浸工程"] = "immersive engineering",
            ["龙之研究"] = "draconic evolution",
            ["星辉魔法"] = "astral sorcery",
            ["血魔法"] = "blood magic",
            ["起源"] = "origins",
            ["农夫乐事"] = "farmers delight",
            ["高清修复"] = "optifine",
            ["铷"] = "rubidium",

            ["优化"] = "optimization",
            ["性能"] = "performance",
            ["帧数"] = "fps",
            ["渲染"] = "rendering",
            ["画质"] = "graphics",
            ["动画"] = "animation",
            ["科技"] = "tech",
            ["魔法"] = "magic",
            ["冒险"] = "adventure",
            ["生存"] = "survival",
            ["建筑"] = "building",
            ["装饰"] = "decoration",
            ["家具"] = "furniture",
            ["存储"] = "storage",
            ["能源"] = "energy",
            ["食物"] = "food",
            ["农业"] = "farming",
            ["生物"] = "mob",
            ["维度"] = "dimension",
            ["世界生成"] = "worldgen",
            ["附魔"] = "enchanting",
            ["背包"] = "inventory",
            ["装备"] = "equipment",
            ["武器"] = "weapon",
            ["工具"] = "tool",
            ["盔甲"] = "armor",
            ["宠物"] = "pet",
            ["坐骑"] = "mount",
            ["村庄"] = "village",
            ["任务"] = "quest",
            ["剧情"] = "story",
            ["界面"] = "ui",
            ["按键"] = "keybind",
            ["音乐"] = "music",
            ["声音"] = "sound",
            ["修复"] = "fix",
            ["兼容"] = "compatibility",
            ["库"] = "library",
            ["前置"] = "library",
            ["汉化"] = "chinese",
            ["中文"] = "chinese",
            ["翻译"] = "translation",
            ["简单"] = "simple",
            ["更多"] = "more",
            ["更好"] = "better",
            ["快速"] = "fast",
            ["现代"] = "modern",
            ["轻量"] = "lightweight",
            ["辅助"] = "utility",
            ["信息"] = "info"
        };

        private static string TranslateByDict(string query)
        {
            var sb = new StringBuilder();
            int i = 0;

            while (i < query.Length)
            {
                if (char.IsWhiteSpace(query[i]) || char.IsPunctuation(query[i])) { i++; continue; }

                bool matched = false;
                for (int len = Math.Min(6, query.Length - i); len >= 1; len--)
                {
                    var piece = query.Substring(i, len);
                    if (Dict.TryGetValue(piece, out var en))
                    {
                        if (sb.Length > 0) sb.Append(' ');
                        sb.Append(en);
                        i += len;
                        matched = true;
                        break;
                    }
                }

                if (!matched) i++;
            }

            return sb.ToString().Trim();
        }
    }
}
