using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Windows.UI.ViewManagement;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Windows.UI;
using WinRT.Interop;

namespace WinUi3_Minecraft_Launcher
{
    public sealed partial class MainWindow : Window
    {
        private AppWindow? _appWindow;
        private Color _accentColor = Color.FromArgb(255, 0, 120, 212);
        private bool _isClosed = false;
        private CancellationTokenSource? _launchCts;
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };

        // 🚨 P/Invoke 调用系统 API 获取当前窗口的 DPI
        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hwnd);

        public MainWindow()
        {
            this.InitializeComponent();

            if (DesktopAcrylicController.IsSupported())
                this.SystemBackdrop = new DesktopAcrylicBackdrop();

            this.ExtendsContentIntoTitleBar = true;
            this.SetTitleBar(AppTitleBar);

            IntPtr hWnd = WindowNative.GetWindowHandle(this);
            WindowId windowId = Win32Interop.GetWindowIdFromWindow(hWnd);
            _appWindow = AppWindow.GetFromWindowId(windowId);

            if (_appWindow != null)
            {
                _appWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
                _appWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;

                var displayArea = DisplayArea.GetFromWindowId(windowId, DisplayAreaFallback.Primary);
                if (displayArea != null)
                {
                    var workArea = displayArea.WorkArea;
                    var state = ConfigService.LoadState();

                    // 🚨 获取当前 DPI 缩放比例（96 DPI 是 100%，192 是 200%）
                    uint dpi = GetDpiForWindow(hWnd);
                    double scaleFactor = dpi / 96.0;

                    int minPhysicalWidth = (int)(1024 * scaleFactor);
                    int minPhysicalHeight = (int)(680 * scaleFactor);

                    int width = state.WindowWidth > 0 ? state.WindowWidth : (int)(workArea.Width * 0.75);
                    int height = state.WindowHeight > 0 ? state.WindowHeight : (int)(workArea.Height * 0.75);

                    width = Math.Clamp(width, minPhysicalWidth, workArea.Width);
                    height = Math.Clamp(height, minPhysicalHeight, workArea.Height);

                    int x = workArea.X + (workArea.Width - width) / 2;
                    int y = workArea.Y + (workArea.Height - height) / 2;

                    if (state.WindowX != 0 && state.WindowY != 0)
                    {
                        if (state.WindowX >= workArea.X && state.WindowX + width <= workArea.X + workArea.Width &&
                            state.WindowY >= workArea.Y && state.WindowY + height <= workArea.Y + workArea.Height)
                        {
                            x = state.WindowX;
                            y = state.WindowY;
                        }
                    }

                    _appWindow.Resize(new Windows.Graphics.SizeInt32(width, height));
                    _appWindow.Move(new Windows.Graphics.PointInt32(x, y));
                }
            }

            if (this.Content is FrameworkElement rootElement)
                rootElement.ActualThemeChanged += (s, e) => UpdateTitleBarTheme();

            this.Activated += (s, e) => UpdateTitleBarTheme();

            this.Closed += (s, e) =>
            {
                _isClosed = true;
                if (_appWindow != null)
                {
                    var state = new AppState
                    {
                        WindowWidth = _appWindow.Size.Width,
                        WindowHeight = _appWindow.Size.Height,
                        WindowX = _appWindow.Position.X,
                        WindowY = _appWindow.Position.Y
                    };
                    ConfigService.SaveState(state);
                }
                _appWindow = null;
                _launchCts?.Cancel();
                _launchCts?.Dispose();
                SaveAccountConfig();

                // 🚨 核心：如果存在已下载的更新，在关闭后静默拉起安装程序
                if (!string.IsNullOrEmpty(LauncherState.PendingUpdatePath) && File.Exists(LauncherState.PendingUpdatePath))
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo
                        {
                            FileName = "cmd.exe",
                            Arguments = $"/c start \"\" \"{LauncherState.PendingUpdatePath}\" /VERYSILENT /NORESTART",
                            CreateNoWindow = true,
                            UseShellExecute = false
                        });
                    }
                    catch { }
                }
            };

            LoadConfigIntoState();
            UpdateVersionDisplay();
            ApplyPersonalization();
            ApplyFeatureGates();

            AccountService.Current.PropertyChanged += (s, e) =>
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    UpdateAccountDisplay();
                    _ = LoadAvatarAsync();
                });
            };

            UpdateTitleBarTheme();
            UpdateAccountDisplay();
            _ = LoadAvatarAsync();
            ContentFrame.Navigate(typeof(Page1));

            // 🚨 首次启动：先弹 EULA，不同意就直接退出
            if (this.Content is FrameworkElement eulaRoot)
                eulaRoot.Loaded += OnRootLoadedForEula;
        }

        private void LoadConfigIntoState()
        {
            try
            {
                var cfg = ConfigService.Load();
                LauncherState.JavaPath = cfg.JavaPath;
                LauncherState.MaxRamMb = cfg.MaxRamMb;
                LauncherState.AutoMemory = cfg.AutoMemory;
                LauncherState.VersionIsolation = cfg.VersionIsolation;
                LauncherState.AutoIsolation = cfg.AutoIsolation;
                LauncherState.CurrentVersionName = cfg.ActiveVersionName;
                LauncherState.CurrentMinecraftPath = cfg.ActiveFolderPath;

                LauncherState.FileDownloadSource = cfg.FileDownloadSource;
                LauncherState.VersionListSource = cfg.VersionListSource;

                AccountService.Current.Type = cfg.AccountType;
                AccountService.Current.Username = string.IsNullOrEmpty(cfg.AccountUsername) ? "Steve" : cfg.AccountUsername;
                AccountService.Current.Uuid = cfg.AccountUuid;
                AccountService.Current.AccessToken = cfg.AccountAccessToken;
                AccountService.Current.AuthServerUrl = cfg.AccountAuthServerUrl;
            }
            catch { }
        }

        public void SaveAccountConfig()
        {
            try
            {
                var cfg = ConfigService.Load();
                cfg.AccountType = AccountService.Current.Type;
                cfg.AccountUsername = AccountService.Current.Username;
                cfg.AccountUuid = AccountService.Current.Uuid;
                cfg.AccountAccessToken = AccountService.Current.AccessToken;
                cfg.AccountAuthServerUrl = AccountService.Current.AuthServerUrl;
                ConfigService.Save(cfg);
            }
            catch { }
        }

        public void UpdateVersionDisplay()
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                CurrentVersionText.Text = string.IsNullOrEmpty(LauncherState.CurrentVersionName) ? "未选择版本" : LauncherState.CurrentVersionName;
            });
        }

        private void UpdateAccountDisplay()
        {
            AccountNameText.Text = AccountService.Current.Username;
            AccountTypeText.Text = AccountService.GetTypeDisplayName();
        }

        private async Task LoadAvatarAsync()
        {
            var username = AccountService.Current.Username;
            var uuid = AccountService.Current.Uuid?.Replace("-", "");
            var authServerUrl = AccountService.Current.AuthServerUrl;

            if (AccountService.Current.Type == AccountType.Offline || (string.IsNullOrEmpty(username) && string.IsNullOrEmpty(uuid)))
            {
                ShowDefaultAvatar();
                return;
            }

            string avatarUrl = "";
            long timestamp = DateTimeOffset.Now.ToUnixTimeSeconds();

            if (!string.IsNullOrEmpty(authServerUrl) && authServerUrl.Contains("littleskin.cn"))
                avatarUrl = $"https://littleskin.cn/avatar/player/{username}?t={timestamp}";
            else if (!string.IsNullOrEmpty(uuid))
            {
                var baseUrl = string.IsNullOrEmpty(authServerUrl) ? "https://crafatar.com" : authServerUrl.Replace("/api/yggdrasil", "");
                if (baseUrl.Contains("crafatar.com"))
                    avatarUrl = $"https://crafatar.com/avatars/{uuid}?size=160&overlay&t={timestamp}";
                else
                    avatarUrl = $"{baseUrl}/avatar/player/{username}?t={timestamp}";
            }
            else { ShowDefaultAvatar(); return; }

            try
            {
                var request = new HttpRequestMessage(HttpMethod.Get, avatarUrl);
                request.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) Chrome/120.0.0.0 Safari/537.36");
                request.Headers.Referrer = new Uri("https://littleskin.cn/");
                var response = await Http.SendAsync(request);
                response.EnsureSuccessStatusCode();

                var bytes = await response.Content.ReadAsByteArrayAsync();
                if (bytes.Length > 0)
                {
                    var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
                    await stream.WriteAsync(bytes.AsBuffer());
                    stream.Seek(0);
                    var bitmap = new BitmapImage { DecodePixelWidth = 80, DecodePixelHeight = 80 };
                    await bitmap.SetSourceAsync(stream);
                    DispatcherQueue.TryEnqueue(() => { AvatarImage.Source = bitmap; AvatarImage.Visibility = Visibility.Visible; DefaultAvatarIcon.Visibility = Visibility.Collapsed; });
                    return;
                }
            }
            catch { }

            DispatcherQueue.TryEnqueue(() => ShowDefaultAvatar());
        }

        private void ShowDefaultAvatar()
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                AvatarImage.Visibility = Visibility.Collapsed;
                AvatarImage.Source = null;
                DefaultAvatarIcon.Visibility = Visibility.Visible;
            });
        }

        public void TriggerLaunch() => LaunchButton_Click(this, new RoutedEventArgs());
        private void ManageVersionButton_Click(object sender, RoutedEventArgs e) => ContentFrame.Navigate(typeof(Page1));

        private async void AccountButton_Click(object sender, RoutedEventArgs e)
        {
            var typeCombo = new ComboBox { Header = "账户类型", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = (int)AccountService.Current.Type };
            typeCombo.Items.Add("离线账户"); typeCombo.Items.Add("微软正版"); typeCombo.Items.Add("第三方认证");

            var usernameBox = new TextBox { Header = "用户名", Text = AccountService.Current.Username, Visibility = AccountService.Current.Type == AccountType.Offline ? Visibility.Visible : Visibility.Collapsed };
            var authServerBox = new TextBox { Header = "认证服务器 URL", Text = string.IsNullOrEmpty(AccountService.Current.AuthServerUrl) ? "https://littleskin.cn/api/yggdrasil" : AccountService.Current.AuthServerUrl, Visibility = AccountService.Current.Type == AccountType.ThirdParty ? Visibility.Visible : Visibility.Collapsed };
            var emailBox = new TextBox { Header = "邮箱 / 账号", Visibility = AccountService.Current.Type == AccountType.ThirdParty ? Visibility.Visible : Visibility.Collapsed };
            var passwordBox = new PasswordBox { Header = "密码", Visibility = AccountService.Current.Type == AccountType.ThirdParty ? Visibility.Visible : Visibility.Collapsed };
            var thirdPartyLoginBtn = new Button { Content = "🔐 登录第三方皮肤站", HorizontalAlignment = HorizontalAlignment.Stretch, Height = 40, Visibility = AccountService.Current.Type == AccountType.ThirdParty ? Visibility.Visible : Visibility.Collapsed };

            var profileSelectorPanel = new StackPanel { Spacing = 8, Visibility = Visibility.Collapsed };
            var profileCombo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
            var confirmProfileBtn = new Button { Content = "✅ 确认选择此角色", HorizontalAlignment = HorizontalAlignment.Stretch, Height = 36 };
            profileSelectorPanel.Children.Add(new TextBlock { Text = "选择角色：" }); profileSelectorPanel.Children.Add(profileCombo); profileSelectorPanel.Children.Add(confirmProfileBtn);

            var thirdPartyStatusText = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Visibility = AccountService.Current.Type == AccountType.ThirdParty ? Visibility.Visible : Visibility.Collapsed, Text = "输入账号密码后登录。" };
            var msHint = new TextBlock { Text = "⚠️ 微软正版暂未配置。", FontSize = 12, Visibility = AccountService.Current.Type == AccountType.Microsoft ? Visibility.Visible : Visibility.Collapsed };

            var panel = new StackPanel { Spacing = 12, MinWidth = 440 };
            panel.Children.Add(typeCombo); panel.Children.Add(usernameBox); panel.Children.Add(authServerBox); panel.Children.Add(emailBox); panel.Children.Add(passwordBox); panel.Children.Add(thirdPartyLoginBtn); panel.Children.Add(profileSelectorPanel); panel.Children.Add(thirdPartyStatusText); panel.Children.Add(msHint);

            string pendingApiRoot = "", pendingAccessToken = "", pendingClientToken = "";
            List<ThirdPartyProfile> pendingProfiles = new();

            thirdPartyLoginBtn.Click += async (s, ee) =>
            {
                var apiRoot = authServerBox.Text.Trim(); var email = emailBox.Text.Trim(); var pwd = passwordBox.Password;
                if (string.IsNullOrEmpty(apiRoot) || string.IsNullOrEmpty(email) || string.IsNullOrEmpty(pwd)) { thirdPartyStatusText.Text = "❌ 请填写完整。"; return; }
                thirdPartyLoginBtn.IsEnabled = false; profileSelectorPanel.Visibility = Visibility.Collapsed; thirdPartyStatusText.Text = "⏳ 正在登录...";
                try
                {
                    var (result, profiles) = await ThirdPartyAuthService.LoginAsync(apiRoot, email, pwd, log => { });
                    if (result != null && !string.IsNullOrEmpty(result.Username))
                    {
                        AccountService.Current.Type = AccountType.ThirdParty; AccountService.Current.Username = result.Username; AccountService.Current.Uuid = result.Uuid; AccountService.Current.AccessToken = result.AccessToken; AccountService.Current.AuthServerUrl = apiRoot;
                        SaveAccountConfig(); thirdPartyStatusText.Text = $"✅ 登录成功：{result.Username}"; return;
                    }
                    if (result != null && profiles != null && profiles.Count > 0)
                    {
                        pendingApiRoot = apiRoot; pendingAccessToken = result.AccessToken; pendingClientToken = result.ClientToken; pendingProfiles = profiles;
                        profileCombo.Items.Clear(); foreach (var p in profiles) profileCombo.Items.Add($"{p.Name} ({(p.Id.Length > 8 ? p.Id.Substring(0, 8) : p.Id)}...)");
                        profileCombo.SelectedIndex = 0; profileSelectorPanel.Visibility = Visibility.Visible; thirdPartyStatusText.Text = "⏳ 请选择角色。";
                    }
                }
                catch (Exception ex) { thirdPartyStatusText.Text = $"❌ 登录失败：{ex.Message}"; }
                finally { thirdPartyLoginBtn.IsEnabled = true; }
            };

            confirmProfileBtn.Click += async (s, ee) =>
            {
                if (pendingProfiles.Count == 0 || profileCombo.SelectedIndex < 0) return;
                confirmProfileBtn.IsEnabled = false; thirdPartyStatusText.Text = "⏳ 获取令牌...";
                try
                {
                    var chosen = pendingProfiles[profileCombo.SelectedIndex];
                    var finalResult = await ThirdPartyAuthService.SelectProfileAsync(pendingApiRoot, pendingAccessToken, pendingClientToken, chosen.Id, chosen.Name, log => { });
                    AccountService.Current.Type = AccountType.ThirdParty; AccountService.Current.Username = finalResult.Username; AccountService.Current.Uuid = finalResult.Uuid; AccountService.Current.AccessToken = finalResult.AccessToken; AccountService.Current.AuthServerUrl = pendingApiRoot;
                    SaveAccountConfig(); thirdPartyStatusText.Text = $"✅ 登录成功：{finalResult.Username}"; profileSelectorPanel.Visibility = Visibility.Collapsed;
                }
                catch (Exception ex) { thirdPartyStatusText.Text = $"❌ 失败：{ex.Message}"; }
                finally { confirmProfileBtn.IsEnabled = true; }
            };

            typeCombo.SelectionChanged += (s, ee) =>
            {
                int idx = typeCombo.SelectedIndex;
                usernameBox.Visibility = idx == 0 ? Visibility.Visible : Visibility.Collapsed;
                authServerBox.Visibility = idx == 2 ? Visibility.Visible : Visibility.Collapsed;
                emailBox.Visibility = idx == 2 ? Visibility.Visible : Visibility.Collapsed;
                passwordBox.Visibility = idx == 2 ? Visibility.Visible : Visibility.Collapsed;
                thirdPartyLoginBtn.Visibility = idx == 2 ? Visibility.Visible : Visibility.Collapsed;
                thirdPartyStatusText.Visibility = idx == 2 ? Visibility.Visible : Visibility.Collapsed;
                msHint.Visibility = idx == 1 ? Visibility.Visible : Visibility.Collapsed;
                if (idx != 2) profileSelectorPanel.Visibility = Visibility.Collapsed;
            };

            var dialog = new ContentDialog { Title = "账户管理", Content = new ScrollViewer { Content = panel, MaxHeight = 600 }, PrimaryButtonText = "保存", CloseButtonText = "取消", XamlRoot = (this.Content as FrameworkElement)?.XamlRoot };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            {
                var newType = (AccountType)typeCombo.SelectedIndex;
                if (newType == AccountType.Offline)
                {
                    AccountService.Current.Type = AccountType.Offline; AccountService.Current.Username = string.IsNullOrWhiteSpace(usernameBox.Text) ? "Steve" : usernameBox.Text.Trim();
                    AccountService.Current.AccessToken = ""; AccountService.Current.Uuid = ""; AccountService.Current.AuthServerUrl = "";
                }
                else if (newType == AccountType.ThirdParty)
                {
                    AccountService.Current.Type = AccountType.ThirdParty; AccountService.Current.AuthServerUrl = authServerBox.Text.Trim();
                }
                SaveAccountConfig();
            }
        }

        private int GetRequiredJavaMajorVersion(string minecraftPath, string versionName)
        {
            int requiredMajor = 8;
            try
            {
                var jsonPath = Path.Combine(minecraftPath, "versions", versionName, versionName + ".json");
                if (File.Exists(jsonPath))
                {
                    var json = JsonDocument.Parse(File.ReadAllText(jsonPath));
                    if (json.RootElement.TryGetProperty("javaVersion", out var jv) && jv.TryGetProperty("majorVersion", out var mv))
                    {
                        return mv.GetInt32();
                    }
                }

                var match = Regex.Match(versionName, @"1\.(\d+)");
                if (match.Success)
                {
                    int minor = int.Parse(match.Groups[1].Value);
                    if (minor >= 21) requiredMajor = 21;
                    else if (minor >= 18) requiredMajor = 17;
                    else if (minor >= 17) requiredMajor = 16;
                }
            }
            catch { }
            return requiredMajor;
        }

        private async void LaunchButton_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(LauncherState.CurrentMinecraftPath) || string.IsNullOrEmpty(LauncherState.CurrentVersionName))
            {
                await ShowMessageAsync("提示", "请先选择版本！");
                return;
            }

            int requiredJava = GetRequiredJavaMajorVersion(LauncherState.CurrentMinecraftPath, LauncherState.CurrentVersionName);
            var javaPath = JavaFinder.FindJavaByMajorVersion(requiredJava);

            if (string.IsNullOrEmpty(javaPath))
            {
                var dialog = new ContentDialog
                {
                    Title = "缺少 Java 运行环境",
                    Content = new TextBlock { Text = $"检测到当前版本 (需要 Java {requiredJava}) 的 Java 运行环境缺失或版本不匹配。\n\n这意味着您将无法正常游玩 Minecraft Java Edition。\n\n是否前往下载页安装？", TextWrapping = TextWrapping.Wrap },
                    PrimaryButtonText = "前往安装",
                    CloseButtonText = "取消",
                    XamlRoot = (this.Content as FrameworkElement)?.XamlRoot
                };

                if (await dialog.ShowAsync() == ContentDialogResult.Primary)
                {
                    ContentFrame.Navigate(typeof(Page2), "Java_Force");
                }
                return;
            }

            ProgressOverlay.Visibility = Visibility.Visible;
            LaunchProgressBar.Value = 0;
            CancelLaunchButton.IsEnabled = true;
            LaunchButton.IsEnabled = false;
            _launchCts = new CancellationTokenSource();
            var token = _launchCts.Token;
            var progress = new Progress<LaunchProgress>(p => { ProgressTitleText.Text = p.Title; ProgressDetailText.Text = p.Detail; LaunchProgressBar.IsIndeterminate = p.IsIndeterminate; if (!p.IsIndeterminate) LaunchProgressBar.Value = p.Percentage; });

            try
            {
                LauncherState.JavaPath = javaPath;
                var config = ConfigService.Load();

                var process = await GameLauncher.LaunchAsync(LauncherState.CurrentMinecraftPath!, LauncherState.CurrentVersionName!, LauncherState.MaxRamMb, config, msg => { }, progress, token);
                ProgressOverlay.Visibility = Visibility.Collapsed;

                if (config.LauncherVisibility == 1)
                {
                    _appWindow?.Hide();
                }
            }
            catch (OperationCanceledException)
            {
                ProgressOverlay.Visibility = Visibility.Collapsed;
                await ShowMessageAsync("已取消", "启动已取消。");
            }
            catch (Exception ex)
            {
                ProgressOverlay.Visibility = Visibility.Collapsed;

                if (ex.Message.Contains("Invalid session") || ex.Message.Contains("Invalid token") || ex.Message.Contains("AuthenticationException") || ex.Message.Contains("AccessToken 为空"))
                {
                    var authDialog = new ContentDialog
                    {
                        Title = "登录已失效",
                        Content = new TextBlock { Text = "您的账户登录状态已过期或无效（Invalid session）。\n\n这通常是因为长时间未登录或 Token 被刷新导致。请点击下方按钮重新登录账户。", TextWrapping = TextWrapping.Wrap },
                        PrimaryButtonText = "重新登录",
                        CloseButtonText = "取消",
                        XamlRoot = (this.Content as FrameworkElement)?.XamlRoot
                    };

                    if (await authDialog.ShowAsync() == ContentDialogResult.Primary)
                    {
                        AccountButton_Click(null, null);
                    }
                }
                else
                {
                    await ShowMessageAsync("启动失败", $"{ex.Message}");
                }
            }
            finally
            {
                LaunchButton.IsEnabled = true;
                _launchCts?.Dispose();
                _launchCts = null;
            }
        }

        private void CancelLaunch_Click(object sender, RoutedEventArgs e) { CancelLaunchButton.IsEnabled = false; ProgressTitleText.Text = "正在取消..."; _launchCts?.Cancel(); }

        private void SettingsButton_Click(object sender, RoutedEventArgs e)
        {
            ContentFrame.Navigate(typeof(Page3));
        }

        private async Task ShowMessageAsync(string title, string message)
        {
            var dialog = new ContentDialog { Title = title, Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, CloseButtonText = "确定", XamlRoot = (this.Content as FrameworkElement)?.XamlRoot };
            try { await dialog.ShowAsync(); } catch { }
        }

        // ================= 个性化：Windows 内置强调色 =================
        // 索引 0 = 跟随系统；1~9 = Windows 主题色板里的内置色
        public static readonly string[] ThemeColorNames =
            { "跟随系统", "蓝", "青", "绿", "黄", "橙", "红", "紫", "粉", "灰" };

        private static readonly Color[] ThemeColors =
        {
            Colors.Transparent,                 // 0 跟随系统（运行时从 UISettings 读）
            Color.FromArgb(255, 0, 120, 212),   // 蓝 #0078D4
            Color.FromArgb(255, 0, 153, 188),   // 青 #0099BC
            Color.FromArgb(255, 16, 124, 16),   // 绿 #107C10
            Color.FromArgb(255, 255, 185, 0),   // 黄 #FFB900
            Color.FromArgb(255, 247, 99, 12),   // 橙 #F7630C
            Color.FromArgb(255, 232, 17, 35),   // 红 #E81123
            Color.FromArgb(255, 135, 100, 184), // 紫 #8764B8
            Color.FromArgb(255, 234, 0, 94),    // 粉 #EA005E
            Color.FromArgb(255, 118, 118, 118)  // 灰 #767676
        };

        public static Color GetThemeColor(int index)
        {
            if (index <= 0)
            {
                try { return new UISettings().GetColorValue(UIColorType.Accent); }
                catch { return Color.FromArgb(255, 0, 120, 212); }
            }
            return ThemeColors[Math.Clamp(index, 1, ThemeColors.Length - 1)];
        }

        /// <summary>
        /// 把个性化设置应用到窗口：标题栏整体着色，页面区域只叠一层很淡的同色。
        /// </summary>
        public void ApplyPersonalization()
        {
            if (_isClosed) return;

            var cfg = ConfigService.Load();
            var accent = GetThemeColor(cfg.ThemeColorIndex);

            _accentColor = accent;

            // 标题栏：整行铺半透明强调色（TitleBarTintRect 覆盖到右侧三件套下面）
            if (TitleBarTintRect != null)
                TitleBarTintRect.Fill = new SolidColorBrush(Color.FromArgb(0x33, accent.R, accent.G, accent.B));
            AppTitleBar.Background = new SolidColorBrush(Colors.Transparent);
            // 页面区域：约 7% 的同色，只在背景上"稍微有一点"
            if (ContentTintRect != null)
                ContentTintRect.Fill = new SolidColorBrush(Color.FromArgb(0x12, accent.R, accent.G, accent.B));

            ApplyBackgroundImage(cfg.BackgroundImagePath, cfg.BackgroundImageOpacity);
            UpdateTitleBarTheme();
        }

        /// <summary>
        /// 设置/清除页面背景图。图片由管理页裁剪成窗口比例后再传进来。
        /// </summary>
        public void ApplyBackgroundImage(string? path, double opacity)
        {
            if (WindowBackgroundImage == null) return;

            try
            {
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    WindowBackgroundImage.Source = null;
                    WindowBackgroundImage.Visibility = Visibility.Collapsed;
                    return;
                }

                var bmp = new BitmapImage();
                using (var fs = File.OpenRead(path))
                {
                    bmp.SetSource(fs.AsRandomAccessStream());
                }

                WindowBackgroundImage.Source = bmp;
                WindowBackgroundImage.Opacity = Math.Clamp(opacity <= 0 ? 0.45 : opacity, 0.05, 1.0);
                WindowBackgroundImage.Visibility = Visibility.Visible;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"加载背景图失败: {ex.Message}");
                WindowBackgroundImage.Source = null;
                WindowBackgroundImage.Visibility = Visibility.Collapsed;
            }
        }

        /// <summary>
        /// 隐藏功能开关（HKLM\SOFTWARE\WML）。
        /// 注意：下载页的入口永远保留 —— DisableDownload 只锁「游戏」分类，
        /// Java / 模组 / 资源包 / 光影包还得从这里下，整页藏掉等于把启动器废一半。
        /// </summary>
        private void ApplyFeatureGates()
        {
            try
            {
                DownloadNavButton.Visibility = Visibility.Visible;
            }
            catch { }
        }

        private void UpdateTitleBarTheme()
        {
            if (_isClosed || _appWindow == null) return;
            try
            {
                var isDarkTheme = this.Content is FrameworkElement rootElement && rootElement.ActualTheme == ElementTheme.Dark;

                // 三件套的背景一律透明，露出下面那条着色矩形，保证标题栏颜色连成一片
                _appWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
                _appWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;

                // 悬停/按下用同一强调色加深，避免出现灰色块把标题栏截断
                _appWindow.TitleBar.ButtonHoverBackgroundColor = Color.FromArgb(0x59, _accentColor.R, _accentColor.G, _accentColor.B);
                _appWindow.TitleBar.ButtonPressedBackgroundColor = Color.FromArgb(0x80, _accentColor.R, _accentColor.G, _accentColor.B);

                if (isDarkTheme)
                {
                    _appWindow.TitleBar.ButtonForegroundColor = Colors.White; _appWindow.TitleBar.ButtonInactiveForegroundColor = Colors.Gray;
                    _appWindow.TitleBar.ButtonHoverForegroundColor = Colors.White;
                }
                else
                {
                    _appWindow.TitleBar.ButtonForegroundColor = Colors.Black; _appWindow.TitleBar.ButtonInactiveForegroundColor = Colors.Gray;
                    _appWindow.TitleBar.ButtonHoverForegroundColor = Colors.Black;
                }
            }
            catch { }
        }

        // ================= 首次启动：最终用户许可协议 (EULA) =================

        private bool _eulaDialogShown;

        private async void OnRootLoadedForEula(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement fe)
                fe.Loaded -= OnRootLoadedForEula;

            if (_eulaDialogShown) return;
            _eulaDialogShown = true;

            AppConfig cfg;
            try { cfg = ConfigService.Load(); } catch { cfg = new AppConfig(); }

            // 同意过一次就不再打扰
            if (cfg.EulaAccepted) return;

            bool accepted = await ShowEulaDialogAsync();

            if (!accepted)
            {
                // 不同意：直接关闭启动器
                try { this.Close(); } catch { }
                try { Application.Current.Exit(); } catch { }
                return;
            }

            try
            {
                var c = ConfigService.Load();
                c.EulaAccepted = true;
                ConfigService.Save(c);
            }
            catch { }
        }

        private async Task<bool> ShowEulaDialogAsync()
        {
            var text = new TextBlock
            {
                Text = EulaText,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
                FontSize = 13,
                LineHeight = 21,
                Margin = new Thickness(2, 2, 14, 2)
            };

            var scroll = new ScrollViewer
            {
                Content = text,
                Height = 340,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollMode = ScrollMode.Auto,
                HorizontalScrollMode = ScrollMode.Disabled,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };

            var dialog = new ContentDialog
            {
                XamlRoot = this.Content.XamlRoot,
                Title = "在使用WML前，请先阅读WML最终用户许可协议",
                Content = scroll,
                PrimaryButtonText = "同意",
                SecondaryButtonText = "阅读完整协议",
                CloseButtonText = "拒绝",
                DefaultButton = ContentDialogButton.Primary
            };

            // 中间那个按钮只负责把阅读区放大，不关闭对话框
            dialog.SecondaryButtonClick += (s, args) =>
            {
                args.Cancel = true;

                double maxHeight = 340;
                if (this.Content is FrameworkElement root && root.ActualHeight > 0)
                    maxHeight = Math.Max(260, root.ActualHeight - 240);

                if (scroll.Height < maxHeight - 1)
                {
                    scroll.Height = maxHeight;
                    dialog.SecondaryButtonText = "收起协议";
                }
                else
                {
                    scroll.Height = 340;
                    dialog.SecondaryButtonText = "阅读完整协议";
                }
            };

            var result = await dialog.ShowAsync();
            return result == ContentDialogResult.Primary;
        }

        /// <summary>协议正文（纯文本，来自 WML最终用户许可协议.rtf）。</summary>
        private const string EulaText =
            """
            WML (WinUI3 Minecraft Launcher) 最终用户许可协议 (EULA)
            最后更新日期：2026年11月26日
            感谢您选择WML启动器！在开始探索方块世界之前，请您（以下简称“用户”）仔细阅读并充分理解本协议的全部内容。
            您下载、安装、运行或使用本软件，即视为您已阅读、理解并同意接受本协议的所有条款。如果您不同意本协议的任何内容，请立即停止使用并删除本软件。
            1. 开源协议与授权
            1.1 本软件是免费、开源的软件。本软件的全部源代码均依据 GNU Affero General Public License v3.0 (AGPL-3.0) 协议进行授权。
            1.2 您享有 AGPL-3.0 协议赋予您的一切权利，包括但不限于：运行、学习、修改本软件，以及再分发本软件（无论是免费还是商业分发）。
            1.3 Copyleft 声明：如果您修改了本软件的源代码并进行分发，您必须以相同的 AGPL-3.0 协议公开您修改后的完整源代码，并保留原作者（WML 开发团队）的署名权。您不能将本软件的衍生作品闭源或作为专有软件发布。
            2. 非官方声明与商标
            2.1 本软件是一个第三方、非官方的 Minecraft 启动器。
            2.2 本软件与 Mojang Studios、Microsoft、Fabric、Forge、NeoForge、Modrinth 及其附属机构没有任何隶属、赞助或背书关系。
            2.3 “Minecraft”及相关标志、游戏资产是 Mojang Studios 的注册商标和版权财产。所有通过本软件下载的第三方模组、光影包、资源包，其版权归其各自的所有者所有。
            3. 数据存储与隐私保护
            3.1 纯本地存储：本软件无需注册账号，没有中央服务器收集您的个人隐私。
            3.2 敏感凭证：您通过微软正版或第三方皮肤站（如 LittleSkin、Ely.by 等）登录时获取的 AccessToken、UUID 等信息，仅加密/明文存储在您本地计算机的 %LocalAppData%\WML 目录下，用于维持登录状态和启动游戏。本软件绝不会将您的凭证上传至任何第三方。
            3.3 网络请求：在使用资源搜索、下载或启动游戏时，本软件会直接向官方 API（如 Modrinth、Mojang）、镜像源（如 MCIM）或您指定的认证服务器发送请求。请遵守对应平台的服务条款和隐私政策。
            3.4 日志记录：为了协助排查游戏崩溃问题，本软件可能会在您的本地目录生成日志文件（如 last_crash.log），这些日志仅供您本地排错使用。
            4. 免责声明（重要）
            4.1 按“原样”提供：本软件按“现状”提供，不附带任何明示或暗示的担保，包括但不限于对适销性、特定用途适用性、安全性和非侵权性的担保。
            4.2 游戏与账号风险：在任何情况下，开发者或贡献者均不对您使用本软件造成的任何直接、间接、偶然、特殊或后果性的损害负责。这包括但不限于：游戏存档丢失、模组冲突导致游戏崩溃、电脑数据损坏，以及因使用第三方认证或非官方 API 导致您的第三方账号（如微软账号、皮肤站账号）被限制或封禁等。
            4.3 第三方组件：本软件使用了包括但不限于 CmlLib.Core、authlib-injector 等开源组件。对于这些第三方组件可能引发的技术问题或安全问题，本软件不承担连带责任。
            4.4 第三方资源：本软件提供的模组搜索与前置自动补全功能仅作为网络请求的辅助工具。对于您下载的第三方文件可能带来的版权纠纷、恶意代码或计算机安全问题，本软件不承担任何责任。
            5. 用户行为规范
            您同意在使用本软件时，不进行以下行为：
            5.1 利用本软件从事任何违反您所在国家/地区法律法规的行为。
            5.2 修改并分发本软件时，恶意植入木马、病毒、后门程序、流氓软件或恶意扣费代码。
            5.3 移除、隐藏或篡改本软件原作者及 AGPL-3.0 协议的版权声明。
            5.4 在未经授权的情况下，将本软件用于商业牟利。
            6. 协议变更
            本软件开发者保留随时修改本协议的权利。协议修改后，将在项目 GitHub 仓库中公布。您继续使用本软件即视为接受修改后的协议。如果您不同意修改后的内容，请立即停止使用。
            7. 联系我们
            如果您对本协议有任何疑问，或者需要报告安全漏洞、提出功能建议，请前往本项目的 GitHub 仓库提交 Issue。
            祝您在方块世界中探索愉快！
            """;

        private void NavButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string pageName)
            {
                switch (pageName)
                {
                    case "Page1": ContentFrame.Navigate(typeof(Page1)); break;
                    case "Page2": ContentFrame.Navigate(typeof(Page2)); break;
                    case "Page3": ContentFrame.Navigate(typeof(Page3)); break;
                    case "Page6": ContentFrame.Navigate(typeof(Page6)); break;
                }
            }
        }
    }
}