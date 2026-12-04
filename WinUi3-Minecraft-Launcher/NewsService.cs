using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace WinUi3_Minecraft_Launcher
{
    /// <summary>一张版本新闻卡（最新正式版 / 最新快照）。</summary>
    public class NewsCardInfo
    {
        public string VersionType { get; set; } = "";
        public string Intro { get; set; } = "";
        public string ImageUrl { get; set; } = "";
        public string Translator { get; set; } = "";
        public string OfficialLink { get; set; } = "";
        public string WikiLink { get; set; } = "";

        public string ServerJar { get; set; } = "";

        public string HomepageJsonLink { get; set; } = "";
        public string VersionId { get; set; } = "";
        public string Title { get; set; } = "";

        public string TypeBadge => VersionType?.ToLowerInvariant() switch
        {
            "release" => "正式版",
            "snapshot" => "快照版",
            "old_beta" => "远古 Beta",
            "old_alpha" => "远古 Alpha",
            _ => string.IsNullOrEmpty(VersionType) ? "版本" : VersionType
        };
    }

    public class NewsFeed
    {
        public DateTime FetchedAt { get; set; }
        public NewsCardInfo? Release { get; set; }
        public NewsCardInfo? Snapshot { get; set; }
        public bool FromCache { get; set; }

        public bool HasAny => Release != null || Snapshot != null;
    }

    /// <summary>
    /// 「最亮的信标」做的新闻主页数据源（PCL2-NewsHomepage-API）。
    /// 对方限 6qph，所以本地缓存 30 分钟，页面每次进来先读缓存，过期才发请求；
    /// 请求失败直接拿旧缓存顶上，绝不因为接口挂了就让主页空着。
    /// </summary>
    public static class NewsService
    {
        private const string ApiUrl = "https://news.bugjump.net/apis/versions/latest";
        private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(30);

        private static readonly HttpClient Http = CreateClient();
        private static readonly SemaphoreSlim Gate = new(1, 1);

        private static HttpClient CreateClient()
        {
            var c = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            c.DefaultRequestHeaders.UserAgent.ParseAdd("WML-Launcher/0.2.1-beta.4");
            return c;
        }

        private static string CacheDir => Path.Combine(AppPaths.ConfigDir, "Cache");
        private static string CacheFile => Path.Combine(CacheDir, "news.json");

        /// <summary>
        /// force=false：缓存没过期就只用缓存；force=true：强制刷新（仍会在失败时回退缓存）。
        /// </summary>
        public static async Task<NewsFeed> LoadAsync(bool force = false, CancellationToken ct = default)
        {
            await Gate.WaitAsync(ct);
            try
            {
                var cached = ReadCache();

                if (!force && cached != null && DateTime.Now - cached.FetchedAt < CacheTtl)
                {
                    cached.FromCache = true;
                    return cached;
                }

                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, ApiUrl);
                    req.Headers.TryAddWithoutValidation("Accept", "application/json");
                    // 对方要求别高频轮询，这里顺带把自己是谁写清楚
                    req.Headers.TryAddWithoutValidation("Referer", "https://news.bugjump.net/");

                    using var resp = await Http.SendAsync(req, ct);
                    resp.EnsureSuccessStatusCode();

                    var raw = await resp.Content.ReadAsStringAsync(ct);
                    var feed = Parse(raw);
                    feed.FetchedAt = DateTime.Now;
                    feed.FromCache = false;

                    WriteCache(raw, feed.FetchedAt);
                    return feed;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    // 网络挂了：有旧缓存就用旧的，没有就返回空
                    if (cached != null)
                    {
                        cached.FromCache = true;
                        return cached;
                    }
                    throw;
                }
            }
            finally
            {
                Gate.Release();
            }
        }

        private static NewsFeed Parse(string raw)
        {
            var feed = new NewsFeed();
            using var doc = JsonDocument.Parse(raw);

            if (doc.RootElement.TryGetProperty("release", out var release) && release.ValueKind == JsonValueKind.Object)
                feed.Release = ParseCard(release);

            if (doc.RootElement.TryGetProperty("snapshot", out var snapshot) && snapshot.ValueKind == JsonValueKind.Object)
                feed.Snapshot = ParseCard(snapshot);

            return feed;
        }

        private static NewsCardInfo ParseCard(JsonElement el) => new()
        {
            VersionType = Str(el, "version-type"),
            Intro = Str(el, "intro"),
            ImageUrl = AbsoluteImage(Str(el, "version-image-link")),
            Translator = Str(el, "translator"),
            OfficialLink = Str(el, "official-link"),
            WikiLink = Str(el, "wiki-link"),
            ServerJar = Str(el, "server-jar"),
            HomepageJsonLink = Str(el, "homepage-json-link"),
            VersionId = Str(el, "version-id"),
            Title = Str(el, "title")
        };

        /// <summary>接口给的配图可能是站内相对路径，这里补全成绝对地址。</summary>
        private static string AbsoluteImage(string url)
        {
            if (string.IsNullOrEmpty(url)) return "";
            if (url.StartsWith("//", StringComparison.Ordinal)) return "https:" + url;
            if (url.StartsWith("/", StringComparison.Ordinal)) return "https://news.bugjump.net" + url;
            return url;
        }

        private static string Str(JsonElement el, string name) =>
            el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

        // ---------------- 缓存 ----------------

        private static NewsFeed? ReadCache()
        {
            try
            {
                if (!File.Exists(CacheFile)) return null;

                var json = File.ReadAllText(CacheFile);
                using var doc = JsonDocument.Parse(json);

                if (!doc.RootElement.TryGetProperty("raw", out var rawEl)) return null;
                var raw = rawEl.GetString();
                if (string.IsNullOrEmpty(raw)) return null;

                var feed = Parse(raw);

                if (doc.RootElement.TryGetProperty("fetchedAt", out var t) &&
                    DateTime.TryParse(t.GetString(), out var dt))
                {
                    feed.FetchedAt = dt;
                }

                return feed;
            }
            catch { return null; }
        }

        private static void WriteCache(string raw, DateTime fetchedAt)
        {
            try
            {
                Directory.CreateDirectory(CacheDir);
                var wrapper = JsonSerializer.Serialize(new
                {
                    fetchedAt = fetchedAt.ToString("o"),
                    raw
                });
                File.WriteAllText(CacheFile, wrapper);
            }
            catch { }
        }

        public static string FormatFetchedAt(DateTime t) => t.ToString("HH:mm");
    }
}
