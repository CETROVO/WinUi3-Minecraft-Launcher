using System;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml;
using Microsoft.Web.WebView2.Core;
using Windows.Graphics;
using Windows.UI;

namespace WinUi3_Minecraft_Launcher
{
    /// <summary>
    /// 正版验证专用的迷你浏览器窗口（WebView2）。
    /// 只干一件事：让用户在微软自己的页面上登录，把授权码带回来。
    ///
    /// 走授权码流程（authorization code + 本地回环）：
    ///  - 回调地址是 http://localhost:随机端口，本机起一个极简 TCP 监听接住它
    ///  - 这样能顺带拿到 refresh_token，令牌过期可以静默续期
    ///  - 隐式流程（#access_token）在这个 client id 上不被接受，会报 invalid_request
    /// </summary>
    public sealed partial class MinecraftAccountLogin : Window
    {
        private const string AuthorizeEndpoint = "https://login.microsoftonline.com/consumers/oauth2/v2.0/authorize";
        private const string Scope = "openid profile offline_access XboxLive.signin";

        private readonly TaskCompletionSource<string?> _codeSource =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private TcpListener? _listener;
        private CancellationTokenSource? _listenCts;
        private bool _finished;
        private bool _webViewReady;

        /// <summary>本次使用的回调地址，换令牌时必须原样带上。</summary>
        public string RedirectUri { get; private set; } = "";

        public MinecraftAccountLogin() : this(null, null) { }

        /// <summary>
        /// 传启动器当前的物理尺寸和位置，窗口会跟它一样大、叠在同一处，
        /// 视觉上像是启动器自己切了个页面，而不是又蹦出来一个别的程序。
        /// </summary>
        public MinecraftAccountLogin(SizeInt32? size, PointInt32? position)
        {
            InitializeComponent();

            Title = "正版验证";

            // 和主窗口一致：伸进标题栏 + 亚克力背景 + 透明三件套
            if (DesktopAcrylicController.IsSupported())
                SystemBackdrop = new DesktopAcrylicBackdrop();

            ExtendsContentIntoTitleBar = true;
            SetTitleBar(AppTitleBar);

            ApplySize(size, position);
            ApplyTitleBarColors();

            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.IsMaximizable = false;
            }

            CancelButton.Click += (_, _) =>
            {
                Finish(null);
                Close();
            };

            Closed += (_, _) =>
            {
                StopListener();
                Finish(null);
            };

            Activated += MinecraftAccountLogin_Activated;
        }

        private void ApplySize(SizeInt32? size, PointInt32? position)
        {
            try
            {
                var targetWidth = size?.Width ?? 0;
                var targetHeight = size?.Height ?? 0;

                if (targetWidth < 480 || targetHeight < 480)
                {
                    // 没传或者传了个离谱的值：按主窗口默认比例兜底
                    var hwnd0 = WinRT.Interop.WindowNative.GetWindowHandle(this);
                    var dpi0 = GetDpiForWindow(hwnd0);
                    var scale0 = dpi0 <= 0 ? 1.0 : dpi0 / 96.0;
                    targetWidth = (int)(1000 * scale0);
                    targetHeight = (int)(680 * scale0);
                }

                AppWindow.ResizeClient(new SizeInt32(targetWidth, targetHeight));

                if (position is PointInt32 pos)
                {
                    AppWindow.Move(pos);
                }
                else
                {
                    var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
                    var x = area.WorkArea.X + (area.WorkArea.Width - targetWidth) / 2;
                    var y = area.WorkArea.Y + (area.WorkArea.Height - targetHeight) / 2;
                    AppWindow.Move(new PointInt32(x, y));
                }
            }
            catch
            {
                // 尺寸算不出来就用默认的，不影响登录
            }
        }

        private void ApplyTitleBarColors()
        {
            try
            {
                var bar = AppWindow.TitleBar;
                bar.ButtonBackgroundColor = Colors.Transparent;
                bar.ButtonInactiveBackgroundColor = Colors.Transparent;
                bar.ButtonHoverBackgroundColor = Color.FromArgb(0x59, 0x00, 0x78, 0xD4);
                bar.ButtonPressedBackgroundColor = Color.FromArgb(0x80, 0x00, 0x78, 0xD4);

                var dark = RootGrid.ActualTheme == ElementTheme.Dark;
                bar.ButtonForegroundColor = dark ? Colors.White : Colors.Black;
                bar.ButtonInactiveForegroundColor = Colors.Gray;
                bar.ButtonHoverForegroundColor = dark ? Colors.White : Colors.Black;
            }
            catch { }
        }

        /// <summary>
        /// 等用户登完。成功返回授权码，取消/关闭返回 null。
        /// </summary>
        public Task<string?> WaitForCodeAsync() => _codeSource.Task;

        private async void MinecraftAccountLogin_Activated(object sender, WindowActivatedEventArgs args)
        {
            if (_webViewReady) return;

            try
            {
                // 先占一个空闲端口，回调地址就是它
                var probe = new TcpListener(IPAddress.Loopback, 0);
                probe.Start();
                var port = ((IPEndPoint)probe.LocalEndpoint).Port;
                probe.Stop();

                RedirectUri = $"http://localhost:{port}";
                StartListener(port);

                // 独立的数据目录：登录状态能记住，下次不用重新输密码
                var dataFolder = System.IO.Path.Combine(AppPaths.ConfigDir, "WebView2");
                System.IO.Directory.CreateDirectory(dataFolder);

                var env = await CoreWebView2Environment.CreateWithOptionsAsync(null, dataFolder, null);
                await Browser.EnsureCoreWebView2Async(env);

                var core = Browser.CoreWebView2;
                core.Settings.AreDefaultContextMenusEnabled = false;
                core.Settings.AreDevToolsEnabled = false;
                core.Settings.IsStatusBarEnabled = false;
                core.Settings.AreBrowserAcceleratorKeysEnabled = false;

                // 页面里要是弹新窗口（比如"以其他账号登录"），别让它跑出这个窗口
                core.NewWindowRequested += (s, e) =>
                {
                    e.Handled = true;
                    if (!string.IsNullOrEmpty(e.Uri)) core.Navigate(e.Uri);
                };

                core.NavigationStarting += Core_NavigationStarting;
                core.NavigationCompleted += Core_NavigationCompleted;

                _webViewReady = true;
                StatusText.Text = "在这个窗口里登录微软账户，成功后会自动回到启动器。";
                core.Navigate(BuildAuthorizeUrl());
            }
            catch (Exception ex)
            {
                LoadingMask.Visibility = Visibility.Collapsed;
                StatusText.Text = "❌ 浏览器组件初始化失败：" + ex.Message;
            }
        }

        private string BuildAuthorizeUrl()
        {
            return AuthorizeEndpoint
                   + "?client_id=" + Uri.EscapeDataString(MicrosoftAuthService.ClientId)
                   + "&response_type=code"
                   + "&redirect_uri=" + Uri.EscapeDataString(RedirectUri)
                   + "&response_mode=query"
                   + "&scope=" + Uri.EscapeDataString(Scope)
                   + "&prompt=select_account";
        }

        // ---------------- 本地回环监听 ----------------

        private void StartListener(int port)
        {
            _listenCts = new CancellationTokenSource();
            _listener = new TcpListener(IPAddress.Loopback, port);
            _listener.Start();

            var token = _listenCts.Token;
            _ = Task.Run(async () =>
            {
                try
                {
                    while (!token.IsCancellationRequested)
                    {
                        using var client = await _listener.AcceptTcpClientAsync(token);
                        using var stream = client.GetStream();

                        var buffer = new byte[8192];
                        var read = await stream.ReadAsync(buffer, token);
                        var request = Encoding.ASCII.GetString(buffer, 0, read);

                        // 只关心请求行：GET /?code=xxx HTTP/1.1
                        var first = request.Split('\n')[0];
                        var pieces = first.Split(' ');
                        var urlPart = pieces.Length > 1 ? pieces[1] : "";

                        var body = Encoding.UTF8.GetBytes(
                            "<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>验证完成</title></head>" +
                            "<body style=\"font-family:Segoe UI,sans-serif;background:#1b1b1b;color:#eee;display:flex;" +
                            "align-items:center;justify-content:center;height:100vh;margin:0\">" +
                            "<div style=\"text-align:center\"><h2>验证完成</h2>" +
                            "<p style=\"color:#aaa\">已收到微软的回调，可以关闭这个窗口了。</p></div></body></html>");

                        var header = "HTTP/1.1 200 OK\r\nContent-Type: text/html; charset=utf-8\r\n" +
                                     $"Content-Length: {body.Length}\r\nConnection: close\r\n\r\n";
                        var headerBytes = Encoding.ASCII.GetBytes(header);
                        await stream.WriteAsync(headerBytes, token);
                        await stream.WriteAsync(body, token);

                        TryHandleResult(urlPart);
                    }
                }
                catch
                {
                    // 关闭窗口时 listener 被打断是正常的
                }
            }, token);
        }

        private void StopListener()
        {
            try
            {
                _listenCts?.Cancel();
                _listener?.Stop();
            }
            catch { }
            _listener = null;
        }

        // ---------------- 拦截跳转 ----------------

        private void Core_NavigationStarting(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs args)
        {
            LoadingMask.Visibility = Visibility.Visible;
            TryHandleResult(args.Uri);
        }

        private async void Core_NavigationCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            if (_finished) return;

            LoadingMask.Visibility = Visibility.Collapsed;
            TitleProgress.IsActive = false;

            // 再问一次页面真实地址，避免参数被吞
            try
            {
                var raw = await sender.ExecuteScriptAsync("location.href");
                if (!string.IsNullOrEmpty(raw) && raw.Length > 2)
                {
                    var url = System.Text.Json.JsonSerializer.Deserialize<string>(raw);
                    if (!string.IsNullOrEmpty(url) && TryHandleResult(url)) return;
                }
            }
            catch { }

            if (!args.IsSuccess)
                StatusText.Text = "页面加载失败，检查一下网络，然后重新打开验证窗口。";
        }

        /// <summary>从回调地址里捞 code 或错误，捞到就收工。</summary>
        private bool TryHandleResult(string? url)
        {
            if (_finished || string.IsNullOrEmpty(url)) return false;

            if (!url.StartsWith("http://localhost", StringComparison.OrdinalIgnoreCase)) return false;

            var codeMatch = Regex.Match(url, @"[?&]code=([^&]+)");
            if (codeMatch.Success)
            {
                var code = Uri.UnescapeDataString(codeMatch.Groups[1].Value);
                if (!string.IsNullOrEmpty(code))
                {
                    Finish(code);
                    Close();
                    return true;
                }
            }

            var errorMatch = Regex.Match(url, @"[?&]error=([^&]+)");
            if (errorMatch.Success)
            {
                var errorCode = Uri.UnescapeDataString(errorMatch.Groups[1].Value);
                var descMatch = Regex.Match(url, @"[?&]error_description=([^&]+)");
                var desc = descMatch.Success
                    ? Uri.UnescapeDataString(descMatch.Groups[1].Value.Replace('+', ' '))
                    : "";

                StatusText.Text = string.IsNullOrEmpty(desc)
                    ? $"❌ 微软返回错误：{errorCode}，可以点取消后重试。"
                    : $"❌ {errorCode}：{desc}";
                return false;
            }

            return false;
        }

        private void Finish(string? code)
        {
            if (_finished) return;
            _finished = true;
            _codeSource.TrySetResult(code);
        }

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hwnd);
    }
}
