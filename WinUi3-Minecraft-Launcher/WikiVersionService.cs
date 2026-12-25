using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace WinUi3_Minecraft_Launcher
{
    /// <summary>
    /// 一个版本的「更新内容」摘要，数据来自中文 Minecraft Wiki 的 MediaWiki API。
    /// </summary>
    public class WikiUpdateSummary
    {
        public string VersionId { get; set; } = "";
        public string PageTitle { get; set; } = "";
        public string Url { get; set; } = "";
        public List<string> Highlights { get; set; } = new();
        public int FixCount { get; set; }

        /// <summary>Infobox 里的发布日期原文，如「2026年12月3日」。</summary>
        public string ReleaseDateText { get; set; } = "";

        /// <summary>Infobox 里的配图文件名，如「26.4-rc-1.jpg」。</summary>
        public string ImageFile { get; set; } = "";

        /// <summary>640px 缩略图（几十 KB）。Wiki 原图动辄几 MB，这里优先缩略图。</summary>
        public string ImageThumbUrl { get; set; } = "";

        /// <summary>配图地址：有缩略图用缩略图，没有才退回 Special:FilePath 原图。</summary>
        public string ImageUrl => !string.IsNullOrEmpty(ImageThumbUrl)
            ? ImageThumbUrl
            : (string.IsNullOrEmpty(ImageFile)
                ? ""
                : "https://zh.minecraft.wiki/w/Special:FilePath/" + Uri.EscapeDataString(ImageFile));

        /// <summary>兼容旧调用点。</summary>
        public string BestImageUrl => ImageUrl;

        public DateTime FetchedAt { get; set; }
        public bool FromCache { get; set; }
        public bool HasAny => Highlights.Count > 0 || FixCount > 0;
    }

    /// <summary>
    /// 中文 Minecraft Wiki 读取器（纯 HTTP + JSON，不碰 WebView2）。
    /// 页面名约定：正式版 Java版26.3、快照 Java版26.3-snapshot-8。
    /// 内容基本不变，本地缓存 7 天。
    /// </summary>
    public static class WikiVersionService
    {
        private const string ApiUrl = "https://zh.minecraft.wiki/api.php";
        private static readonly TimeSpan CacheTtl = TimeSpan.FromDays(7);

        private static readonly HttpClient Http = CreateClient();
        private static readonly SemaphoreSlim Gate = new(1, 1);

        private static HttpClient CreateClient()
        {
            var c = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            // Wiki 对 UA 比较敏感，写清楚自己是谁
            c.DefaultRequestHeaders.UserAgent.ParseAdd("WML-Launcher/0.2.1-beta.4 (Minecraft launcher; +https://github.com/CETROVO/WinUi3-Minecraft-Launcher)");
            c.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
            return c;
        }

        private static string CacheDir => Path.Combine(AppPaths.ConfigDir, "Cache");

        private static string CacheFile(string versionId) =>
            Path.Combine(CacheDir, "wiki_" + Sanitize(versionId) + ".json");

        private static string Sanitize(string s)
        {
            foreach (var ch in Path.GetInvalidFileNameChars()) s = s.Replace(ch, '_');
            return s.Replace(' ', '_');
        }

        public static string PageUrl(string versionId) =>
            "https://zh.minecraft.wiki/w/" + Uri.EscapeDataString("Java版" + versionId);

        /// <summary>
        /// 拿某个版本的更新摘要。失败返回空对象（HasAny=false），调用方自己决定要不要显示。
        /// </summary>
        public static async Task<WikiUpdateSummary> GetAsync(string versionId, bool force = false, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(versionId)) return new WikiUpdateSummary();

            await Gate.WaitAsync(ct);
            try
            {
                var cached = ReadCache(versionId);

                if (!force && cached != null && DateTime.Now - cached.FetchedAt < CacheTtl)
                {
                    cached.FromCache = true;
                    return cached;
                }

                var title = "Java版" + versionId;
                var url = ApiUrl +
                          "?action=parse&prop=wikitext&format=json&formatversion=2&redirects=1&page=" +
                          Uri.EscapeDataString(title);

                try
                {
                    var json = await Http.GetStringAsync(url, ct);

                    using var doc = JsonDocument.Parse(json);
                    if (!doc.RootElement.TryGetProperty("parse", out var parse)) return cached ?? new WikiUpdateSummary();
                    if (!parse.TryGetProperty("wikitext", out var wt)) return cached ?? new WikiUpdateSummary();

                    var wikitext = wt.GetString() ?? "";
                    if (wikitext.Length == 0) return cached ?? new WikiUpdateSummary();

                    var summary = Parse(versionId, wikitext);

                    // Wiki 原图动辄 1–3 MB，先用 640px 缩略图，几十 KB 就能上屏
                    if (!string.IsNullOrEmpty(summary.ImageFile))
                        summary.ImageThumbUrl = await ResolveThumbUrlAsync(summary.ImageFile, ct);

                    summary.FetchedAt = DateTime.Now;
                    summary.FromCache = false;

                    WriteCache(versionId, summary);
                    return summary;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    if (cached != null) { cached.FromCache = true; return cached; }
                    return new WikiUpdateSummary();
                }
            }
            finally
            {
                Gate.Release();
            }
        }

        /// <summary>问 MediaWiki 要 640px 缩略图的直链（/images/thumb/...）。</summary>
        private static async Task<string> ResolveThumbUrlAsync(string imageFile, CancellationToken ct)
        {
            try
            {
                var url = ApiUrl +
                          "?action=query&prop=imageinfo&iiprop=url&iiurlwidth=640&format=json&formatversion=2&titles=" +
                          Uri.EscapeDataString("File:" + imageFile);

                var json = await Http.GetStringAsync(url, ct);
                using var doc = JsonDocument.Parse(json);

                if (!doc.RootElement.TryGetProperty("query", out var query)) return "";
                if (!query.TryGetProperty("pages", out var pages) || pages.GetArrayLength() == 0) return "";

                var page = pages[0];
                if (!page.TryGetProperty("imageinfo", out var info) || info.GetArrayLength() == 0) return "";

                var first = info[0];
                if (first.TryGetProperty("thumburl", out var thumb) && thumb.ValueKind == JsonValueKind.String)
                    return thumb.GetString() ?? "";
            }
            catch { }
            return "";
        }

        // ---------------- 解析 ----------------

        private static WikiUpdateSummary Parse(string versionId, string wikitext)
        {
            var summary = new WikiUpdateSummary
            {
                VersionId = versionId,
                PageTitle = "Java版" + versionId,
                Url = PageUrl(versionId)
            };

            // Infobox（{{Infobox version ...}}）里的发布日期与配图
            var dateMatch = Regex.Match(wikitext, @"\|\s*date\s*=\s*([^\n|}]+)");
            if (dateMatch.Success) summary.ReleaseDateText = Clean(dateMatch.Groups[1].Value);

            var imageMatch = Regex.Match(wikitext, @"\|\s*image\s*=\s*([^\n|}]+)");
            if (imageMatch.Success)
            {
                var file = Clean(imageMatch.Groups[1].Value);
                // 可能是「26.3.jpg\26.3 Traditional.png」，只取第一个
                var sep = file.IndexOfAny(new[] { '\\', '/' });
                if (sep > 0) file = file.Substring(0, sep);
                summary.ImageFile = file.Trim();
            }

            var sections = SplitSections(wikitext);

            // 「更改」更像玩家关心的更新说明，放前面；「新内容」后面加前缀
            if (sections.TryGetValue("更改", out var changeBody))
            {
                foreach (var line in ExtractItems(changeBody))
                    summary.Highlights.Add(line);
            }

            if (sections.TryGetValue("新内容", out var newBody))
            {
                foreach (var line in ExtractItems(newBody))
                    summary.Highlights.Add("[新增] " + line);
            }

            if (sections.TryGetValue("修复", out var fixBody))
            {
                var fixes = ExtractFixes(fixBody);
                summary.FixCount = fixes.Count;
            }

            // 同一页里可能出现重名，去重保序
            var seen = new HashSet<string>(StringComparer.Ordinal);
            summary.Highlights = summary.Highlights.Where(h => seen.Add(h)).ToList();

            return summary;
        }

        /// <summary>按 == 标题 == 切章节（忽略 === 子标题）。</summary>
        private static Dictionary<string, string> SplitSections(string wikitext)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            var matches = Regex.Matches(wikitext, @"^==(?!=)\s*([^=\n]+?)\s*==\s*$", RegexOptions.Multiline);

            for (int i = 0; i < matches.Count; i++)
            {
                var name = matches[i].Groups[1].Value.Trim();
                var start = matches[i].Index + matches[i].Length;
                var end = i + 1 < matches.Count ? matches[i + 1].Index : wikitext.Length;
                if (end <= start) continue;

                var body = wikitext.Substring(start, end - start);
                if (!result.ContainsKey(name)) result[name] = body;
            }

            return result;
        }

        /// <summary>
        /// 从章节正文里提「对象：改动」条目，同一个对象的多条改动合并成一句，省得刷屏。
        /// 形如：
        ///   '''[[紫颂果]]'''
        ///   * 食用紫颂果不再会传送到[[世界边界]]外。
        /// </summary>
        private static List<string> ExtractItems(string body)
        {
            var order = new List<string>();
            var map = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            var subject = "";

            void Add(string text)
            {
                var key = subject.Length > 0 ? subject : "其他";
                if (!map.TryGetValue(key, out var list))
                {
                    list = new List<string>();
                    map[key] = list;
                    order.Add(key);
                }
                if (!list.Contains(text)) list.Add(text);
            }

            foreach (var raw in body.Split('\n'))
            {
                var line = raw.Trim();

                if (line.Length == 0) continue;
                if (line.StartsWith("{|") || line.StartsWith("|}") || line.StartsWith("|-") || line.StartsWith("|")) continue;
                if (line.StartsWith("{{")) continue;

                if (line.StartsWith("'''"))
                {
                    var title = Clean(Regex.Replace(line, @"'{2,}", ""));
                    if (title.Length > 0 && title.Length < 40) subject = title;
                    continue;
                }

                if (line.StartsWith("*") && !line.StartsWith("**"))
                {
                    var text = Clean(line.TrimStart('*').Trim());
                    if (text.Length >= 2) Add(text);
                }
            }

            var result = new List<string>();
            foreach (var key in order)
            {
                var list = map[key];
                var joined = string.Join("；", list.Take(3));
                if (list.Count > 3) joined += $"（等 {list.Count} 项）";

                var item = key == "其他" ? joined : key + "：" + joined;
                if (item.Length > 140) item = item.Substring(0, 137) + "…";
                result.Add(item);
            }

            return result;
        }

        /// <summary>解析 {{fixes|...|id|描述|...}} 里的漏洞条目。</summary>
        private static List<string> ExtractFixes(string body)
        {
            var list = new List<string>();

            foreach (var raw in body.Split('\n'))
            {
                var line = raw.Trim();

                // |40597|Minecraft内置的全屏模式与macOS的全屏相互影响…
                var m = Regex.Match(line, @"^\|\s*(\d+)\s*\|(.+)$");
                if (!m.Success) continue;

                var desc = Clean(m.Groups[2].Value);
                if (desc.Length >= 2) list.Add(desc);
            }

            return list;
        }

        /// <summary>把 wikitext 洗成人话。</summary>
        private static string Clean(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";

            s = Regex.Replace(s, @"<ref[^>]*/\s*>", "");
            s = Regex.Replace(s, @"<ref.*?</ref>", "", RegexOptions.Singleline);
            s = Regex.Replace(s, @"<[^>]+>", "");

            // {{slink|页面|章节}} → 章节；其它模板直接丢掉
            for (int i = 0; i < 3; i++)
                s = Regex.Replace(s, @"\{\{slink\|[^|}]*\|([^|}]+)[^}]*\}\}", "$1");

            for (int i = 0; i < 3; i++)
                s = Regex.Replace(s, @"\{\{[^{}]*\}\}", "");

            s = Regex.Replace(s, @"\[\[[^\]|]*\|([^\]]*)\]\]", "$1");
            s = Regex.Replace(s, @"\[\[([^\]]*)\]\]", "$1");
            s = Regex.Replace(s, @"'{2,}", "");
            s = Regex.Replace(s, @"\[\s*https?://\S+\s*([^\]]*)\]", "$1");

            s = WebUtility.HtmlDecode(s);
            s = Regex.Replace(s, @"\s{2,}", " ");
            return s.Trim().Trim('，', ',', '。', ';', '；');
        }

        // ---------------- 缓存 ----------------

        private static WikiUpdateSummary? ReadCache(string versionId)
        {
            try
            {
                var file = CacheFile(versionId);
                if (!File.Exists(file)) return null;

                var json = File.ReadAllText(file);
                var s = JsonSerializer.Deserialize<WikiUpdateSummary>(json);
                if (s == null) return null;
                if (string.IsNullOrEmpty(s.Url)) s.Url = PageUrl(versionId);
                return s;
            }
            catch { return null; }
        }

        private static void WriteCache(string versionId, WikiUpdateSummary summary)
        {
            try
            {
                Directory.CreateDirectory(CacheDir);
                File.WriteAllText(CacheFile(versionId), JsonSerializer.Serialize(summary));
            }
            catch { }
        }
    }
}
