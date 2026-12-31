using Microsoft.UI;
using Microsoft.UI.Composition.SystemBackdrops;
using Windows.UI.ViewManagement;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.UI;
using WinRT.Interop;

namespace WinUi3_Minecraft_Launcher
{
    public sealed partial class MainWindow : Window
    {
        private AppWindow? _appWindow;
        private Color _accentColor = Color.FromArgb(255, 0, 120, 212);
        private bool _isClosed = false;
        private UISettings? _uiSettings;                 // 深色/浅色跟随系统用，必须留引用，否则事件会被回收
        private CancellationTokenSource? _launchCts;
        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };

        // 🚨 P/Invoke 调用系统 API 获取当前窗口的 DPI
        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hwnd);

        public MainWindow()
        {
            // 令牌必须先注册进 Application.Resources，再 InitializeComponent（WmlTokens 见 DesignTokens.cs）。
            // Page 在 Frame 里初始化时只认 Application.Resources，查不到窗口那一层。
            WmlTokens.Install();

            this.InitializeComponent();

            // 游戏进程退出（含玩着玩着崩溃 / F3+C 手动崩溃）时自动分析；启动阶段崩溃由启动 catch 负责，对话框有去重
            RunningInstanceService.Instance.InstanceExited += OnInstanceExitedForCrash;

            // 材质：云母（Mica）。Win11 22000+ 才有，老系统退到亚克力，再不行就纯色。
            // Mica 是窗口级材质，采的是桌面壁纸 —— 元素只要半透明就能透出它，
            // 不需要自己进合成器做模糊，所以滚动也不会整块变透明。
            try
            {
                if (MicaController.IsSupported())
                    this.SystemBackdrop = new MicaBackdrop { Kind = MicaKind.BaseAlt };
                else if (DesktopAcrylicController.IsSupported())
                    this.SystemBackdrop = new DesktopAcrylicBackdrop();
            }
            catch { }

            this.ExtendsContentIntoTitleBar = true;
            this.SetTitleBar(AppTitleBar);

            IntPtr hWnd = WindowNative.GetWindowHandle(this);
            WindowId windowId = Win32Interop.GetWindowIdFromWindow(hWnd);
            _appWindow = AppWindow.GetFromWindowId(windowId);

            if (_appWindow != null)
            {
                _appWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
                _appWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;

                // Release 绿色版没有 MSIX 清单，图标得自己塞进去
                _ = ApplyAppIconAsync();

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
            {
                rootElement.ActualThemeChanged += (s, e) => UpdateTitleBarTheme();

                // 12/8 生日彩蛋：等根容器第一次布局完再铺，彩带才知道窗口多大
                if (rootElement is Panel rootPanel)
                    rootPanel.Loaded += (s, e) => BirthdayEasterEgg.TryShow(rootPanel);
            }

            this.Activated += (s, e) => UpdateTitleBarTheme();

            this.Closed += (s, e) =>
            {
                _isClosed = true;

                try
                {
                    _autoSaveTimer?.Stop();
                    _autoSaveTimer = null;
                }
                catch { }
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
            LogService.Info($"配置载入：Java={LauncherState.JavaPath ?? "(自动检测)"} · 内存={LauncherState.MaxRamMb}MB · 当前版本={LauncherState.CurrentVersionName ?? "(未选)"} · 目录={LauncherState.CurrentMinecraftPath ?? "(未选)"}");

            StartAutoSaveTimer();
            UpdateVersionDisplay();
            ApplyAppTheme();
            HookSystemThemeWatcher();
            ApplyPersonalization();
            ApplyFeatureGates();
            ApplyUiMode();

            AccountService.Current.PropertyChanged += (s, e) =>
            {
                DispatcherQueue.TryEnqueue(() =>
                {
                    UpdateAccountDisplay();
                    _ = LoadAvatarAsync();
                });
            };

            UpdateTitleBarTheme();

            // 标题栏的「下载管理」按钮跟着下载状态亮/灭
            DownloadCenter.Changed += () => DispatcherQueue.TryEnqueue(UpdateDownloadIndicator);
            UpdateDownloadIndicator();
            UpdateAccountDisplay();
            _ = LoadAvatarAsync();
            ContentFrame.Navigated += ContentFrame_Navigated;
            _authWarmupTask = TrySilentMsaRefreshAsync();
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

                // 多账户：一次性装载列表（老配置会自动迁移成第一条），再同步进 Current
                AccountStore.Load(cfg);
                _msaRefreshToken = AccountStore.Active?.RefreshToken ?? "";
            }
            catch { }
        }

        /// <summary>启动自动保存。每次 tick 只写主窗口自己掌握的状态，不覆盖设置页刚存的东西。</summary>
        private void StartAutoSaveTimer()
        {
            if (_autoSaveTimer != null) return;

            _autoSaveTimer = new Microsoft.UI.Xaml.DispatcherTimer
            {
                Interval = TimeSpan.FromMinutes(5)
            };
            _autoSaveTimer.Tick += (s, e) => AutoSaveNow();
            _autoSaveTimer.Start();

            LogService.Info("自动保存已启用：每 5 分钟写一次配置（账户 + 当前版本）");
        }

        private void AutoSaveNow()
        {
            try
            {
                // 先读盘上最新的一份，只覆盖我们负责的字段
                var cfg = ConfigService.Load();

                // 多账户：Current 的现状写回激活条目，再整体落盘
                AccountStore.SyncFromCurrent(_msaRefreshToken);
                AccountStore.WriteBack(cfg);

                if (!string.IsNullOrWhiteSpace(LauncherState.CurrentVersionName))
                {
                    cfg.ActiveVersionName = LauncherState.CurrentVersionName;
                    cfg.ActiveFolderPath = LauncherState.CurrentMinecraftPath ?? cfg.ActiveFolderPath;
                }

                ConfigService.Save(cfg);

                if (_appWindow != null)
                {
                    ConfigService.SaveState(new AppState
                    {
                        WindowWidth = _appWindow.Size.Width,
                        WindowHeight = _appWindow.Size.Height,
                        WindowX = _appWindow.Position.X,
                        WindowY = _appWindow.Position.Y
                    });
                }

                LogService.Info("自动保存完成");
            }
            catch (Exception ex)
            {
                LogService.Warn($"自动保存失败：{ex.Message}");
            }
        }

        public void SaveAccountConfig()
        {
            try
            {
                var cfg = ConfigService.Load();
                // 多账户：先把 Current 的令牌/名字写回激活条目，再整份落盘
                AccountStore.SyncFromCurrent(_msaRefreshToken);
                AccountStore.WriteBack(cfg);
                ConfigService.Save(cfg);
            }
            catch { }
        }

        /// <summary>
        /// 登录成功后的统一入口：写入 Current → 合并进账户列表（同身份就更新凭据）→
        /// 设为当前 → 落盘 → 刷界面头像。
        /// 离线的 data 为空字符串即可。
        /// </summary>
        private void CommitAccount(AccountType type, string username, string uuid, string accessToken,
                                   string authServerUrl, string? serverName = null, string? refreshToken = null)
        {
            if (!string.IsNullOrEmpty(refreshToken)) _msaRefreshToken = refreshToken;

            var entry = new AccountEntry
            {
                Type = type,
                Username = string.IsNullOrWhiteSpace(username) ? "Steve" : username.Trim(),
                Uuid = uuid ?? "",
                AccessToken = accessToken ?? "",
                AuthServerUrl = authServerUrl ?? "",
                RefreshToken = refreshToken ?? "",
                ServerName = serverName ?? ""
            };

            var saved = AccountStore.AddOrUpdate(entry, makeActive: true);
            AccountStore.Persist();

            UpdateAccountDisplay();
            _ = LoadAvatarAsync();

            LogService.Info($"[Account] 已保存账户 {saved.Username}（{saved.TypeName}），共 {AccountStore.Accounts.Count} 个");
        }

        public void UpdateVersionDisplay()
        {
            // 先自愈：实例可能在别的地方被删了（版本详情页、手动删目录），
            // 这里发现目录没了就把选择清掉，顺手写回配置，别让侧栏一直挂着幽灵版本。
            ValidateCurrentVersion();

            DispatcherQueue.TryEnqueue(() =>
            {
                var versionText = string.IsNullOrEmpty(LauncherState.CurrentVersionName) ? "未选择版本" : LauncherState.CurrentVersionName;
                if (CurrentVersionText != null) CurrentVersionText.Text = versionText;
                if (ModernCurrentVersionText != null) ModernCurrentVersionText.Text = versionText;
            });
        }

        /// <summary>当前选中的版本目录不存在时，清掉选择并持久化。</summary>
        private static void ValidateCurrentVersion()
        {
            var name = LauncherState.CurrentVersionName;
            var mcDir = LauncherState.CurrentMinecraftPath;

            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(mcDir)) return;

            bool exists;
            try { exists = Directory.Exists(Path.Combine(mcDir, "versions", name)); }
            catch { return; }

            if (exists) return;

            LogService.Warn($"当前版本「{name}」的目录已不存在，自动清除选择");

            LauncherState.CurrentVersionName = null;

            try
            {
                var cfg = ConfigService.Load();
                cfg.ActiveVersionName = "";
                ConfigService.Save(cfg);
            }
            catch { }
        }

        private void UpdateAccountDisplay()
        {
            var userName = AccountService.Current.Username;
            var typeName = AccountService.GetTypeDisplayName();

            if (AccountNameText != null) AccountNameText.Text = userName;
            if (AccountTypeText != null) AccountTypeText.Text = typeName;
            if (ModernAccountNameText != null) ModernAccountNameText.Text = userName;
            if (ModernAccountTypeText != null) ModernAccountTypeText.Text = typeName;
        }

        private string _msaRefreshToken = "";

        /// <summary>
        /// 启动时那次正版令牌预热的句柄。
        /// 启动器一打开就在后台换令牌，点「启动游戏」时只需要等它收尾，
        /// 不用在启动流程里现场等微软的几个来回。
        /// </summary>
        private Task? _authWarmupTask;

        /// <summary>每 5 分钟把账户与当前版本写回配置，崩溃也不至于停留在很久以前的配置。</summary>
        private Microsoft.UI.Xaml.DispatcherTimer? _autoSaveTimer;

        /// <summary>
        /// 启动时静默续登：refresh_token → MSA → XBL → XSTS → Minecraft，全程后台跑。
        /// 失败就保持现状并记日志，用户下次点账户图标可以手动重登。
        /// </summary>
        private async Task TrySilentMsaRefreshAsync()
        {
            if (AccountService.Current.Type != AccountType.Microsoft) return;
            if (string.IsNullOrWhiteSpace(_msaRefreshToken)) return;

            var started = Environment.TickCount64;

            try
            {
                // 微软那边一串请求偶尔会卡住，20 秒还不回来就当失败，别让任务永远挂着
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

                LogService.Info("[MSAuth] 启动预热：开始用 refresh_token 换新令牌");

                var r = await MicrosoftAuthService.RefreshAsync(_msaRefreshToken, m => LogService.Info(m), cts.Token);

                if (!string.IsNullOrWhiteSpace(r.RefreshToken)) _msaRefreshToken = r.RefreshToken;

                AccountService.Current.Username = r.Username;
                AccountService.Current.Uuid = r.Uuid;
                AccountService.Current.AccessToken = r.AccessToken;
                AccountService.Current.AuthServerUrl = "";

                // 微软会轮换 refresh_token：换到手立刻落盘，别等退出时才存，
                // 半路崩了旧的 token 就废了，用户得重新登录。
                SaveAccountConfig();

                LogService.Info($"[MSAuth] 启动预热完成（{Environment.TickCount64 - started}ms）：{r.Username}");
            }
            catch (OperationCanceledException)
            {
                LogService.Warn("[MSAuth] 启动预热超时（20s），继续用旧令牌");
            }
            catch (InvalidOperationException ex)
            {
                // invalid_grant：refresh_token 彻底失效，只能手动重登
                LogService.Warn($"[MSAuth] 启动预热失败，需要重新登录：{ex.Message}");
            }
            catch (Exception ex)
            {
                LogService.Warn($"[MSAuth] 启动预热失败（保持旧状态）：{ex.Message}");
            }
        }

        /// <summary>
        /// 启动游戏前给预热留一点收尾时间。
        /// 正常情况早跑完了，这里几乎不花时间；真没跑完也不硬等。
        /// </summary>
        private async Task WaitAuthWarmupAsync(int maxMs)
        {
            var task = _authWarmupTask;
            if (task == null || task.IsCompleted) return;

            try
            {
                var finished = await Task.WhenAny(task, Task.Delay(maxMs)).ConfigureAwait(true);
                if (finished != task)
                    LogService.Info($"[MSAuth] 令牌预热仍未完成，先继续启动（已等 {maxMs}ms）");
            }
            catch { }
        }

        // 头像缓存目录：系统盘\WML\UserPic，一个账号一张 png
        private static string AvatarDir => Path.Combine(AppPaths.Root, "UserPic");

        private async Task LoadAvatarAsync()
        {
            var type = AccountService.Current.Type;
            var username = AccountService.Current.Username ?? "";
            var uuid = (AccountService.Current.Uuid ?? "").Replace("-", "").ToLowerInvariant();
            var authServerUrl = AccountService.Current.AuthServerUrl ?? "";

            if (string.IsNullOrEmpty(username) && string.IsNullOrEmpty(uuid))
            {
                ShowDefaultAvatar();
                return;
            }

            // 离线账户默认也能按用户名去皮肤站拿头像；
            // 注册表 DisableOfflineSkin = 1 时整段跳过，直接默认人像
            if (type == AccountType.Offline && FeatureFlags.DisableOfflineSkin)
            {
                ShowDefaultAvatar();
                return;
            }

            var stamp = DateTimeOffset.Now.ToUnixTimeSeconds();

            // 缓存文件名：优先 uuid，没有就退到用户名
            var key = uuid.Length == 32 ? uuid : SafeFileName(username);
            if (string.IsNullOrEmpty(key))
            {
                ShowDefaultAvatar();
                return;
            }

            string localPath;
            try
            {
                Directory.CreateDirectory(AvatarDir);
                localPath = Path.Combine(AvatarDir, key + ".png");
            }
            catch
            {
                localPath = "";
            }

            // 1. 先把本地那张显示出来，启动瞬间就有头像，不用等网络
            var shownFromCache = false;
            if (!string.IsNullOrEmpty(localPath) && File.Exists(localPath))
            {
                var cached = await TryLoadAvatarFileAsync(localPath);
                if (cached != null)
                {
                    ShowAvatar(cached);
                    shownFromCache = true;
                }
            }

            // 2. 再去拉一张新的，成功就先把文件写好再替换，失败就继续用旧的
            var urls = new List<string>();

            if (!string.IsNullOrEmpty(authServerUrl) && authServerUrl.Contains("littleskin.cn"))
            {
                urls.Add($"https://littleskin.cn/avatar/player/{username}?t={stamp}");
            }
            else if (!string.IsNullOrEmpty(authServerUrl) && !authServerUrl.Contains("crafatar"))
            {
                var baseUrl = authServerUrl.Replace("/api/yggdrasil", "").TrimEnd('/');
                urls.Add($"{baseUrl}/avatar/player/{username}?t={stamp}");
            }

            if (type == AccountType.Offline)
            {
                urls.Add($"https://mc-heads.net/avatar/{Uri.EscapeDataString(username)}/160");
                urls.Add($"https://minotar.net/helm/{Uri.EscapeDataString(username)}/160.png");
            }
            else if (!string.IsNullOrEmpty(uuid) && uuid.Length == 32)
            {
                if (type == AccountType.Microsoft)
                {
                    // 正版三级兜底：mc-heads → crafatar → minotar
                    urls.Add($"https://mc-heads.net/avatar/{uuid}/160");
                    urls.Add($"https://api.mineatar.io/face/{uuid}?scale=8&t={stamp}");
                    urls.Add($"https://crafatar.com/avatars/{uuid}?size=160&overlay&t={stamp}");
                    urls.Add($"https://minotar.net/helm/{uuid}/160.png");
                }
                else
                {
                    urls.Add($"https://crafatar.com/avatars/{uuid}?size=160&overlay&t={stamp}");
                    urls.Add($"https://mc-heads.net/avatar/{uuid}/160");
                }
            }
            else if (!string.IsNullOrEmpty(username))
            {
                urls.Add($"https://mc-heads.net/avatar/{Uri.EscapeDataString(username)}/160");
                urls.Add($"https://minotar.net/helm/{Uri.EscapeDataString(username)}/160.png");
            }

            foreach (var url in urls)
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(6));

                    var request = new HttpRequestMessage(HttpMethod.Get, url);
                    request.Headers.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) Chrome/120.0.0.0 Safari/537.36");
                    if (url.Contains("littleskin.cn"))
                        request.Headers.Referrer = new Uri("https://littleskin.cn/");

                    using var response = await Http.SendAsync(request, cts.Token);
                    if (!response.IsSuccessStatusCode) continue;

                    var bytes = await response.Content.ReadAsByteArrayAsync(cts.Token);
                    if (bytes.Length < 100) continue;

                    // 先落盘（临时文件），成功了再替换旧的，避免下到一半把头像弄坏
                    if (!string.IsNullOrEmpty(localPath))
                    {
                        try
                        {
                            var tmp = localPath + ".tmp";
                            await File.WriteAllBytesAsync(tmp, bytes, cts.Token);
                            File.Move(tmp, localPath, overwrite: true);
                        }
                        catch
                        {
                            // 存不进去（权限/占用）不影响显示，这张走内存
                        }
                    }

                    // 显示的是刚写下去那张，顺手确保解码规格一致
                    var bitmap = await TryLoadAvatarFileAsync(localPath)
                                 ?? await DecodeAvatarAsync(bytes);

                    if (bitmap != null) ShowAvatar(bitmap);
                    return;
                }
                catch
                {
                    // 这家不行换下一家
                }
            }

            if (!shownFromCache) ShowDefaultAvatar();
        }

        private static string SafeFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "";
            var invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(name.Length);
            foreach (var ch in name)
                sb.Append(Array.IndexOf(invalid, ch) >= 0 ? '_' : ch);
            return sb.ToString().Trim();
        }

        private async Task<BitmapImage?> TryLoadAvatarFileAsync(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;

                using var stream = File.OpenRead(path);
                var bitmap = new BitmapImage { DecodePixelWidth = 96, DecodePixelHeight = 96 };
                await bitmap.SetSourceAsync(stream.AsRandomAccessStream());
                return bitmap;
            }
            catch
            {
                return null;
            }
        }

        private async Task<BitmapImage?> DecodeAvatarAsync(byte[] bytes)
        {
            try
            {
                var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
                await stream.WriteAsync(bytes.AsBuffer());
                stream.Seek(0);

                var bitmap = new BitmapImage { DecodePixelWidth = 96, DecodePixelHeight = 96 };
                await bitmap.SetSourceAsync(stream);
                return bitmap;
            }
            catch
            {
                return null;
            }
        }

        private void ShowAvatar(BitmapImage bitmap)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (AvatarImage != null)
                {
                    AvatarImage.Source = bitmap;
                    AvatarImage.Visibility = Visibility.Visible;
                }
                if (DefaultAvatarIcon != null) DefaultAvatarIcon.Visibility = Visibility.Collapsed;

                if (ModernAvatarImage != null)
                {
                    ModernAvatarImage.Source = bitmap;
                    ModernAvatarImage.Visibility = Visibility.Visible;
                }
                if (ModernDefaultAvatarIcon != null) ModernDefaultAvatarIcon.Visibility = Visibility.Collapsed;

                AvatarUpdated?.Invoke();
            });
        }

        private void ShowDefaultAvatar()
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (AvatarImage != null)
                {
                    AvatarImage.Visibility = Visibility.Collapsed;
                    AvatarImage.Source = null;
                }
                if (DefaultAvatarIcon != null) DefaultAvatarIcon.Visibility = Visibility.Visible;

                if (ModernAvatarImage != null)
                {
                    ModernAvatarImage.Visibility = Visibility.Collapsed;
                    ModernAvatarImage.Source = null;
                }
                if (ModernDefaultAvatarIcon != null) ModernDefaultAvatarIcon.Visibility = Visibility.Visible;

                AvatarUpdated?.Invoke();
            });
        }

        public void TriggerLaunch() => LaunchButton_Click(this, new RoutedEventArgs());

        // 标题栏那两个控件故意用 FindName 拿，不直接引用字段：
        // 万一 MainWindow.xaml 没换成新版，也只是按钮不显示，不会编译报错。
        private Button? _downloadManagerButton;
        private ProgressRing? _downloadTitleRing;
        private Button? _modernDownloadManagerButton;
        private ProgressRing? _modernDownloadTitleRing;
        private bool _downloadUiResolved;

        private void ResolveDownloadUi()
        {
            if (_downloadUiResolved) return;
            _downloadUiResolved = true;
            try
            {
                var root = this.Content as FrameworkElement;
                if (root == null) return;
                _downloadManagerButton = root.FindName("DownloadManagerButton") as Button;
                _downloadTitleRing = root.FindName("DownloadTitleRing") as ProgressRing;
                _modernDownloadManagerButton = root.FindName("ModernDownloadManagerButton") as Button;
                _modernDownloadTitleRing = root.FindName("ModernDownloadTitleRing") as ProgressRing;
            }
            catch { }
        }

        private void DownloadManagerButton_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                ContentFrame.Navigate(typeof(Page8));
                UpdateNavSelection("Page8");
            }
            catch { }
        }

        private void UpdateDownloadIndicator()
        {
            try
            {
                ResolveDownloadUi();
                var running = DownloadCenter.IsRunning;

                if (_downloadTitleRing != null)
                {
                    _downloadTitleRing.IsActive = running;
                    _downloadTitleRing.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
                }

                if (_downloadManagerButton != null)
                    _downloadManagerButton.Opacity = running ? 1.0 : 0.8;

                if (_modernDownloadTitleRing != null)
                {
                    _modernDownloadTitleRing.IsActive = running;
                    _modernDownloadTitleRing.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
                }

                if (_modernDownloadManagerButton != null)
                    _modernDownloadManagerButton.Opacity = running ? 1.0 : 0.85;
            }
            catch { }
        }

        private async void AccountButton_Click(object sender, RoutedEventArgs e)
        {
            await ShowAccountPanelAsync();
        }

        /// <summary>
        /// 账户面板：列表 + 添加 / 删除。点「使用此账户」切换，点「添加账户」进登录流程。
        /// 结构参考 HMCL / PCL2 的做法 —— 列表常驻，新建走独立对话框，切换不动令牌。
        /// </summary>
        private async Task ShowAccountPanelAsync()
        {
            while (true)
            {
                var list = new ListView
                {
                    ItemsSource = AccountStore.Accounts,
                    SelectionMode = ListViewSelectionMode.Single,
                    Height = 300,
                    ItemTemplate = BuildAccountRowTemplate(),
                    HorizontalContentAlignment = HorizontalAlignment.Stretch
                };
                if (AccountStore.Active != null) list.SelectedItem = AccountStore.Active;

                var delBtn = new Button
                {
                    Content = "删除选中",
                    Height = 32,
                    Padding = new Thickness(14, 0, 14, 0),
                    CornerRadius = new CornerRadius(6)
                };
                var hintText = new TextBlock
                {
                    Text = "登录凭据只存在本机配置里，密码从不保存；正版账户靠 refresh_token 免密续登。",
                    FontSize = 11,
                    Opacity = 0.7,
                    TextWrapping = TextWrapping.Wrap,
                    VerticalAlignment = VerticalAlignment.Center
                };

                var bottomRow = new Grid();
                bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                bottomRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                Grid.SetColumn(delBtn, 0);
                Grid.SetColumn(hintText, 1);
                hintText.Margin = new Thickness(12, 0, 0, 0);
                bottomRow.Children.Add(delBtn);
                bottomRow.Children.Add(hintText);

                delBtn.Click += (s2, e2) =>
                {
                    if (list.SelectedItem is not AccountEntry target) return;
                    AccountStore.Remove(target.Id);
                    AccountStore.Persist();
                    UpdateAccountDisplay();
                    _ = LoadAvatarAsync();
                    list.SelectedItem = AccountStore.Active;
                    LogService.Info($"[Account] 删除账户 {target.Username}，剩余 {AccountStore.Accounts.Count} 个");
                };

                var panel = new StackPanel { Spacing = 12, Width = 460 };
                panel.Children.Add(list);
                panel.Children.Add(bottomRow);

                var dlg = new ContentDialog
                {
                    Title = $"账户 · {AccountStore.Accounts.Count} 个",
                    Content = panel,
                    PrimaryButtonText = "使用此账户",
                    SecondaryButtonText = "添加账户",
                    CloseButtonText = "关闭",
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = (this.Content as FrameworkElement)?.XamlRoot
                };

                ContentDialogResult r;
                try { r = await dlg.ShowAsync(); }
                catch { return; }

                if (r == ContentDialogResult.Primary)
                {
                    if (list.SelectedItem is AccountEntry chosen && chosen.Id != AccountStore.ActiveId)
                    {
                        AccountService.SwitchTo(chosen.Id);
                        // 微软账户的 refresh_token 是跟着账户走的，切换后必须换掉，
                        // 否则后台预热会拿上一个账户的令牌去续登
                        _msaRefreshToken = AccountStore.Active?.RefreshToken ?? "";
                        UpdateAccountDisplay();
                        _ = LoadAvatarAsync();
                        LogService.Info($"[Account] 切换到 {chosen.Username}（{chosen.TypeName}）");
                    }
                    return;
                }

                if (r == ContentDialogResult.Secondary)
                {
                    // 先关面板再开登录框：WinUI 同时只允许一个 ContentDialog
                    await ShowAccountLoginDialogAsync();
                    continue;   // 回到列表，让用户看到刚加的那个
                }

                return;
            }
        }

        /// <summary>账户列表的行模板：图标 + 名字 + 类型/服务器。</summary>
        private static DataTemplate BuildAccountRowTemplate()
        {
            const string xaml = @"<DataTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
                <Grid Padding='0,7' ColumnSpacing='10'>
                    <Grid.ColumnDefinitions>
                        <ColumnDefinition Width='Auto' />
                        <ColumnDefinition Width='*' />
                    </Grid.ColumnDefinitions>
                    <Border Width='34' Height='34' CornerRadius='17' VerticalAlignment='Center'
                            Background='{ThemeResource ControlFillColorDefaultBrush}'>
                        <FontIcon Glyph='&#xE77B;' FontSize='16' Foreground='{ThemeResource TextFillColorSecondaryBrush}' />
                    </Border>
                    <StackPanel Grid.Column='1' VerticalAlignment='Center' Spacing='1'>
                        <TextBlock Text='{Binding Username}' FontSize='14' FontWeight='SemiBold' TextTrimming='CharacterEllipsis' />
                        <TextBlock Text='{Binding Subtitle}' FontSize='11' Opacity='0.7' TextTrimming='CharacterEllipsis' />
                    </StackPanel>
                </Grid>
            </DataTemplate>";

            return (DataTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load(xaml);
        }

        /// <summary>
        /// 添加/编辑一个账户（原来的账户对话框）。
        /// 三种登录方式共用一套面板，登录成功或点保存都走 CommitAccount。
        /// </summary>
        private async Task ShowAccountLoginDialogAsync()
        {
            var typeCombo = new ComboBox { Header = "账户类型", HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = (int)AccountService.Current.Type };
            typeCombo.Items.Add("离线账户"); typeCombo.Items.Add("正版验证"); typeCombo.Items.Add("第三方认证");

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
            // ===== 正版验证面板 =====
            bool msVisible = AccountService.Current.Type == AccountType.Microsoft;

            var msStatusText = new TextBlock
            {
                Text = AccountService.Current.Type == AccountType.Microsoft && !string.IsNullOrEmpty(AccountService.Current.AccessToken)
                    ? $"已登录：{AccountService.Current.Username}"
                    : "点击下面按钮，浏览器会打开授权页面；把显示的代码填进去即可。",
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Visibility = msVisible ? Visibility.Visible : Visibility.Collapsed
            };

            var msCodeText = new TextBlock
            {
                Text = "",
                FontSize = 26,
                FontWeight = new Windows.UI.Text.FontWeight(700),
                FontFamily = new FontFamily("Consolas"),
                IsTextSelectionEnabled = true,
                HorizontalAlignment = HorizontalAlignment.Center,
                CharacterSpacing = 80,          // 八位码拉开一点，好念也好对
                Visibility = Visibility.Collapsed
            };

            var msCopyBtn = new Button
            {
                Content = "📋 复制代码",
                Height = 32,
                HorizontalAlignment = HorizontalAlignment.Center,
                Visibility = Visibility.Collapsed
            };
            msCopyBtn.Click += (s2, e2) =>
            {
                if (TryCopyText(msCodeText.Text))
                    msStatusText.Text = $"代码 {msCodeText.Text} 已复制，粘贴到浏览器页面即可。";
                else
                    msStatusText.Text = $"复制失败，请手动选中代码 {msCodeText.Text}。";
            };

            var msLoginBtn = new Button
            {
                Content = "🔑 开始正版验证",
                Height = 40,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Visibility = msVisible ? Visibility.Visible : Visibility.Collapsed
            };

            if (!ConfigService.Load().ExperimentalMsAuth)
            {
                msLoginBtn.IsEnabled = false;
                msStatusText.Text = "「设置 > 实验性」里关闭了正版验证，打开开关后才能验证微软账户。";
            }

            var msPanel = new StackPanel { Spacing = 8 };
            msPanel.Children.Add(msStatusText);
            msPanel.Children.Add(msCodeText);
            msPanel.Children.Add(msCopyBtn);
            msPanel.Children.Add(msLoginBtn);

            var panel = new StackPanel { Spacing = 12, MinWidth = 440 };
            panel.Children.Add(typeCombo); panel.Children.Add(usernameBox); panel.Children.Add(authServerBox); panel.Children.Add(emailBox); panel.Children.Add(passwordBox); panel.Children.Add(thirdPartyLoginBtn); panel.Children.Add(profileSelectorPanel); panel.Children.Add(thirdPartyStatusText); panel.Children.Add(msPanel);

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
                        CommitAccount(AccountType.ThirdParty, result.Username, result.Uuid, result.AccessToken, apiRoot,
                                      AccountEntry.ShortServer(apiRoot));
                        thirdPartyStatusText.Text = $"✅ 登录成功：{result.Username}";
                        return;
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
                    CommitAccount(AccountType.ThirdParty, finalResult.Username, finalResult.Uuid, finalResult.AccessToken,
                                  pendingApiRoot, AccountEntry.ShortServer(pendingApiRoot));
                    thirdPartyStatusText.Text = $"✅ 登录成功：{finalResult.Username}";
                    profileSelectorPanel.Visibility = Visibility.Collapsed;
                }
                catch (Exception ex) { thirdPartyStatusText.Text = $"❌ 失败：{ex.Message}"; }
                finally { confirmProfileBtn.IsEnabled = true; }
            };

            msLoginBtn.Click += async (s, ee) =>
            {
                msLoginBtn.IsEnabled = false;
                msCodeText.Visibility = Visibility.Collapsed;
                msCopyBtn.Visibility = Visibility.Collapsed;
                msStatusText.Text = "⏳ 正在打开登录窗口…";

                try
                {
                    // 弹一个独立窗口，只用来做正版验证
                    // 跟启动器同尺寸、叠在同一位置，避免视觉上像是另一个程序
                    var loginWindow = new MinecraftAccountLogin(_appWindow?.Size, _appWindow?.Position);
                    loginWindow.Activate();

                    msStatusText.Text = "请在登录窗口里完成微软账户验证…";

                    var code = await loginWindow.WaitForCodeAsync();
                    var redirectUri = loginWindow.RedirectUri;

                    if (string.IsNullOrEmpty(code) || string.IsNullOrEmpty(redirectUri))
                    {
                        msStatusText.Text = "已取消验证，可以重新点按钮。";
                        return;
                    }

                    msStatusText.Text = "✅ 验证通过，正在换取游戏令牌…";

                    var result = await MicrosoftAuthService.LoginWithAuthCodeAsync(
                        code,
                        redirectUri,
                        msg => DispatcherQueue.TryEnqueue(() => msStatusText.Text = msg));

                    if (result != null && !string.IsNullOrEmpty(result.AccessToken))
                    {
                        _msaRefreshToken = result.RefreshToken;

                        CommitAccount(AccountType.Microsoft, result.Username, result.Uuid, result.AccessToken,
                                      "", null, result.RefreshToken);

                        typeCombo.SelectedIndex = (int)AccountType.Microsoft;

                        msCodeText.Visibility = Visibility.Collapsed;
                        msCopyBtn.Visibility = Visibility.Collapsed;
                        msStatusText.Text = $"✅ 已登录：{result.Username}";
                    }
                    else
                    {
                        msStatusText.Text = "验证已通过，但没能换到游戏令牌，请重试。";
                    }
                }
                catch (Exception ex)
                {
                    msStatusText.Text = $"❌ 登录失败：{ex.Message}";
                }
                finally
                {
                    msLoginBtn.IsEnabled = true;
                }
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
                msStatusText.Visibility = idx == 1 ? Visibility.Visible : Visibility.Collapsed;
                msLoginBtn.Visibility = idx == 1 ? Visibility.Visible : Visibility.Collapsed;
                if (idx != 1)
                {
                    msCodeText.Visibility = Visibility.Collapsed;
                    msCopyBtn.Visibility = Visibility.Collapsed;
                }
                if (idx != 2) profileSelectorPanel.Visibility = Visibility.Collapsed;
            };

            var dialog = new ContentDialog { Title = "账户管理", Content = new ScrollViewer { Content = panel, MaxHeight = 600 }, PrimaryButtonText = "保存", CloseButtonText = "取消", XamlRoot = (this.Content as FrameworkElement)?.XamlRoot };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            {
                var newType = (AccountType)typeCombo.SelectedIndex;
                if (newType == AccountType.Offline)
                {
                    CommitAccount(AccountType.Offline,
                                  string.IsNullOrWhiteSpace(usernameBox.Text) ? "Steve" : usernameBox.Text.Trim(),
                                  "", "", "");
                }
                else if (newType == AccountType.ThirdParty)
                {
                    // 没重新登录的话就是改服务器地址，其它凭据沿用当前账户
                    var cur = AccountService.Current;
                    CommitAccount(AccountType.ThirdParty, cur.Username, cur.Uuid, cur.AccessToken,
                                  authServerBox.Text.Trim(), AccountEntry.ShortServer(authServerBox.Text.Trim()));
                }
                else if (newType == AccountType.Microsoft)
                {
                    if (string.IsNullOrEmpty(AccountService.Current.AccessToken))
                    {
                        await ShowMessageAsync("还没验证", "请先在弹窗里点「开始正版验证」完成授权，再点保存。");
                        return;
                    }
                    var cur = AccountService.Current;
                    CommitAccount(AccountType.Microsoft, cur.Username, cur.Uuid, cur.AccessToken,
                                  "", null, _msaRefreshToken);
                }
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
            // RC-1：已经有启动流程在跑就直接吞掉后面的点击，
            // 否则自检弹窗那几秒连点会叠出好几个启动任务。
            if (_launchCts != null) return;

            // 正版令牌从打开启动器起就在后台换，这里只等它收尾（最多 3 秒）
            await WaitAuthWarmupAsync(3000);

            if (AccountService.Current.Type == AccountType.Microsoft && !ConfigService.Load().ExperimentalMsAuth)
            {
                await ShowMessageAsync("正版验证已关闭",
                    "「设置 > 实验性」里关闭了微软正版验证。\n\n想用正版启动，先到那里重新打开开关；或者把账户换成离线账户。");
                return;
            }

            if (string.IsNullOrEmpty(LauncherState.CurrentMinecraftPath) || string.IsNullOrEmpty(LauncherState.CurrentVersionName))
            {
                await ShowMessageAsync("提示", "请先选择版本！");
                return;
            }

            // RC-1：启动前自检。目录 / JSON / Java / 内存 / 磁盘一次查完，
            // 缺什么当场说人话，别等 CmlLib 把英文堆栈甩到用户脸上。
            var preflight = PreflightService.Check(
                LauncherState.CurrentMinecraftPath, LauncherState.CurrentVersionName,
                LauncherState.MaxRamMb, LauncherState.JavaPath);

            if (!preflight.Ok)
            {
                var checkDialog = new ContentDialog
                {
                    Title = preflight.HasBlocking ? "启动前检查没通过" : "启动前检查有警告",
                    Content = new TextBlock
                    {
                        Text = PreflightService.ToText(preflight),
                        TextWrapping = TextWrapping.Wrap,
                        MaxWidth = 560
                    },
                    PrimaryButtonText = preflight.HasBlocking ? "去设置" : "仍然启动",
                    SecondaryButtonText = "打开日志",
                    CloseButtonText = "取消",
                    XamlRoot = (this.Content as FrameworkElement)?.XamlRoot
                };

                var choice = await checkDialog.ShowAsync();

                if (choice == ContentDialogResult.Secondary)
                {
                    try { Process.Start(new ProcessStartInfo { FileName = LogService.LogDirectory, UseShellExecute = true }); } catch { }
                    return;
                }

                if (choice != ContentDialogResult.Primary) return;

                if (preflight.HasBlocking)
                {
                    ContentFrame.Navigate(typeof(Page3));
                    return;
                }

                LogService.Warn("用户在自检有警告的情况下选择继续启动");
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
            if (LaunchButton != null) LaunchButton.IsEnabled = false;
            if (ModernLaunchButton != null) ModernLaunchButton.IsEnabled = false;
            _launchCts = new CancellationTokenSource();
            var token = _launchCts.Token;
            var progress = new Progress<LaunchProgress>(p => { ProgressTitleText.Text = p.Title; ProgressDetailText.Text = p.Detail; LaunchProgressBar.IsIndeterminate = p.IsIndeterminate; if (!p.IsIndeterminate) LaunchProgressBar.Value = p.Percentage; });

            try
            {
                LauncherState.JavaPath = javaPath;
                var config = ConfigService.Load();

                // 单实例设置（版本详情页 > 实例设置）优先于全局配置
                var versionDir = Path.Combine(
                    LauncherState.CurrentMinecraftPath!, "versions", LauncherState.CurrentVersionName!);
                var instance = InstanceSettings.Load(versionDir);

                if (instance.Enabled)
                {
                    if (instance.UseCustomMemory && instance.MaxRamMb > 0)
                    {
                        LauncherState.MaxRamMb = instance.MaxRamMb;
                        config.MaxRamMb = instance.MaxRamMb;
                        config.AutoMemory = false;
                    }

                    if (!string.IsNullOrWhiteSpace(instance.JavaPath) && File.Exists(instance.JavaPath))
                        javaPath = instance.JavaPath;

                    if (!string.IsNullOrWhiteSpace(instance.JvmArgs))
                        config.JvmArgs = (config.JvmArgs + " " + instance.JvmArgs).Trim();

                    if (!string.IsNullOrWhiteSpace(instance.GameArgs))
                        config.GameArgs = (config.GameArgs + " " + instance.GameArgs).Trim();

                    config.VersionIsolation = instance.VersionIsolation;
                }

                // 正版话：启动前先换一张新鲜令牌，避免 24 小时过期导致 Invalid session
                if (AccountService.Current.Type == AccountType.Microsoft)
                {
                    await RefreshTokenBeforeLaunchAsync();
                }

                var process = await GameLauncher.LaunchAsync(LauncherState.CurrentMinecraftPath!, LauncherState.CurrentVersionName!, LauncherState.MaxRamMb, config, msg => { }, progress, token);
                if (process == null) throw new Exception("构建游戏进程失败。");

                // 登记为“正在运行的实例”：Page1 启动按钮据此显示单实例/下拉；进程退出自动移除
                try
                {
                    // 版本隔离时 ApplyIsolation 已把 WorkingDirectory 改到 versions\<版本>，
                    // 崩溃报告就在那下面；取不到才退回 .minecraft 根目录
                    var workDir = !string.IsNullOrWhiteSpace(process.StartInfo.WorkingDirectory)
                        ? process.StartInfo.WorkingDirectory
                        : LauncherState.CurrentMinecraftPath;

                    RunningInstanceService.Instance.Register(
                        process,
                        LauncherState.CurrentVersionName ?? "Minecraft",
                        ChildKind.Game,
                        workDir);
                }
                catch { }

                // 进度条别急着收：等 Minecraft 窗口真的出现再关
                LaunchProgressBar.IsIndeterminate = true;
                ProgressTitleText.Text = "等待游戏窗口";
                ProgressDetailText.Text = "游戏进程已创建，正在等待 Minecraft 窗口出现…";

                bool appeared = await WaitForGameWindowAsync(process, TimeSpan.FromSeconds(90), token);

                // 窗口出来了先把进度补满、停一会儿再淡出：
                // 立刻消失会显得很突兀，像闪了一下。窗口没出来就少停一会儿。
                if (appeared)
                {
                    LaunchProgressBar.IsIndeterminate = false;
                    LaunchProgressBar.Value = 100;
                    ProgressTitleText.Text = "游戏已启动";
                    ProgressDetailText.Text = "正在进入 Minecraft…";
                }

                await HideProgressOverlayAsync(appeared ? 1500 : 300);

                if (config.LauncherVisibility == 1)
                {
                    _appWindow?.Hide();
                }

                if (!appeared)
                {
                    await ShowMessageAsync("启动提示", "游戏进程仍在运行，但 90 秒内没有检测到窗口。\n\n可能是加载 Mod 较慢，稍等即可；如果一直没有窗口，请检查 Java 或日志。");
                }
            }
            catch (OperationCanceledException)
            {
                await HideProgressOverlayAsync(120);
                await ShowMessageAsync("已取消", "启动已取消。");
            }
            catch (Exception ex)
            {
                await HideProgressOverlayAsync(120);

                // RC-1：把最新一份 crash-report 的路径直接写进启动器日志
                LogLatestCrashReport(LauncherState.CurrentMinecraftPath);
                LogService.Error($"启动失败：{LauncherState.CurrentVersionName} / {ex.Message}", ex);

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
                    var mcDir = LauncherState.CurrentMinecraftPath;
                    var exitCode = CrashAnalyzer.TryParseExitCode(ex.Message);

                    // 只有“像游戏崩溃”的异常才做分析；“请先选择版本”这类业务提示走原来的弹窗
                    if (CrashAnalyzer.ShouldAnalyze(mcDir, ex.Message, exitCode))
                    {
                        // JVM 刚退出时 crash-report 可能还在落盘，稍等再读
                        await Task.Delay(800);

                        var diag = await Task.Run(() =>
                            CrashAnalyzer.Analyze(mcDir, LauncherState.CurrentVersionName, exitCode, ex.Message));

                        if (diag != null)
                        {
                            LogService.Warn($"崩溃分析命中 [{diag.RuleId}]：{diag.Title}");
                            await ShowCrashDiagnosisAsync(diag);
                            return;
                        }
                    }

                    await ShowMessageAsync("启动失败", $"{ex.Message}");
                }
            }
            finally
            {
                if (LaunchButton != null) LaunchButton.IsEnabled = true;
                if (ModernLaunchButton != null) ModernLaunchButton.IsEnabled = true;
                _launchCts?.Dispose();
                _launchCts = null;
            }
        }


        /// <summary>
        /// 启动失败时把最新一份 crash-report 抬进启动器日志。
        /// 用户只要发日志，我们就能直接看到真正的报错，不用再问他"crash-reports 里有啥"。
        /// </summary>
        private static void LogLatestCrashReport(string? mcDir)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(mcDir)) return;

                var dir = Path.Combine(mcDir, "crash-reports");
                if (!Directory.Exists(dir)) return;

                var latest = Directory.GetFiles(dir, "*.txt")
                    .OrderByDescending(File.GetLastWriteTime)
                    .FirstOrDefault();

                if (latest == null) return;

                LogService.Warn($"最新崩溃报告：{latest}（{File.GetLastWriteTime(latest):yyyy-MM-dd HH:mm}）");
            }
            catch { }
        }
        /// <summary>
        /// 收进度层：先停一下，再淡出，避免"啪"地一下消失得让人以为崩了。
        /// </summary>
        private async Task HideProgressOverlayAsync(int delayMs)
        {
            try
            {
                if (delayMs > 0) await Task.Delay(delayMs);

                var fade = new DoubleAnimation
                {
                    From = 1,
                    To = 0,
                    Duration = new Duration(TimeSpan.FromMilliseconds(220)),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };

                Storyboard.SetTarget(fade, ProgressOverlay);
                Storyboard.SetTargetProperty(fade, "Opacity");

                var sb = new Storyboard();
                sb.Children.Add(fade);

                var done = new TaskCompletionSource<bool>();
                sb.Completed += (s2, e2) => done.TrySetResult(true);

                sb.Begin();
                await done.Task;
            }
            catch
            {
                // 动画挂了也要保证收起来
            }

            ProgressOverlay.Visibility = Visibility.Collapsed;
            ProgressOverlay.Opacity = 1;
        }

        /// <summary>
        /// 启动前强制换一张新令牌。失败不中断：还有旧 token 就继续试，
        /// 一个都没有才让 GameLauncher 抛「请先完成微软登录」。
        /// </summary>
        private async Task RefreshTokenBeforeLaunchAsync()
        {
            ProgressTitleText.Text = "正在刷新正版令牌";
            ProgressDetailText.Text = "向微软请求新的启动令牌…";
            LaunchProgressBar.IsIndeterminate = true;

            bool ok = false;
            try
            {
                if (!string.IsNullOrWhiteSpace(_msaRefreshToken))
                {
                    var r = await MicrosoftAuthService.RefreshAsync(_msaRefreshToken, _ => { });

                    if (!string.IsNullOrWhiteSpace(r.RefreshToken)) _msaRefreshToken = r.RefreshToken;

                    AccountService.Current.Username = r.Username;
                    AccountService.Current.Uuid = r.Uuid;
                    AccountService.Current.AccessToken = r.AccessToken;
                    AccountService.Current.AuthServerUrl = "";
                    SaveAccountConfig();
                    ok = true;
                }
                else
                {
                    ok = !string.IsNullOrEmpty(AccountService.Current.AccessToken);
                }
            }
            catch
            {
                // 刷新失败但还有旧令牌 → 继续启动
                ok = !string.IsNullOrEmpty(AccountService.Current.AccessToken);
            }

            ProgressDetailText.Text = ok
                ? $"令牌已就绪：{AccountService.Current.Username}"
                : "令牌刷新失败，改用现有令牌启动。";
            LaunchProgressBar.IsIndeterminate = false;
        }

        /// <summary>
        /// 轮询等游戏窗口出现。进程提前退出会立刻报错，超时就返回 false（不判失败）。
        /// </summary>
        private static async Task<bool> WaitForGameWindowAsync(Process process, TimeSpan timeout, CancellationToken token)
        {
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < timeout)
            {
                token.ThrowIfCancellationRequested();

                try { process.Refresh(); } catch { }

                if (process.HasExited)
                    throw new Exception($"游戏进程已退出（退出码 {process.ExitCode}），可能是 Java 或 Mod 报错，请查看日志。");

                if (process.MainWindowHandle != IntPtr.Zero)
                    return true;

                await Task.Delay(300, token);
            }

            return false;
        }

        private void CancelLaunch_Click(object sender, RoutedEventArgs e) { CancelLaunchButton.IsEnabled = false; ProgressTitleText.Text = "正在取消..."; _launchCts?.Cancel(); }

        /// <summary>标题栏「公告」：镜像源可靠性说明。单独一个入口，不挤在主页里。</summary>
        private async void AnnouncementButton_Click(object sender, RoutedEventArgs e)
        {
            var doc = new RichTextBlock { TextWrapping = TextWrapping.Wrap, LineHeight = 22 };

            var para = new Paragraph();

            void Add(string text, bool bold = false, bool mono = false)
            {
                var run = new Run { Text = text };
                if (bold) run.FontWeight = Microsoft.UI.Text.FontWeights.SemiBold;
                if (mono) run.FontFamily = new FontFamily("Consolas");
                para.Inlines.Add(run);
            }

            Add("经本启动器严格实测，");
            Add("bmclapi.178965.xyz", bold: true, mono: true);
            Add(" 在处理 Assets 请求时，存在返回 HTTP 200 但");
            Add("文件内容被截断（数据不完整）", bold: true);
            Add("的严重缺陷。为保证游戏文件安全，本启动器已永久禁用该源，且该镜像源已进入永久黑名单。");

            doc.Blocks.Add(para);

            var dialog = new ContentDialog
            {
                Title = "关于镜像源可靠性的说明",
                Content = doc,
                CloseButtonText = "知道了",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = (this.Content as FrameworkElement)?.XamlRoot
            };

            try { await dialog.ShowAsync(); } catch { }
        }

        /// <summary>左侧「实例管理」：换加载器专用页。</summary>
        private void InstanceManagerButton_Click(object sender, RoutedEventArgs e)
        {
            ContentFrame.Navigate(typeof(Page11));
            UpdateNavSelection(null);
        }

        private async Task ShowMessageAsync(string title, string message)
        {
            var dialog = new ContentDialog { Title = title, Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, CloseButtonText = "确定", XamlRoot = (this.Content as FrameworkElement)?.XamlRoot };
            try { await dialog.ShowAsync(); } catch { }
        }

        /// <summary>
        /// PCL 风格崩溃分析窗：红色错误头 + “崩溃原因 / 解决建议”卡片 + 可折叠详情，
        /// 主按钮执行对应动作（下载 Java / 打开报告 / 打开 mods 等），次按钮打开完整日志。
        /// </summary>
        private bool _crashDialogOpen;
        private string? _lastCrashReportPath;
        private DateTime _lastCrashReportTime = DateTime.MinValue;

        /// <summary>运行中实例退出：等崩溃报告落盘后分析并弹窗。正常退出（code=0 且无新报告）不打扰。</summary>
        private void OnInstanceExitedForCrash(RunningInstance inst, int exitCode)
        {
            try
            {
                DispatcherQueue.TryEnqueue(async () =>
                {
                    try
                    {
                        if (inst.Kind != ChildKind.Game || _crashDialogOpen) return;

                        var mcDir = inst.WorkingDir;
                        if (!CrashAnalyzer.ShouldAnalyze(mcDir, null, exitCode)) return;

                        // JVM 退出后 crash-report 还要写一小会儿
                        await Task.Delay(1200);

                        var diag = await Task.Run(() =>
                            CrashAnalyzer.Analyze(mcDir, inst.Title, exitCode, null));

                        if (diag != null)
                            await ShowCrashDiagnosisAsync(diag);
                    }
                    catch { }
                });
            }
            catch { }
        }

        private async Task ShowCrashDiagnosisAsync(CrashDiagnosis diag)
        {
            // 启动 catch 与进程 Exited 可能同时命中同一份报告：对话框已开或 20 秒内同报告就不再弹
            if (_crashDialogOpen) return;
            if (!string.IsNullOrEmpty(diag.ReportPath)
                && diag.ReportPath == _lastCrashReportPath
                && DateTime.Now - _lastCrashReportTime < TimeSpan.FromSeconds(20))
                return;

            _crashDialogOpen = true;
            _lastCrashReportPath = diag.ReportPath;
            _lastCrashReportTime = DateTime.Now;

            try
            {
                Brush Res(string key, string fallbackHex)
                {
                    try
                    {
                        if (Application.Current.Resources.TryGetValue(key, out var b) && b is Brush br)
                            return br;
                    }
                    catch { }
                    return new SolidColorBrush(new Windows.UI.Color
                    {
                        A = 0xFF,
                        R = Convert.ToByte(fallbackHex[0..2], 16),
                        G = Convert.ToByte(fallbackHex[2..4], 16),
                        B = Convert.ToByte(fallbackHex[4..6], 16)
                    });
                }

                var primaryText = Res("TextFillColorPrimaryBrush", "14161A");
                var secondaryText = Res("TextFillColorSecondaryBrush", "6C6F79");
                var cardBg = Res("LayerFillColorAltBrush", "F3F3F3");

                // —— 头部：红圆白叉 + 大标题 + 版本副标题 ——
                var iconCircle = new Border
                {
                    Width = 40,
                    Height = 40,
                    CornerRadius = new CornerRadius(20),
                    Background = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(0xFF, 0xE8, 0x11, 0x23)),
                    Child = new FontIcon
                    {
                        Glyph = "\uE783", // Cancel 叉
                        FontSize = 20,
                        Foreground = new SolidColorBrush(Microsoft.UI.Colors.White),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };

                var titleStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
                titleStack.Children.Add(new TextBlock
                {
                    Text = "游戏崩溃了",
                    FontSize = 20,
                    FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                    Foreground = primaryText
                });
                titleStack.Children.Add(new TextBlock
                {
                    Text = LauncherState.CurrentVersionName ?? "未知版本",
                    FontSize = 12,
                    Foreground = secondaryText
                });

                var header = new Grid { ColumnSpacing = 12 };
                header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                Grid.SetColumn(iconCircle, 0);
                Grid.SetColumn(titleStack, 1);
                header.Children.Add(iconCircle);
                header.Children.Add(titleStack);

                FrameworkElement MakeCard(string label, string body, bool bodySelectable = false)
                {
                    var sp = new StackPanel { Spacing = 6 };
                    sp.Children.Add(new TextBlock
                    {
                        Text = label,
                        FontSize = 12,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        Foreground = secondaryText
                    });
                    var tb = new TextBlock
                    {
                        Text = body,
                        TextWrapping = TextWrapping.Wrap,
                        LineHeight = 21,
                        Foreground = primaryText,
                        IsTextSelectionEnabled = bodySelectable
                    };
                    sp.Children.Add(tb);

                    return new Border
                    {
                        Background = cardBg,
                        CornerRadius = new CornerRadius(8),
                        Padding = new Thickness(14, 11, 14, 11),
                        Child = sp
                    };
                }

                var bodyPanel = new StackPanel { Spacing = 10 };
                bodyPanel.Children.Add(header);

                // 崩溃原因
                bodyPanel.Children.Add(MakeCard("崩溃原因", diag.Title));

                // 解决建议
                if (!string.IsNullOrWhiteSpace(diag.Suggestion))
                    bodyPanel.Children.Add(MakeCard("解决建议", diag.Suggestion));

                // 详情折叠：证据行 + 报告路径 + 打开报告按钮
                var detailPanel = new StackPanel { Spacing = 8 };

                if (!string.IsNullOrWhiteSpace(diag.Evidence))
                {
                    detailPanel.Children.Add(new TextBlock
                    {
                        Text = diag.Evidence,
                        TextWrapping = TextWrapping.Wrap,
                        FontFamily = new FontFamily("Consolas"),
                        FontSize = 12,
                        LineHeight = 17,
                        IsTextSelectionEnabled = true,
                        Foreground = secondaryText
                    });
                }

                if (!string.IsNullOrEmpty(diag.ReportPath))
                {
                    detailPanel.Children.Add(new TextBlock
                    {
                        Text = diag.ReportPath,
                        TextWrapping = TextWrapping.Wrap,
                        FontSize = 11,
                        IsTextSelectionEnabled = true,
                        Foreground = secondaryText
                    });

                    var openReportBtn = new HyperlinkButton
                    {
                        Content = "打开完整崩溃报告",
                        NavigateUri = null
                    };
                    openReportBtn.Click += (_, _) =>
                        CrashAnalyzer.PerformAction(CrashActionKind.OpenReport, diag);
                    detailPanel.Children.Add(openReportBtn);
                }

                if (detailPanel.Children.Count > 0)
                {
                    bodyPanel.Children.Add(new Expander
                    {
                        Header = "查看错误详情",
                        Content = detailPanel,
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        IsExpanded = false
                    });
                }

                var hasLog = !string.IsNullOrEmpty(diag.LogPath) && File.Exists(diag.LogPath);
                var primaryIsLog = diag.PrimaryAction == CrashActionKind.OpenLog;

                var dialog = new ContentDialog
                {
                    Content = new ScrollViewer
                    {
                        MaxHeight = 520,
                        Content = bodyPanel,
                        VerticalScrollBarVisibility = ScrollBarVisibility.Auto
                    },
                    PrimaryButtonText = string.IsNullOrEmpty(diag.PrimaryButtonText) ? "打开崩溃报告" : diag.PrimaryButtonText,
                    SecondaryButtonText = (hasLog && !primaryIsLog) ? "打开游戏日志" : "",
                    CloseButtonText = "关闭",
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = (this.Content as FrameworkElement)?.XamlRoot
                };

                var result = await dialog.ShowAsync();

                if (result == ContentDialogResult.Primary)
                    CrashAnalyzer.PerformAction(diag.PrimaryAction, diag);
                else if (result == ContentDialogResult.Secondary && hasLog)
                    CrashAnalyzer.PerformAction(CrashActionKind.OpenLog, diag);
            }
            catch (Exception ex)
            {
                LogService.Error("崩溃分析对话框显示失败", ex);
                await ShowMessageAsync(diag.Title, diag.Suggestion);
            }
            finally
            {
                _crashDialogOpen = false;
            }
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
        /// 深浅色：0=跟随系统（ElementTheme.Default），1=浅色，2=深色。
        /// 只改根容器的 RequestedTheme，所有页面跟着统一切换，不用逐个页面改。
        /// </summary>
        public void ApplyAppTheme()
        {
            if (_isClosed) return;

            int mode = 0;
            try { mode = ConfigService.Load().AppTheme; } catch { }

            var theme = mode switch
            {
                1 => ElementTheme.Light,
                2 => ElementTheme.Dark,
                _ => ElementTheme.Default
            };

            // 实际是不是浅色：固定档听设置，跟随系统档听系统
            var isLight = mode == 1
                          || (mode == 0 && Application.Current.RequestedTheme == ApplicationTheme.Light);

            if (this.Content is FrameworkElement root)
            {
                root.RequestedTheme = theme;

                // Mica/Acrylic 只跟系统主题走，XAML 切浅色它们不会跟着变浅，
                // 结果就是「文字变黑、底还是深灰」。所以固定浅/深时自己压一层底色。
                // alpha 降到 40%：窗口级 Mica 能明显透出来，卡片自身再用 70% 底色保证可读性。
                if (root is Panel panel)
                {
                    panel.Background = mode switch
                    {
                        1 => new SolidColorBrush(Color.FromArgb(0x66, 0xF3, 0xF3, 0xF3)),
                        2 => new SolidColorBrush(Color.FromArgb(0x66, 0x20, 0x20, 0x20)),
                        _ => null
                    };
                }
            }

            UpdateTitleBarSurface(isLight, _accentColor);

            // 深浅切换后把导航胶囊刷一遍：未选中项靠 ThemeResource 自己变，
            // 但「跟随系统」时强调色也会变，选中胶囊得重新取一次颜色
            UpdateNavSelection(CurrentPageTag());

            UpdateTitleBarTheme();
        }

        /// <summary>
        /// 跟随系统时，Windows 切主题不会通知 XAML，得自己听 UISettings.ColorValuesChanged。
        /// 这个回调在非 UI 线程，必须 DispatcherQueue 转回来再改 UI。
        /// </summary>
        private void HookSystemThemeWatcher()
        {
            try
            {
                _uiSettings = new UISettings();
                _uiSettings.ColorValuesChanged += (s, e) =>
                {
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        try
                        {
                            // 用户固定成浅色/深色时，系统变了也不理
                            if (ConfigService.Load().AppTheme != 0) return;
                            ApplyAppTheme();
                        }
                        catch { }
                    });
                };
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"监听系统主题失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 标题栏整行铺一个「底色 + 强调色」混合出来的实色。
        /// 为什么不只靠下面那个半透明 TintRect：标题栏左侧有一块会被系统层染成深色，
        /// 浅色模式下就会露出一条黑边，直接给 AppTitleBar 上不透明底最省事。
        /// </summary>
        private void UpdateTitleBarSurface(bool isLight, Color accent)
        {
            if (_isClosed || AppTitleBar == null) return;

            try
            {
                // 两套外壳各用各的底色：
                //   经典界面——沿用原来的深蓝灰 #1A2230，强调色掺 18%，和 alpha.2 观感一致；
                //   现代风格——Modrinth 画布色 #16181C，强调色只掺 10%，
                //              顶栏要的是"几乎黑的一整条"，掺多了会变成彩色条。
                var workbench = CurrentUiMode == 1;

                var baseColor = workbench
                    ? (isLight ? Color.FromArgb(255, 0xF5, 0xF6, 0xF8) : Color.FromArgb(255, 0x16, 0x18, 0x1C))
                    : (isLight ? Color.FromArgb(255, 0xF3, 0xF3, 0xF3) : Color.FromArgb(255, 0x1A, 0x22, 0x30));

                var surface = Blend(baseColor, accent, workbench ? 0.10 : 0.18);

                // 底板负责颜色：它是 Row0 全宽（含右侧三件套那 140px），实色才能让
                // 系统按钮区和标题栏颜色连成一片。
                if (TitleBarTintRect != null)
                {
                    // 现代风格：顶栏只压一层淡淡的同色（22% 不透明），透出下面的 Mica；
                    // 经典界面保持原样的一整条实色，观感一点没动。
                    TitleBarTintRect.Fill = new SolidColorBrush(workbench
                        ? Color.FromArgb(0x38, surface.R, surface.G, surface.B)
                        : surface);
                    TitleBarTintRect.Opacity = 1;
                }

                // 两套顶栏都保持透明，避免和底板叠出第二种颜色
                if (AppTitleBar != null) AppTitleBar.Background = new SolidColorBrush(Colors.Transparent);
                if (ModernTitleBar != null) ModernTitleBar.Background = new SolidColorBrush(Colors.Transparent);
            }
            catch { }
        }

        private string CurrentPageTag()
        {
            var type = ContentFrame?.CurrentSourcePageType;

            if (type == typeof(Page2)) return "Page2";
            if (type == typeof(Page3)) return "Page3";
            if (type == typeof(Page6)) return "Page6";
            return "Page1";
        }

        private static Color Blend(Color a, Color b, double ratio)
        {
            byte Mix(byte x, byte y) => (byte)Math.Clamp(x + (y - x) * ratio, 0, 255);
            return Color.FromArgb(255, Mix(a.R, b.R), Mix(a.G, b.G), Mix(a.B, b.B));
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

            // 标题栏颜色统一交给 UpdateTitleBarSurface，这里不再单独铺半透明层
            if (AppTitleBar != null) AppTitleBar.Background = new SolidColorBrush(Colors.Transparent);
            if (ModernTitleBar != null) ModernTitleBar.Background = new SolidColorBrush(Colors.Transparent);
            // 页面区域：约 7% 的同色，只在背景上"稍微有一点"
            if (ContentTintRect != null)
                ContentTintRect.Fill = new SolidColorBrush(Color.FromArgb(0x12, accent.R, accent.G, accent.B));

            ApplyBackgroundImage(cfg.BackgroundImagePath, cfg.BackgroundImageOpacity);

            var isLight = cfg.AppTheme == 1
                          || (cfg.AppTheme == 0 && Application.Current.RequestedTheme == ApplicationTheme.Light);
            UpdateTitleBarSurface(isLight, accent);

            // 强调色变了，导航胶囊跟着换色（未选中项靠 ThemeResource 自己变）
            UpdateNavSelection(CurrentPageTag());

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
            最后更新日期：2026年11月28日
            感谢您选择WML启动器！在开始探索方块世界之前，请您（以下简称“用户”）仔细阅读并充分理解本协议的全部内容。
            您下载、安装、运行或使用本软件，即视为您已阅读、理解并同意接受本协议的所有条款。如果您不同意本协议的任何内容，请立即停止使用并删除本软件。
            1. 开源协议与授权
            1.1 本软件是免费、开源的软件。本软件的全部源代码均依据 GNU Affero General Public License v3.0 (AGPL-3.0) 协议进行授权。
            1.2 您享有 AGPL-3.0 协议赋予您的一切权利，包括但不限于：运行、学习、修改本软件，以及再分发本软件（无论是免费还是商业分发）。
            1.3 Copyleft 声明：如果您修改了本软件的源代码并进行分发，您必须以相同的 AGPL-3.0 协议公开您修改后的完整源代码，并保留原作者（WML 开发团队）的署名权。您不能将本软件的衍生作品闭源或作为专有软件发布。
            1.4 网络使用条款（AGPL 第 13 条）：如果您修改本软件并将其作为网络服务提供给他人使用（例如搭建在线启动器、云游戏平台或远程调用本软件功能的服务），您必须向这些使用者提供您修改后的完整源代码。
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
            5.4 在未经授权的情况下，将本软件用于商业牟利（注：AGPL-3.0 允许收费分发，但您必须提供对应源码且不得限制他人免费获取）。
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

                UpdateNavSelection(pageName);
            }
        }

        /// <summary>
        /// 顶部导航的选中态：强调色胶囊 + 反差字色，其余透明 + 跟随主题的文字色。
        /// tag 传 "Page1"~"Page6"，不认识的就不高亮。
        /// </summary>
        private void UpdateNavSelection(string? tag)
        {
            try
            {
                // 经典界面的顶栏胶囊 + 现代风格的图标栏，两套都要跟着高亮走，
                // 不然切模式之后导航就没有选中态了。
                var items = new (Button Btn, string Tag)[]
                {
                    (NavLaunchButton, "Page1"),
                    (DownloadNavButton, "Page2"),
                    (NavManageButton, "Page3"),
                    (NavMoreButton, "Page6"),
                    (ModernNavLaunchButton, "Page1"),
                    (ModernDownloadNavButton, "Page2"),
                    (ModernNavManageButton, "Page3"),
                    (ModernNavMoreButton, "Page6")
                };

                var accent = GetThemeColor(ConfigService.Load().ThemeColorIndex);

                // 胶囊铺主题色，字色按背景亮度选：黄/青这类亮色上用黑字，其余用白字
                var onAccent = new SolidColorBrush(IsLightColor(accent) ? Colors.Black : Colors.White);

                foreach (var (btn, t) in items)
                {
                    if (btn == null) continue;

                    var on = string.Equals(t, tag, StringComparison.OrdinalIgnoreCase);

                    if (on)
                    {
                        btn.Background = new SolidColorBrush(accent);
                        btn.Foreground = onAccent;
                        ApplyNavChildForeground(btn, onAccent);
                    }
                    else
                    {
                        // 关键：不要从 Application.Current.Resources 里取画笔。
                        // 那是按「应用主题」解析的，浅色/深色切换后拿到的还是系统那套颜色，
                        // 结果就是浅色底上挂着白字。ClearValue 交还给样式里的 ThemeResource，
                        // 它会跟着元素自身的 RequestedTheme 走。
                        btn.ClearValue(Control.BackgroundProperty);
                        btn.ClearValue(Control.ForegroundProperty);
                        ClearNavChildForeground(btn);
                    }
                }
            }
            catch { }
        }

        /// <summary>Button 的 Foreground 不会自动传给 Content 里的 TextBlock/FontIcon，得手动刷。</summary>
        private static void ApplyNavChildForeground(Button btn, Brush brush)
        {
            if (btn.Content is not Panel panel) return;

            foreach (var child in panel.Children)
            {
                switch (child)
                {
                    case TextBlock tb:
                        tb.Foreground = brush;
                        break;
                    case FontIcon fi:
                        fi.Foreground = brush;
                        break;
                }
            }
        }

        /// <summary>还原成「继承父级 / 跟随主题」，别把主题色钉死在控件上。</summary>
        private static void ClearNavChildForeground(Button btn)
        {
            if (btn.Content is not Panel panel) return;

            foreach (var child in panel.Children)
            {
                switch (child)
                {
                    case TextBlock tb:
                        tb.ClearValue(TextBlock.ForegroundProperty);
                        break;
                    case FontIcon fi:
                        fi.ClearValue(IconElement.ForegroundProperty);
                        break;
                }
            }
        }

        /// <summary>粗略判断亮色（人眼权重），决定压在强调色上是黑字还是白字。</summary>
        private static bool IsLightColor(Color c)
            => (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) > 160;

        /// <summary>页面自己跳转（比如「管理版本」按钮进 Page1）时，也跟着亮对应的导航项。</summary>
        private void ContentFrame_Navigated(object sender, NavigationEventArgs e)
        {
            var tag = e.SourcePageType == typeof(Page2) ? "Page2"
                    : e.SourcePageType == typeof(Page3) ? "Page3"
                    : e.SourcePageType == typeof(Page6) ? "Page6"
                    : "Page1";

            UpdateNavSelection(tag);
            ApplyGlassToCurrentTree();
        }

        /// <summary>
        /// 当前界面模式（0=经典界面，1=现代风格）。静态是为了让页面不用每次重新读配置文件。
        /// </summary>
        public static int CurrentUiMode { get; private set; } = -1;

        /// <summary>
        /// 两套界面外壳：
        ///   0 = 经典：左侧 260 侧栏（头像 / 实例管理 / 当前版本 / 启动），主页右侧铺满。
        ///   1 = 现代风格：外壳换成 Modrinth 风（48px 顶栏 + 72px 图标栏），
        ///       主页自己切成「左侧账户卡+版本卡 / 右侧新闻」两栏。
        /// mode 传了就直接用（设置页刚改完，配置可能还没落盘），没传才去读配置。
        /// </summary>
        public void ApplyUiMode(int? mode = null)
        {
            if (_isClosed) return;
            if (SidebarPanel == null) return;

            int value;
            if (mode.HasValue)
            {
                value = mode.Value;
            }
            else
            {
                try { value = ConfigService.Load().UiMode; }
                catch { value = 0; }
            }

            var workbench = value == 1;
            CurrentUiMode = workbench ? 1 : 0;

            // alpha.3：两套外壳并存，只切 Visibility ——
            //   经典界面（Classic）：原来的顶栏（品牌 + 四导航胶囊 + 公告/下载管理）+ 260px 侧栏，一点没动；
            //   现代风格（Modern） ：Modrinth 风的 48px 顶栏（品牌 + 版本 + 启动 + 账户）+ 72px 图标栏。
            if (SidebarPanel != null)
                SidebarPanel.Visibility = workbench ? Visibility.Collapsed : Visibility.Visible;
            if (ModernSidebarPanel != null)
                ModernSidebarPanel.Visibility = workbench ? Visibility.Visible : Visibility.Collapsed;

            if (AppTitleBar != null)
                AppTitleBar.Visibility = workbench ? Visibility.Collapsed : Visibility.Visible;
            if (ModernTitleBar != null)
                ModernTitleBar.Visibility = workbench ? Visibility.Visible : Visibility.Collapsed;

            SidebarColumn.Width = workbench ? new GridLength(72) : new GridLength(260);

            // 两套的玻璃底托都不需要了：现代图标栏本身就是纯色画布
            if (NavBackdrop != null) NavBackdrop.Visibility = Visibility.Collapsed;
            if (ModernNavBackdrop != null) ModernNavBackdrop.Visibility = Visibility.Collapsed;

            // 拖拽区跟着当前顶栏走。Collapsed 的元素不能当 TitleBar，所以放在 Visibility 之后。
            try
            {
                if (workbench && ModernTitleBar != null) this.SetTitleBar(ModernTitleBar);
                else if (!workbench && AppTitleBar != null) this.SetTitleBar(AppTitleBar);
            }
            catch { }

            // 背景光：玻璃得有东西可采样。现代 UI 给足，经典界面淡一点，免得两张皮。
            if (WorkbenchGlowLayer != null)
            {
                WorkbenchGlowLayer.Visibility = Visibility.Visible;
                WorkbenchGlowLayer.Opacity = workbench ? 1.0 : 0.45;
            }

            UpdateNavSelection(CurrentPageTag());

            // 正停在主页就顺手重排，不然要等下次导航才看到效果。
            // 走反射调用：万一 Page1.xaml.cs 还是旧版（没有这个方法），也只是不重排，不会编译不过。
            try
            {
                var home = ContentFrame?.Content;
                home?.GetType()
                    .GetMethod("RefreshWorkbenchLayout",
                        System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
                    ?.Invoke(home, null);
            }
            catch { }

            ApplyGlassToCurrentTree();

            LogService.Info($"[UI] 界面模式切换为 {(workbench ? "现代风格" : "经典界面")}");
        }

        /// <summary>
        /// 已废弃：0.2.3-alpha.3 起材质换成窗口级 Mica，不再往元素里插模糊视觉。
        /// 保留这个空方法是为了不让 NavButton_Click / 导航事件里的调用点改一遍
        /// —— 那些地方就算将来加回来也不该再走 Win2D 那套（滚动时会整块变透明）。
        /// </summary>
        private void ApplyGlassToCurrentTree()
        {
            // 什么都不做。玻璃层已由 App.xaml 里的半透明色（LiquidGlass*）+ 窗口 Mica 代替。
        }

        /// <summary>给页面用的：打开账户对话框 / 实例管理 / 拿主窗口已经加载好的头像。</summary>
        public void OpenAccountDialog() => AccountButton_Click(this, new RoutedEventArgs());

        public void OpenInstanceManager() => InstanceManagerButton_Click(this, new RoutedEventArgs());

        public ImageSource? TryGetAvatarSource() => AvatarImage?.Source;

        /// <summary>头像加载完（或清空）时通知页面，省得页面再去实现一遍皮肤站逻辑。</summary>
        public event Action? AvatarUpdated;

        /// <summary>
        /// 把文本塞进系统剪贴板。Flush() 是为了程序切走/关闭后内容还在。
        /// </summary>
        private static bool TryCopyText(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;

            try
            {
                var dp = new DataPackage();
                dp.SetText(text);
                Clipboard.SetContent(dp);
                Clipboard.Flush();
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Release/绿色版下没有 MSIX 清单，任务栏和标题栏会是白纸图标。
        /// 这里把 Assets 里的 PNG 现场转成 .ico 再交给 AppWindow.SetIcon。
        /// </summary>
        private async Task ApplyAppIconAsync()
        {
            try
            {
                var baseDir = AppContext.BaseDirectory;

                // 优先直接用 Logo_Modern 下现成的多尺寸 ICO（16/32/48/64/128 都在里面），
                // 这样任务栏、Alt+Tab 的小图标不会被拉伸糊掉；没有才回退到 PNG → ICO。
                var icoDir = Path.Combine(baseDir, "Logo_Modern");
                if (Directory.Exists(icoDir))
                {
                    var built = Directory.EnumerateFiles(icoDir, "*.ico")
                        .OrderByDescending(f => new FileInfo(f).Length)   // 尺寸最全的那个
                        .FirstOrDefault();
                    if (built != null)
                    {
                        _appWindow?.SetIcon(built);
                        return;
                    }
                }

                var source = new[]
                {
                    Path.Combine(baseDir, "Assets", "Square44x44Logo.scale-200.png"),
                    Path.Combine(baseDir, "Assets", "Square150x150Logo.scale-200.png"),
                    Path.Combine(baseDir, "Assets", "Logo.png"),
                    Path.Combine(baseDir, "Logo.png")
                }.FirstOrDefault(File.Exists);

                if (source == null) return;

                var cacheDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WML");
                Directory.CreateDirectory(cacheDir);

                var icoPath = Path.Combine(cacheDir, "app.ico");

                if (!File.Exists(icoPath) || File.GetLastWriteTimeUtc(icoPath) < File.GetLastWriteTimeUtc(source))
                    await PngToIcoAsync(source, icoPath);

                _appWindow?.SetIcon(icoPath);
            }
            catch
            {
                // 图标搞不出来也不影响使用
            }
        }

        /// <summary>PNG → 单张 256×256、32 位 BGRA 的 ICO（BMP 存法，兼容性最好）。</summary>
        private static async Task PngToIcoAsync(string pngPath, string icoPath)
        {
            const int size = 256;

            using var fileStream = File.OpenRead(pngPath);
            var decoder = await BitmapDecoder.CreateAsync(fileStream.AsRandomAccessStream());

            var transform = new BitmapTransform
            {
                ScaledWidth = size,
                ScaledHeight = size,
                InterpolationMode = BitmapInterpolationMode.Cubic
            };

            var pixelData = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Straight,
                transform,
                ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.DoNotColorManage);

            var pixels = pixelData.DetachPixelData();

            var maskRowBytes = ((size + 31) / 32) * 4;   // 每行 1 bit/像素，4 字节对齐
            var maskBytes = maskRowBytes * size;
            var imageBytes = 40 + pixels.Length + maskBytes;

            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms);

            // ICONDIR
            bw.Write((ushort)0);        // reserved
            bw.Write((ushort)1);        // type = icon
            bw.Write((ushort)1);        // count

            // ICONDIRENTRY（256 在这里写 0）
            bw.Write((byte)0);
            bw.Write((byte)0);
            bw.Write((byte)0);          // 调色板数
            bw.Write((byte)0);
            bw.Write((ushort)1);        // planes
            bw.Write((ushort)32);       // bpp
            bw.Write(imageBytes);
            bw.Write(22);               // 数据偏移

            // BITMAPINFOHEADER：高度要写两倍（XOR + AND）
            bw.Write(40);
            bw.Write(size);
            bw.Write(size * 2);
            bw.Write((ushort)1);
            bw.Write((ushort)32);
            bw.Write(0);                // BI_RGB
            bw.Write(pixels.Length + maskBytes);
            bw.Write(0);
            bw.Write(0);
            bw.Write(0);
            bw.Write(0);

            // 像素自下而上
            var stride = size * 4;
            for (var y = size - 1; y >= 0; y--)
                bw.Write(pixels, y * stride, stride);

            // AND 掩码全 0，透明度交给 alpha 通道
            bw.Write(new byte[maskBytes]);

            bw.Flush();

            await File.WriteAllBytesAsync(icoPath, ms.ToArray());
        }

        /// <summary>用系统默认浏览器打开授权页，失败时把地址回显到状态栏。</summary>
        private async Task LaunchBrowser(string url)
        {
            try
            {
                await Windows.System.Launcher.LaunchUriAsync(new Uri(url));
            }
            catch
            {
                // 打不开浏览器就算了，用户还能手动复制地址
            }
        }
    }
}