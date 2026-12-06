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