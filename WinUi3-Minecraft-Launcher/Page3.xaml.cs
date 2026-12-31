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
        private string? _downloadedInstallerPath;
        private string _pendingUpdateSha256 = "";          // asset 自带 digest（sha256:xxx）
        private string _pendingUpdateSha256Url = "";       // 退路：同版本挂的 .sha256 附属文件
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
            UiModeComboBox.SelectedIndex = Math.Clamp(_config.UiMode, 0, 1);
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
            InstallNowButton.Visibility = Visibility.Collapsed;
            InstallNowButton.IsEnabled = false;
            InstallNowButton.Content = "立即安装";
            _downloadedInstallerPath = null;
            UpdateProgressBar.Visibility = Visibility.Collapsed;
            UpdateProgressBar.Value = 0;
            _pendingUpdateUrl = "";
            _pendingUpdateTag = "";
            _pendingUpdateSha256 = "";
            _pendingUpdateSha256Url = "";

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

                // 一次拉列表，而不是走 /releases/latest：
                // 仓库里只有预发布时 latest 直接 404，表现就是“永远拉不到更新”。
                const string apiUrl =
                    "https://api.github.com/repos/CETROVO/WinUi3-Minecraft-Launcher/releases?per_page=30";

                string json;
                using (var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(20)))
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, apiUrl);
                    request.Headers.CacheControl =
                        new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };

                    using var resp = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cts.Token);

                    if (!resp.IsSuccessStatusCode)
                    {
                        UpdateStatusText.Text = $"检查更新失败：GitHub 返回 {(int)resp.StatusCode} {resp.ReasonPhrase}";
                        UpdateStatusText.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Red);
                        return;
                    }

                    json = await resp.Content.ReadAsStringAsync(cts.Token);
                }

                using var doc = JsonDocument.Parse(json);

                if (doc.RootElement.ValueKind != JsonValueKind.Array)
                {
                    UpdateStatusText.Text = "检查更新失败：更新服务器返回了意料之外的内容";
                    UpdateStatusText.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Red);
                    return;
                }

                // 在当前通道里挑版本号最大的那个（不是靠接口返回顺序）
                string latestTag = "";
                JsonElement latestRelease = default;
                bool sawAnyRelease = false;

                foreach (var release in doc.RootElement.EnumerateArray())
                {
                    sawAnyRelease = true;

                    if (release.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True)
                        continue;

                    string tag = release.TryGetProperty("tag_name", out var tagProp)
                        ? (tagProp.GetString() ?? "") : "";
                    if (string.IsNullOrWhiteSpace(tag)) continue;

                    bool markedPre = release.TryGetProperty("prerelease", out var pre)
                        && pre.ValueKind == JsonValueKind.True;
                    bool looksPre = LooksPrerelease(tag);

                    // 正式通道跳过预发布；Beta 通道全收
                    if (!isBeta && (markedPre || looksPre)) continue;

                    if (string.IsNullOrEmpty(latestTag) || CompareVersion(tag, latestTag) == VersionCompare.Newer)
                    {
                        latestTag = tag;
                        latestRelease = release;
                    }
                }

                if (!sawAnyRelease)
                {
                    UpdateStatusText.Text = "更新服务器上还没有发布过任何版本";
                    UpdateStatusText.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.LightGray);
                    return;
                }

                if (string.IsNullOrEmpty(latestTag))
                {
                    UpdateStatusText.Text = isBeta
                        ? "当前通道下没有可用的 Beta 版本"
                        : "正式通道还没有发布过正式版（目前只有预发布），把通道切到 Beta 再试";
                    UpdateStatusText.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.LightGray);
                    return;
                }

                string releaseBody = latestRelease.TryGetProperty("body", out var bodyProp)
                    ? (bodyProp.GetString() ?? "暂无更新说明。") : "暂无更新说明。";

                string downloadUrl = "";
                string assetDigest = "";
                string exeName = "";
                string sidecarUrl = "";

                if (latestRelease.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
                {
                    // 第一遍：找 .exe 和它的 digest
                    foreach (var asset in assets.EnumerateArray())
                    {
                        string assetName = asset.TryGetProperty("name", out var nameProp)
                            ? (nameProp.GetString() ?? "") : "";

                        if (!assetName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;

                        string candidateUrl = asset.TryGetProperty("browser_download_url", out var urlProp)
                            ? (urlProp.GetString() ?? "") : "";

                        if (string.IsNullOrEmpty(candidateUrl)) continue;

                        downloadUrl = candidateUrl;
                        exeName = assetName;
                        assetDigest = asset.TryGetProperty("digest", out var digProp)
                            ? (digProp.GetString() ?? "") : "";
                        break;
                    }

                    // 第二遍：没有 digest 就找同名 .sha256 / SHA256SUMS 附属文件
                    if (string.IsNullOrEmpty(NormalizeSha256(assetDigest)) && !string.IsNullOrEmpty(exeName))
                    {
                        foreach (var asset in assets.EnumerateArray())
                        {
                            string assetName = asset.TryGetProperty("name", out var nameProp)
                                ? (nameProp.GetString() ?? "") : "";

                            bool isSidecar = assetName.Equals(exeName + ".sha256", StringComparison.OrdinalIgnoreCase)
                                          || assetName.Equals(exeName + ".sha256.txt", StringComparison.OrdinalIgnoreCase)
                                          || assetName.Equals("SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase);

                            if (!isSidecar) continue;

                            sidecarUrl = asset.TryGetProperty("browser_download_url", out var urlProp)
                                ? (urlProp.GetString() ?? "") : "";
                            break;
                        }
                    }
                }

                _pendingUpdateSha256 = assetDigest;
                _pendingUpdateSha256Url = sidecarUrl;

                LogService.Info($"[Update] 通道={(isBeta ? "Beta" : "Release")} 远端={latestTag} 本地={currentVersion} 校验值={(string.IsNullOrEmpty(NormalizeSha256(assetDigest)) ? (string.IsNullOrEmpty(sidecarUrl) ? "无" : "sidecar") : "digest")}");

                if (CompareVersion(latestTag, currentVersion) == VersionCompare.Newer)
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
                            UpdateStatusText.Text =
                                $"发现新版本 WML {latestTag}（当前 v{currentVersion}），点“下载更新”获取安装包";
                            UpdateStatusText.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Orange);
                            DownloadUpdateButton.Visibility = Visibility.Visible;
                            DownloadUpdateButton.IsEnabled = true;
                            DownloadUpdateButton.Content = "下载更新";
                        }
                    }
                    else
                    {
                        UpdateStatusText.Text = "发现新版本，但这个 Release 里没有挂 .exe 附件";
                        UpdateStatusText.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Red);
                    }
                }
                else
                {
                    UpdateStatusText.Text = $"已是最新版本（当前 v{currentVersion}，远端 {latestTag}）";
                    UpdateStatusText.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.LightGreen);
                }
            }
            catch (OperationCanceledException)
            {
                UpdateStatusText.Text = "检查更新超时：GitHub 直连不稳定，挂加速器或系统代理后重试";
                UpdateStatusText.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Red);
                LogService.Warn("[Update] 检查更新超时");
            }
            catch (Exception ex)
            {
                UpdateStatusText.Text = $"检查更新失败：{ex.Message}";
                UpdateStatusText.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Red);
                LogService.Warn($"[Update] 检查更新异常：{ex}");
            }
            finally
            {
                CheckUpdateButton.IsEnabled = true;
            }
        }

        // ---------------- 版本号比较（语义化版本，认后缀阶段） ----------------

        private enum VersionCompare
        {
            Older = -1,
            Same = 0,
            Newer = 1
        }

        private sealed class VersionParts
        {
            public List<int> Numbers = new();
            public int Stage = 9;   // 9 = 正式版，最高
            public int StageNum = 0;
        }

        private static readonly Dictionary<string, int> StageRanks = new(StringComparer.OrdinalIgnoreCase)
        {
            ["dev"] = 0,
            ["alpha"] = 1,
            ["a"] = 1,
            ["beta"] = 2,
            ["b"] = 2,
            ["rc"] = 3,
            ["pre"] = 4,
            ["preview"] = 4
        };

        /// <summary>
        /// 0.2.2-alpha.1 &lt; 0.2.2-alpha.2 &lt; 0.2.2-beta.1 &lt; 0.2.2-rc.1 &lt; 0.2.2 &lt; 0.2.3-alpha.1
        /// </summary>
        private static VersionCompare CompareVersion(string remote, string local)
        {
            var a = ParseVersionParts(remote);
            var b = ParseVersionParts(local);
            if (a == null || b == null) return VersionCompare.Same;

            int len = Math.Max(a.Numbers.Count, b.Numbers.Count);
            for (int i = 0; i < len; i++)
            {
                int x = i < a.Numbers.Count ? a.Numbers[i] : 0;
                int y = i < b.Numbers.Count ? b.Numbers[i] : 0;
                if (x != y) return x > y ? VersionCompare.Newer : VersionCompare.Older;
            }

            if (a.Stage != b.Stage) return a.Stage > b.Stage ? VersionCompare.Newer : VersionCompare.Older;
            if (a.StageNum != b.StageNum) return a.StageNum > b.StageNum ? VersionCompare.Newer : VersionCompare.Older;

            return VersionCompare.Same;
        }

        private static VersionParts? ParseVersionParts(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;

            string text = raw.Trim();
            if (text.StartsWith("v", StringComparison.OrdinalIgnoreCase)) text = text.Substring(1);

            int plus = text.IndexOf('+');
            if (plus >= 0) text = text.Substring(0, plus);

            string main = text;
            string? pre = null;

            int dash = text.IndexOf('-');
            if (dash >= 0)
            {
                main = text.Substring(0, dash);
                pre = text.Substring(dash + 1);
            }

            var parts = new VersionParts();

            foreach (var seg in main.Split('.', StringSplitOptions.RemoveEmptyEntries))
            {
                if (int.TryParse(seg, out var n)) parts.Numbers.Add(n);
                else { if (pre == null) pre = seg; break; }   // 0.2.2alpha 这种写法
            }

            if (parts.Numbers.Count == 0) parts.Numbers.Add(0);

            if (!string.IsNullOrEmpty(pre))
            {
                parts.Stage = 4;
                parts.StageNum = 0;

                var m = System.Text.RegularExpressions.Regex.Match(pre, @"([A-Za-z]+)\.?(\d*)");
                if (m.Success && m.Groups[1].Value.Length > 0)
                {
                    string word = m.Groups[1].Value.ToLowerInvariant();
                    if (StageRanks.TryGetValue(word, out var rank)) parts.Stage = rank;
                    if (int.TryParse(m.Groups[2].Value, out var num)) parts.StageNum = num;
                }
                else if (int.TryParse(pre, out var onlyNum))
                {
                    parts.Stage = 4;
                    parts.StageNum = onlyNum;
                }
            }

            return parts;
        }

        /// <summary>tag 里带 -xxx 就当预发布，防作者忘了勾 prerelease 标记。</summary>
        private static bool LooksPrerelease(string tag)
        {
            string t = (tag ?? "").Trim();
            if (t.StartsWith("v", StringComparison.OrdinalIgnoreCase)) t = t.Substring(1);

            int plus = t.IndexOf('+');
            if (plus >= 0) t = t.Substring(0, plus);

            return t.Contains('-');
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
        /// 立即安装已下载并通过 SHA256 校验的更新：拉起安装包并退出 WML。
        /// 清空 PendingUpdatePath，避免主窗口 Closed 时再静默拉起一次安装器。
        /// </summary>
        private async void InstallNow_Click(object sender, RoutedEventArgs e)
        {
            var path = _downloadedInstallerPath ?? LauncherState.PendingUpdatePath;

            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                UpdateStatusText.Text = "安装包不存在，请重新下载更新。";
                InstallNowButton.IsEnabled = false;
                InstallNowButton.Visibility = Visibility.Collapsed;
                return;
            }

            InstallNowButton.IsEnabled = false;
            InstallNowButton.Content = "正在启动安装…";

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c start \"\" \"{path}\" /VERYSILENT /NORESTART",
                    CreateNoWindow = true,
                    UseShellExecute = false
                });

                // 防止 Closed 事件里用 PendingUpdatePath 再启动一遍
                LauncherState.PendingUpdatePath = null;

                await Task.Delay(600);
                Microsoft.UI.Xaml.Application.Current.Exit();
            }
            catch (Exception ex)
            {
                InstallNowButton.IsEnabled = true;
                InstallNowButton.Content = "立即安装";
                UpdateStatusText.Text = $"启动安装失败：{ex.Message}";
                LogService.Warn($"[Update] 立即安装失败：{ex}");
            }
        }

        /// <summary>
        /// 流式下载更新包 → 落地前校验 SHA256 → 通过才算数。
        /// 校验值优先取 GitHub Release 附件自带的 digest，其次找同一版本挂的 .sha256 附属文件；
        /// 两者都没有时：手动模式先问一句，静默模式记日志放过（状态栏标注未校验）。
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

                // ---------- SHA256 校验 ----------
                string expectedHash = await ResolveExpectedHashAsync();
                string verifyNote;

                if (string.IsNullOrEmpty(expectedHash))
                {
                    if (reportProgress && !await ConfirmNoHashAsync())
                    {
                        UpdateProgressBar.Visibility = Visibility.Collapsed;
                        UpdateStatusText.Text = "已取消：这个版本没有提供 SHA256，无法确认安装包没被动过";
                        UpdateStatusText.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.LightGray);
                        DownloadUpdateButton.Content = "下载更新";
                        DownloadUpdateButton.IsEnabled = true;
                        DownloadUpdateButton.Visibility = Visibility.Visible;
                        return;   // finally 会把 .part 删掉
                    }

                    verifyNote = "，但该 Release 没提供 SHA256，未做校验";
                    LogService.Warn($"[Update] {version} 没有 SHA256 校验值，跳过校验");
                }
                else
                {
                    if (reportProgress)
                    {
                        UpdateStatusText.Text = "正在校验 SHA256...";
                        UpdateStatusText.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.LightGray);
                    }

                    UpdateProgressBar.IsIndeterminate = true;
                    if (reportProgress) UpdateProgressBar.Visibility = Visibility.Visible;

                    string actualHash = await ComputeSha256Async(tempFile!);

                    if (!string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException(
                            $"SHA256 校验不通过（期望 {ShortHash(expectedHash)}，实际 {ShortHash(actualHash)}），安装包已丢弃");
                    }

                    LogService.Info($"[Update] {version} SHA256 校验通过 {actualHash}");
                    verifyNote = $"（SHA256 {ShortHash(actualHash)} 校验通过）";
                }

                if (File.Exists(savePath)) File.Delete(savePath);
                File.Move(tempFile!, savePath);
                tempFile = null;

                LauncherState.PendingUpdatePath = savePath;

                UpdateProgressBar.IsIndeterminate = false;
                UpdateProgressBar.Value = 100;
                if (!reportProgress) UpdateProgressBar.Visibility = Visibility.Collapsed;

                UpdateStatusText.Text =
                    $"新版本 {version} 已下载完成{verifyNote}（{FormatSize(new FileInfo(savePath).Length)}），关闭启动器后会自动安装";
                UpdateStatusText.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.LightGreen);

                DownloadUpdateButton.Content = "已下载";
                DownloadUpdateButton.IsEnabled = false;
                DownloadUpdateButton.Visibility = Visibility.Visible;

                // 安装包就绪：亮出“立即安装”，只有此刻才可点
                _downloadedInstallerPath = savePath;
                InstallNowButton.Content = "立即安装";
                InstallNowButton.IsEnabled = true;
                InstallNowButton.Visibility = Visibility.Visible;
            }
            catch (Exception ex)
            {
                UpdateProgressBar.Visibility = Visibility.Collapsed;
                UpdateStatusText.Text = $"下载更新失败：{ex.Message}";
                UpdateStatusText.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Red);
                DownloadUpdateButton.Content = "重试下载";
                DownloadUpdateButton.IsEnabled = true;
                DownloadUpdateButton.Visibility = Visibility.Visible;
                LogService.Warn($"[Update] 下载失败：{ex}");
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

        // ---------------- SHA256 相关 ----------------

        /// <summary>拿到期望的 SHA256：release 附件 digest 优先，其次 .sha256 附属文件。</summary>
        private async Task<string> ResolveExpectedHashAsync()
        {
            string hash = NormalizeSha256(_pendingUpdateSha256);
            if (!string.IsNullOrEmpty(hash)) return hash;

            if (string.IsNullOrEmpty(_pendingUpdateSha256Url)) return "";

            try
            {
                string text = await Http.GetStringAsync(_pendingUpdateSha256Url);
                var m = System.Text.RegularExpressions.Regex.Match(text, "[0-9a-fA-F]{64}");
                if (m.Success)
                {
                    LogService.Info("[Update] 校验值取自 .sha256 附属文件");
                    return m.Value.ToLowerInvariant();
                }

                LogService.Warn("[Update] .sha256 文件里没找到 64 位哈希");
            }
            catch (Exception ex)
            {
                LogService.Warn($"[Update] 拉取 .sha256 失败：{ex.Message}");
            }

            return "";
        }

        private static async Task<string> ComputeSha256Async(string path)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
            using var sha = System.Security.Cryptography.SHA256.Create();
            byte[] hash = await sha.ComputeHashAsync(fs);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        private static string NormalizeSha256(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";

            string t = raw.Trim();

            if (t.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                t = t.Substring("sha256:".Length);

            t = t.Trim().ToLowerInvariant();

            return t.Length == 64 && t.All(Uri.IsHexDigit) ? t : "";
        }

        private static string ShortHash(string hash)
            => string.IsNullOrEmpty(hash) || hash.Length < 12 ? hash : hash.Substring(0, 12) + "…";

        private async Task<bool> ConfirmNoHashAsync()
        {
            var dialog = new ContentDialog
            {
                Title = "这个版本没有提供 SHA256",
                Content = new TextBlock
                {
                    Text = "GitHub 上既没有附件 digest，也没有 .sha256 文件，下载的安装包无法验证完整性（不排除被中间人替换或镜像篡改）。仍然继续使用吗？",
                    TextWrapping = TextWrapping.Wrap
                },
                PrimaryButtonText = "仍然使用",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = this.XamlRoot
            };

            try { return await dialog.ShowAsync() == ContentDialogResult.Primary; }
            catch { return false; }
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

        private void UiModeComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_isLoaded || UiModeComboBox.SelectedIndex < 0) return;

            _config.UiMode = Math.Clamp(UiModeComboBox.SelectedIndex, 0, 1);
            SaveConfig();
            (App.MainWindow as MainWindow)?.ApplyUiMode(_config.UiMode);
        }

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