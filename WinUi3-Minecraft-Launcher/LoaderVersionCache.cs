using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace WinUi3_Minecraft_Launcher
{
    /// <summary>
    /// 加载器版本清单的内存缓存 + 启动预热。
    ///
    /// 以前是「点哪个加载器才去拉哪个」，网慢的时候点开 Fabric 要转三秒圈。
    /// 现在启动器一打开就在后台把最近几个版本 × 六种加载器的清单全部拉好，
    /// 用户点进去是直接从内存取，0 网络等待。
    ///
    /// 约定：所有方法返回的列表都是「最新在前」的展示顺序，UI 层直接往里倒就行。
    /// </summary>
    public static class LoaderVersionCache
    {
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };

        /// <summary>key → 拉取任务，同一个 key 并发只会真正请求一次。</summary>
        private static readonly ConcurrentDictionary<string, Lazy<Task<List<string>>>> Memo =
            new ConcurrentDictionary<string, Lazy<Task<List<string>>>>(StringComparer.OrdinalIgnoreCase);

        private static Lazy<Task<Dictionary<string, string>>>? _liteLoaderMap;
        private static readonly object LiteLock = new object();

        static LoaderVersionCache()
        {
            Http.DefaultRequestHeaders.UserAgent.ParseAdd("WML-Launcher/1.0");
        }

        // ================= 对外：按加载器取版本列表 =================

        public static Task<List<string>> GetFabricLoadersAsync(string mcVersion) =>
            Memoized($"fabric|{mcVersion}", () =>
                FetchLoaderListAsync($"https://meta.fabricmc.net/v2/versions/loader/{Uri.EscapeDataString(mcVersion)}"));

        public static Task<List<string>> GetQuiltLoadersAsync(string mcVersion) =>
            Memoized($"quilt|{mcVersion}", () =>
                FetchLoaderListAsync($"https://meta.quiltmc.org/v3/versions/loader/{Uri.EscapeDataString(mcVersion)}"));

        public static Task<List<string>> GetFabricApiAsync(string mcVersion) =>
            Memoized($"fabricapi|{mcVersion}", () => FetchFabricApiAsync(mcVersion));

        public static Task<List<string>> GetForgeLoadersAsync(string mcVersion) =>
            Memoized($"forge|{mcVersion}", () => FetchForgeAsync(mcVersion));

        public static Task<List<string>> GetOptiFineAsync(string mcVersion) =>
            Memoized($"optifine|{mcVersion}", () => FetchOptiFineAsync(mcVersion));

        public static Task<List<string>> GetNeoForgeLoadersAsync(string mcVersion) =>
            Memoized($"neoforge|{mcVersion}", () => FetchNeoForgeAsync(mcVersion));

        public static async Task<List<string>> GetLiteLoaderAsync(string mcVersion)
        {
            try
            {
                var map = await GetLiteLoaderMapAsync().ConfigureAwait(false);
                return map.TryGetValue(mcVersion ?? "", out var version) && !string.IsNullOrEmpty(version)
                    ? new List<string> { version }
                    : new List<string>();
            }
            catch
            {
                // 失败就别把这个坏结果永久留在 _liteLoaderMap 里
                lock (LiteLock) { _liteLoaderMap = null; }
                throw;
            }
        }

        /// <summary>某个 key 是不是已经拉好了（调试/日志用）。</summary>
        public static bool IsReady(string key) =>
            Memo.TryGetValue(key, out var lazy) && lazy.IsValueCreated && lazy.Value.IsCompletedSuccessfully;

        // ================= 缓存骨架 =================

        private static Task<List<string>> Memoized(string key, Func<Task<List<string>>> factory)
        {
            // 注意：lambda 参数别用 _ ，否则下面 out _ 会被解析成那个参数（CS1503）
            var lazy = Memo.GetOrAdd(key, k => new Lazy<Task<List<string>>>(async () =>
            {
                try
                {
                    return await factory().ConfigureAwait(false);
                }
                catch
                {
                    // 失败不缓存，用户下次点还能再试
                    Memo.TryRemove(k, out var _discard);
                    throw;
                }
            }));

            return lazy.Value;
        }

        // ================= 启动预热 =================

        /// <summary>
        /// 启动器一开就在后台跑：先做加载器可用性检测（七个接口一次性拉齐、缓存 6 小时），
        /// 再把「最新正式版 + 本地最近几个实例的基础版本」的加载器版本清单全部预取。
        /// 全程不抛异常，失败只写日志。
        /// </summary>
        public static async Task StartBackgroundWarmupAsync()
        {
            try
            {
                var targets = await CollectTargetVersionsAsync().ConfigureAwait(false);
                if (targets.Count == 0) return;

                LogService.Info($"加载器预热开始：{string.Join(", ", targets)}");

                foreach (var mc in targets)
                {
                    // 🚨 有下载任务在跑时，预热必须先让路。
                    // 预热是 7 个接口 × 好几个版本的并发，全打在 bmclapi 上，
                    // 一旦把它打成 429，正在下载的版本 JSON / jar 就会跟着进冷却，界面看着像卡死。
                    while (DownloadCenter.IsRunning)
                        await Task.Delay(3000).ConfigureAwait(false);

                    LoaderAvailability availability;
                    try
                    {
                        availability = await LoaderSupportService.DetectAsync(mc).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        LogService.Warn($"预热 {mc} 的加载器可用性失败：{ex.Message}");
                        continue;
                    }

                    var jobs = new List<Task>();

                    if (availability.Fabric)
                    {
                        jobs.Add(Swallow(GetFabricLoadersAsync(mc)));
                        jobs.Add(Swallow(GetFabricApiAsync(mc)));
                    }
                    if (availability.Quilt) jobs.Add(Swallow(GetQuiltLoadersAsync(mc)));
                    if (availability.Forge) jobs.Add(Swallow(GetForgeLoadersAsync(mc)));
                    if (availability.NeoForge) jobs.Add(Swallow(GetNeoForgeLoadersAsync(mc)));
                    if (availability.OptiFine) jobs.Add(Swallow(GetOptiFineAsync(mc)));
                    if (availability.LiteLoader) jobs.Add(Swallow(GetLiteLoaderAsync(mc)));

                    if (jobs.Count == 0) continue;

                    await Task.WhenAll(jobs).ConfigureAwait(false);
                    LogService.Info($"加载器预热完成：{mc}（{jobs.Count} 个清单）");

                    // 两个版本之间喘口气，别把 bmclapi 的短时配额一口气吃光
                    await Task.Delay(800).ConfigureAwait(false);
                }

                LogService.Info("加载器预热全部结束");
            }
            catch (Exception ex)
            {
                LogService.Warn($"加载器预热异常终止：{ex.Message}");
            }
        }

        private static async Task Swallow(Task task)
        {
            try { await task.ConfigureAwait(false); }
            catch { }
        }

        /// <summary>最新正式版 + 本地最近 4 个实例的基础版本。</summary>
        private static async Task<List<string>> CollectTargetVersionsAsync()
        {
            var list = new List<string>();

            try
            {
                var json = await Http.GetStringAsync("https://launchermeta.mojang.com/mc/game/version_manifest_v2.json").ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("latest", out var latest)
                    && latest.TryGetProperty("release", out var release)
                    && release.GetString() is string releaseVersion
                    && releaseVersion.Length > 0)
                {
                    list.Add(releaseVersion);
                }
            }
            catch { }

            try
            {
                var mcDir = LauncherState.CurrentMinecraftPath;
                if (!string.IsNullOrEmpty(mcDir))
                {
                    var root = Path.Combine(mcDir, "versions");
                    if (Directory.Exists(root))
                    {
                        var recent = new DirectoryInfo(root).GetDirectories()
                            .Where(d => File.Exists(Path.Combine(d.FullName, d.Name + ".json")))
                            .OrderByDescending(d => d.LastWriteTimeUtc)
                            .Take(4);

                        foreach (var dir in recent)
                        {
                            try
                            {
                                var info = InstanceInstallService.Inspect(mcDir, dir.Name);
                                var baseVersion = string.IsNullOrEmpty(info.BaseVersion) ? dir.Name : info.BaseVersion;
                                if (!string.IsNullOrEmpty(baseVersion)) list.Add(baseVersion);
                            }
                            catch { }
                        }
                    }
                }
            }
            catch { }

            return list
                .Where(v => !string.IsNullOrWhiteSpace(v) && !v.StartsWith("Java_Force", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        // ================= 具体拉取 =================

        /// <summary>Fabric / Quilt 的 loader 接口结构一致：[{ loader: { version } }]，本身最新在前。</summary>
        private static async Task<List<string>> FetchLoaderListAsync(string url)
        {
            var json = await Http.GetStringAsync(url).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);

            var list = new List<string>();

            if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;

            foreach (var element in doc.RootElement.EnumerateArray())
            {
                if (element.TryGetProperty("loader", out var loader)
                    && loader.TryGetProperty("version", out var version)
                    && version.GetString() is string ver
                    && ver.Length > 0)
                {
                    list.Add(ver);
                }
            }

            return list;
        }

        private static async Task<List<string>> FetchFabricApiAsync(string mcVersion)
        {
            var url = $"https://api.modrinth.com/v2/project/fabric-api/version?game_versions=[\"{Uri.EscapeDataString(mcVersion)}\"]&loaders=[\"fabric\"]";
            var json = await Http.GetStringAsync(url).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);

            var list = new List<string>();

            if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;

            foreach (var element in doc.RootElement.EnumerateArray())
            {
                if (element.TryGetProperty("version_number", out var ver) && ver.GetString() is string s && s.Length > 0)
                    list.Add(s);
            }

            return list;
        }

        /// <summary>Forge：BMCLAPI 按 MC 版本查，接口旧的在前面，翻转成新的在前。</summary>
        private static async Task<List<string>> FetchForgeAsync(string mcVersion)
        {
            var json = await Http.GetStringAsync($"https://bmclapi2.bangbang93.com/forge/minecraft/{Uri.EscapeDataString(mcVersion)}").ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);

            var list = new List<string>();

            if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;

            foreach (var element in doc.RootElement.EnumerateArray())
            {
                if (element.TryGetProperty("version", out var ver) && ver.GetString() is string s && s.Length > 0)
                    list.Add(s);
            }

            list.Reverse();
            return list;
        }

        private static async Task<List<string>> FetchOptiFineAsync(string mcVersion)
        {
            var json = await Http.GetStringAsync($"https://bmclapi2.bangbang93.com/optifine/{Uri.EscapeDataString(mcVersion)}").ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);

            var list = new List<string>();

            if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;

            foreach (var element in doc.RootElement.EnumerateArray())
            {
                var type = element.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
                var patch = element.TryGetProperty("patch", out var p) ? p.GetString() ?? "" : "";
                if (!string.IsNullOrEmpty(type) && !string.IsNullOrEmpty(patch))
                    list.Add($"{type}_{patch}");
            }

            list.Reverse();
            return list;
        }

        // ---------- NeoForge ----------

        private static Task<List<string>>? _neoForgeModernAll;
        private static Task<List<string>>? _neoForgeLegacyAll;
        private static readonly SemaphoreSlim NeoGate = new SemaphoreSlim(1, 1);

        private static async Task<List<string>> FetchNeoForgeAsync(string mcVersion)
        {
            var isLegacy = mcVersion == "1.20.1";
            Task<List<string>> allTask;

            await NeoGate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (isLegacy)
                {
                    _neoForgeLegacyAll ??= FetchMavenVersionsWithFallbackAsync(
                        "net/neoforged/forge",
                        "https://maven.neoforged.net/api/maven/versions/releases/net/neoforged/forge");
                    allTask = _neoForgeLegacyAll!;
                }
                else
                {
                    _neoForgeModernAll ??= FetchMavenVersionsWithFallbackAsync(
                        "net/neoforged/neoforge",
                        "https://maven.neoforged.net/api/maven/versions/releases/net/neoforged/neoforge");
                    allTask = _neoForgeModernAll!;
                }
            }
            finally
            {
                NeoGate.Release();
            }

            List<string> all;
            try
            {
                all = await allTask.ConfigureAwait(false);
            }
            catch
            {
                // 失败的 task 别永久留着，下次重试要能重新发起请求
                await NeoGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (isLegacy) _neoForgeLegacyAll = null;
                    else _neoForgeModernAll = null;
                }
                finally
                {
                    NeoGate.Release();
                }
                throw;
            }

            string prefix;
            if (mcVersion == "1.20.1") prefix = "47.1";
            else if (mcVersion.StartsWith("1.", StringComparison.OrdinalIgnoreCase)) prefix = mcVersion.Substring(2);
            else prefix = mcVersion;

            if (prefix == "21") prefix = "21.0";

            var list = all
                .Where(v => v.StartsWith(prefix + ".", StringComparison.OrdinalIgnoreCase)
                         || v.StartsWith(prefix + "-", StringComparison.OrdinalIgnoreCase))
                .ToList();

            list.Reverse();
            return list;
        }

        /// <summary>全量 maven 版本号：先走 BMCLAPI 的 maven-metadata.xml，挂了再试官方 API。</summary>
        private static async Task<List<string>> FetchMavenVersionsWithFallbackAsync(string mavenPath, string officialApiUrl)
        {
            try
            {
                var xml = await Http.GetStringAsync($"https://bmclapi2.bangbang93.com/maven/{mavenPath}/maven-metadata.xml").ConfigureAwait(false);
                var doc = XDocument.Parse(xml);
                var list = doc.Descendants("version")
                    .Select(x => x.Value.Trim())
                    .Where(x => x.Length > 0)
                    .ToList();

                if (list.Count > 0) return list;
            }
            catch { }

            var json = await Http.GetStringAsync(officialApiUrl).ConfigureAwait(false);
            using var jd = JsonDocument.Parse(json);

            var versions = new List<string>();
            if (jd.RootElement.TryGetProperty("versions", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.GetString() is string s && s.Length > 0) versions.Add(s);
                }
            }
            return versions;
        }

        // ---------- LiteLoader ----------

        private static Task<Dictionary<string, string>> GetLiteLoaderMapAsync()
        {
            lock (LiteLock)
            {
                _liteLoaderMap ??= new Lazy<Task<Dictionary<string, string>>>(FetchLiteLoaderMapAsync);
                return _liteLoaderMap.Value;
            }
        }

        /// <summary>一次性把 versions.json 摊平成「MC 版本 → LiteLoader 版本」。</summary>
        private static async Task<Dictionary<string, string>> FetchLiteLoaderMapAsync()
        {
            var json = await Http.GetStringAsync("https://dl.liteloader.com/versions/versions.json").ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);

            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            if (!doc.RootElement.TryGetProperty("versions", out var versions) || versions.ValueKind != JsonValueKind.Object)
                return map;

            foreach (var entry in versions.EnumerateObject())
            {
                if (!entry.Value.TryGetProperty("snapshots", out var snapshots)) continue;
                if (!snapshots.TryGetProperty("com.mumfrey:liteloader", out var node)) continue;
                if (node.ValueKind != JsonValueKind.Object) continue;

                var picked = node.TryGetProperty("latest", out var latest)
                    ? latest
                    : node.EnumerateObject().Select(p => p.Value).FirstOrDefault();

                if (picked.ValueKind != JsonValueKind.Object) continue;

                if (picked.TryGetProperty("version", out var version) && version.GetString() is string ver && ver.Length > 0)
                    map[entry.Name] = ver;
            }

            return map;
        }
    }
}
