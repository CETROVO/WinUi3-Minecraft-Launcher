using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Windows.UI;

namespace WinUi3_Minecraft_Launcher
{
    public enum AccountType { Offline, Microsoft, ThirdParty }
    public enum DownloadSource { Auto, Official, Mirror }

    public class GameVersion : INotifyPropertyChanged
    {
        private string _displayName = string.Empty;
        private bool _isActive;
        public string Id { get; set; } = string.Empty;
        public string Path { get; set; } = string.Empty;
        public string DisplayName { get => _displayName; set { _displayName = value; OnPropertyChanged(); } }
        public bool IsActive { get => _isActive; set { _isActive = value; OnPropertyChanged(); OnPropertyChanged(nameof(ActiveVisibility)); } }
        public Visibility ActiveVisibility => IsActive ? Visibility.Visible : Visibility.Collapsed;
        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public class MinecraftFolder : INotifyPropertyChanged
    {
        private string _displayName = string.Empty;
        private bool _isActive;
        public string Path { get; set; } = string.Empty;
        public string DisplayName { get => _displayName; set { _displayName = value; OnPropertyChanged(); } }
        public bool IsActive { get => _isActive; set { _isActive = value; OnPropertyChanged(); OnPropertyChanged(nameof(ActiveVisibility)); } }
        public Visibility ActiveVisibility => IsActive ? Visibility.Visible : Visibility.Collapsed;
        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public class LaunchProgress
    {
        public string Title { get; set; } = "正在启动...";
        public string Detail { get; set; } = "";
        public double Percentage { get; set; } = 0;
        public bool IsIndeterminate { get; set; } = false;
    }

    public class FolderEntry
    {
        public string Path { get; set; } = "";
        public string DisplayName { get; set; } = "";
    }

    public class AppConfig
    {
        public List<FolderEntry> Folders { get; set; } = new();
        public string? ActiveFolderPath { get; set; }
        public string? ActiveVersionName { get; set; }

        // 启动选项
        public bool VersionIsolation { get; set; } = true;
        public bool AutoIsolation { get; set; } = true;
        public int IsolationMode { get; set; } = 0;
        public int LauncherVisibility { get; set; } = 0;
        public int ProcessPriority { get; set; } = 1;
        public int WindowSize { get; set; } = 0;

        // 内存分配
        public bool AutoMemory { get; set; } = true;
        public int MaxRamMb { get; set; } = 4096;

        // 高级选项
        public string JvmArgs { get; set; } = "-XX:-OmitStackTraceInFastThrow -Djdk.lang.Process.allowAmbiguousCommands=True -Dfml.ignoreInvalidMinecraftCertificates=True";
        public string GameArgs { get; set; } = "";
        public string PreLaunchCommand { get; set; } = "";
        public string? JavaPath { get; set; }
        public int MemoryAlgorithm { get; set; } = 0;
        public bool DisableJavaLaunchWrapper { get; set; } = false;
        public bool DisableLWJGLUnsafeAgent { get; set; } = false;
        public bool UseHighPerformanceGpu { get; set; } = true;

        // 下载设置
        public int FileDownloadSource { get; set; } = 0;
        public int VersionListSource { get; set; } = 0;

        // 社区资源设置
        public int CommunitySource { get; set; } = 0;

        // 资源面板上次的筛选（下次进页面接着用）
        public string ResourceFilterVersion { get; set; } = "全部版本";
        public string ResourceFilterLoader { get; set; } = "全部";
        public int ResourceFilterSort { get; set; } = 0;
        public int FileNameFormat { get; set; } = 0;
        public int ModManageStyle { get; set; } = 0;

        // 辅助功能
        public bool ShowReleaseUpdate { get; set; } = false;
        public bool ShowSnapshotUpdate { get; set; } = false;
        public bool AutoSetChinese { get; set; } = true;

        // 启动器设置
        public int LauncherSystemUpdate { get; set; } = 1; // 1=开启, 2=关闭
        public int UpdateChannel { get; set; } = 0; // 🚨 新增：0=正式版, 1=Beta版
        public int LauncherSystemPosts { get; set; } = 2;
        public string CacheFolder { get; set; } = "";
        public bool AllowAnonData { get; set; } = true;

        // 合规
        public bool EulaAccepted { get; set; } = false;               // 是否已同意最终用户许可协议

        // 个性化（管理 > 个性化）
        public int AppTheme { get; set; } = 0;                        // 0=跟随系统，1=浅色，2=深色
        public int ThemeColorIndex { get; set; } = 0;                 // 0=跟随系统，1~9=Windows 内置强调色
        public int UiMode { get; set; } = 0;                          // 0=经典界面，1=现代工作台
        public string BackgroundImagePath { get; set; } = "";         // 已经裁剪好的背景图
        public double BackgroundImageOpacity { get; set; } = 0.45;

        // 实验性
        public bool ExperimentalMsAuth { get; set; } = false;         // 微软正版验证（实验性），默认关闭；开启后才能用正版账户启动

        // 离线皮肤（设置 > 离线皮肤）；注册表 DisableOfflineSkin=1 时整个入口隐藏
        public string OfflineSkinPath { get; set; } = "";             // 本地皮肤 PNG 路径
        public bool OfflineSkinSlim { get; set; } = false;            // false=经典(Steve)，true=纤细(Alex)

        // 账户
        public AccountType AccountType { get; set; } = AccountType.Offline;
        public string AccountUsername { get; set; } = "Steve";
        public string AccountUuid { get; set; } = "";
        public string AccountAccessToken { get; set; } = "";
        public string AccountAuthServerUrl { get; set; } = "";

        /// <summary>微软账号的 refresh_token。存着它下次启动就能免密续登，通常 90 天有效。</summary>
        /// <remarks>多账户之后这个字段只是「当前账户的镜像」，真实数据在 Accounts 里。</remarks>
        public string AccountRefreshToken { get; set; } = "";

        // ===== 多账户（0.2.3-alpha.3 起）=====

        /// <summary>
        /// 账户列表。老版本只有上面那组 AccountType/AccountUsername/... 平铺字段，
        /// AccountStore.Load() 发现列表为空时会拿它们造出第一条，升级不丢登录态。
        /// </summary>
        public List<AccountEntry> Accounts { get; set; } = new();

        /// <summary>当前激活账户在 Accounts 里的 Id。空则自动取最近使用的那个。</summary>
        public string ActiveAccountId { get; set; } = "";
    }

    public class AppState
    {
        public int WindowWidth { get; set; } = 1450;
        public int WindowHeight { get; set; } = 850;
        public int WindowX { get; set; } = 100;
        public int WindowY { get; set; } = 100;
        public int LastSelectedPageIndex { get; set; } = 0;
    }

    public class LoaderVersion : INotifyPropertyChanged
    {
        private bool _isSelected;
        private bool _isStable;
        public string Version { get; set; } = "";
        public bool IsStable { get => _isStable; set { _isStable = value; OnPropertyChanged(); } }
        public string TypeText => IsStable ? "稳定版" : "测试版";
        public bool IsSelected { get => _isSelected; set { _isSelected = value; OnPropertyChanged(); OnPropertyChanged(nameof(SelectedVisibility)); } }
        public Visibility SelectedVisibility => IsSelected ? Visibility.Visible : Visibility.Collapsed;
        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public class LoaderItem : INotifyPropertyChanged
    {
        private string _statusText = "可以添加";
        private bool _isCompatible = true;
        private bool _isSelected = false;
        private bool _isExpanded = false;
        private Visibility _showRemoveButton = Visibility.Collapsed;
        private Visibility _showArrow = Visibility.Visible;
        public string Name { get; set; } = "";
        public string SelectedVersion { get; set; } = "";
        public ObservableCollection<LoaderVersion> Versions { get; set; } = new();
        public string StatusText { get => _statusText; set { _statusText = value; OnPropertyChanged(); } }
        public bool IsCompatible { get => _isCompatible; set { _isCompatible = value; OnPropertyChanged(); } }
        public bool IsSelected { get => _isSelected; set { _isSelected = value; OnPropertyChanged(); ShowRemoveButton = value ? Visibility.Visible : Visibility.Collapsed; ShowArrow = value ? Visibility.Collapsed : Visibility.Visible; } }
        public bool IsExpanded { get => _isExpanded; set { _isExpanded = value; OnPropertyChanged(); } }
        public Visibility ShowRemoveButton { get => _showRemoveButton; set { _showRemoveButton = value; OnPropertyChanged(); } }
        public Visibility ShowArrow { get => _showArrow; set { _showArrow = value; OnPropertyChanged(); } }
        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public class RemoteVersion
    {
        public string Id { get; set; } = "";
        public string Type { get; set; } = "";
        public string Url { get; set; } = "";
        public string ReleaseTime { get; set; } = "";
        /// <summary>
        /// 🚨 这里绝对不能写 new SolidColorBrush(...) 当默认值。
        /// 这个对象是 DownloadService 在后台线程里成批构造的，而 WinUI 的 Brush 只活在 UI 线程，
        /// 后台线程上创建不会给你「跨线程访问」的友好提示，而是直接甩
        /// COMException 0x8000FFFF「Catastrophic failure」，整个启动器当场带走。
        /// 默认 null，颜色统一由 Page2.FillVersionGroups 在 UI 线程上赋。
        /// </summary>
        public SolidColorBrush? DotColor { get; set; }

        /// <summary>列表里显示用：ISO 转本地时间，前面加「发布于」。</summary>
        public string ReleaseTimeText
        {
            get
            {
                if (string.IsNullOrWhiteSpace(ReleaseTime)) return "";
                if (DateTimeOffset.TryParse(ReleaseTime, out var dt))
                    return "发布于 " + dt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
                return "发布于 " + ReleaseTime;
            }
        }
    }

    public class ModItem : INotifyPropertyChanged
    {
        private string _updateStatus = "";
        private Visibility _updateBtnVisibility = Visibility.Collapsed;
        private string _latestVersion = "";
        public string FilePath { get; set; } = "";
        public string ModId { get; set; } = "";
        public string Name { get; set; } = "";
        public string CurrentVersion { get; set; } = "";
        public Microsoft.UI.Xaml.Media.ImageSource? ImageSource { get; set; }
        public string LatestVersion { get => _latestVersion; set { _latestVersion = value; OnPropertyChanged(); } }
        public string UpdateStatus { get => _updateStatus; set { _updateStatus = value; OnPropertyChanged(); } }
        public Visibility UpdateBtnVisibility { get => _updateBtnVisibility; set { _updateBtnVisibility = value; OnPropertyChanged(); } }
        public string LatestDownloadUrl { get; set; } = "";
        public string LatestFileName { get; set; } = "";

        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public class ModrinthProject : INotifyPropertyChanged
    {
        public string ProjectId { get; set; } = "";
        public string Title { get; set; } = "";
        public string Description { get; set; } = "";
        public string IconUrl { get; set; } = "";
        public int Downloads { get; set; }
        public string ProjectType { get; set; } = "";
        private Microsoft.UI.Xaml.Media.ImageSource? _imageSource;
        public Microsoft.UI.Xaml.Media.ImageSource? ImageSource { get => _imageSource; set { _imageSource = value; OnPropertyChanged(); } }
        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public class BoolToVisibilityConverter : Microsoft.UI.Xaml.Data.IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, string language) => (value is bool b && b) ? Visibility.Visible : Visibility.Collapsed;
        public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotImplementedException();
    }
}