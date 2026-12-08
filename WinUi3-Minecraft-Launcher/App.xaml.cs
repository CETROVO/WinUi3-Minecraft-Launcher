using Microsoft.UI.Xaml;
using System;
using System.Threading.Tasks;

namespace WinUi3_Minecraft_Launcher
{
    public partial class App : Application
    {
        public static Window? MainWindow { get; private set; }

        public App()
        {
            this.InitializeComponent();

            // 日志要最先起来：后面任何一步崩了都得留下证据
            LogService.Init();
            HookGlobalExceptionHandlers();

            LogService.Info("App 构造完成，准备创建主窗口");
        }

        protected override void OnLaunched(LaunchActivatedEventArgs args)
        {
            LogService.Info("OnLaunched 开始");

            // 🚨 启动词典服务（挂载定时器、拉取更新）
            _ = TranslationService.InitializeAsync();

            MainWindow = new MainWindow();
            MainWindow.Activate();

            LogService.Info("主窗口已激活");

            // 后台预热加载器清单：等用户点开「下载」时，版本列表已经在内存里了。
            // 稍微等一会儿，让主窗口先把配置和实例列表读出来，预热才有版本可挑。
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(1500);
                    await LoaderVersionCache.StartBackgroundWarmupAsync();
                }
                catch (Exception ex)
                {
                    LogService.Warn($"启动预热调度失败：{ex.Message}");
                }
            });
        }

        /// <summary>
        /// 三条兜底：UI 线程、后台线程（AppDomain）、以及没人 await 的 Task。
        /// 写进日志不吞掉异常本身（UI 线程那条不设 Handled，让系统照常处理）。
        /// </summary>
        private void HookGlobalExceptionHandlers()
        {
            this.UnhandledException += (s, e) =>
            {
                LogService.Error("UI 线程未处理异常", e.Exception);
            };

            AppDomain.CurrentDomain.UnhandledException += (s, e) =>
            {
                var ex = e.ExceptionObject as Exception;
                LogService.Error($"AppDomain 未处理异常（IsTerminating={e.IsTerminating}）", ex);
            };

            TaskScheduler.UnobservedTaskException += (s, e) =>
            {
                LogService.Error("未观察的 Task 异常", e.Exception);
                e.SetObserved();
            };
        }
    }
}
//（注：内容由AI生成）