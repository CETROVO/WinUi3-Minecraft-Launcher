using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace WinUi3_Minecraft_Launcher
{
    /// <summary>实例列表里的一行。</summary>
    public sealed class InstanceRow
    {
        public string Name { get; set; } = "";
        public string Subtitle { get; set; } = "";
        public string Loader { get; set; } = "原版";
        public string LoaderVersion { get; set; } = "";
        public string BaseVersion { get; set; } = "";
        public string Dir { get; set; } = "";
        public int ModCount { get; set; }

        public string LoaderDisplay => string.IsNullOrEmpty(LoaderVersion) ? Loader : $"{Loader} {LoaderVersion}";
    }

    public sealed partial class Page11 : Page
    {
        private readonly ObservableCollection<InstanceRow> _instances = new();
        private string _mcDir = "";

        public Page11()
        {
            this.InitializeComponent();
            InstanceList.ItemsSource = _instances;
        }

        // ================= 导入本地 .mrpack =================

        private async void ImportModpack_Click(object sender, RoutedEventArgs e)
        {
            var mcDir = LauncherState.CurrentMinecraftPath ?? ConfigService.Load().ActiveFolderPath ?? "";
            if (string.IsNullOrEmpty(mcDir))
            {
                await ShowAsync("提示", "请先在「启动」页选择一个 .minecraft 文件夹。");
                return;
            }

            var picker = new Windows.Storage.Pickers.FileOpenPicker
            {
                SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.Downloads
            };
            picker.FileTypeFilter.Add(".mrpack");
            picker.FileTypeFilter.Add(".zip");

            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);

            var file = await picker.PickSingleFileAsync();
            if (file == null) return;

            ModpackIndex index;
            try
            {
                index = await ModpackInstallService.ParseAsync(file.Path);
            }
            catch (Exception ex)
            {
                await ShowAsync("无法读取整合包", ex.Message);
                return;
            }

            var baseName = ModpackInstallService.SuggestName(index.Name, index.VersionId);
            var name = baseName;
            var suffix = 2;
            while (Directory.Exists(Path.Combine(mcDir, "versions", name)))
                name = $"{baseName}-{suffix++}";

            var confirm = await ShowAsync("导入整合包",
                $"整合包：{file.Name}\n\n" +
                $"名称：{index.Name}\n" +
                $"Minecraft：{index.McVersion}\n" +
                $"加载器：{index.LoaderDisplay}\n" +
                $"文件数：{index.Files.Count}\n\n" +
                $"将安装为新实例：{name}",
                true);

            if (confirm != ContentDialogResult.Primary) return;

            DownloadCenter.Begin(name);
            Frame?.Navigate(typeof(Page8));

            try
            {
                var progress = new Progress<ModpackProgress>(p => DownloadCenter.Report(p.Status, null, p.Percent));

                await ModpackInstallService.InstallAsync(file.Path, name, mcDir, progress, DownloadCenter.Token);
                DownloadCenter.Complete($"整合包 {name} 导入完成");
            }
            catch (OperationCanceledException)
            {
                DownloadCenter.Fail("已取消导入");
            }
            catch (Exception ex)
            {
                DownloadCenter.Fail("导入失败：" + ex.Message);
            }
        }

        private async Task<ContentDialogResult> ShowAsync(string title, string message, bool confirm = false)
        {
            if (this.XamlRoot == null) return ContentDialogResult.None;

            var dialog = new ContentDialog
            {
                Title = title,
                Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                CloseButtonText = confirm ? "取消" : "知道了",
                XamlRoot = this.XamlRoot
            };

            if (confirm) dialog.PrimaryButtonText = "开始导入";

            return await dialog.ShowAsync();
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            LoadInstances();
        }

        private void LoadInstances()
        {
            _instances.Clear();
            _mcDir = LauncherState.CurrentMinecraftPath ?? "";

            var selectedName = LauncherState.CurrentVersionName ?? "";

            if (string.IsNullOrEmpty(_mcDir) || !Directory.Exists(Path.Combine(_mcDir, "versions")))
            {
                EmptyListHint.Visibility = Visibility.Visible;
                EmptyListHint.Text = string.IsNullOrEmpty(_mcDir)
                    ? "还没选 .minecraft 文件夹，去「启动」页挑一个。"
                    : "这个 .minecraft 里还没有 versions 目录。";
                return;
            }

            EmptyListHint.Visibility = Visibility.Collapsed;

            try
            {
                foreach (var dir in Directory.GetDirectories(Path.Combine(_mcDir, "versions")))
                {
                    var name = Path.GetFileName(dir);

                    // 没有同名 JSON 的残缺目录不列出来，免得点了报错
                    if (!File.Exists(Path.Combine(dir, name + ".json"))) continue;

                    var info = InstanceInstallService.Inspect(_mcDir, name);
                    if (!info.Exists) continue;

                    _instances.Add(new InstanceRow
                    {
                        Name = name,
                        Subtitle = $"{(string.IsNullOrEmpty(info.BaseVersion) ? "未知版本" : info.BaseVersion)} · {CountMods(dir)} 个模组",
                        Loader = info.IsLoader ? info.Loader : "原版",
                        LoaderVersion = info.LoaderVersion,
                        BaseVersion = info.BaseVersion,
                        Dir = dir,
                        ModCount = CountMods(dir)
                    });
                }
            }
            catch (Exception ex)
            {
                EmptyListHint.Visibility = Visibility.Visible;
                EmptyListHint.Text = "读 versions 目录失败：" + ex.Message;
                return;
            }

            // 当前实例排最前，其余按名字倒序（新版一般在新版本号上）
            var ordered = _instances
                .OrderByDescending(x => string.Equals(x.Name, selectedName, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(x => x.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            _instances.Clear();
            foreach (var item in ordered) _instances.Add(item);

            DetailPanel.Visibility = Visibility.Collapsed;
            EmptyHint.Visibility = Visibility.Visible;

            if (_instances.Count == 0)
            {
                EmptyListHint.Visibility = Visibility.Visible;
                EmptyListHint.Text = "versions 里一个完整实例都没有。";
            }
        }

        private static int CountMods(string versionDir)
        {
            try
            {
                var modsDir = Path.Combine(versionDir, "mods");
                if (!Directory.Exists(modsDir)) return 0;
                return Directory.GetFiles(modsDir, "*.jar").Length;
            }
            catch { return 0; }
        }

        /// <summary>返回上一级：有栈就退栈，没有就回启动页，别让用户卡在这。</summary>
        private void Back_Click(object sender, RoutedEventArgs e)
        {
            if (Frame != null && Frame.CanGoBack)
            {
                Frame.GoBack();
                return;
            }

            Frame?.Navigate(typeof(Page1));
        }

        private void Refresh_Click(object sender, RoutedEventArgs e) => LoadInstances();

        private void InstanceList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (InstanceList.SelectedItem is not InstanceRow row) return;

            EmptyHint.Visibility = Visibility.Collapsed;
            DetailPanel.Visibility = Visibility.Visible;

            DetailNameText.Text = row.Name;
            DetailSubtitleText.Text = string.Equals(row.Name, LauncherState.CurrentVersionName, StringComparison.OrdinalIgnoreCase)
                ? "当前启动的实例"
                : "未设为当前版本";
            DetailBaseText.Text = string.IsNullOrEmpty(row.BaseVersion) ? "-" : row.BaseVersion;
            DetailLoaderText.Text = row.LoaderDisplay;
            DetailModsText.Text = row.ModCount.ToString();
            DetailPathText.Text = row.Dir;

            DetailTipText.Text = row.Loader == "原版"
                ? "这是纯原版实例。想上 Fabric / Forge 之类的，点「修改安装」原地加，不用重装。"
                : $"当前是 {row.LoaderDisplay}。换加载器或换版本都走「修改安装」，旧加载器文件会先备份再清理。";

            ModifyButton.IsEnabled = true;
        }

        private void ModifyButton_Click(object sender, RoutedEventArgs e)
        {
            if (InstanceList.SelectedItem is not InstanceRow row) return;

            Frame?.Navigate(typeof(Page5), new ModifyInstallArgs
            {
                MinecraftPath = _mcDir,
                InstanceName = row.Name
            });
        }

        private void OpenFolder_Click(object sender, RoutedEventArgs e)
        {
            if (InstanceList.SelectedItem is not InstanceRow row) return;

            try
            {
                if (Directory.Exists(row.Dir))
                    Process.Start(new ProcessStartInfo { FileName = row.Dir, UseShellExecute = true });
            }
            catch { }
        }
    }
}
