using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace WinUi3_Minecraft_Launcher
{
    /// <summary>
    /// 多线程下载器：大文件走 HTTP Range 分段并发，小文件或服务器不支持 Range 时自动回退单流。
    ///
    /// 🚨 两条铁律（都是被 429 打出来的）：
    /// 1. 每个 host 单独限流。BMCLAPI 对同一 IP 的请求配额很短，开 30 条并发上去会直接被
    ///    429 淹没，然后整条链路全部降速 —— 比单线程还慢。所以 bmclapi 只给 6 条。
    /// 2. 收到 429 就整个 host 一起歇着。Retry-After 说多久就等多久，别硬刚，
    ///    硬刚只会让后面的请求一起排队进 429。
    /// </summary>
    public static class MultiThreadDownloader
    {
        /// <summary>低于这个大小不分段——分段探测的往返比省下的时间还多。</summary>
        public const long SegmentThreshold = 4L * 1024 * 1024;

        /// <summary>
        /// 单个文件最多切几段。
        /// 🚨 这里给 32 不是炫技：Mojang 的 CDN 对**单条连接**限得很死（实测一条就 10KB/s 上下），
        /// 唯一能提上去的办法就是多开连接，PCL 的「百线程」也是同一个道理。
        /// </summary>
        public const int MaxSegments = 32;

        /// <summary>容易限流的 host 给少一点并发，其余放开。</summary>
        private const int ThrottledHostConnections = 6;

        /// <summary>官方 CDN 不限流，但单连接慢，所以给足连接数。</summary>
        private const int CdnHostConnections = 32;

        private const int NormalHostConnections = 16;

        /// <summary>
        /// 资源 CDN 单独放行：assets 是几千个小文件，并发全靠文件数堆，
        /// 卡在 32 条的话预取器开 48 个文件也只能有 32 个在真正跑。
        /// </summary>
        private const int AssetsHostConnections = 64;

        /// <summary>429 之后最多重试几次。</summary>
        private const int MaxAttempts = 5;

        private static readonly HttpClient Http = CreateClient();

        /// <summary>host → 并发闸门。</summary>
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> HostGates = new();

        /// <summary>分段下载心跳用的时间戳（毫秒），只是为了让日志里能看到"到底还活着没有"。</summary>
        private static readonly long[] HeartbeatTick = new long[1];

        /// <summary>host → 冷却结束的 TickCount64。429 期间所有请求一起等。</summary>
        private static readonly ConcurrentDictionary<string, long> HostCooldownUntil = new();

        /// <summary>
        /// 🚨 血泪坑：SocketsHttpHandler 的 ConnectTimeout 超时、HttpClient.Timeout 超时，
        /// 抛的都是 TaskCanceledException（OperationCanceledException 的子类）。
        /// 如果见到 OperationCanceledException 就当「用户取消」，用户明明没点取消，
        /// 下载管理却会跳出「已取消下载」——就是被这个坑的。
        /// 判据只有一个：外部传进来的 token 真的 Cancel 了，才算取消。
        /// </summary>
        public static bool IsUserCancel(Exception ex, CancellationToken ct)
        {
            return ex is OperationCanceledException && ct.IsCancellationRequested;
        }

        private static HttpClient CreateClient()
        {
            // 🚨 关键：强制 HTTP/1.1。
            // HTTP/2 对同一个 host 只会开一条 TCP 连接做多路复用，我们的分段 Range 会全挤在那一条连接上，
            // 带宽根本不叠加。走 1.1 之后每个请求独立连接，才能真·多线程把带宽吃满。
            var handler = new SocketsHttpHandler
            {
                MaxConnectionsPerServer = 64,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                AutomaticDecompression = DecompressionMethods.None,
                ConnectTimeout = TimeSpan.FromSeconds(15)
            };

            var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(30) };
            client.DefaultRequestVersion = HttpVersion.Version11;
            client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
            client.DefaultRequestHeaders.UserAgent.ParseAdd("WML-Launcher/1.0");
            return client;
        }

        /// <summary>
        /// 下载到 destPath。onProgress 回调 (已下载字节, 总字节)，总字节未知时为 -1。
        /// </summary>
        public static async Task DownloadAsync(
            string url, string destPath, long knownSize,
            Action<long, long>? onProgress, CancellationToken ct = default,
            long segmentThreshold = SegmentThreshold,
            long targetSegmentSize = 1024L * 1024,
            int maxSegments = MaxSegments)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);

            // 已知是小文件：别浪费一次 Range 探测
            if (knownSize > 0 && knownSize < segmentThreshold)
            {
                await DownloadSingleAsync(url, destPath, knownSize, onProgress, ct).ConfigureAwait(false);
                return;
            }

            var (supportsRange, total, finalUrl) = await ProbeAsync(url, ct).ConfigureAwait(false);

            if (!string.Equals(finalUrl, url, StringComparison.OrdinalIgnoreCase))
                LogService.Info($"[重定向] {HostOf(url)} → {HostOf(finalUrl)}");

            if (!supportsRange || total < segmentThreshold)
            {
                await DownloadSingleAsync(finalUrl, destPath, total > 0 ? total : knownSize, onProgress, ct).ConfigureAwait(false);
                return;
            }

            // 用真实地址分段：省掉每段的 302，host 闸门也按真正的 CDN 判定（能给 32 条）
            await DownloadSegmentedAsync(new[] { finalUrl }, destPath, total, onProgress, ct, targetSegmentSize, maxSegments).ConfigureAwait(false);
        }

        /// <summary>
        /// 多源分段下载：把同一个文件切成 N 段，分散到所有可用源上并发拉。
        /// 这是「PCL 百线程」真正有用的形态——不是对一个源开 100 条连接，而是把源也用上。
        /// 任何一个源出问题只会拖慢它自己那几段，不会让整份文件失败。
        /// </summary>
        public static async Task DownloadMultiAsync(
            IReadOnlyList<string> urls, string destPath, long knownSize,
            Action<long, long>? onProgress, CancellationToken ct = default,
            long segmentThreshold = SegmentThreshold,
            long targetSegmentSize = 1024L * 1024,
            int maxSegments = MaxSegments)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);

            if (urls.Count <= 1)
            {
                await DownloadAsync(urls[0], destPath, knownSize, onProgress, ct, segmentThreshold, targetSegmentSize, maxSegments).ConfigureAwait(false);
                return;
            }

            // 并发探测每个源：拿到真实地址 + 是否支持 Range + 总大小
            var probes = await Task.WhenAll(urls.Select(async u =>
            {
                try { return (url: u, probe: await ProbeAsync(u, ct).ConfigureAwait(false)); }
                catch (OperationCanceledException ex) when (ct.IsCancellationRequested) { throw; }
                catch { return (url: u, probe: (supportsRange: false, total: -1L, finalUrl: u)); }
            })).ConfigureAwait(false);

            var total = probes.Select(p => p.probe.total).Where(t => t > 0).DefaultIfEmpty(knownSize).Max();

            if (total <= 0 || total < segmentThreshold)
            {
                await DownloadAsync(urls[0], destPath, knownSize, onProgress, ct, segmentThreshold, targetSegmentSize, maxSegments).ConfigureAwait(false);
                return;
            }

            // 支持 Range 的源才能参与分段，其余丢掉（它们只会拖后腿）
            var sources = probes
                .Where(p => p.probe.supportsRange && p.probe.total == total)
                .Select(p => p.probe.finalUrl)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (sources.Count == 0)
            {
                await DownloadAsync(urls[0], destPath, knownSize, onProgress, ct, segmentThreshold, targetSegmentSize, maxSegments).ConfigureAwait(false);
                return;
            }

            LogService.Info($"[分段] {HostOf(urls[0])} 共 {total / 1024 / 1024} MB，使用 {sources.Count} 个源：{string.Join(" / ", sources.Select(HostOf))}");

            await DownloadSegmentedAsync(sources, destPath, total, onProgress, ct, targetSegmentSize, maxSegments).ConfigureAwait(false);
        }

        /// <summary>
        /// 快速测速：只拉文件开头的若干字节，用来在多源之间挑最快的那个。
        /// 走同一套 host 闸门，所以不会被当成「额外加压」。
        /// 返回 字节/秒；失败返回 -1。
        /// </summary>
        public static async Task<double> MeasureSpeedAsync(string url, long maxBytes = 256L * 1024, CancellationToken ct = default)
        {
            var host = HostOf(url);

            try
            {
                await WaitCooldownAsync(host, ct).ConfigureAwait(false);

                var gate = GateFor(host);
                await gate.WaitAsync(ct).ConfigureAwait(false);

                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    request.Headers.Range = new RangeHeaderValue(0, maxBytes - 1);

                    var sw = Stopwatch.StartNew();

                    using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                    if (!response.IsSuccessStatusCode) return -1;

                    await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);

                    var buffer = new byte[64 * 1024];
                    long total = 0;

                    while (total < maxBytes)
                    {
                        var n = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                        if (n == 0) break;
                        total += n;
                    }

                    sw.Stop();

                    if (total <= 0) return -1;
                    if (total < 16 * 1024) return -1;   // 数据太少，测不准，宁可当失败

                    return total / Math.Max(0.05, sw.Elapsed.TotalSeconds);
                }
                finally
                {
                    gate.Release();
                }
            }
            catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return -1;
            }
        }

        /// <summary>
        /// 小文本请求（版本 JSON 之类）。走同一套 host 闸门和 429 处理，
        /// 免得别的代码自己 new 一个 HttpClient 裸奔，撞上限流还以为网络断了。
        /// </summary>
        public static async Task<string> GetStringAsync(string url, CancellationToken ct = default)
        {
            var host = HostOf(url);
            Exception? last = null;

            for (var attempt = 0; attempt < MaxAttempts; attempt++)
            {
                await WaitCooldownAsync(host, ct).ConfigureAwait(false);

                var gate = GateFor(host);
                await gate.WaitAsync(ct).ConfigureAwait(false);

                var throttled = false;

                try
                {
                    using var response = await Http.GetAsync(url, ct).ConfigureAwait(false);

                    if ((int)response.StatusCode == 429)
                    {
                        MarkThrottled(host, response.Headers.RetryAfter?.ToString(), attempt);
                        last = new IOException($"{url} 被限流（429）");
                        throttled = true;
                    }
                    else
                    {
                        response.EnsureSuccessStatusCode();
                        return await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    last = ex;
                }
                finally
                {
                    gate.Release();
                }

                if (!throttled && attempt < MaxAttempts - 1)
                    await Task.Delay(300 * (attempt + 1), ct).ConfigureAwait(false);
            }

            throw new IOException($"请求失败：{url}", last);
        }

        // ================= 限流骨架 =================

        private static SemaphoreSlim GateFor(string host)
        {
            return HostGates.GetOrAdd(host, h =>
            {
                var limit = IsThrottledHost(h)
                    ? ThrottledHostConnections
                    : h.Contains("resources.download.minecraft", StringComparison.OrdinalIgnoreCase)
                        ? AssetsHostConnections
                        : IsCdnHost(h) ? CdnHostConnections : NormalHostConnections;

                return new SemaphoreSlim(limit, limit);
            });
        }

        private static bool IsThrottledHost(string host) =>
            host.Contains("bangbang93", StringComparison.OrdinalIgnoreCase) ||
            host.Contains("piston-meta", StringComparison.OrdinalIgnoreCase) ||
            host.Contains("launchermeta", StringComparison.OrdinalIgnoreCase);

        /// <summary>Mojang 的 CDN：不限流，但单连接限速，靠连接数堆速度。</summary>
        private static bool IsCdnHost(string host) =>
            host.Contains("piston-data", StringComparison.OrdinalIgnoreCase) ||
            host.Contains("launcher.mojang", StringComparison.OrdinalIgnoreCase) ||
            host.Contains("resources.download.minecraft", StringComparison.OrdinalIgnoreCase) ||
            host.Contains("libraries.minecraft", StringComparison.OrdinalIgnoreCase) ||
            host.Contains("178965", StringComparison.OrdinalIgnoreCase) ||          // bmclapi 现在的下载节点
            host.Contains("bangbang93.download", StringComparison.OrdinalIgnoreCase);

        /// <summary>等到该 host 的冷却时间结束（别人收到 429 时我们也要等）。</summary>
        /// <summary>
        /// 等到该 host 的冷却结束。
        /// 🚨 但不能无限干等：如果还要等超过 5 秒，说明这个源现在根本不能用，
        /// 直接抛出去让上层换源。以前在这里傻等 120 秒，界面就是「247 B/s … 5%」一动不动。
        /// </summary>
        private static async Task WaitCooldownAsync(string host, CancellationToken ct, int maxWaitSeconds = 5)
        {
            while (true)
            {
                var until = HostCooldownUntil.TryGetValue(host, out var t) ? t : 0;
                var wait = until - Environment.TickCount64;
                if (wait <= 0) return;

                if (wait > maxWaitSeconds * 1000L)
                    throw new IOException($"{host} 正在限流冷却（还要 {wait / 1000}s），先换源");

                await Task.Delay((int)Math.Min(wait, 5000), ct).ConfigureAwait(false);
            }
        }

        private static void MarkThrottled(string host, string? retryAfter, int attempt)
        {
            var seconds = ParseRetryAfterSeconds(retryAfter);
            if (seconds <= 0) seconds = Math.Min(60, 2 * (attempt + 1));

            var until = Environment.TickCount64 + (long)seconds * 1000;
            HostCooldownUntil.AddOrUpdate(host, until, (_, old) => Math.Max(old, until));

            LogService.Warn($"命中限流：{host} 暂停 {seconds}s 后再试");
        }

        /// <summary>Retry-After 可能给秒数，也可能给 HTTP 日期。</summary>
        private static int ParseRetryAfterSeconds(string? header)
        {
            if (string.IsNullOrWhiteSpace(header)) return 0;

            if (int.TryParse(header.Trim(), out var sec) && sec > 0) return Math.Min(sec, 120);

            try
            {
                var date = DateTimeOffset.Parse(header.Trim());
                var diff = (int)(date - DateTimeOffset.Now).TotalSeconds;
                return Math.Clamp(diff, 0, 120);
            }
            catch { return 0; }
        }


        private static void TryDelete(string path)
        {
            try { File.Delete(path); } catch { }
        }

        /// <summary>
        /// 换名。Windows 上 "Move 覆盖已有文件" 要求目标没被任何进程打开，
        /// 杀毒软件扫一眼、CmlLib 校验一次，都会让这步失败，进而把整个文件判成失败重下。
        /// 所以：先删目标再 Move；都不行就退化成复制（不改 inode，避免硬链接失效）。
        /// </summary>
        private static void MoveWithRetry(string from, string to)
        {
            Exception? last = null;

            for (var i = 0; i < 6; i++)
            {
                try
                {
                    if (File.Exists(to)) File.Delete(to);
                    File.Move(from, to);
                    return;
                }
                catch (Exception ex)
                {
                    last = ex;
                    Thread.Sleep(200 * (i + 1));
                }
            }

            // 复制兜底：目标被读锁定时 Move 会失败，但读锁定通常允许写入新内容？
            // 不行就继续重试，绝不因为这一步把已经下好的字节丢掉。
            for (var i = 0; i < 6; i++)
            {
                try
                {
                    File.Copy(from, to, true);
                    TryDelete(from);
                    return;
                }
                catch (Exception ex)
                {
                    last = ex;
                    Thread.Sleep(200 * (i + 1));
                }
            }

            throw new IOException($"重命名失败：{to}", last);
        }

        private static string HostOf(string url)
        {
            try { return new Uri(url).Host; }
            catch { return "unknown"; }
        }

        // ================= 探测 =================

        /// <summary>
        /// 探测：是否支持 Range、总大小，以及**跟随重定向后的真实地址**。
        /// 🚨 第三条是关键：BMCLAPI 的 /version/{v}/client 是 302 到 CDN，
        /// 拿原始 URL 去分段的话，每段都要先吃一次 302，而且 host 闸门按 bmclapi 判成
        /// 「限流源只给 6 条连接」——这就是死卡在 60KB/s 的真凶。
        /// </summary>
        private static async Task<(bool supportsRange, long total, string finalUrl)> ProbeAsync(string url, CancellationToken ct)
        {
            var host = HostOf(url);

            for (var attempt = 0; attempt < MaxAttempts; attempt++)
            {
                await WaitCooldownAsync(host, ct).ConfigureAwait(false);

                var gate = GateFor(host);
                await gate.WaitAsync(ct).ConfigureAwait(false);

                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    request.Headers.Range = new RangeHeaderValue(0, 0);

                    using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

                    // HttpClient 自动跟随重定向，RequestUri 就是真正打到的那台机器
                    var finalUrl = response.RequestMessage?.RequestUri?.ToString() ?? url;

                    if (response.StatusCode == HttpStatusCode.PartialContent)
                    {
                        var total = response.Content.Headers.ContentRange?.Length ?? -1;
                        return (total > 0, total, finalUrl);
                    }

                    if ((int)response.StatusCode == 429)
                    {
                        MarkThrottled(host, response.Headers.RetryAfter?.ToString(), attempt);
                        continue;
                    }

                    // 200 说明服务器无视了 Range，只能单流
                    return (false, response.Content.Headers.ContentLength ?? -1, finalUrl);
                }
                catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    if (attempt == MaxAttempts - 1) return (false, -1, url);
                    await Task.Delay(300 * (attempt + 1), ct).ConfigureAwait(false);
                }
                finally
                {
                    gate.Release();
                }
            }

            return (false, -1, url);
        }

        // ================= 多源分段并发 =================

        /// <summary>
        /// 分段并发下载。urls 是**多个源的最终地址**：第 i 段用 urls[i % urls.Count]。
        /// 🚨 为什么多源：国内到单个 CDN 的单连接就 5~15KB/s，一个源就算开 32 段，
        /// 也全是在同一台机器上排队。把段摊到不同源（官方 CDN / launcher.mojang / bmclapi 节点），
        /// 带宽才是真的叠加。
        /// </summary>
        private static async Task DownloadSegmentedAsync(
            IReadOnlyList<string> urls, string destPath, long total, Action<long, long>? onProgress, CancellationToken ct,
            long targetSegmentSize = 1024L * 1024, int maxSegments = MaxSegments)
        {
            var tmp = destPath + ".part";

            using var handle = File.OpenHandle(tmp, FileMode.Create, FileAccess.Write, FileShare.Read);
            RandomAccess.SetLength(handle, total);

            // 用来在失败/超时时一次性掐掉所有段
            using var segCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

            // 按 4MB 一段切，20MB 的文件就是 5 段 → 5 条连接同时拉
            // 每段至少 32KB，否则切得太碎，请求开销比数据还多
            targetSegmentSize = Math.Max(32 * 1024, targetSegmentSize);
            var segments = (int)Math.Clamp((total + targetSegmentSize - 1) / targetSegmentSize, 2, Math.Max(2, maxSegments));
            var segmentSize = total / segments;
            var received = new long[1];
            var lastReport = new long[1];

            var tasks = new List<Task>(segments);

            for (var i = 0; i < segments; i++)
            {
                var start = i * segmentSize;
                var end = i == segments - 1 ? total - 1 : start + segmentSize - 1;

                if (start > end) break;

                var s = start;
                var e = end;

                // 段按源轮转，让每个源都在干活
                var segUrl = urls[i % urls.Count];

                tasks.Add(Task.Run(async () =>
                {
                    await DownloadSegmentAsync(segUrl, handle, s, e, segCts.Token, bytes =>
                    {
                        var done = Interlocked.Add(ref received[0], bytes);

                        // 心跳：每 5 秒往日志里写一行，卡住时就知道到底停在哪
                        var heartbeat = Environment.TickCount64;
                        if (heartbeat - Interlocked.Read(ref HeartbeatTick[0]) >= 5000)
                        {
                            Interlocked.Exchange(ref HeartbeatTick[0], heartbeat);
                            LogService.Info($"[分段] {done / 1024 / 1024}MB / {total / 1024 / 1024}MB");
                        }

                        // 每个缓冲块都回调会把 UI 线程刷爆，100ms 一次足够
                        var now = heartbeat;
                        if (now - Interlocked.Read(ref lastReport[0]) < 100 && done < total) return;
                        Interlocked.Exchange(ref lastReport[0], now);

                        onProgress?.Invoke(done, total);
                    }, ct).ConfigureAwait(false);
                }, segCts.Token));
            }

            // 🚨 整体看门狗：任何一段悄悄挂住（排队等闸门、连接半死），
            // 表现就是「22.0 MB / 22.0 MB、60%、一动不动」。5 分钟还没收尾直接抛，让上层换源重试。
            var all = Task.WhenAll(tasks);
            var watchdog = Task.Delay(TimeSpan.FromMinutes(5), ct);

            try
            {
                if (await Task.WhenAny(all, watchdog).ConfigureAwait(false) != all)
                    throw new IOException("分段下载超时（5 分钟未收尾）");

                await all.ConfigureAwait(false);
            }
            catch
            {
                // 🚨 异常时必须把所有段彻底停掉再交出去。
                // 否则残留的段还握着 tmp 的文件句柄继续写，上层换源重试会立刻撞
                // 「The process cannot access the file because it is being used by another process.」
                // —— 日志里那几百条"文件被占用"就是这么来的。
                try { segCts.Cancel(); } catch { }
                try { await Task.WhenAll(tasks).ConfigureAwait(false); } catch { }

                // RC-1：失败/取消就把半截的 .part 清掉，别在用户盘里留垃圾
                TryDelete(tmp);
                throw;
            }

            if (File.Exists(destPath)) TryDelete(destPath);
            MoveWithRetry(tmp, destPath);

            onProgress?.Invoke(total, total);
        }

        private static async Task DownloadSegmentAsync(
            string url, SafeFileHandle handle, long start, long end, CancellationToken cancelAll,
            Action<long> onBytes, CancellationToken ct)
        {
            var host = HostOf(url);
            Exception? last = null;

            // 🚨 断点续传：重试时从已经写进文件的 offset 接着拉，不要从 start 重来。
            // 慢链路上重来一次等于白干，几次重试就能把整个文件拖死。
            var offset = start;

            for (var attempt = 0; attempt < MaxAttempts; attempt++)
            {
                if (offset > end) return;

                // 整体已经判失败，就别再发了
                cancelAll.ThrowIfCancellationRequested();

                await WaitCooldownAsync(host, ct).ConfigureAwait(false);

                var gate = GateFor(host);
                await gate.WaitAsync(ct).ConfigureAwait(false);

                var throttled = false;

                // 单个段最多磨 90 秒。超时抛的 TaskCanceledException 不是用户取消，
                 // 会落进下面的 catch，offset 已经在文件里，下一轮从断点接着拉。
                using var segTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
                using var link = CancellationTokenSource.CreateLinkedTokenSource(ct, segTimeout.Token);

                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    request.Headers.Range = new RangeHeaderValue(offset, end);

                    using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, link.Token).ConfigureAwait(false);

                    if ((int)response.StatusCode == 429)
                    {
                        MarkThrottled(host, response.Headers.RetryAfter?.ToString(), attempt);
                        last = new IOException($"分段 {start}-{end} 被限流（429）");
                        throttled = true;
                    }
                    else if (response.StatusCode != HttpStatusCode.PartialContent)
                    {
                        throw new IOException($"分段请求被拒（HTTP {(int)response.StatusCode}）");
                    }
                    else
                    {
                        await using var stream = await response.Content.ReadAsStreamAsync(link.Token).ConfigureAwait(false);

                        var buffer = ArrayPool<byte>.Shared.Rent(65536);
                        try
                        {
                            int n;

                            while ((n = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), link.Token).ConfigureAwait(false)) > 0)
                            {
                                await RandomAccess.WriteAsync(handle, buffer.AsMemory(0, n), offset, link.Token).ConfigureAwait(false);
                                offset += n;
                                onBytes(n);
                            }

                            var expected = end - start + 1;
                            if (offset - start != expected)
                                throw new IOException($"分段长度不符：{offset - start}/{expected}");
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(buffer);
                        }

                        return;
                    }
                }
                catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    last = ex;
                }
                finally
                {
                    gate.Release();
                }

                // 被限流就不用额外退避了，WaitCooldownAsync 已经等过了
                if (!throttled && attempt < MaxAttempts - 1)
                    await Task.Delay(300 * (attempt + 1), ct).ConfigureAwait(false);
            }

            throw new IOException($"分段 {start}-{end} 下载失败：{last?.Message}", last);
        }

        // ================= 单流 =================

        private static async Task DownloadSingleAsync(
            string url, string destPath, long total, Action<long, long>? onProgress, CancellationToken ct)
        {
            var host = HostOf(url);
            var tmp = destPath + ".part";

            Exception? last = null;

            for (var attempt = 0; attempt < MaxAttempts; attempt++)
            {
                await WaitCooldownAsync(host, ct).ConfigureAwait(false);

                var gate = GateFor(host);
                await gate.WaitAsync(ct).ConfigureAwait(false);

                var throttled = false;
                var finalTotal = total;

                try
                {
                    using (var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                    {
                        if ((int)response.StatusCode == 429)
                        {
                            MarkThrottled(host, response.Headers.RetryAfter?.ToString(), attempt);
                            last = new IOException("被限流（429）");
                            throttled = true;
                        }
                        else
                        {
                            response.EnsureSuccessStatusCode();

                            var size = total;
                            if (size <= 0) size = response.Content.Headers.ContentLength ?? -1;
                            finalTotal = size;

                            await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                            await using var output = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

                            var buffer = ArrayPool<byte>.Shared.Rent(81920);
                            var lastReport = 0L;
                            var received = 0L;

                            try
                            {
                                int n;
                                while ((n = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
                                {
                                    await output.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                                    received += n;

                                    var now = Environment.TickCount64;
                                    if (now - lastReport >= 100)
                                    {
                                        lastReport = now;
                                        onProgress?.Invoke(received, size);
                                    }
                                }
                            }
                            finally
                            {
                                ArrayPool<byte>.Shared.Return(buffer);
                            }

                            if (File.Exists(destPath)) File.Delete(destPath);
                            File.Move(tmp, destPath);

                            onProgress?.Invoke(finalTotal > 0 ? finalTotal : new FileInfo(destPath).Length, finalTotal);
                            return;
                        }
                    }
                }
                catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    last = ex;
                }
                finally
                {
                    gate.Release();
                }

                if (!throttled && attempt < MaxAttempts - 1)
                    await Task.Delay(300 * (attempt + 1), ct).ConfigureAwait(false);
            }

            throw new IOException($"下载失败：{last?.Message}", last);
        }
    }
}
