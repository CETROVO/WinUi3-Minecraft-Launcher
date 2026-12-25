using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace WinUi3_Minecraft_Launcher
{
    /// <summary>Mojang 版本清单里的一个版本条目。</summary>
    public class MojangVersionEntry
    {
        public string Id { get; set; } = "";
        public string Type { get; set; } = "";
        public DateTime ReleaseTime { get; set; }
        public string Url { get; set; } = "";
    }

    /// <summary>版本清单的 latest 段（正式版 + 最新快照）。</summary>
    public class MojangLatestInfo
    {
        public MojangVersionEntry? Release { get; set; }
        public MojangVersionEntry? Snapshot { get; set; }

        /// <summary>清单里最近的若干个正式版（含最新），用于「往期更新」。</summary>
        public List<MojangVersionEntry> RecentReleases { get; set; } = new();

        public DateTime FetchedAt { get; set; }
        public bool FromCache { get; set; }

        /// <summary>缓存结构版本。老缓存（快照取的是 latest.snapshot）直接丢弃。</summary>
        public int Schema { get; set; }

        /// <summary>快照比正式版新才值得展示（正式版发布后 latest.snapshot 往往还是老的预发布）。</summary>
        public bool SnapshotIsNewer =>
            Snapshot != null && Release != null && Snapshot.ReleaseTime > Release.ReleaseTime;
    }

    /// <summary>
    /// Mojang 官方版本清单。信标 API 在「最新是正式版」时不返回快照，
    /// 这里补上 latest.snapshot，用来做「最新预览版」卡片。
    /// </summary>
    public static class MojangVersionService
    {
        private const string ManifestUrl = "https://launchermeta.mojang.com/mc/game/version_manifest_v2.json";
        private const int CacheSchema = 2;
        private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(30);

        private static readonly HttpClient Http = CreateClient();
        private static readonly SemaphoreSlim Gate = new(1, 1);

        private static HttpClient CreateClient()
        {
            var c = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
            c.DefaultRequestHeaders.UserAgent.ParseAdd("WML-Launcher/0.2.1-beta.4");
            return c;
        }

        private static string CacheDir => Path.Combine(AppPaths.ConfigDir, "Cache");
        private static string CacheFile => Path.Combine(CacheDir, "mojang_latest.json");

        public static async Task<MojangLatestInfo?> GetLatestAsync(bool force = false, CancellationToken ct = default)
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
                    var json = await Http.GetStringAsync(ManifestUrl, ct);
                    var info = Parse(json);
                    if (info == null) return cached;

                    info.FetchedAt = DateTime.Now;
                    info.FromCache = false;
                    WriteCache(info);
                    return info;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    return cached;
                }
            }
            finally
            {
                Gate.Release();
            }
        }

        private static MojangLatestInfo? Parse(string json)
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (!root.TryGetProperty("latest", out var latest)) return null;
            if (!root.TryGetProperty("versions", out var versions) || versions.ValueKind != JsonValueKind.Array) return null;

            var releaseId = latest.TryGetProperty("release", out var r) ? r.GetString() : null;
            var snapshotId = latest.TryGetProperty("snapshot", out var s) ? s.GetString() : null;

            var info = new MojangLatestInfo();

            MojangVersionEntry ReadEntry(JsonElement v, string id)
            {
                var entry = new MojangVersionEntry
                {
                    Id = id,
                    Type = v.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "",
                    Url = v.TryGetProperty("url", out var u) ? u.GetString() ?? "" : ""
                };

                if (v.TryGetProperty("releaseTime", out var rt) &&
                    DateTime.TryParse(rt.GetString(), out var dt))
                {
                    entry.ReleaseTime = dt.ToLocalTime();
                }

                return entry;
            }

            foreach (var v in versions.EnumerateArray())
            {
                var id = v.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                if (string.IsNullOrEmpty(id)) continue;

                var type = v.TryGetProperty("type", out var t2) ? t2.GetString() ?? "" : "";

                // 清单本身按发布时间倒序，取前几个 release 就是「往期」
                if (type == "release" && info.RecentReleases.Count < 6)
                    info.RecentReleases.Add(ReadEntry(v, id));

                if (id == releaseId) info.Release = ReadEntry(v, id);

                // latest.snapshot 在「刚发正式版」时会指回正式版自己（26.4.1 就是这么来的），
                // 所以这里直接从倒序清单里抓第一条 type=snapshot，才是真正的最新快照。
                if (info.Snapshot == null && type == "snapshot")
                    info.Snapshot = ReadEntry(v, id);
                else if (info.Snapshot == null && id == snapshotId && id != releaseId)
                    info.Snapshot = ReadEntry(v, id);   // 兜底：清单里没标 snapshot 时按 latest 字段来

                if (info.Release != null && info.Snapshot != null && info.RecentReleases.Count >= 6) break;
            }

            return info;
        }

        private static MojangLatestInfo? ReadCache()
        {
            try
            {
                if (!File.Exists(CacheFile)) return null;
                var info = JsonSerializer.Deserialize<MojangLatestInfo>(File.ReadAllText(CacheFile));
                if (info == null || info.Schema != CacheSchema) return null;
                return info;
            }
            catch { return null; }
        }

        private static void WriteCache(MojangLatestInfo info)
        {
            try
            {
                Directory.CreateDirectory(CacheDir);
                info.Schema = CacheSchema;
                File.WriteAllText(CacheFile, JsonSerializer.Serialize(info));
            }
            catch { }
        }
    }
}
