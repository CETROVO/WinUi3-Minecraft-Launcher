using System;
using System.Net.NetworkInformation;
using System.Threading;

namespace WinUi3_Minecraft_Launcher
{
    /// <summary>
    /// 全局下载中心：下载任务的状态、进度、速度都放这儿，
    /// 安装逻辑还留在 Page5，只是把 UI 从「弹窗」挪到独立的「下载管理」页。
    /// 换页面、切分类都不会打断下载，因为任务本身是在 Page5 的 async 流程里跑的。
    /// </summary>
    public static class DownloadCenter
    {
        /// <summary>状态有变化就喊一声，页面自己决定要不要刷新。</summary>
        public static event Action? Changed;

        public static bool IsRunning { get; private set; }
        public static string TaskName { get; private set; } = "";
        public static string Status { get; private set; } = "";
        public static string FileInfo { get; private set; } = "";
        public static double Percent { get; private set; }
        public static string SpeedText { get; private set; } = "0 KB/s";
        public static bool CancelRequested => _cts != null && _cts.IsCancellationRequested;

        public static CancellationToken Token => _cts?.Token ?? CancellationToken.None;

        private static CancellationTokenSource? _cts;

        /// <summary>任务代次。每次 Begin +1，旧任务晚到的完成/失败回调靠它丢弃。</summary>
        private static int _session;
        private static Timer? _speedTimer;
        private static long _lastReceivedBytes = -1;

        /// <summary>
        /// 开始一个新任务，返回本次任务的代次。
        /// 🚨 一定要先 Cancel 旧的：旧任务还在等 429 冷却 / 重试，不打断它会继续占着连接和闸门。
        /// </summary>
        public static int Begin(string taskName)
        {
            try { _cts?.Cancel(); } catch { }
            try { _cts?.Dispose(); } catch { }

            _cts = new CancellationTokenSource();
            _session++;
            IsRunning = true;
            TaskName = string.IsNullOrWhiteSpace(taskName) ? "新实例" : taskName;
            Status = "正在准备…";
            FileInfo = "";
            Percent = 0;
            SpeedText = "0 KB/s";
            _lastReceivedBytes = -1;

            StartSpeedTimer();
            Raise();
            return _session;
        }

        /// <summary>这个代次还是当前任务吗？旧任务晚到的回调靠它判断该不该改界面。</summary>
        public static bool IsCurrent(int session)
        {
            return session == _session;
        }

        public static void Report(string? status = null, string? fileInfo = null, double progress = -1)
        {
            if (status != null) Status = status;
            if (fileInfo != null) FileInfo = fileInfo;
            if (progress >= 0) Percent = Math.Clamp(progress, 0, 100);
            Raise();
        }

        public static void Complete(string status = "安装完成")
        {
            IsRunning = false;
            Status = status;
            Percent = 100;
            StopSpeedTimer();
            Raise();
        }

        public static void Fail(string status)
        {
            IsRunning = false;
            Status = status;
            StopSpeedTimer();
            Raise();
        }

        public static void Cancel()
        {
            if (!IsRunning) return;
            try { _cts?.Cancel(); } catch { }
            Status = "正在取消…";
            Raise();
        }

        /// <summary>在各个阶段之间调用，取消后直接跳出整条安装流程。</summary>
        public static void ThrowIfCancelled()
        {
            if (Token.IsCancellationRequested) throw new OperationCanceledException("用户取消了下载。");
        }

        private static void Raise()
        {
            try { Changed?.Invoke(); } catch { }
        }

        private static void StartSpeedTimer()
        {
            StopSpeedTimer();
            _speedTimer = new Timer(_ => SampleSpeed(), null, 1000, 1000);
        }

        private static void StopSpeedTimer()
        {
            try { _speedTimer?.Dispose(); } catch { }
            _speedTimer = null;
        }

        private static void SampleSpeed()
        {
            try
            {
                long current = 0;
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                    current += ni.GetIPStatistics().BytesReceived;
                }

                if (_lastReceivedBytes >= 0 && current >= _lastReceivedBytes)
                {
                    var delta = current - _lastReceivedBytes;
                    SpeedText = FormatSpeed(delta);
                }

                _lastReceivedBytes = current;
                Raise();
            }
            catch { }
        }

        private static string FormatSpeed(long bytesPerSecond)
        {
            double kb = bytesPerSecond / 1024.0;
            if (kb >= 1024) return $"{kb / 1024:F2} MB/s";
            if (kb >= 1) return $"{kb:F1} KB/s";
            return $"{bytesPerSecond} B/s";
        }
    }
}
