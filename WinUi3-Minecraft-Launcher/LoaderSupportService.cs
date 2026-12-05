using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace WinUi3_Minecraft_Launcher
{
    /// <summary>某个 MC 版本到底能吃哪些加载器。</summary>
    public sealed class LoaderAvailability
    {
        public bool Fabric { get; set; }
        public bool Quilt { get; set; }
        public bool Forge { get; set; }
        public bool NeoForge { get; set; }
        public bool OptiFine { get; set; }
        public bool LiteLoader { get; set; }

        /// <summary>true = 数据来自官方接口；false = 接口没拉到，走的规则推断。</summary>
        public bool FromTable { get; set; }

        public bool AnyLoader => Fabric || Quilt || Forge || NeoForge || OptiFine || LiteLoader;
    }

    /// <summary>
    /// 加载器支持判断——全部动态拉，代码里一个版本号都不写。
    /// 七个接口并发查一次，结果缓存 6 小时；哪一项没拉到，那一项单独走规则兜底，不影响别的。
    /// </summary>
    public static class LoaderSupportService
    {
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };

        private const int CacheHours = 6;

        private sealed class LoaderSets
        {
            public HashSet<string>? AllVersions;
            public HashSet<string>? Fabric;
            public HashSet<string>? Quilt;
            public HashSet<string>? Forge;
            public HashSet<string>? NeoForge;
            public HashSet<string>? OptiFine;
            public HashSet<string>? LiteLoader;
        }

        private static LoaderSets? _cache;
        private static DateTime _cacheTime = DateTime.MinValue;
        private static readonly SemaphoreSlim Gate = new(1, 1);
        private static readonly object Sync = new();

        /// <summary>这批数据是什么时候拉到的，UI 上可以显示"x 分钟前更新"。</summary>
        public static DateTime? LastUpdated
        {
            get { lock (Sync) return _cache == null ? null : _cacheTime; }
        }

        /// <summary>丢掉缓存，下一次 DetectAsync 会重新拉。</summary>
        public static void InvalidateCache()
        {
            lock (Sync)
            {
                _cache = null;
                _cacheTime = DateTime.MinValue;
            }
        }

        /// <summary>
        /// 手动刷新：绕过缓存强制重拉；七个接口全炸时保留上一次的数据，不把列表刷成空。
        /// </summary>
        public static Task<LoaderAvailability> RefreshAsync(string mcVersion) => DetectCoreAsync(mcVersion, force: true);

        // ================= 对外入口 =================

        public static Task<LoaderAvailability> DetectAsync(string mcVersion) => DetectCoreAsync(mcVersion, force: false);

        private static async Task<LoaderAvailability> DetectCoreAsync(string mcVersion, bool force)
        {
            var raw = (mcVersion ?? "").Trim();

            if (raw.Length == 0 || raw.StartsWith("Java_Force", StringComparison.OrdinalIgnoreCase))
                return new LoaderAvailability();

            var sets = await GetSetsAsync(force);

            if (IsKnown(sets, raw))
                return FromSets(sets, raw);

            var numeric = NumericPrefix(raw);
            if (numeric.Length > 0 && numeric != raw && IsKnown(sets, numeric))
                return FromSets(sets, numeric);

            return RuleBased(numeric.Length > 0 ? numeric : raw);
        }

        /// <summary>某个加载器支持的全部 MC 版本（给列表页/调试用）。</summary>
        public static async Task<IReadOnlyCollection<string>?> GetSupportedVersionsAsync(string loader)
        {
            var sets = await GetSetsAsync(force: false);
            var set = loader switch
            {
                "Fabric" => sets.Fabric,
                "Quilt" => sets.Quilt,
                "Forge" => sets.Forge,
                "NeoForge" => sets.NeoForge,
                "OptiFine" => sets.OptiFine,
                "LiteLoader" => sets.LiteLoader,
                _ => null
            };
            return set?.ToList();
        }

        // ================= 数据获取（并发、逐项失败不互相拖累） =================

        private static async Task<LoaderSets> GetSetsAsync(bool force)
        {
            if (!force)
            {
                var quick = _cache;
                if (quick != null && (DateTime.Now - _cacheTime).TotalHours < CacheHours)
                    return quick;
            }

            await Gate.WaitAsync();
            try
            {
                if (!force && _cache != null && (DateTime.Now - _cacheTime).TotalHours < CacheHours)
                    return _cache;

                var previous = _cache;
                var previousTime = _cacheTime;

                var sets = new LoaderSets();

                // 七个接口并发拉，任何一个挂了都只影响它自己
                await Task.WhenAll(
                    SafeFillAsync(() => FetchMojangVersionsAsync(), v => sets.AllVersions = v),
                    SafeFillAsync(() => FetchGameListAsync("https://meta.fabricmc.net/v2/versions/game"), v => sets.Fabric = v),
                    SafeFillAsync(() => FetchGameListAsync("https://meta.quiltmc.org/v3/versions/game"), v => sets.Quilt = v),
                    SafeFillAsync(() => FetchForgeAsync(), v => sets.Forge = v),
                    SafeFillAsync(() => FetchNeoForgeAsync(), v => sets.NeoForge = v),
                    SafeFillAsync(() => FetchOptiFineAsync(), v => sets.OptiFine = v),
                    SafeFillAsync(() => FetchLiteLoaderAsync(), v => sets.LiteLoader = v)
                );

                var gotSomething = sets.AllVersions != null || sets.Fabric != null || sets.Quilt != null
                                || sets.Forge != null || sets.NeoForge != null
                                || sets.OptiFine != null || sets.LiteLoader != null;

                if (gotSomething)
                {
                    lock (Sync)
                    {
                        _cache = sets;
                        _cacheTime = DateTime.Now;
                    }
                    return sets;
                }

                // 一个都没拉到：手动刷新时把旧数据放回去，别让用户白点
                lock (Sync)
                {
                    if (previous != null)
                    {
                        _cache = previous;
                        _cacheTime = previousTime;
                        return previous;
                    }
                }

                return sets;
            }
            finally
            {
                Gate.Release();
            }
        }

        private static async Task SafeFillAsync(Func<Task<HashSet<string>?>> fetch, Action<HashSet<string>?> assign)
        {
            try
            {
                var value = await fetch();
                if (value != null) assign(value);
            }
            catch
            {
                // 单项失败就这样，不填，Detect 时那一项自动走规则
            }
        }

        private static async Task<HashSet<string>?> FetchMojangVersionsAsync()
        {
            var json = await Http.GetStringAsync("https://launchermeta.mojang.com/mc/game/version_manifest_v2.json");
            using var doc = JsonDocument.Parse(json);

            if (!doc.RootElement.TryGetProperty("versions", out var versions))
                return null;

            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var v in versions.EnumerateArray())
            {
                if (v.TryGetProperty("id", out var id) && id.GetString() is string s && s.Length > 0)
                    set.Add(s);
            }
            return set.Count > 0 ? set : null;
        }

        /// <summary>Fabric / Quilt 的 game 列表，结构一样：[{"version":"1.20.1","stable":true}]</summary>
        private static async Task<HashSet<string>?> FetchGameListAsync(string url)
        {
            var json = await Http.GetStringAsync(url);
            using var doc = JsonDocument.Parse(json);

            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return null;

            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                if (e.TryGetProperty("version", out var v) && v.GetString() is string s && s.Length > 0)
                    set.Add(s);
            }
            return set.Count > 0 ? set : null;
        }

        /// <summary>BMCLAPI 的 forge 全量 MC 列表：["1.7.10","1.12.2",...]</summary>
        private static async Task<HashSet<string>?> FetchForgeAsync()
        {
            var json = await Http.GetStringAsync("https://bmclapi2.bangbang93.com/forge/minecraft");
            using var doc = JsonDocument.Parse(json);

            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return null;

            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                var s = e.GetString();
                if (!string.IsNullOrEmpty(s)) set.Add(s);
            }
            return set.Count > 0 ? set : null;
        }

        /// <summary>NeoForge 走 maven-metadata：20.4.x 对应 1.20.4，26.3.x 对应 26.3，1.20.1 另有 forge 分支。</summary>
        private static async Task<HashSet<string>?> FetchNeoForgeAsync()
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var modern = await FetchMavenVersionsAsync("https://bmclapi2.bangbang93.com/maven/net/neoforged/neoforge/maven-metadata.xml");
            if (modern != null)
            {
                foreach (var v in modern)
                {
                    var mc = NeoForgeVersionToMc(v);
                    if (!string.IsNullOrEmpty(mc)) set.Add(mc);
                }
            }

            var legacy = await FetchMavenVersionsAsync("https://bmclapi2.bangbang93.com/maven/net/neoforged/forge/maven-metadata.xml");
            if (legacy != null)
            {
                foreach (var v in legacy)
                {
                    var m = Regex.Match(v, @"^(1\.\d+\.\d+)-");
                    if (m.Success) set.Add(m.Groups[1].Value);
                }
            }

            return set.Count > 0 ? set : null;
        }

        private static async Task<List<string>?> FetchMavenVersionsAsync(string url)
        {
            var xml = await Http.GetStringAsync(url);
            var doc = XDocument.Parse(xml);
            var list = doc.Descendants("version").Select(x => x.Value.Trim()).Where(x => x.Length > 0).ToList();
            return list.Count > 0 ? list : null;
        }

        /// <summary>20.4.237 → 1.20.4；21.0.30-beta → 1.21；26.3.0.119 → 26.3</summary>
        private static string? NeoForgeVersionToMc(string version)
        {
            if (string.IsNullOrEmpty(version)) return null;

            var parts = version.Split('.');
            if (parts.Length < 2 || !int.TryParse(parts[0], out var major)) return null;

            if (major >= 24) return $"{parts[0]}.{TrimBeta(parts[1])}";
            if (major >= 20 && int.TryParse(parts[1], out var minor))
                return minor == 0 ? $"1.{major}" : $"1.{major}.{minor}";

            return null;
        }

        private static string TrimBeta(string part)
        {
            var idx = part.IndexOfAny(new[] { '-', '+' });
            return idx < 0 ? part : part.Substring(0, idx);
        }

        /// <summary>OptiFine 的 versionList，每条带 mcversion。</summary>
        private static async Task<HashSet<string>?> FetchOptiFineAsync()
        {
            var json = await Http.GetStringAsync("https://bmclapi2.bangbang93.com/optifine/versionList");
            using var doc = JsonDocument.Parse(json);

            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return null;

            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                if (e.TryGetProperty("mcversion", out var v) && v.GetString() is string s && s.Length > 0)
                    set.Add(s);
            }
            return set.Count > 0 ? set : null;
        }

        /// <summary>LiteLoader 的 versions.json，键就是它支持过的 MC 版本。</summary>
        private static async Task<HashSet<string>?> FetchLiteLoaderAsync()
        {
            var json = await Http.GetStringAsync("https://dl.liteloader.com/versions/versions.json");
            using var doc = JsonDocument.Parse(json);

            if (!doc.RootElement.TryGetProperty("versions", out var versions) || versions.ValueKind != JsonValueKind.Object)
                return null;

            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in versions.EnumerateObject())
            {
                if (!string.IsNullOrEmpty(p.Name)) set.Add(p.Name);
            }
            return set.Count > 0 ? set : null;
        }

        // ================= 判断与兜底 =================

        private static bool IsKnown(LoaderSets sets, string version)
        {
            if (string.IsNullOrEmpty(version)) return false;

            if (sets.AllVersions != null)
                return sets.AllVersions.Contains(version);

            // 清单都没拉到，就任何加载器集合认识它也算
            return Any(sets.Fabric, version) || Any(sets.Quilt, version) || Any(sets.Forge, version)
                || Any(sets.NeoForge, version) || Any(sets.OptiFine, version) || Any(sets.LiteLoader, version);
        }

        private static bool Any(HashSet<string>? set, string version) => set != null && set.Contains(version);

        private static LoaderAvailability FromSets(LoaderSets sets, string version) => new()
        {
            Fabric = sets.Fabric?.Contains(version) ?? RuleFabric(version),
            Quilt = sets.Quilt?.Contains(version) ?? RuleQuilt(version),
            Forge = sets.Forge?.Contains(version) ?? RuleForge(version),
            NeoForge = sets.NeoForge?.Contains(version) ?? RuleNeoForge(version),
            OptiFine = sets.OptiFine?.Contains(version) ?? RuleOptiFine(version),
            LiteLoader = sets.LiteLoader?.Contains(version) ?? RuleLiteLoader(version),
            FromTable = true
        };

        private static string NumericPrefix(string version)
        {
            var m = Regex.Match(version, @"^\d+\.\d+(?:\.\d+)?");
            return m.Success ? m.Value : "";
        }

        private static LoaderAvailability RuleBased(string version)
        {
            // b1.7.3 / a1.2.6 这种远古版，解析不出数字就是没加载器，只剩原版
            if (string.IsNullOrEmpty(version) || !char.IsDigit(version[0]))
                return new LoaderAvailability();

            return new LoaderAvailability
            {
                Fabric = RuleFabric(version),
                Quilt = RuleQuilt(version),
                Forge = RuleForge(version),
                NeoForge = RuleNeoForge(version),
                OptiFine = RuleOptiFine(version),
                LiteLoader = RuleLiteLoader(version),
                FromTable = false
            };
        }

        private static bool RuleFabric(string v) => Compare(v, "1.14") >= 0;
        private static bool RuleQuilt(string v) => Compare(v, "1.14") >= 0;
        private static bool RuleNeoForge(string v) => Compare(v, "1.20.1") >= 0;
        private static bool RuleForge(string v) => Compare(v, "1.0") >= 0;
        private static bool RuleOptiFine(string v) => Compare(v, "1.7.10") >= 0;
        private static bool RuleLiteLoader(string v) => Compare(v, "1.5.2") >= 0 && Compare(v, "1.12.2") <= 0;

        /// <summary>只认前三段数字，1.12.2 小于 1.14 这种判断。</summary>
        private static int Compare(string a, string b)
        {
            var pa = Parse(a);
            var pb = Parse(b);
            if (pa == null || pb == null) return 1; // 解析不了就当支持，宁可多给也别少给

            for (int i = 0; i < 3; i++)
            {
                if (pa[i] != pb[i]) return pa[i].CompareTo(pb[i]);
            }
            return 0;
        }

        private static int[]? Parse(string version)
        {
            if (string.IsNullOrWhiteSpace(version)) return null;

            var clean = new string(version.TakeWhile(c => char.IsDigit(c) || c == '.').ToArray());
            var parts = clean.Split('.', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) return null;

            var result = new int[3];
            for (int i = 0; i < 3 && i < parts.Length; i++)
            {
                int.TryParse(parts[i], out result[i]);
            }
            return result;
        }
    }
}
