using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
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
    /// 所有分段共享一个全局连接闸门，不会出现「6 个文件 × 4 段 = 24 条连接同时抢带宽」的场面。
    /// </summary>
    public static class MultiThreadDownloader
    {
        /// <summary>低于这个大小不分段——分段探测的往返比省下的时间还多。</summary>
        public const long SegmentThreshold = 8L * 1024 * 1024;

        /// <summary>单个文件最多切几段。</summary>
        public const int MaxSegments = 4;

        /// <summary>整个进程同时在跑的分段连接数。</summary>
        private const int MaxGlobalConnections = 16;

        private static readonly HttpClient Http = CreateClient();
        private static readonly SemaphoreSlim GlobalGate = new(MaxGlobalConnections, MaxGlobalConnections);

        private static HttpClient CreateClient()
        {
            var client = new HttpClient { Timeout = TimeSpan.FromMinutes(30) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("WML-Launcher/1.0");
            return client;
        }

        /// <summary>
        /// 下载到 destPath。onProgress 回调 (已下载字节, 总字节)，总字节未知时为 -1。
        /// </summary>
        public static async Task DownloadAsync(
            string url, string destPath, long knownSize,
            Action<long, long>? onProgress, CancellationToken ct = default)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);

            // 已知是小文件：别浪费一次 Range 探测
            if (knownSize > 0 && knownSize < SegmentThreshold)
            {
                await DownloadSingleAsync(url, destPath, knownSize, onProgress, ct).ConfigureAwait(false);
                return;
            }

            var (supportsRange, total) = await ProbeAsync(url, ct).ConfigureAwait(false);

            if (!supportsRange || total < SegmentThreshold)
            {
                await DownloadSingleAsync(url, destPath, total > 0 ? total : knownSize, onProgress, ct).ConfigureAwait(false);
                return;
            }

            await DownloadSegmentedAsync(url, destPath, total, onProgress, ct).ConfigureAwait(false);
        }

        // ================= 探测 =================

        private static async Task<(bool supportsRange, long total)> ProbeAsync(string url, CancellationToken ct)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Range = new RangeHeaderValue(0, 0);

                using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.PartialContent)
                {
                    var total = response.Content.Headers.ContentRange?.Length ?? -1;
                    return (total > 0, total);
                }

                // 200 说明服务器无视了 Range，只能单流
                return (false, response.Content.Headers.ContentLength ?? -1);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return (false, -1);
            }
        }

        // ================= 分段并发 =================

        private static async Task DownloadSegmentedAsync(
            string url, string destPath, long total, Action<long, long>? onProgress, CancellationToken ct)
        {
            var tmp = destPath + ".part";

            using var handle = File.OpenHandle(tmp, FileMode.Create, FileAccess.Write, FileShare.Read);
            RandomAccess.SetLength(handle, total);

            var segments = total >= SegmentThreshold * 4 ? MaxSegments : 2;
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

                tasks.Add(Task.Run(async () =>
                {
                    await DownloadSegmentAsync(url, handle, s, e, bytes =>
                    {
                        var done = Interlocked.Add(ref received[0], bytes);

                        // 每个缓冲块都回调会把 UI 线程刷爆，100ms 一次足够
                        var now = Environment.TickCount64;
                        if (now - Interlocked.Read(ref lastReport[0]) < 100 && done < total) return;
                        Interlocked.Exchange(ref lastReport[0], now);

                        onProgress?.Invoke(done, total);
                    }, ct).ConfigureAwait(false);
                }, ct));
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);

            if (File.Exists(destPath)) File.Delete(destPath);
            File.Move(tmp, destPath);

            onProgress?.Invoke(total, total);
        }

        private static async Task DownloadSegmentAsync(
            string url, SafeFileHandle handle, long start, long end,
            Action<long> onBytes, CancellationToken ct)
        {
            await GlobalGate.WaitAsync(ct).ConfigureAwait(false);

            try
            {
                Exception? last = null;

                for (var attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        using var request = new HttpRequestMessage(HttpMethod.Get, url);
                        request.Headers.Range = new RangeHeaderValue(start, end);

                        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

                        if (response.StatusCode != HttpStatusCode.PartialContent)
                            throw new IOException($"分段请求被拒（HTTP {(int)response.StatusCode}）");

                        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);

                        var buffer = ArrayPool<byte>.Shared.Rent(65536);
                        try
                        {
                            var offset = start;
                            int n;

                            while ((n = await stream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false)) > 0)
                            {
                                await RandomAccess.WriteAsync(handle, buffer.AsMemory(0, n), offset, ct).ConfigureAwait(false);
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
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        last = ex;
                        if (attempt < 2)
                            await Task.Delay(300 * (attempt + 1), ct).ConfigureAwait(false);
                    }
                }

                throw new IOException($"分段 {start}-{end} 下载失败：{last?.Message}", last);
            }
            finally
            {
                GlobalGate.Release();
            }
        }

        // ================= 单流 =================

        private static async Task DownloadSingleAsync(
            string url, string destPath, long total, Action<long, long>? onProgress, CancellationToken ct)
        {
            var tmp = destPath + ".part";

            using (var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();

                if (total <= 0) total = response.Content.Headers.ContentLength ?? -1;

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
                            onProgress?.Invoke(received, total);
                        }
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }

            if (File.Exists(destPath)) File.Delete(destPath);
            File.Move(tmp, destPath);

            onProgress?.Invoke(total > 0 ? total : new FileInfo(destPath).Length, total);
        }
    }
}
//（注：内容由AI生成）
