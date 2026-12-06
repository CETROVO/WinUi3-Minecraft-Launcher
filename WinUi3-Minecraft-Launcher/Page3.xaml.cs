using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.UI;

namespace WinUi3_Minecraft_Launcher
{
    public sealed partial class Page3 : Page
    {
        private AppConfig _config = new();
        private List<string> _javaList = new();
        private bool _isLoaded = false;
        private DispatcherTimer _memoryTimer;
        private bool _isUpdatingMemoryUI = false;
        private static readonly HttpClient Http = new HttpClient();

        // 更新下载相关
        private string _pendingUpdateUrl = "";
        private string _pendingUpdateTag = "";
        private bool _isDownloadingUpdate = false;

        public Page3()
        {
            this.InitializeComponent();
            _memoryTimer = new DispatcherTimer();
            _memoryTimer.Interval = TimeSpan.FromSeconds(1);
            _memoryTimer.Tick += (s, e) => UpdateMemoryBars();

            Http.DefaultRequestHeaders.UserAgent.ParseAdd("WML-Launcher/1.0");
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);

            // 每次进来重新加载，二次进入时控件赋值不会反向触发保存
            _isLoaded = false;
            _config = ConfigService.Load();
            LoadConfigToUI();
            _isLoaded = true;

            var navItems = new List<string> { "启动", "更新", "个性化" };

            // 离线皮肤：注册表 HKLM\SOFTWARE\WML\DisableOfflineSkin = 1 时整块藏掉
            if (!FeatureFlags.DisableOfflineSkin)
                navItems.Add("离线皮肤");

            navItems.Add("实验性");
            navItems.Add("实例信息");
            navItems.Add("其他");

            SettingsNavList.ItemsSource = navItems;
            SettingsNavList.SelectedIndex = 0;

            _memoryTimer.Start();

            // 初始化时显示当前状态
            UpdateStatusText.Text = "WML 正在初始化...";
            UpdateStatusText.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.LightGray);

            DownloadUpdateButton.Visibility = Visibility.Collapsed;
            UpdateProgressBar.Visibility = Visibility.Collapsed;
            UpdateProgressBar.Value = 0;
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            base.OnNavigatedFrom(e);
            _memoryTimer.Stop();
        }

        /// <summary>
        /// 正版验证开关：写回 Config.ini 的 [General] ExperimentalMsAuth。
        /// 关掉之后 MainWindow / GameLauncher 会强制走离线启动。
        /// </summary>
        private void ExperimentalMsAuthToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (_config == null || !_isLoaded) return;

            _config.ExperimentalMsAuth = ExperimentalMsAuthToggle.IsOn;
            ConfigService.Save(_config);

            ExperimentalMsAuthInfoBar.Message = _config.ExperimentalMsAuth
                ? "已开启：账户弹窗里可以使用「使用 Microsoft 账号登录」。"
                : "已关闭：带正版账户启动时会被强制按离线模式运行，领域服和皮肤都不会生效。";
            ExperimentalMsAuthInfoBar.IsOpen = true;
        }

        // ==================== 离线皮肤 ====================

        private static string OfflineSkinDir => Path.Combine(AppPaths.Root, "Skins");

        private async void PickOfflineSkin_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var picker = new FileOpenPicker
                {
                    ViewMode = PickerViewMode.Thumbnail,
                    SuggestedStartLocation = PickerLocationId.PicturesLibrary
                };
                picker.FileTypeFilter.Add(".png");

                if (App.MainWindow is not Window win) return;
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(win));

                var file = await picker.PickSingleFileAsync();
                if (file == null) return;

                PickOfflineSkinButton.IsEnabled = false;

                // 皮肤必须是 64 宽、32 或 64 高，别的尺寸游戏会当坏图
                using (var check = await file.OpenReadAsync())
                {
                    var decoder = await BitmapDecoder.CreateAsync(check);
                    if (decoder.PixelWidth != 64 || (decoder.PixelHeight != 64 && decoder.PixelHeight != 32))
                    {
                        OfflineSkinStatusText.Text = $"❌ 这张是 {decoder.PixelWidth}×{decoder.PixelHeight}，皮肤必须是 64×64 或 64×32。";
                        return;
                    }

                    if (decoder.PixelHeight == 32)
                        OfflineSkinStatusText.Text = "⚠️ 这是旧版 64×32 皮肤，在 1.8 之后的版本里手臂和腿部会有拉伸。";
                }

                Directory.CreateDirectory(OfflineSkinDir);

                var name = AccountService.Current.Username;
                if (string.IsNullOrWhiteSpace(name)) name = _config.AccountUsername;
                if (string.IsNullOrWhiteSpace(name)) name = "offline";

                var target = Path.Combine(OfflineSkinDir, SafeFileName(name) + ".png");

                // 先写临时文件再替换，避免占着文件把旧皮肤弄坏
                var tmp = target + ".tmp";
                File.Copy(file.Path, tmp, true);
                File.Move(tmp, target, true);

                _config.OfflineSkinPath = target;
                SaveConfig();

                RefreshOfflineSkinPreview();
                OfflineSkinStatusText.Text = $"✅ 已保存到 {target}，下次启动离线版本就会用这张皮肤。";
            }
            catch (Exception ex)
            {
                OfflineSkinStatusText.Text = "❌ 选择皮肤失败：" + ex.Message;
            }
            finally
            {
                PickOfflineSkinButton.IsEnabled = true;
            }
        }

        private void ClearOfflineSkin_Click(object sender, RoutedEventArgs e)
        {
            var old = _config.OfflineSkinPath;

            _config.OfflineSkinPath = "";
            SaveConfig();

            try { if (!string.IsNullOrWhiteSpace(old) && File.Exists(old)) File.Delete(old); } catch { }

            RefreshOfflineSkinPreview();
            OfflineSkinStatusText.Text = "已恢复默认皮肤。";
        }

        private void OfflineSkinModel_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isLoaded) return;

            _config.OfflineSkinSlim = OfflineSkinModelCombo.SelectedIndex == 1;
            SaveConfig();
            OfflineSkinStatusText.Text = _config.OfflineSkinSlim
                ? "手臂模型：纤细（Alex）"
                : "手臂模型：经典（Steve）";
        }

        private void RefreshOfflineSkinPreview()
        {
            var path = _config.OfflineSkinPath;
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                try
                {
                    OfflineSkinPreview.Source = LoadBitmap(path);
                    OfflineSkinPreview.Visibility = Visibility.Visible;
                    OfflineSkinPreviewHint.Visibility = Visibility.Collapsed;
                    return;
                }
                catch { }
            }

            OfflineSkinPreview.Source = null;
            OfflineSkinPreview.Visibility = Visibility.Collapsed;
            OfflineSkinPreviewHint.Visibility = Visibility.Visible;
        }

        private static string SafeFileName(string name)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var sb = new System.Text.StringBuilder(name.Length);
            foreach (var ch in name)
                sb.Append(Array.IndexOf(invalid, ch) >= 0 ? '_' : ch);
            return sb.ToString().Trim();
        }

        private void SettingsNavList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (SettingsNavList.SelectedItem is string category)
            {
                StartupPanel.Visibility = category == "启动" ? Visibility.Visible : Visibility.Collapsed;
                UpdatePanel.Visibility = category == "更新" ? Visibility.Visible : Visibility.Collapsed;
                PersonalizationPanel.Visibility = category == "个性化" ? Visibility.Visible : Visibility.Collapsed;
                OfflineSkinPanel.Visibility = category == "离线皮肤" ? Visibility.Visible : Visibility.Collapsed;
                ExperimentalPanel.Visibility = category == "实验性" ? Visibility.Visible : Visibility.Collapsed;
                OtherPanel.Visibility = category == "其他" ? Visibility.Visible : Visibility.Collapsed;
                InstancePanel.Visibility = category == "实例信息" ? Visibility.Visible : Visibility.Collapsed;

                if (category == "实例信息") LoadInstanceInfo();
            }
        }

        /// <summary>设置页的「实例信息」：读当前启动实例的 JSON 与目录，画一张概览卡。</summary>
        private void LoadInstanceInfo()
        {
            var mcDir = LauncherState.CurrentMinecraftPath ?? "";
            var name = LauncherState.CurrentVersionName ?? "";

            if (string.IsNullOrEmpty(mcDir) || string.IsNullOrEmpty(name))
            {
                InstanceHintText.Text = "当前没有选中的实例，去「启动」页选一个版本。";
                InstIdText.Text = "-";
                InstGameVersionText.Text = "-";
                InstLoaderText.Text = "-";
                InstJavaText.Text = "-";
                InstModsText.Text = "0";
                InstSavesText.Text = "0";
                InstPacksText.Text = "0";
                InstShadersText.Text = "0";
                InstPathText.Text = "-";
                return;
            }

            var info = InstanceInstallService.Inspect(mcDir, name);
            var versionDir = Path.Combine(mcDir, "versions", name);

            InstanceHintText.Text = $"当前启动实例：{name}。换加载器请到「实例管理」，别在这乱点（笑）。";

            InstIdText.Text = name;
            InstGameVersionText.Text = string.IsNullOrEmpty(info.BaseVersion) ? "-" : info.BaseVersion;
            InstLoaderText.Text = info.IsLoader
                ? (string.IsNullOrEmpty(info.LoaderVersion) ? info.Loader : $"{info.Loader} {info.LoaderVersion}")
                : "原版 (Vanilla)";
            InstJavaText.Text = info.JavaMajor > 0 ? $"Java {info.JavaMajor}" : "未指定";
            InstPathText.Text = versionDir;

            InstModsText.Text = CountInstanceItems(versionDir, mcDir, "mods", "*.jar").ToString();
            InstSavesText.Text = CountInstanceDirs(mcDir, versionDir, "saves").ToString();
            InstPacksText.Text = CountInstanceItems(versionDir, mcDir, "resourcepacks", "*").ToString();
            InstShadersText.Text = CountInstanceItems(versionDir, mcDir, "shaderpacks", "*").ToString();
        }

        /// <summary>快捷打开：按 Tag 找目录，没有的顺手建一个，别让按钮点了没反应。</summary>
        private async void OpenKnownFolder_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not string kind) return;

            var mcDir = LauncherState.CurrentMinecraftPath ?? "";
            var name = LauncherState.CurrentVersionName ?? "";

            if (string.IsNullOrEmpty(mcDir) && kind != "wmlconfig")
            {
                await new ContentDialog
                {
                    Title = "还没选 .minecraft",
                    Content = "先去「启动」页挑一个 .minecraft 文件夹。",
                    CloseButtonText = "知道了",
                    XamlRoot = this.XamlRoot
                }.ShowAsync();
                return;
            }

            var instanceDir = Path.Combine(mcDir, "versions", name);

            var target = kind switch
            {
                "minecraft" => mcDir,
                "versions" => Path.Combine(mcDir, "versions"),
                "instance" => instanceDir,
                "mods" => FirstExisting(Path.Combine(instanceDir, "mods"), Path.Combine(mcDir, "mods")),
                "saves" => FirstExisting(Path.Combine(instanceDir, "saves"), Path.Combine(mcDir, "saves")),
                "resourcepacks" => FirstExisting(Path.Combine(instanceDir, "resourcepacks"), Path.Combine(mcDir, "resourcepacks")),
                "logs" => FirstExisting(Path.Combine(instanceDir, "logs"), Path.Combine(mcDir, "logs")),
                "config" => FirstExisting(Path.Combine(instanceDir, "config"), Path.Combine(mcDir, "config")),
                "wmlconfig" => AppPaths.ConfigDir,
                _ => ""
            };

            if (string.IsNullOrEmpty(target)) return;

            try
            {
                if (!Directory.Exists(target)) Directory.CreateDirectory(target);
                Process.Start(new ProcessStartInfo { FileName = target, UseShellExecute = true });
            }
            catch { }
        }

        /// <summary>版本隔离目录优先，没有再落到 .minecraft 根。</summary>
        private static string FirstExisting(string isolated, string fallback)
            => Directory.Exists(isolated) ? isolated : fallback;

        private static int CountInstanceItems(string versionDir, string mcDir, string sub, string pattern)
        {
            try
            {
                var dir = Path.Combine(versionDir, sub);
                if (!Directory.Exists(dir)) dir = Path.Combine(mcDir, sub);
                if (!Directory.Exists(dir)) return 0;

                return Directory.GetFiles(dir, pattern, SearchOption.TopDirectoryOnly)
                    .Count(f => !f.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) &&
                                !f.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase));
            }
            catch { return 0; }
        }

        private static int CountInstanceDirs(string mcDir, string versionDir, string sub)
        {
            try
            {
                var dir = Path.Combine(versionDir, sub);
                if (!Directory.Exists(dir)) dir = Path.Combine(mcDir, sub);
                if (!Directory.Exists(dir)) return 0;

                return Directory.GetDirectories(dir).Length;
            }
            catch { return 0; }
        }

        private void LoadConfigToUI()
        {
            _isUpdatingMemoryUI = true;

            // --- 启动面板 ---
            IsolationComboBox.SelectedIndex = _config.IsolationMode;
            LauncherVisibilityComboBox.SelectedIndex = _config.LauncherVisibility;
            ProcessPriorityComboBox.SelectedIndex = _config.ProcessPriority;
            WindowSizeComboBox.SelectedIndex = _config.WindowSize;
            if (_config.AutoMemory) AutoMemoryRadio.IsChecked = true; else CustomMemoryRadio.IsChecked = true;
            MemorySlider.Value = _config.MaxRamMb;
            MemorySlider.IsEnabled = !_config.AutoMemory;
            MemorySliderText.Text = $"{_config.MaxRamMb} MB";
            UpdateMemoryBars();
            JvmArgsTextBox.Text = _config.JvmArgs;
            GameArgsTextBox.Text = _config.GameArgs;
            PreLaunchCommandTextBox.Text = _config.PreLaunchCommand;
            MemoryAlgorithmComboBox.SelectedIndex = _config.MemoryAlgorithm;
            DisableLaunchWrapperCheckBox.IsChecked = _config.DisableJavaLaunchWrapper;
            DisableUnsafeAgentCheckBox.IsChecked = _config.DisableLWJGLUnsafeAgent;
            UseHighPerformanceGpuCheckBox.IsChecked = _config.UseHighPerformanceGpu;
            RefreshJavaList();

            // --- 更新面板 ---
            EnableAutoUpdateToggle.IsOn = _config.LauncherSystemUpdate == 1;
            UpdateChannelComboBox.SelectedIndex = _config.UpdateChannel;

            // --- 其他面板 ---
            FileSourceComboBox.SelectedIndex = _config.FileDownloadSource;
            VersionListSourceComboBox.SelectedIndex = _config.VersionListSource;
            CommunitySourceComboBox.SelectedIndex = _config.CommunitySource;
            FileNameFormatComboBox.SelectedIndex = _config.FileNameFormat;
            ModManageStyleComboBox.SelectedIndex = _config.ModManageStyle;
            // --- 个性化面板 ---
            AppThemeComboBox.SelectedIndex = Math.Clamp(_config.AppTheme, 0, 2);
            ThemeColorComboBox.Items.Clear();
            foreach (var name in MainWindow.ThemeColorNames) ThemeColorComboBox.Items.Add(name);
            ThemeColorComboBox.SelectedIndex = Math.Clamp(_config.ThemeColorIndex, 0, MainWindow.ThemeColorNames.Length - 1);
            BackgroundOpacitySlider.Value = _config.BackgroundImageOpacity <= 0 ? 0.45 : _config.BackgroundImageOpacity;
            UpdateThemePreview();
            RefreshBackgroundPreview();

            // --- 实验性面板 ---
            ExperimentalMsAuthToggle.IsOn = _config.ExperimentalMsAuth;
            ExperimentalMsAuthInfoBar.IsOpen = false;

            ShowReleaseUpdateCheckBox.IsChecked = _config.ShowReleaseUpdate;
            ShowSnapshotUpdateCheckBox.IsChecked = _config.ShowSnapshotUpdate;
            AutoSetChineseCheckBox.IsChecked = _config.AutoSetChinese;
            LauncherAnnouncementComboBox.SelectedIndex = (_config.LauncherSystemPosts == 1) ? 1 : 0;
            CacheFolderTextBox.Text = _config.CacheFolder;
            AllowAnonDataCheckBox.IsChecked = _config.AllowAnonData;

            _isUpdatingMemoryUI = false;

            // 离线皮肤
            try
            {
                OfflineSkinModelCombo.SelectedIndex = _config.OfflineSkinSlim ? 1 : 0;
                RefreshOfflineSkinPreview();
            }
            catch { }
        }

        private void SaveConfig()
        {
            if (!_isLoaded) return;

            // 自动内存：把实时算出来的值写进配置，MainWindow 启动时拿到的就是对的
            if (_config.AutoMemory)
            {
                double total = MemoryAllocator.GetTotalPhysicalMemoryGB();
                double avail = MemoryAllocator.GetAvailablePhysicalMemoryGB();
                double used = Math.Max(0, total - avail);
                double allocated = Math.Clamp(total - 1.0 - used, 1.0, 8.0);
                _config.MaxRamMb = Math.Clamp((int)(Math.Round(allocated * 1024 / 512.0) * 512), 1024, 8192);
            }

            _config.AutoIsolation = _config.IsolationMode == 1;
            _config.VersionIsolation = _config.IsolationMode == 0;
            ConfigService.Save(_config);
            LauncherState.JavaPath = _config.JavaPath;
            LauncherState.MaxRamMb = _config.MaxRamMb;
            LauncherState.AutoMemory = _config.AutoMemory;
            LauncherState.AutoIsolation = _config.AutoIsolation;
            LauncherState.VersionIsolation = _config.VersionIsolation;
        }

        private void UpdateMemoryBars()
        {
            if (_isUpdatingMemoryUI) return;

            double totalGb = MemoryAllocator.GetTotalPhysicalMemoryGB();
            double availGb = MemoryAllocator.GetAvailablePhysicalMemoryGB();
            double usedGb = totalGb - availGb;
            if (usedGb < 0) usedGb = 0;

            double allocatedGb;
            if (_config.AutoMemory)
            {
                allocatedGb = totalGb - 1.0 - usedGb;
                if (allocatedGb < 1.0) allocatedGb = 1.0;
                if (allocatedGb > 8.0) allocatedGb = 8.0;
                MemorySliderText.Text = $"{(int)(allocatedGb * 1024)} MB (自动)";
            }
            else
            {
                allocatedGb = _config.MaxRamMb / 1024.0;
            }

            UsedMemoryText.Text = $"{usedGb:F1} GB / {totalGb:F1} GB";
            AllocatedMemoryText.Text = $"{allocatedGb:F1} GB";

            double totalWidth = 600;
            double usedRatio = usedGb / totalGb;
            double allocRatio = allocatedGb / totalGb;

            UsedMemoryBar.Width = Math.Max(0, Math.Min(totalWidth, usedRatio * totalWidth));
            AllocatedMemoryBar.Margin = new Thickness(UsedMemoryBar.Width, 0, 0, 0);
            AllocatedMemoryBar.Width = Math.Max(0, Math.Min(totalWidth - UsedMemoryBar.Width, allocRatio * totalWidth));
        }

        private void RefreshJavaList()
        {
            _javaList = JavaFinder.FindAllJavas();
            JavaListComboBox.Items.Clear();
            JavaListComboBox.Items.Add(new ComboBoxItem { Content = "让 WML 自动选择合适的 Java", Tag = "auto" });
            if (_javaList.Count == 0)
            {
                JavaListComboBox.Items.Add(new ComboBoxItem { Content = "未找到 Java，请前往下载", Tag = "none" });
                JavaListComboBox.SelectedIndex = 1;
            }
            else
            {
                foreach (var java in _javaList)
                {
                    int ver = JavaFinder.GetJavaMajorVersion(java);
                    JavaListComboBox.Items.Add(new ComboBoxItem { Content = $"Java {ver} - {java}", Tag = java });
                }
                if (string.IsNullOrEmpty(_config.JavaPath)) JavaListComboBox.SelectedIndex = 0;
                else
                {
                    int index = _javaList.FindIndex(j => j.Equals(_config.JavaPath, StringComparison.OrdinalIgnoreCase));
                    JavaListComboBox.SelectedIndex = index >= 0 ? index + 1 : 0;
                }
            }
        }

        // ================= 更新逻辑 =================
        private async void UpdateChannelComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isLoaded) return;
            int newIndex = UpdateChannelComboBox.SelectedIndex;

            if (newIndex == 1 && _config.UpdateChannel != 1)
            {
                var warning = new ContentDialog
                {
                    Title = "⚠️ 切换到测试版",
                    Content = new TextBlock { Text = "Beta 版包含最新功能，但可能极不稳定。\n\n您确定要切换到 Beta 版通道吗？", TextWrapping = TextWrapping.Wrap },
                    PrimaryButtonText = "确定切换",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Close,
                    XamlRoot = this.XamlRoot
                };

                if (await warning.ShowAsync() != ContentDialogResult.Primary)
                {
                    UpdateChannelComboBox.SelectedIndex = _config.UpdateChannel;
                    return;
                }
            }

            _config.UpdateChannel = newIndex;
            SaveConfig();
            _ = CheckUpdateInternalAsync(false);
        }

        private void EnableAutoUpdateToggle_Toggled(object sender, RoutedEventArgs e)
        {
            if (!_isLoaded) return;
            _config.LauncherSystemUpdate = EnableAutoUpdateToggle.IsOn ? 1 : 2;
            SaveConfig();
        }

        private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
        {
            await CheckUpdateInternalAsync(true);
        }

        private async Task CheckUpdateInternalAsync(bool isManual)
        {
            CheckUpdateButton.IsEnabled = false;

            DownloadUpdateButton.Visibility = Visibility.Collapsed;
            DownloadUpdateButton.IsEnabled = true;
            DownloadUpdateButton.Content = "下载更新";
            UpdateProgressBar.Visibility = Visibility.Collapsed;
            UpdateProgressBar.Value = 0;
            _pendingUpdateUrl = "";
            _pendingUpdateTag = "";

            UpdateStatusText.Text = "正在检查更新...";
            UpdateStatusText.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.LightGray);
            ReleaseNotesScrollViewer.Visibility = Visibility.Collapsed;
            ReleaseNotesText.Text = "";
            UpdateStatusBorder.Visibility = Visibility.Visible;

            try
            {
                string currentVersion = Assembly.GetExecutingAssembly()
                    .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
                    .InformationalVersion ?? "0.2.0";

                if (currentVersion.Contains("+")) currentVersion = currentVersion.Split('+')[0];

                bool isBeta = _config.UpdateChannel == 1;
                string apiUrl = isBeta
                    ? "https://api.github.com/repos/CETROVO/WinUi3-Minecraft-Launcher/releases"
                    : "https://api.github.com/repos/CETROVO/WinUi3-Minecraft-Launcher/releases/latest";

                var res = await Http.GetStringAsync(apiUrl);
                using var doc = JsonDocument.Parse(res);

                JsonElement latestRelease = default;
                if (isBeta)
                {
                    bool found = false;
                    foreach (var release in doc.RootElement.EnumerateArray())
                    {
                        if (release.GetProperty("prerelease").GetBoolean())
                        {
                            latestRelease = release;
                            found = true;
                            break;
                        }
                    }
                    if (!found)
                    {
                        UpdateStatusText.Text = "当前通道下没有可用的 Beta 版本";
                        UpdateStatusText.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.LightGray);
                        return;
                    }
                }
                else
                {
                    latestRelease = doc.RootElement;
                }

                string latestTag = latestRelease.GetProperty("tag_name").GetString() ?? "";
                string releaseBody = latestRelease.GetProperty("body").GetString() ?? "暂无更新说明。";
                string downloadUrl = "";

                var assets = latestRelease.GetProperty("assets");
                foreach (var asset in assets.EnumerateArray())
                {
                    string name = asset.GetProperty("name").GetString() ?? "";
                    if (name.EndsWith(".exe"))
                    {
                        downloadUrl = asset.GetProperty("browser_download_url").GetString() ?? "";
                        break;
                    }
                }

                // 🚨 核心：版本降级拦截
                if (IsNewerVersion(latestTag, currentVersion))
                {
                    UpdateStatusText.Text = $"有可用的更新：WML {latestTag}";
                    UpdateStatusText.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Orange);
                    ReleaseNotesText.Text = releaseBody;
                    ReleaseNotesScrollViewer.Visibility = Visibility.Visible;

                    if (!string.IsNullOrEmpty(downloadUrl))
                    {
                        _pendingUpdateUrl = downloadUrl;
                        _pendingUpdateTag = latestTag;

                        if (!isManual)
                        {
                            UpdateStatusText.Text = $"发现新版本 {latestTag}，正在后台自动下载...";
                            await AutoDownloadUpdateAsync(downloadUrl, latestTag);
                        }
                        else
                        {
                            // 手动检查：不弹对话框，只在下面亮出「下载更新」按钮
                            UpdateStatusText.Text = $"发现新版本 WML {latestTag}（当前 v{currentVersion}），点“下载更新”获取安装包";
                            UpdateStatusText.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Orange);
                            DownloadUpdateButton.Visibility = Visibility.Visible;
                            DownloadUpdateButton.IsEnabled = true;
                            DownloadUpdateButton.Content = "下载更新";
                        }
                    }
                    else
                    {
                        UpdateStatusText.Text = "发现新版本，但未找到下载直链";
                        UpdateStatusText.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Red);
                    }
                }
                else
                {
                    UpdateStatusText.Text = "您当前使用的是最新版本";
                    UpdateStatusText.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.LightGreen);
                }
            }
            catch (Exception ex)
            {
                UpdateStatusText.Text = "检查更新失败，请检查网络连接或加速器状态";
                UpdateStatusText.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Red);
                System.Diagnostics.Debug.WriteLine(ex.Message);
            }
            finally
            {
                CheckUpdateButton.IsEnabled = true;
            }
        }

        private bool IsNewerVersion(string latestTag, string currentVersion)
        {
            try
            {
                string cleanLatest = System.Text.RegularExpressions.Regex.Match(latestTag, @"\d+(\.\d+)*").Value;
                string cleanCurrent = System.Text.RegularExpressions.Regex.Match(currentVersion, @"\d+(\.\d+)*").Value;

                if (Version.TryParse(cleanLatest, out var latestVer) && Version.TryParse(cleanCurrent, out var currentVer))
                {
                    return latestVer > currentVer;
                }
            }
            catch { }
            return latestTag.Replace("v", "") != currentVersion;
        }

        // 启动后的静默自动下载
        private async Task AutoDownloadUpdateAsync(string url, string version)
        {
            await DownloadUpdateAsync(url, version, false);
        }

        // 「下载更新」按钮
        private async void DownloadUpdate_Click(object sender, RoutedEventArgs e)
        {
            if (_isDownloadingUpdate) return;

            if (string.IsNullOrEmpty(_pendingUpdateUrl))
            {
                await ShowMsg("下载更新", "还没有可用的更新地址，请先点「立即检查更新」。");
                return;
            }

            await DownloadUpdateAsync(_pendingUpdateUrl, _pendingUpdateTag, true);
        }

        /// <summary>
        /// 流式下载更新包：边下边写盘、边报进度。
        /// reportProgress=false 用于启动后的静默自动下载，不动进度条。
        /// </summary>
        private async Task DownloadUpdateAsync(string url, string version, bool reportProgress)
        {
            if (_isDownloadingUpdate || string.IsNullOrEmpty(url)) return;

            _isDownloadingUpdate = true;
            string? tempFile = null;

            try
            {
                CheckUpdateButton.IsEnabled = false;
                DownloadUpdateButton.IsEnabled = false;
                DownloadUpdateButton.Content = "下载中...";

                if (reportProgress)
                {
                    UpdateProgressBar.IsIndeterminate = true;
                    UpdateProgressBar.Visibility = Visibility.Visible;
                }

                string updateDir = Path.Combine(Path.GetTempPath(), "WML-Update");
                Directory.CreateDirectory(updateDir);

                string safeVersion = string.IsNullOrEmpty(version) ? "latest" : version.Replace("/", "_").Replace("\\", "_");
                string savePath = Path.Combine(updateDir, $"WML_Setup_{safeVersion}.exe");
                tempFile = savePath + ".part";

                using (var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead))
                {
                    resp.EnsureSuccessStatusCode();
                    long total = resp.Content.Headers.ContentLength ?? -1;

                    using var src = await resp.Content.ReadAsStreamAsync();
                    using var dst = new FileStream(tempFile, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

                    byte[] buffer = new byte[81920];
                    long received = 0;
                    long lastReceived = 0;
                    long lastMs = 0;
                    var sw = Stopwatch.StartNew();
                    int read;

                    while ((read = await src.ReadAsync(buffer, 0, buffer.Length)) > 0)
                    {
                        await dst.WriteAsync(buffer, 0, read);
                        received += read;

                        long nowMs = sw.ElapsedMilliseconds;
                        if (reportProgress && nowMs - lastMs >= 400)
                        {
                            double speed = (received - lastReceived) / Math.Max(0.001, (nowMs - lastMs) / 1000.0);

                            if (total > 0)
                            {
                                double pct = Math.Clamp(received * 100.0 / total, 0, 100);
                                UpdateProgressBar.IsIndeterminate = false;
                                UpdateProgressBar.Value = pct;
                                UpdateStatusText.Text = $"正在下载更新 {pct:F1}%（{FormatSize(received)} / {FormatSize(total)}，{FormatSize((long)speed)}/s）";
                            }
                            else
                            {
                                UpdateProgressBar.IsIndeterminate = true;
                                UpdateStatusText.Text = $"正在下载更新（已下载 {FormatSize(received)}，{FormatSize((long)speed)}/s）";
                            }

                            UpdateStatusText.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.LightGray);
                            lastMs = nowMs;
                            lastReceived = received;
                        }
                    }

                    await dst.FlushAsync();
                }

                if (File.Exists(savePath)) File.Delete(savePath);
                File.Move(tempFile!, savePath);
                tempFile = null;

                LauncherState.PendingUpdatePath = savePath;

                UpdateProgressBar.IsIndeterminate = false;
                UpdateProgressBar.Value = 100;
                if (!reportProgress) UpdateProgressBar.Visibility = Visibility.Collapsed;

                UpdateStatusText.Text = $"新版本 {version} 已下载完成（{FormatSize(new FileInfo(savePath).Length)}），关闭启动器后会自动安装";
                UpdateStatusText.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.LightGreen);

                DownloadUpdateButton.Content = "已下载";
                DownloadUpdateButton.IsEnabled = false;
                DownloadUpdateButton.Visibility = Visibility.Visible;
            }
            catch (Exception ex)
            {
                UpdateProgressBar.Visibility = Visibility.Collapsed;
                UpdateStatusText.Text = $"下载更新失败：{ex.Message}";
                UpdateStatusText.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Red);
                DownloadUpdateButton.Content = "重试下载";
                DownloadUpdateButton.IsEnabled = true;
                DownloadUpdateButton.Visibility = Visibility.Visible;
                System.Diagnostics.Debug.WriteLine(ex);
            }
            finally
            {
                if (tempFile != null && File.Exists(tempFile))
                {
                    try { File.Delete(tempFile); } catch { }
                }

                CheckUpdateButton.IsEnabled = true;
                _isDownloadingUpdate = false;
            }
        }

        private static string FormatSize(long bytes)
        {
            if (bytes < 1024) return $"{bytes} B";
            if (bytes < 1024L * 1024L) return $"{bytes / 1024.0:F1} KB";
            return $"{bytes / (1024.0 * 1024.0):F1} MB";
        }

        private async Task ShowMsg(string title, string content)
        {
            var dialog = new ContentDialog { Title = title, Content = new TextBlock { Text = content, TextWrapping = TextWrapping.Wrap }, CloseButtonText = "确定", XamlRoot = this.XamlRoot };
            try { await dialog.ShowAsync(); } catch { }
        }

        // ================= 个性化 =================
        private static string BackgroundDir => AppPaths.ConfigDir;
        private static string BackgroundPath => AppPaths.BackgroundPath;

        private void AppThemeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isLoaded || AppThemeComboBox.SelectedIndex < 0) return;

            _config.AppTheme = Math.Clamp(AppThemeComboBox.SelectedIndex, 0, 2);
            SaveConfig();
            (App.MainWindow as MainWindow)?.ApplyAppTheme();
        }

        private void ThemeColorComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isLoaded) return;

            _config.ThemeColorIndex = ThemeColorComboBox.SelectedIndex;
            SaveConfig();
            UpdateThemePreview();
            (App.MainWindow as MainWindow)?.ApplyPersonalization();
        }

        private void UpdateThemePreview()
        {
            int idx = Math.Clamp(_config.ThemeColorIndex, 0, MainWindow.ThemeColorNames.Length - 1);
            var c = MainWindow.GetThemeColor(idx);

            ThemePreviewBorder.Background = new SolidColorBrush(Color.FromArgb(0x33, c.R, c.G, c.B));
            ThemePreviewText.Text = $"标题栏预览 · {MainWindow.ThemeColorNames[idx]}";
        }

        private void BackgroundOpacitySlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
        {
            if (!_isLoaded) return;

            _config.BackgroundImageOpacity = e.NewValue;
            SaveConfig();

            // 预览框跟着不透明度一起变，免得调完还得回主界面看效果
            BackgroundPreviewImage.Opacity = e.NewValue;

            if (!string.IsNullOrEmpty(_config.BackgroundImagePath))
                (App.MainWindow as MainWindow)?.ApplyBackgroundImage(_config.BackgroundImagePath, _config.BackgroundImageOpacity);
        }

        private async void ImportBackground_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var picker = new FileOpenPicker
                {
                    ViewMode = PickerViewMode.Thumbnail,
                    SuggestedStartLocation = PickerLocationId.PicturesLibrary
                };
                foreach (var ext in new[] { ".png", ".jpg", ".jpeg", ".bmp", ".webp", ".tif", ".tiff" })
                    picker.FileTypeFilter.Add(ext);

                if (App.MainWindow is not Window win) return;
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(win));

                var file = await picker.PickSingleFileAsync();
                if (file == null) return;

                ImportBackgroundButton.IsEnabled = false;
                ImportBackgroundButton.Content = "正在裁剪...";

                var saved = await CropAndSaveBackgroundAsync(file);
                if (!string.IsNullOrEmpty(saved))
                {
                    _config.BackgroundImagePath = saved;
                    if (_config.BackgroundImageOpacity <= 0) _config.BackgroundImageOpacity = 0.45;
                    BackgroundOpacitySlider.Value = _config.BackgroundImageOpacity;
                    SaveConfig();
                    RefreshBackgroundPreview();
                    (App.MainWindow as MainWindow)?.ApplyBackgroundImage(saved, _config.BackgroundImageOpacity);
                }
            }
            catch (Exception ex)
            {
                await ShowMsg("导入背景失败", ex.Message);
            }
            finally
            {
                ImportBackgroundButton.Content = "导入背景图片";
                ImportBackgroundButton.IsEnabled = true;
            }
        }

        private void ClearBackground_Click(object sender, RoutedEventArgs e)
        {
            _config.BackgroundImagePath = "";
            SaveConfig();
            RefreshBackgroundPreview();
            (App.MainWindow as MainWindow)?.ApplyBackgroundImage(null, _config.BackgroundImageOpacity);

            try { if (File.Exists(BackgroundPath)) File.Delete(BackgroundPath); } catch { }
        }

        private void RefreshBackgroundPreview()
        {
            var path = _config.BackgroundImagePath;
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                BackgroundPreviewImage.Source = LoadBitmap(path);
                BackgroundPreviewImage.Opacity = _config.BackgroundImageOpacity;
                BackgroundPreviewImage.Visibility = Visibility.Visible;
                BackgroundPreviewHint.Visibility = Visibility.Collapsed;

                // 预览框按窗口比例伸缩，图片用 Uniform 完整显示，不再二次裁剪
                double aspect = 16.0 / 9.0;
                if (App.MainWindow is MainWindow mw && mw.Content is FrameworkElement fe
                    && fe.ActualWidth > 200 && fe.ActualHeight > 200)
                {
                    aspect = fe.ActualWidth / fe.ActualHeight;
                }

                BackgroundPreviewBorder.Width = 520;
                BackgroundPreviewBorder.Height = Math.Clamp(520 / aspect, 150, 380);
            }
            else
            {
                BackgroundPreviewImage.Source = null;
                BackgroundPreviewImage.Visibility = Visibility.Collapsed;
                BackgroundPreviewHint.Visibility = Visibility.Visible;
                BackgroundPreviewBorder.Width = 520;
                BackgroundPreviewBorder.Height = 220;
            }
        }

        private static BitmapImage LoadBitmap(string path)
        {
            var bmp = new BitmapImage();
            using var fs = File.OpenRead(path);
            bmp.SetSource(fs.AsRandomAccessStream());
            return bmp;
        }

        /// <summary>
        /// 按当前窗口比例居中裁剪 + 缩放到 1080p 级别，输出到「系统盘\WML\WML\background.jpg」
        /// </summary>
        private async Task<string?> CropAndSaveBackgroundAsync(StorageFile file)
        {
            double aspect = 16.0 / 9.0;
            if (App.MainWindow is MainWindow mw && mw.Content is FrameworkElement fe
                && fe.ActualWidth > 200 && fe.ActualHeight > 200)
            {
                aspect = fe.ActualWidth / fe.ActualHeight;
            }

            int outHeight = 1080;
            int outWidth = (int)Math.Round(outHeight * aspect);
            if (outWidth > 2560)
            {
                outWidth = 2560;
                outHeight = (int)Math.Round(outWidth / aspect);
            }

            using var src = await file.OpenAsync(FileAccessMode.Read);
            var decoder = await BitmapDecoder.CreateAsync(src);

            double imgW = decoder.PixelWidth;
            double imgH = decoder.PixelHeight;
            double cropW, cropH;
            if (imgW / imgH > aspect) { cropH = imgH; cropW = imgH * aspect; }
            else { cropW = imgW; cropH = imgW / aspect; }

            uint cropX = (uint)Math.Max(0, Math.Round((imgW - cropW) / 2));
            uint cropY = (uint)Math.Max(0, Math.Round((imgH - cropH) / 2));
            uint cropWidth = (uint)Math.Max(2, Math.Round(Math.Min(cropW, imgW - cropX)));
            uint cropHeight = (uint)Math.Max(2, Math.Round(Math.Min(cropH, imgH - cropY)));

            // 第一步：只裁剪、不在这里缩放。
            // Bounds 与 ScaledWidth 同时塞进 BitmapTransform 会触发 WIC 的
            // WINCODEC_ERR_INSUFFICIENTBUFFER (0x88982F8C)，这正是导入失败的根因。
            var cropTransform = new BitmapTransform
            {
                Bounds = new BitmapBounds { X = cropX, Y = cropY, Width = cropWidth, Height = cropHeight }
            };

            var pixels = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                cropTransform,
                ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.DoNotColorManage);

            var data = pixels.DetachPixelData();

            // 保险：有的解码器会带行对齐填充，SetPixelData 要求严格等于 宽×高×4
            long expected = (long)cropWidth * cropHeight * 4;
            if (data.Length < expected)
                throw new Exception($"裁剪结果像素数据不足：{data.Length} 字节，期望 {expected} 字节");
            if (data.Length > expected)
                Array.Resize(ref data, (int)expected);

            Directory.CreateDirectory(BackgroundDir);
            var folder = await StorageFolder.GetFolderFromPathAsync(BackgroundDir);
            var outFile = await folder.CreateFileAsync("background.jpg", CreationCollisionOption.ReplaceExisting);

            using var dst = await outFile.OpenAsync(FileAccessMode.ReadWrite);
            dst.Size = 0;

            // 第二步：交给编码器缩放，缩到 1080p 级别
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, dst);
            encoder.BitmapTransform.InterpolationMode = BitmapInterpolationMode.Fant;
            encoder.BitmapTransform.ScaledWidth = (uint)outWidth;
            encoder.BitmapTransform.ScaledHeight = (uint)outHeight;
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                cropWidth, cropHeight, 96, 96, data);
            await encoder.FlushAsync();

            return outFile.Path;
        }

        // ================= 其他原有事件 =================
        private void RefreshJavaList_Click(object sender, RoutedEventArgs e) => RefreshJavaList();
        private void IsolationComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) { _config.IsolationMode = IsolationComboBox.SelectedIndex; SaveConfig(); }
        private void LauncherVisibilityComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) { _config.LauncherVisibility = LauncherVisibilityComboBox.SelectedIndex; SaveConfig(); }
        private void ProcessPriorityComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) { _config.ProcessPriority = ProcessPriorityComboBox.SelectedIndex; SaveConfig(); }
        private void WindowSizeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) { _config.WindowSize = WindowSizeComboBox.SelectedIndex; SaveConfig(); }
        private void MemoryMode_Checked(object sender, RoutedEventArgs e) { if (!_isLoaded) return; _config.AutoMemory = AutoMemoryRadio.IsChecked == true; MemorySlider.IsEnabled = !_config.AutoMemory; if (!_config.AutoMemory) MemorySliderText.Text = $"{_config.MaxRamMb} MB"; UpdateMemoryBars(); SaveConfig(); }
        private void MemorySlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e) { if (!_isLoaded || _isUpdatingMemoryUI) return; _config.MaxRamMb = (int)e.NewValue; MemorySliderText.Text = $"{_config.MaxRamMb} MB"; UpdateMemoryBars(); SaveConfig(); }
        private void JvmArgsTextBox_TextChanged(object sender, TextChangedEventArgs e) { _config.JvmArgs = JvmArgsTextBox.Text; SaveConfig(); }
        private void GameArgsTextBox_TextChanged(object sender, TextChangedEventArgs e) { _config.GameArgs = GameArgsTextBox.Text; SaveConfig(); }
        private void PreLaunchCommandTextBox_TextChanged(object sender, TextChangedEventArgs e) { _config.PreLaunchCommand = PreLaunchCommandTextBox.Text; SaveConfig(); }
        private void JavaListComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) { if (!_isLoaded) return; if (JavaListComboBox.SelectedItem is ComboBoxItem item && item.Tag is string tag) { _config.JavaPath = (tag == "auto" || tag == "none") ? null : tag; SaveConfig(); } }
        private void MemoryAlgorithmComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) { _config.MemoryAlgorithm = MemoryAlgorithmComboBox.SelectedIndex; SaveConfig(); }
        private void DisableLaunchWrapperCheckBox_Changed(object sender, RoutedEventArgs e) { _config.DisableJavaLaunchWrapper = DisableLaunchWrapperCheckBox.IsChecked == true; SaveConfig(); }
        private void DisableUnsafeAgentCheckBox_Changed(object sender, RoutedEventArgs e) { _config.DisableLWJGLUnsafeAgent = DisableUnsafeAgentCheckBox.IsChecked == true; SaveConfig(); }
        private void UseHighPerformanceGpuCheckBox_Changed(object sender, RoutedEventArgs e) { _config.UseHighPerformanceGpu = UseHighPerformanceGpuCheckBox.IsChecked == true; SaveConfig(); }
        private void FileSourceComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) { _config.FileDownloadSource = FileSourceComboBox.SelectedIndex; SaveConfig(); }
        private void VersionListSourceComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) { _config.VersionListSource = VersionListSourceComboBox.SelectedIndex; SaveConfig(); }
        private void CommunitySourceComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) { _config.CommunitySource = CommunitySourceComboBox.SelectedIndex; SaveConfig(); }
        private void FileNameFormatComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) { _config.FileNameFormat = FileNameFormatComboBox.SelectedIndex; SaveConfig(); }
        private void ModManageStyleComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) { _config.ModManageStyle = ModManageStyleComboBox.SelectedIndex; SaveConfig(); }
        private void ShowReleaseUpdateCheckBox_Changed(object sender, RoutedEventArgs e) { _config.ShowReleaseUpdate = ShowReleaseUpdateCheckBox.IsChecked == true; SaveConfig(); }
        private void ShowSnapshotUpdateCheckBox_Changed(object sender, RoutedEventArgs e) { _config.ShowSnapshotUpdate = ShowSnapshotUpdateCheckBox.IsChecked == true; SaveConfig(); }
        private void AutoSetChineseCheckBox_Changed(object sender, RoutedEventArgs e) { _config.AutoSetChinese = AutoSetChineseCheckBox.IsChecked == true; SaveConfig(); }
        private void LauncherAnnouncementComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e) { _config.LauncherSystemPosts = LauncherAnnouncementComboBox.SelectedIndex == 1 ? 1 : 2; SaveConfig(); }
        private void CacheFolderTextBox_TextChanged(object sender, TextChangedEventArgs e) { _config.CacheFolder = CacheFolderTextBox.Text; SaveConfig(); }
        private void AllowAnonDataCheckBox_Changed(object sender, RoutedEventArgs e) { _config.AllowAnonData = AllowAnonDataCheckBox.IsChecked == true; SaveConfig(); }
        private async void ExportSettings_Click(object sender, RoutedEventArgs e) { await ShowMsg("导出设置", "等待接入文件保存对话框逻辑..."); }
        private void ImportSettings_Click(object sender, RoutedEventArgs e) { _ = ShowMsg("导入设置", "等待接入文件读取对话框逻辑..."); }
    }
}