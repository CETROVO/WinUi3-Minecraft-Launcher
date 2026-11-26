using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System;
using System.Diagnostics;
using System.IO;
using Windows.UI;

namespace WinUi3_Minecraft_Launcher
{
    public sealed partial class Page6 : Page
    {
        private static readonly SolidColorBrush NavSelectedBrush = new(Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF));
        private static readonly SolidColorBrush NavNormalBrush = new(Colors.Transparent);

        public Page6()
        {
            this.InitializeComponent();
            this.Loaded += Page6_Loaded;
        }

        private void Page6_Loaded(object sender, RoutedEventArgs e)
        {
            // 隐藏功能：只有 HKLM\SOFTWARE\WML 里 DisableNewMorePage = 1 才出现左侧导航 + 百宝箱
            bool showRail = FeatureFlags.DisableNewMorePage;

            MoreNavRail.Visibility = showRail ? Visibility.Visible : Visibility.Collapsed;

            if (!showRail)
            {
                TreasurePanel.Visibility = Visibility.Collapsed;
                MoreContentScroll.Visibility = Visibility.Visible;
                return;
            }

            ShowMoreContent();
        }

        private void MoreNavItem_Click(object sender, RoutedEventArgs e) => ShowMoreContent();

        private void TreasureNavItem_Click(object sender, RoutedEventArgs e) => ShowTreasure();

        private void ShowMoreContent()
        {
            MoreContentScroll.Visibility = Visibility.Visible;
            TreasurePanel.Visibility = Visibility.Collapsed;

            MoreNavItem.Background = NavSelectedBrush;
            TreasureNavItem.Background = NavNormalBrush;
        }

        private void ShowTreasure()
        {
            MoreContentScroll.Visibility = Visibility.Collapsed;
            TreasurePanel.Visibility = Visibility.Visible;

            MoreNavItem.Background = NavNormalBrush;
            TreasureNavItem.Background = NavSelectedBrush;

            RefreshFlags();
        }

        private void RefreshFlags()
        {
            FlagStatusText.Text = $"HKLM\\{FeatureFlags.RegistryPath}\n\n{FeatureFlags.Snapshot()}";
        }

        private void ReloadFlags_Click(object sender, RoutedEventArgs e) => RefreshFlags();

        private void OpenRegistry_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo { FileName = "regedit.exe", UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"打开注册表失败: {ex.Message}");
            }
        }

        private void OpenWmlDir_Click(object sender, RoutedEventArgs e)
            => OpenFolder(AppPaths.Root);

        private void OpenMcDir_Click(object sender, RoutedEventArgs e)
        {
            string? dir = LauncherState.CurrentMinecraftPath;

            if (string.IsNullOrWhiteSpace(dir))
            {
                try { dir = ConfigService.Load().ActiveFolderPath; } catch { }
            }

            if (string.IsNullOrWhiteSpace(dir))
                dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".minecraft");

            OpenFolder(dir);
        }

        private void OpenUpdateCache_Click(object sender, RoutedEventArgs e)
            => OpenFolder(Path.Combine(Path.GetTempPath(), "WML-Update"));

        private void OpenFolder(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;

            try
            {
                Directory.CreateDirectory(path);
                Process.Start(new ProcessStartInfo
                {
                    FileName = path,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"打开目录失败: {ex.Message}");
            }
        }

        private void OpenUrl_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string url)
            {
                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = url,
                        UseShellExecute = true
                    });
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"打开链接失败: {ex.Message}");
                }
            }
        }
    }
}
