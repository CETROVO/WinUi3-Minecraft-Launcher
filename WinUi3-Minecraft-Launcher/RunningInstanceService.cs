using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;

namespace WinUi3_Minecraft_Launcher
{
    /// <summary>
    /// 被 WML 拉起来的子进程类型。现在只有游戏，将来本地开服器、外部工具直接复用同一张表。
    /// </summary>
    public enum ChildKind
    {
        Game,
        Server,
        Tool
    }

    /// <summary>
    /// 一个“正在运行的实例”。进程退出时自动从 <see cref="RunningInstanceService.Items"/> 移除。
    /// 该对象的属性会在进程 Exited 的线程池线程上变化，UI 订阅方必须自己 DispatcherQueue 切回 UI 线程。
    /// </summary>
    public sealed class RunningInstance : IDisposable
    {
        public int Pid { get; }
        public string Title { get; }
        public ChildKind Kind { get; }
        public string? WorkingDir { get; }
        public DateTime StartedAt { get; }

        internal Process Process { get; }

        public RunningInstance(Process process, string title, ChildKind kind, string? workingDir)
        {
            Process = process ?? throw new ArgumentNullException(nameof(process));
            Pid = SafeId(process);
            Title = string.IsNullOrWhiteSpace(title) ? "Minecraft" : title;
            Kind = kind;
            WorkingDir = workingDir;
            StartedAt = DateTime.Now;
        }

        private static int SafeId(Process p)
        {
            try { return p.Id; } catch { return 0; }
        }

        /// <summary>把游戏窗口拉到最前。进程还没出窗口或已退出时返回 false。</summary>
        public bool FocusWindow()
        {
            try
            {
                Process.Refresh();
                if (Process.HasExited) return false;

                var handle = Process.MainWindowHandle;
                if (handle == IntPtr.Zero) return false;

                if (IsIconic(handle))
                    ShowWindow(handle, SW_RESTORE);

                SetForegroundWindow(handle);
                return true;
            }
            catch
            {
                return false;
            }
        }

        public void Dispose()
        {
            try { Process.EnableRaisingEvents = false; } catch { }
        }

        private const int SW_RESTORE = 9;

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);
    }

    /// <summary>
    /// 全局唯一的运行实例登记表。MainWindow 拿到游戏进程后 Register，
    /// Page1 的启动按钮根据 Items.Count 决定显示单实例还是下拉。
    /// </summary>
    public sealed class RunningInstanceService
    {
        public static RunningInstanceService Instance { get; } = new();

        /// <summary>UI 直接绑定的集合；增删可能来自后台线程，订阅方记得切线程。</summary>
        public ObservableCollection<RunningInstance> Items { get; } = new();

        /// <summary>集合发生增删（已切回 UI 线程）。订阅方用 DispatcherQueue 刷新界面。</summary>
        public event Action? Changed;

        /// <summary>某个子进程退出（后台线程触发，订阅方需自行切 UI 线程），参数为实例与退出码。</summary>
        public event Action<RunningInstance, int>? InstanceExited;

        private readonly object _gate = new();
        private DispatcherQueue? _dq;

        private RunningInstanceService() { }

        public RunningInstance Register(Process process, string title, ChildKind kind = ChildKind.Game, string? workingDir = null)
        {
            // Register 在启动按钮的 UI 线程上调用，记下队列；Exited 回调在后台线程，要切回来改集合
            _dq ??= DispatcherQueue.GetForCurrentThread();

            var item = new RunningInstance(process, title, kind, workingDir);

            RunOnUi(() =>
            {
                lock (_gate) Items.Add(item);
                Changed?.Invoke();
            });

            try
            {
                process.EnableRaisingEvents = true;
                process.Exited += (_, _) =>
                {
                    int code = 0;
                    try { code = process.ExitCode; } catch { }
                    try { InstanceExited?.Invoke(item, code); } catch { }
                    Remove(item);
                };
            }
            catch
            {
                // 进程可能已经退出；主动移除一次
                Remove(item);
            }

            return item;
        }

        public void Remove(RunningInstance item)
        {
            RunOnUi(() =>
            {
                bool removed;
                lock (_gate) removed = Items.Remove(item);

                if (removed)
                {
                    item.Dispose();
                    Changed?.Invoke();
                }
            });
        }

        private void RunOnUi(Action action)
        {
            if (_dq == null || _dq.HasThreadAccess)
                action();
            else
                _dq.TryEnqueue(() => action());
        }

        /// <summary>当前是否还有未退出的游戏/服务端实例。</summary>
        public bool HasAny => Items.Count > 0;

        public int Count => Items.Count;

        /// <summary>只有一个实例时取它，否则 null。</summary>
        public RunningInstance? Single => Items.Count == 1 ? Items[0] : null;
    }
}
