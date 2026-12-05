using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using WinRT.Interop;

namespace WinUi3_Minecraft_Launcher
{
    /// <summary>
    /// 启动器内置的微软登录窗口：用 WebView2 显示微软自己的登录页，
    /// 全程不打开外部浏览器；令牌轮询仍然走 MicrosoftAuthService（设备码流程）。
    /// </summary>
    public sealed class MicrosoftLoginWindow : Window
    {
        private readonly WebView2 _web = new();
        private readonly TextBlock _codeText;
        private readonly TextBlock _statusText;
        private readonly Button _cancelBtn;
        private readonly TaskCompletionSource<MicrosoftAuthResult?> _done = new();
        private readonly CancellationTokenSource _cts = new(TimeSpan.FromMinutes(10));

        private bool _webReady;
        private string _pendingUri = "";
        private bool _finished;

        /// <summary>失败原因（成功时为 null）。</summary>
        public string? LastError { get; private set; }

        public MicrosoftLoginWindow()
        {
            Title = "登录 Microsoft 账户";

            var root = new Grid
            {
                Padding = new Thickness(24, 18, 24, 18),
                RowSpacing = 12,
                Background = GetBrush("ApplicationPageBackgroundThemeBrush", Windows.UI.Color.FromArgb(255, 32, 32, 32))
            };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            // 标题 + 说明
            var header = new StackPanel { Spacing = 6 };
            header.Children.Add(new TextBlock
            {
                Text = "登录 Microsoft 账户",
                FontSize = 20,
                FontWeight = new Windows.UI.Text.FontWeight(700)
            });
            header.Children.Add(new TextBlock
            {
                Text = "请在下方页面登录，登录过程中需要的代码已自动填在下面：",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Foreground = GetBrush("TextFillColorSecondaryBrush", Windows.UI.Color.FromArgb(255, 160, 160, 160))
            });

            // 设备码 + 复制
            var codeRow = new Grid { ColumnSpacing = 12 };
            codeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            codeRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            _codeText = new TextBlock
            {
                Text = "——————",
                FontSize = 26,
                FontFamily = new FontFamily("Consolas"),
                FontWeight = new Windows.UI.Text.FontWeight(700),
                IsTextSelectionEnabled = true,
                VerticalAlignment = VerticalAlignment.Center
            };
            codeRow.Children.Add(_codeText);

            var copyBtn = new Button { Content = "复制代码", Height = 32, VerticalAlignment = VerticalAlignment.Center };
            copyBtn.Click += (s, e) =>
            {
                var dp = new DataPackage();
                dp.SetText(_codeText.Text ?? "");
                Clipboard.SetContent(dp);
            };
            Grid.SetColumn(copyBtn, 1);
            codeRow.Children.Add(copyBtn);

            // WebView2
            _web.DefaultBackgroundColor = Windows.UI.Color.FromArgb(255, 255, 255, 255);
            Grid.SetRow(_web, 2);

            // 底部状态 + 取消
            var footer = new Grid { ColumnSpacing = 12 };
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            _statusText = new TextBlock
            {
                Text = "正在连接微软登录服务…",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center
            };
            footer.Children.Add(_statusText);

            _cancelBtn = new Button { Content = "取消", Height = 34, MinWidth = 90 };
            _cancelBtn.Click += (s, e) => Finish(null, null);
            Grid.SetColumn(_cancelBtn, 1);
            footer.Children.Add(_cancelBtn);

            Grid.SetRow(header, 0);
            Grid.SetRow(codeRow, 1);
            Grid.SetRow(footer, 3);

            root.Children.Add(header);
            root.Children.Add(codeRow);
            root.Children.Add(_web);
            root.Children.Add(footer);

            Content = root;

            Closed += (s, e) => Finish(null, null);

            var hwnd = WindowNative.GetWindowHandle(this);
            var appWindow = AppWindow.GetFromWindowId(Microsoft.UI.Win32Interop.GetWindowIdFromWindow(hwnd));
            appWindow.Resize(new SizeInt32(620, 820));
            CenterOnScreen(appWindow);

            root.Loaded += async (s, e) => await StartAsync();
        }

        /// <summary>显示窗口并等待登录结果；取消/失败返回 null。</summary>
        public Task<MicrosoftAuthResult?> ShowAsync()
        {
            Activate();
            return _done.Task;
        }

        private async Task StartAsync()
        {
            try
            {
                // WebView2 运行时缺失时 EnsureCoreWebView2Async 会抛，走降级
                await _web.EnsureCoreWebView2Async();
                _webReady = true;

                if (!string.IsNullOrEmpty(_pendingUri))
                    _web.Source = new Uri(_pendingUri);
            }
            catch (Exception ex)
            {
                LastError = "无法初始化内置浏览器（可能缺少 WebView2 运行时）：" + ex.Message;
                _statusText.Text = "内置浏览器不可用，请复制上面的代码，到任意浏览器打开 microsoft.com/link 完成登录。";
                return;
            }

            try
            {
                var result = await MicrosoftAuthService.LoginAsync(
                    msg => Dispatcher(() => _statusText.Text = msg),
                    (code, uri) => Dispatcher(() =>
                    {
                        _codeText.Text = code;
                        _pendingUri = uri;
                        _statusText.Text = "已生成代码，正在打开微软登录页…";
                        if (_webReady) _web.Source = new Uri(uri);
                    }),
                    _cts.Token);

                Finish(result, null);
            }
            catch (OperationCanceledException)
            {
                Finish(null, "登录已取消。");
            }
            catch (Exception ex)
            {
                Finish(null, ex.Message);
            }
        }

        private void Dispatcher(Action action)
        {
            try { DispatcherQueue.TryEnqueue(() => action()); } catch { }
        }

        private void Finish(MicrosoftAuthResult? result, string? error)
        {
            if (_finished) return;
            _finished = true;

            if (!string.IsNullOrEmpty(error)) LastError = error;
            if (error != null) Dispatcher(() => _statusText.Text = "❌ " + error);

            try { _cts.Cancel(); } catch { }
            _done.TrySetResult(result);

            // 成功才自动关窗；失败留着让用户看清原因，自己点关闭
            if (result != null)
                Dispatcher(() => { try { Close(); } catch { } });
        }

        private static Brush GetBrush(string key, Windows.UI.Color fallback)
        {
            try
            {
                if (Application.Current.Resources.TryGetValue(key, out var value) && value is Brush brush)
                    return brush;
            }
            catch { }
            return new SolidColorBrush(fallback);
        }

        private static void CenterOnScreen(AppWindow appWindow)
        {
            try
            {
                var area = DisplayArea.GetFromWindowId(appWindow.Id, DisplayAreaFallback.Primary);
                var work = area.WorkArea;
                int x = work.X + (work.Width - appWindow.Size.Width) / 2;
                int y = work.Y + (work.Height - appWindow.Size.Height) / 2;
                appWindow.Move(new PointInt32(x, y));
            }
            catch { }
        }
    }
}
