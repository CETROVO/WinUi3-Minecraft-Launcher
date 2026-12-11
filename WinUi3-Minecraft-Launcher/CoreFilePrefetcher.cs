using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace WinUi3_Minecraft_Launcher
{
    /// <summary>
    /// 原版核心文件的并发预取器。
    ///
    /// 为什么需要它：CmlLib 自带的安装是串行的，几千个 assets 小文件排队下，速度上不去。
    /// 这里在 InstallAsync 之前，把 client.jar、libraries、assets index 和 assets objects
    /// 用 MultiThreadDownloader 并发下好；之后 CmlLib 校验发现文件都在，就只补漏，不再重复下载。
    ///
    /// 设计原则：只加速，不负责正确性。任何一步失败都吞掉并记日志，剩下的交给 CmlLib 兜底，
    /// 绝不能因为预取失败导致装不上。
    /// </summary>
    public static class CoreFilePrefetcher
    {
        /// <summary>
        /// 同时在跑的文件数。别开太大：文件层并发叠上分段并发，会把 bmclapi 打进 429，
        /// 429 一多整条链路就废了。真正的并发上限在 MultiThreadDownloader 的 host 闸门里。
        /// </summary>
        private const int ParallelFiles = 24;

        /// <summary>
        /// assets 是几千个几十 KB 的小文件，瓶颈完全是往返延迟不是带宽，
        /// 所以它单独用一个更高的并发池：24 条拉 4000 个文件要等到天亮。
        /// </summary>
        private const int AssetsParallel = 48;

        private const string BmclApi = "https://bmclapi2.bangbang93.com";


        /// <summary>官方资源 CDN：assets 有几千个，只有它不限流。</summary>
        private const string OfficialAssets = "https://resources.download.minecraft.net";

        /// <summary>官方库地址：bmclapi 被限流时的备用。</summary>
        private const string OfficialLibraries = "https://libraries.minecraft.net";

        public sealed class PrefetchProgress
        {
            public string Status { get; set; } = "";
            public int Done { get; set; }
            public int Total { get; set; }
            public long DownloadedBytes { get; set; }
            public long TotalBytes { get; set; }

            /// <summary>有字节总量就按字节算，没有就退化成按文件个数算。</summary>
            public double Percent
            {
                get
                {
                    if (TotalBytes > 0)
                        return Math.Clamp((double)DownloadedBytes / TotalBytes * 100, 0, 100);
                    return Total <= 0 ? 0 : Math.Clamp((double)Done / Total * 100, 0, 100);
                }
            }
        }

        private sealed class FileTask
        {
            /// <summary>jar / lib / asset，只用来分并发池和进度文案。</summary>
            public string Kind = "lib";

            public string Url = "";
            public string FallbackUrl = "";
            public string Path = "";
            public long Size;

            /// <summary>Size 未知时，文件至少要有这么大才算下好了（防止把半截文件当成品）。</summary>
            public long MinValidSize = 1;

            /// <summary>备用地址（第三条起，第二条在 FallbackUrl）。</summary>
            public List<string> ExtraUrls = new();
        }

        /// <summary>
        /// 预取某个版本（含 inheritsFrom 父链）需要的文件。
        /// includeClientJar：是否把 versions\&lt;版本&gt;\&lt;版本&gt;.jar 也准备好。
        /// </summary>
        public static async Task PrefetchAsync(
            string mcDir, string mcVersion, bool includeClientJar,
            IProgress<PrefetchProgress>? progress, CancellationToken ct = default)
        {
            try
            {
                var tasks = new List<FileTask>();
                var indexFailed = false;

                var chain = await ReadVersionChainAsync(mcDir, mcVersion, ct).ConfigureAwait(false);

                if (includeClientJar)
                {
                    var jar = VanillaCoreService.GetClientJarPath(mcDir, mcVersion);

                    // 🚨 顺序有讲究：官方直链放第一。
                    // BMCLAPI 的 /version/../client 实测是 302 到 piston-data，中间那跳没省任何带宽，
                    // 反而让连接数被 bmclapi 的限流闸门卡住（6 条）；直接打官方 CDN 才能开 32 条。
                    var official = FindClientJarUrl(chain);
                    var bmclApiUrl = $"{BmclApi}/version/{Uri.EscapeDataString(mcVersion)}/client";

                    var task = new FileTask
                    {
                        Url = string.IsNullOrEmpty(official) ? bmclApiUrl : official,
                        FallbackUrl = string.IsNullOrEmpty(official) ? "" : bmclApiUrl,
                        Path = jar,
                        Size = chain.ClientJarSize,
                        MinValidSize = chain.ClientJarSize > 0 ? chain.ClientJarSize : 1024 * 1024
                    };

                    if (!string.IsNullOrEmpty(chain.ClientJarSha1))
                    {
                        // launcher.mojang.com 实测比 piston-data 单流快一截；178965 是 bmclapi 的国内节点
                        task.ExtraUrls.Add($"https://launcher.mojang.com/v1/objects/{chain.ClientJarSha1}/client.jar");
                        task.ExtraUrls.Add($"https://bmclapi.178965.xyz/download/{chain.ClientJarSha1}?name=client.jar");
                    }

                    tasks.Add(task);
                }

                CollectLibraries(mcDir, chain.Libraries, tasks);

                if (!string.IsNullOrEmpty(chain.AssetIndexId))
                {
                    var indexPath = Path.Combine(mcDir, "assets", "indexes", chain.AssetIndexId + ".json");

                    // 🚨 bmclapi 的 /assets/indexes/{id}.json 实测一律 404（它不镜像索引），
                    // 唯一可靠的是版本 JSON 里给的官方地址。索引拿不到，assets 就整段静默跳过，
                    // 界面就卡在「正在补全依赖库…」慢慢转 —— 所以这里失败必须说出来，不能吞。
                    if (!IsIndexUsable(indexPath))
                    {
                        // 同一个 assetIndex id 的内容是固定的（1.20.1 用的就是 id "5"），
                        // 本地留一份，换实例、重装、开新目录都不用再去磨官方那个慢索引。
                        var ok = TryRestoreIndexFromCache(chain.AssetIndexId!, indexPath);

                        if (!ok)
                        {
                            var indexUrls = new List<string>();
                            if (!string.IsNullOrWhiteSpace(chain.AssetIndexUrl)) indexUrls.Add(chain.AssetIndexUrl!);
                            indexUrls.Add($"{BmclApi}/assets/indexes/{chain.AssetIndexId}.json");

                            ok = await TryFetchIndexAsync(indexUrls, indexPath, ct).ConfigureAwait(false);
                        }
                        if (!ok)
                        {
                            indexFailed = true;
                            LogService.Warn($"[索引] {chain.AssetIndexId} 所有源都失败，assets 改由安装器补全");
                            progress?.Report(new PrefetchProgress { Status = "资源索引下载失败，资源文件改由安装器补全…" });
                        }
                        else
                        {
                            SaveIndexToCache(chain.AssetIndexId!, indexPath);
                        }
                    }

                    if (IsIndexUsable(indexPath))
                        CollectAssets(mcDir, indexPath, tasks);
                }

                // 已存在的直接剔掉，避免白跑一次探测
                tasks = tasks
                    .Where(t => !IsAlreadyValid(t))
                    .GroupBy(t => t.Path, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.First())
                    .ToList();

                if (tasks.Count == 0)
                {
                    progress?.Report(new PrefetchProgress { Status = "核心文件已就绪", Total = 0 });
                    return;
                }

                var assetCount = tasks.Count(t => t.Kind == "asset");

                // 插值里不能直接塞三元的字符串字面量（内层引号会把插值串截断，就是 CS8361），先算好
                var batchLabel = assetCount == tasks.Count ? "资源文件" : "核心文件";

                progress?.Report(new PrefetchProgress
                {
                    Status = tasks.Count == 1
                        ? "正在分段下载核心文件…"
                        : $"正在并发下载{batchLabel}（{tasks.Count} 个）…",
                    Total = tasks.Count,
                    TotalBytes = tasks.Sum(t => t.Size > 0 ? t.Size : 20L * 1024 * 1024)
                });

                // 🚨 同一个目标路径只能有一个下载任务。
                // 父链合并、artifact 与 classifiers 交叉时完全可能出现两条任务指向同一个 jar，
                // 两个任务同时写同一个 .part / 同时改名，就是日志里那串
                // "The process cannot access the file because it is being used by another process."
                tasks = tasks
                    .GroupBy(t => t.Path, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.First())
                    .ToList();

                // 用数组包一层：Interlocked 需要 ref，被 lambda 捕获的局部变量不能直接 ref
                var done = new int[1];
                var bytes = new long[1];
                var failed = new int[1];
                var fileGate = new SemaphoreSlim(ParallelFiles, ParallelFiles);
                var assetGate = new SemaphoreSlim(AssetsParallel, AssetsParallel);
                var lastReportTick = new long[1];

                // 总量：知道大小的按真实大小，不知道的（client.jar）按 20MB 估
                var expectedTotal = tasks.Sum(t => t.Size > 0 ? t.Size : 20L * 1024 * 1024);

                // 把「当前正在下的那个文件的已下载字节」实时报出去。
                // 🚨 以前只在一个文件**下完**之后才 Report，所以 22MB 的 client.jar 在下的时候，
                // 界面会一直显示「0 B / 22.0 MB」，可网卡速度明明在跑（用户看到的 2MB/s）。
                void ReportProgress()
                {
                    progress?.Report(new PrefetchProgress
                    {
                        Status = tasks.Count == 1
                            ? "正在分段下载核心文件…"
                            : $"正在并发下载{batchLabel}（{Volatile.Read(ref done[0])}/{tasks.Count}）…",
                        Done = Volatile.Read(ref done[0]),
                        Total = tasks.Count,
                        DownloadedBytes = Volatile.Read(ref bytes[0]),
                        TotalBytes = expectedTotal
                    });
                }

                var running = tasks.Select(async task =>
                {
                    var gate = task.Kind == "asset" ? assetGate : fileGate;
                    await gate.WaitAsync(ct).ConfigureAwait(false);
                    try
                    {
                        var (ok, _) = await DownloadOneAsync(task, b =>
                        {
                            Interlocked.Add(ref bytes[0], b);

                            var now = Environment.TickCount64;
                            var prev = Interlocked.Read(ref lastReportTick[0]);
                            if (now - prev < 150) return;

                            // 谁抢到谁上报，其它线程直接跳过，避免 32 段同时刷 UI
                            if (Interlocked.CompareExchange(ref lastReportTick[0], now, prev) != prev) return;

                            ReportProgress();
                        }, ct).ConfigureAwait(false);

                        Interlocked.Increment(ref done[0]);
                        if (!ok) Interlocked.Increment(ref failed[0]);

                        ReportProgress();
                    }
                    finally
                    {
                        gate.Release();
                    }
                });

                await Task.WhenAll(running).ConfigureAwait(false);

                if (failed[0] > 0)
                    LogService.Warn($"核心文件预取完成，{failed[0]} 个失败，交给 CmlLib 补：{mcVersion}");

                progress?.Report(new PrefetchProgress
                {
                    Status = indexFailed
                        ? "核心文件已就绪（资源索引未取到，资源文件由安装器补全）"
                        : failed[0] > 0 ? "核心文件已就绪（部分交给安装器补全）" : "核心文件已就绪",
                    Done = tasks.Count,
                    Total = tasks.Count,
                    DownloadedBytes = bytes[0],
                    TotalBytes = bytes[0]
                });
            }
            catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // 预取只是加速，失败一律降级
                LogService.Warn($"核心文件预取失败，回退串行安装：{ex.Message}");
            }
        }

        // ================= 版本链 =================

        private sealed class VersionChain
        {
            public List<JsonElement> Libraries { get; } = new();
            public string? AssetIndexId { get; set; }
            public string? AssetIndexUrl { get; set; }
            public string? ClientJarUrl { get; set; }

            /// <summary>客户端 jar 的真实大小，用来验证残file。</summary>
            public long ClientJarSize { get; set; }

            public string? ClientJarSha1 { get; set; }
        }

        /// <summary>版本 JSON 里的 downloads.client.url；没有就返回 null。</summary>
        private static string? FindClientJarUrl(VersionChain chain)
        {
            if (string.IsNullOrEmpty(chain.ClientJarUrl)) return null;
            return chain.ClientJarUrl;
        }

        /// <summary>
        /// 顺着 inheritsFrom 往上读，子版本的库优先，同名库（group:artifact）只留先出现的。
        /// JsonDocument 故意不 Dispose —— JsonElement 还要继续用。
        /// </summary>
        private static async Task<VersionChain> ReadVersionChainAsync(
            string mcDir, string version, CancellationToken ct, int depth = 0)
        {
            var chain = new VersionChain();

            var jsonPath = VanillaCoreService.GetVersionJsonPath(mcDir, version);
            if (!File.Exists(jsonPath) || depth > 4) return chain;

            var text = await File.ReadAllTextAsync(jsonPath, ct).ConfigureAwait(false);

            JsonDocument doc;
            try { doc = JsonDocument.Parse(text); }
            catch { return chain; }

            var root = doc.RootElement;

            if (root.TryGetProperty("libraries", out var libs) && libs.ValueKind == JsonValueKind.Array)
            {
                foreach (var lib in libs.EnumerateArray())
                    chain.Libraries.Add(lib);
            }

            if (root.TryGetProperty("assetIndex", out var ai) && ai.ValueKind == JsonValueKind.Object)
            {
                if (ai.TryGetProperty("id", out var id)) chain.AssetIndexId = id.GetString();
                if (ai.TryGetProperty("url", out var url)) chain.AssetIndexUrl = url.GetString();
            }

            if (root.TryGetProperty("downloads", out var dl)
                && dl.ValueKind == JsonValueKind.Object
                && dl.TryGetProperty("client", out var client)
                && client.ValueKind == JsonValueKind.Object)
            {
                if (client.TryGetProperty("url", out var cu)) chain.ClientJarUrl = cu.GetString();
                if (client.TryGetProperty("size", out var cs) && cs.TryGetInt64(out var csv)) chain.ClientJarSize = csv;
                if (client.TryGetProperty("sha1", out var ch)) chain.ClientJarSha1 = ch.GetString();
            }

            if (root.TryGetProperty("inheritsFrom", out var parentEl)
                && parentEl.GetString() is string parent
                && !string.IsNullOrWhiteSpace(parent)
                && !string.Equals(parent, version, StringComparison.OrdinalIgnoreCase))
            {
                var parentChain = await ReadVersionChainAsync(mcDir, parent, ct, depth + 1).ConfigureAwait(false);

                // 父版本的库排后面：子版本放最后覆盖，所以先加父、再加子更直观；
                // 这里子是先收的，直接按「去重保留第一个」就等于子优先
                chain.Libraries.AddRange(parentChain.Libraries);

                chain.AssetIndexId ??= parentChain.AssetIndexId;
                chain.AssetIndexUrl ??= parentChain.AssetIndexUrl;
                chain.ClientJarUrl ??= parentChain.ClientJarUrl;
                chain.ClientJarSha1 ??= parentChain.ClientJarSha1;
                if (chain.ClientJarSize <= 0) chain.ClientJarSize = parentChain.ClientJarSize;
            }

            return chain;
        }

        private static void CollectLibraries(string mcDir, List<JsonElement> libraries, List<FileTask> tasks)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var lib in libraries)
            {
                if (!AppliesToWindows(lib)) continue;

                var key = lib.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? "" : "";
                if (!string.IsNullOrEmpty(key) && !seen.Add(key)) continue;

                if (!lib.TryGetProperty("downloads", out var downloads) || downloads.ValueKind != JsonValueKind.Object)
                    continue;

                if (downloads.TryGetProperty("artifact", out var artifact))
                    AddLibraryFile(mcDir, artifact, tasks);

                // natives：CmlLib 会自己解压，这里先把压缩包下好
                if (downloads.TryGetProperty("classifiers", out var classifiers) && classifiers.ValueKind == JsonValueKind.Object)
                {
                    foreach (var cls in classifiers.EnumerateObject())
                    {
                        if (!cls.Name.Contains("windows", StringComparison.OrdinalIgnoreCase)) continue;
                        AddLibraryFile(mcDir, cls.Value, tasks);
                    }
                }
            }
        }

        private static void AddLibraryFile(string mcDir, JsonElement file, List<FileTask> tasks)
        {
            if (file.ValueKind != JsonValueKind.Object) return;

            var path = file.TryGetProperty("path", out var p) ? p.GetString() : null;
            var url = file.TryGetProperty("url", out var u) ? u.GetString() : null;
            var size = file.TryGetProperty("size", out var s) && s.TryGetInt64(out var sv) ? sv : 0;

            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(url)) return;

            tasks.Add(new FileTask
            {
                // BMCLAPI 的 maven 镜像国内快，但会被限流；撞 429 就换官方库站
                Url = $"{BmclApi}/maven/{path}",
                FallbackUrl = $"{OfficialLibraries}/{path}",
                Path = Path.Combine(mcDir, "libraries", path.Replace('/', Path.DirectorySeparatorChar)),
                Size = size
            });
        }

        /// <summary>Mojang 的 rules：没写 rules 就是全平台，写了就得有 allow 才生效。</summary>
        private static bool AppliesToWindows(JsonElement lib)
        {
            if (!lib.TryGetProperty("rules", out var rules) || rules.ValueKind != JsonValueKind.Array)
                return true;

            var allowed = false;

            foreach (var rule in rules.EnumerateArray())
            {
                var action = rule.TryGetProperty("action", out var a) ? a.GetString() : null;

                string? osName = null;
                if (rule.TryGetProperty("os", out var os) && os.TryGetProperty("name", out var n))
                    osName = n.GetString();

                // 没有 os 条件的规则对所有平台都成立
                if (osName != null && !string.Equals(osName, "windows", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (string.Equals(action, "allow", StringComparison.OrdinalIgnoreCase)) allowed = true;
                else if (string.Equals(action, "disallow", StringComparison.OrdinalIgnoreCase)) allowed = false;
            }

            return allowed;
        }

        private static void CollectAssets(string mcDir, string indexPath, List<FileTask> tasks)
        {
            try
            {
                if (!File.Exists(indexPath)) return;

                using var doc = JsonDocument.Parse(File.ReadAllText(indexPath));
                if (!doc.RootElement.TryGetProperty("objects", out var objects)) return;

                foreach (var obj in objects.EnumerateObject())
                {
                    if (obj.Value.ValueKind != JsonValueKind.Object) continue;

                    var hash = obj.Value.TryGetProperty("hash", out var h) ? h.GetString() : null;
                    if (string.IsNullOrEmpty(hash) || hash.Length < 2) continue;

                    var size = obj.Value.TryGetProperty("size", out var s) && s.TryGetInt64(out var sv) ? sv : 0;
                    var prefix = hash.Substring(0, 2);

                    tasks.Add(new FileTask
                    {
                        Kind = "asset",
                        Url = $"{OfficialAssets}/{prefix}/{hash}",
                        // 官方 CDN 国内偶尔抽风，单文件失败就换 bmclapi 同一个 object。
                        // 实测只有这两个源可靠：bmclapi.178965 的 /download/{hash} 对 assets
                        // 会返回 200 但内容截断（626032 只给 540672），比失败更坏，所以不用它。
                        FallbackUrl = $"{BmclApi}/assets/{prefix}/{hash}",
                        Path = Path.Combine(mcDir, "assets", "objects", prefix, hash),
                        Size = size
                    });
                }
            }
            catch (Exception ex)
            {
                LogService.Warn($"解析资源索引失败：{ex.Message}");
            }
        }

        /// <summary>索引文件能用吗：存在、是合法 JSON、有非空 objects。</summary>
        private static bool IsIndexUsable(string path)
        {
            try
            {
                if (!File.Exists(path)) return false;

                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                return doc.RootElement.TryGetProperty("objects", out var objects)
                       && objects.ValueKind == JsonValueKind.Object
                       && objects.EnumerateObject().Any();
            }
            catch { return false; }
        }

        /// <summary>索引缓存目录：系统盘\WML\Cache\asset-indexes。</summary>
        private static string IndexCacheDir => Path.Combine(AppPaths.Root, "Cache", "asset-indexes");

        private static bool TryRestoreIndexFromCache(string id, string indexPath)
        {
            try
            {
                var cache = Path.Combine(IndexCacheDir, id + ".json");
                if (!IsIndexUsable(cache)) return false;

                Directory.CreateDirectory(Path.GetDirectoryName(indexPath)!);
                File.Copy(cache, indexPath, true);
                LogService.Info($"[索引] {id} 命中本地缓存");
                return true;
            }
            catch { return false; }
        }

        private static void SaveIndexToCache(string id, string indexPath)
        {
            try
            {
                Directory.CreateDirectory(IndexCacheDir);
                File.Copy(indexPath, Path.Combine(IndexCacheDir, id + ".json"), true);
            }
            catch { }
        }

        /// <summary>依次尝试索引地址，第一个解析成功的写盘。</summary>
        private static async Task<bool> TryFetchIndexAsync(IReadOnlyList<string> urls, string indexPath, CancellationToken ct)
        {
            foreach (var url in urls)
            {
                ct.ThrowIfCancellationRequested();

                try
                {
                    var text = await MultiThreadDownloader.GetStringAsync(url, ct).ConfigureAwait(false);
                    if (string.IsNullOrWhiteSpace(text) || text.Length < 64) continue;

                    using var doc = JsonDocument.Parse(text);
                    if (!doc.RootElement.TryGetProperty("objects", out var objects)
                        || objects.ValueKind != JsonValueKind.Object
                        || !objects.EnumerateObject().Any())
                        continue;

                    Directory.CreateDirectory(Path.GetDirectoryName(indexPath)!);
                    await File.WriteAllTextAsync(indexPath, text, ct).ConfigureAwait(false);
                    LogService.Info($"[索引] {Path.GetFileName(indexPath)} 来自 {HostOf(url)}");
                    return true;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    LogService.Warn($"[索引] {HostOf(url)} 失败：{ex.Message}");
                }
            }

            return false;
        }

        private static string HostOf(string url)
        {
            try { return new Uri(url).Host; }
            catch { return url; }
        }

        // ================= 下载 =================

        private static bool IsAlreadyValid(FileTask task)
        {
            try
            {
                if (!File.Exists(task.Path)) return false;

                var length = new FileInfo(task.Path).Length;
                if (task.Size > 0) return length == task.Size;

                return length >= Math.Max(1, task.MinValidSize);
            }
            catch { return false; }
        }

        private static async Task<(bool ok, long bytes)> DownloadOneAsync(FileTask task, Action<long> onBytes, CancellationToken ct)
        {
            try
            {
                if (IsAlreadyValid(task)) return (true, 0);

                Directory.CreateDirectory(Path.GetDirectoryName(task.Path)!);

                var before = File.Exists(task.Path) ? new FileInfo(task.Path).Length : 0;

                // 下载器给的是「本文件已下字节（累计）」，转成增量喂给总进度
                var lastReported = 0L;
                Action<long, long> perFile = (bytesDone, _) =>
                {
                    var delta = bytesDone - lastReported;
                    if (delta > 0)
                    {
                        lastReported = bytesDone;
                        onBytes(delta);
                    }
                };

                var urls = new List<string> { task.Url };
                if (!string.IsNullOrWhiteSpace(task.FallbackUrl)) urls.Add(task.FallbackUrl);
                urls.AddRange(task.ExtraUrls);

                // assets 平均几百 KB，整段单连接拉就是「一条连接的速度」；
                // 给大一点的 asset 也切几段，靠连接数把官方 CDN 的单连接限速绕过去。
                var segThreshold = task.Kind == "asset" ? 256L * 1024 : 4L * 1024 * 1024;
                var segTarget = task.Kind == "asset" ? 128L * 1024 : 1024L * 1024;
                var segMax = task.Kind == "asset" ? 4 : 32;

                try
                {
                    // 大文件（client.jar）会先测速挑最快的源，小文件按顺序试
                    // rank 传 true：只有 >=8MB 的大文件才会真去测速，小的直接按顺序试
                    await MirrorDownloader.DownloadAsync(urls, task.Path, task.Size, perFile, true, ct,
                        segThreshold, segTarget, segMax).ConfigureAwait(false);
                }
                catch (OperationCanceledException ex) when (ct.IsCancellationRequested) { throw; }

                var after = new FileInfo(task.Path).Length;
                return (true, Math.Max(0, after - before));
            }
            catch (OperationCanceledException ex) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                Debug.WriteLine($"预取失败 {task.Url}: {ex.Message}");
                return (false, 0);
            }
        }
    }
}
