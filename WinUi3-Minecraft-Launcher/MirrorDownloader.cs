using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace WinUi3_Minecraft_Launcher
{
    /// <summary>
    /// 多源下载：给同一个文件列几个地址，先各拉一小段测速，挑最快的那个下。
    ///
    /// 这是 PCL 那套「四源自动切换」的简化版。国内常见情况是：
    /// BMCLAPI 走缓存很快，但撞 429 或者热门文件被回源到 piston-data 之后就跟国外一样慢；
    /// 官方源平时慢，但某些时段反而通畅。谁快谁慢每个文件都不一样，所以每次现测。
    ///
    /// 测速结果按「文件大小 + 主机组合」缓存 10 分钟，避免同一个 jar 反复测。
    /// </summary>
    public static class MirrorDownloader
    {
        /// <summary>测速只拉这么多，够判断量级了。</summary>
        private const long ProbeBytes = 256 * 1024;

        /// <summary>小于这个的文件不值得多源测速，直接按顺序试。</summary>
        private const long RankThreshold = 8 * 1024 * 1024;

        private static readonly TimeSpan RankCacheLife = TimeSpan.FromMinutes(10);

        /// <summary>
        /// 同一个目标文件只允许一条下载线在跑。
        /// 预取、CmlLib 补齐、手动重试三条路都可能盯上同一个 jar，
        /// 并发写同一个 .part + 抢着改名，就是日志里那串"文件被占用"的来源。
        /// </summary>
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> PathLocks = new();

        private static readonly ConcurrentDictionary<string, (string url, DateTime at)> RankCache = new();

        /// <summary>
        /// 依次尝试多个地址。rank=true 时先并发测速再按速度排序。
        /// onProgress 只认第一个真正开始下数据的源，切换源时进度会重来（正常现象）。
        /// </summary>
        public static async Task DownloadAsync(
            IReadOnlyList<string> urls, string destPath, long knownSize,
            Action<long, long>? onProgress, bool rank = true, CancellationToken ct = default,
            long segmentThreshold = MultiThreadDownloader.SegmentThreshold,
            long targetSegmentSize = 1024L * 1024,
            int maxSegments = MultiThreadDownloader.MaxSegments)
        {
            var candidates = urls
                .Where(u => !string.IsNullOrWhiteSpace(u))
                .Select(u => u.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (candidates.Count == 0)
                throw new ArgumentException("没有可用的下载地址", nameof(urls));

            var pathLock = PathLocks.GetOrAdd(Path.GetFullPath(destPath), _ => new SemaphoreSlim(1, 1));
            await pathLock.WaitAsync(ct).ConfigureAwait(false);

            try
            {
                await DownloadCoreAsync(candidates, destPath, knownSize, onProgress, rank, ct,
                    segmentThreshold, targetSegmentSize, maxSegments).ConfigureAwait(false);
            }
            finally
            {
                pathLock.Release();
            }
        }

        private static async Task DownloadCoreAsync(
            List<string> candidates, string destPath, long knownSize,
            Action<long, long>? onProgress, bool rank, CancellationToken ct,
            long segmentThreshold, long targetSegmentSize, int maxSegments)
        {
            if (candidates.Count == 1)
            {
                await MultiThreadDownloader.DownloadAsync(candidates[0], destPath, knownSize, onProgress, ct,
                    segmentThreshold, targetSegmentSize, maxSegments).ConfigureAwait(false);
                return;
            }

            var ordered = rank && knownSize >= RankThreshold
                ? await RankAsync(candidates, ct).ConfigureAwait(false)
                : candidates;

            // ① 多源一起上：段摊到各个源，带宽才是真的叠加
            try
            {
                await MultiThreadDownloader.DownloadMultiAsync(ordered, destPath, knownSize, onProgress, ct,
                    segmentThreshold, targetSegmentSize, maxSegments).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogService.Warn($"[分段] 多源并发失败，退回单源逐个重试：{ex.Message}");
            }

            // ② 多源不行就逐个单源兜底，保证最终能下到
            Exception? last = null;

            foreach (var url in ordered)
            {
                ct.ThrowIfCancellationRequested();

                try
                {
                    await MultiThreadDownloader.DownloadAsync(url, destPath, knownSize, onProgress, ct,
                        segmentThreshold, targetSegmentSize, maxSegments).ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    last = ex;
                    LogService.Warn($"下载源失败，换下一个：{HostOf(url)} → {ex.Message}");
                }
            }

            throw new IOException("所有下载源都失败了", last);
        }

        // ================= 测速排序 =================

        private static async Task<List<string>> RankAsync(List<string> urls, CancellationToken ct)
        {
            var key = string.Join("|", urls.OrderBy(u => u, StringComparer.OrdinalIgnoreCase))
                      + "|" + (Environment.TickCount64 / (long)RankCacheLife.TotalMilliseconds);

            if (RankCache.TryGetValue(key, out var cached) && DateTime.Now - cached.at < RankCacheLife)
                return BuildOrderFromFirst(urls, cached.url);

            var scores = new ConcurrentDictionary<string, double>();

            await Task.WhenAll(urls.Select(async u =>
            {
                double speed;
                try
                {
                    speed = await MultiThreadDownloader.MeasureSpeedAsync(u, ProbeBytes, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException ex) when (ct.IsCancellationRequested) { throw; }
                catch { speed = -1; }

                scores[u] = speed;
                LogService.Info($"[测速] {HostOf(u)} = " + (speed > 0 ? $"{speed / 1024:F0} KB/s" : "失败") + $"（{u}）");
            })).ConfigureAwait(false);

            var best = scores
                .Where(kv => kv.Value > 0)
                .OrderByDescending(kv => kv.Value)
                .Select(kv => kv.Key)
                .FirstOrDefault();

            if (best != null)
            {
                RankCache[key] = (best, DateTime.Now);
                LogService.Info($"[选源] 采用 {HostOf(best)}");
            }

            // 测不出速度的排最后，但照样留着当兜底
            return scores
                .OrderByDescending(kv => kv.Value)
                .Select(kv => kv.Key)
                .ToList();
        }

        private static List<string> BuildOrderFromFirst(List<string> urls, string first) =>
            urls.OrderBy(u => string.Equals(u, first, StringComparison.OrdinalIgnoreCase) ? 0 : 1).ToList();

        private static string HostOf(string url)
        {
            try { return new Uri(url).Host; }
            catch { return url; }
        }
    }
}
