using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace WinUi3_Minecraft_Launcher
{
    /// <summary>
    /// 资源详情页（PCL 式）：上面项目信息，中间筛选，下面版本列表，右侧选安装实例。
    /// </summary>
    public sealed partial class Page9 : Page
    {
        private ResourceNavArgs _args = new();
        private MrProject? _project;
        private List<MrVersion> _allVersions = new();
        private bool _isLoading;
        private bool _suppressFilterEvents;

        public Page9()
        {
            this.InitializeComponent();
        }

        protected override async void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);

            if (e.Parameter is ResourceNavArgs args)
                _args = args;

            ProjectTitleText.Text = string.IsNullOrEmpty(_args.Title) ? "加载中…" : _args.Title;
            LoadInstances();
            LoadSaves();
            ApplyTargetMode();
            await LoadProjectAsync();
        }

        // ---------------- 数据加载 ----------------

        private async Task LoadProjectAsync()
        {
            try
            {
                _project = await ModrinthService.GetProjectAsync(
                    string.IsNullOrEmpty(_args.ProjectId) ? _args.Title : _args.ProjectId);

                ProjectTitleText.Text = _project.Title;
                ProjectMetaText.Text = _project.MetaText;
                ProjectDescText.Text = _project.Description;

                if (!string.IsNullOrEmpty(_project.IconUrl))
                {
                    var icon = await ModrinthService.LoadImageAsync(_project.IconUrl);
                    if (icon != null) ProjectIcon.Source = icon;
                }

                // 版本筛选下拉：项目的游戏版本倒序 + 加载器
                _suppressFilterEvents = true;

                GameVersionCombo.Items.Clear();
                GameVersionCombo.Items.Add("全部版本");
                foreach (var gv in _project.GameVersions.Distinct().OrderByDescending(SortKey))
                    GameVersionCombo.Items.Add(gv);
                GameVersionCombo.SelectedIndex = 0;

                LoaderCombo.Items.Clear();
                LoaderCombo.Items.Add("全部");
                foreach (var ld in _project.Loaders.Distinct())
                    LoaderCombo.Items.Add(ld);
                LoaderCombo.SelectedIndex = 0;

                _suppressFilterEvents = false;

                await LoadVersionsAsync();
            }
            catch (Exception ex)
            {
                LoadingPanel.Visibility = Visibility.Collapsed;
                StatusText.Text = $"加载失败：{ex.Message}";
            }
        }

        private static string SortKey(string v)
        {
            // 让 1.21.4 排在 1.21 前面，别按字符串排成 1.9 > 1.21
            var parts = v.Split('.');
            var sb = new System.Text.StringBuilder();
            foreach (var p in parts)
            {
                int n = 0;
                int.TryParse(new string(p.TakeWhile(char.IsDigit).ToArray()), out n);
                sb.Append(n.ToString("D3"));
            }
            return sb.ToString();
        }

        private async Task LoadVersionsAsync()
        {
            if (_isLoading) return;
            _isLoading = true;

            LoadingPanel.Visibility = Visibility.Visible;
            VersionList.Visibility = Visibility.Collapsed;
            EmptyPanel.Visibility = Visibility.Collapsed;
            StatusText.Text = "";

            try
            {
                var gv = GameVersionCombo.SelectedItem as string;
                var ld = LoaderCombo.SelectedItem as string;

                // 资源包、光影包没有加载器概念，别把 facets 传坏
                if (_args.ProjectType is "resourcepack" or "shader" or "datapack") ld = null;

                _allVersions = await ModrinthService.GetVersionsAsync(
                    _project?.ProjectId ?? _args.ProjectId, gv, ld);

                VersionList.ItemsSource = _allVersions;

                LoadingPanel.Visibility = Visibility.Collapsed;
                VersionList.Visibility = _allVersions.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                EmptyPanel.Visibility = _allVersions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            catch (Exception ex)
            {
                LoadingPanel.Visibility = Visibility.Collapsed;
                EmptyPanel.Visibility = Visibility.Visible;
                StatusText.Text = $"加载版本失败：{ex.Message}";
            }
            finally
            {
                _isLoading = false;
            }
        }

        private async void Filter_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressFilterEvents) return;
            if (_project == null) return;
            await LoadVersionsAsync();
        }

        private void LoadInstances()
        {
            InstanceCombo.Items.Clear();

            var root = ConfigService.Load().ActiveFolderPath;
            if (string.IsNullOrEmpty(root)) return;

            var versionsDir = Path.Combine(root, "versions");
            if (!Directory.Exists(versionsDir)) return;

            var items = new List<InstalledVersionItem>();
            foreach (var dir in Directory.GetDirectories(versionsDir))
            {
                var name = Path.GetFileName(dir);
                if (!File.Exists(Path.Combine(dir, name + ".json"))) continue;

                var mcVer = System.Text.RegularExpressions.Regex.Match(name, @"\d+\.\d+(\.\d+)?").Value;
                if (string.IsNullOrEmpty(mcVer)) continue;

                var lower = name.ToLowerInvariant();
                var loader = "vanilla";
                if (lower.Contains("neoforge")) loader = "neoforge";
                else if (lower.Contains("fabric")) loader = "fabric";
                else if (lower.Contains("quilt")) loader = "quilt";
                else if (lower.Contains("forge")) loader = "forge";

                items.Add(new InstalledVersionItem { Name = name, McVersion = mcVer, Loader = loader });
            }

            foreach (var item in items) InstanceCombo.Items.Add(item);

            var active = items.FirstOrDefault(x => x.Name == ConfigService.Load().ActiveVersionName);
            if (active != null) InstanceCombo.SelectedItem = active;
        }

        /// <summary>数据包/世界要落到具体存档里，这里列出 saves 目录下带 level.dat 的存档。</summary>
        private void LoadSaves()
        {
            SaveCombo.Items.Clear();

            var root = ConfigService.Load().ActiveFolderPath;
            if (string.IsNullOrEmpty(root)) return;

            var savesDir = Path.Combine(root, "saves");
            if (!Directory.Exists(savesDir)) return;

            var names = new List<string>();
            foreach (var dir in Directory.GetDirectories(savesDir))
            {
                if (!File.Exists(Path.Combine(dir, "level.dat"))) continue;
                names.Add(Path.GetFileName(dir));
            }

            names.Sort(StringComparer.OrdinalIgnoreCase);
            foreach (var n in names) SaveCombo.Items.Add(n);

            if (SaveCombo.Items.Count > 0) SaveCombo.SelectedIndex = 0;
            else SaveCombo.PlaceholderText = "暂无存档（先进游戏创建）";
        }

        /// <summary>数据包不装进实例，而是装进存档，所以把「安装至」换成「存档」。</summary>
        private void ApplyTargetMode()
        {
            bool isDatapack = _args.ProjectType == "datapack";

            InstallToLabel.Text = isDatapack ? "存档" : "安装至";
            InstanceCombo.Visibility = isDatapack ? Visibility.Collapsed : Visibility.Visible;
            SaveCombo.Visibility = isDatapack ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>
        /// 下载页整合包 → 直接建成实例：下载 .mrpack → 解析 dependencies → 装原版 + 加载器 → 落文件。
        /// </summary>
        private async Task InstallModpackAsync(MrVersion version)
        {
            var root = ConfigService.Load().ActiveFolderPath;
            if (string.IsNullOrEmpty(root))
            {
                await ShowDialogAsync("提示", "还没有选择 .minecraft 目录。");
                return;
            }

            var file = version.PrimaryFile;
            if (file == null || string.IsNullOrEmpty(file.Url))
            {
                await ShowDialogAsync("提示", "这个整合包版本没有可下载的文件。");
                return;
            }

            var baseName = ModpackInstallService.SuggestName(_project?.Title ?? _args.Title, version.VersionNumber);
            var name = baseName;
            var suffix = 2;
            while (Directory.Exists(Path.Combine(root, "versions", name)))
                name = $"{baseName}-{suffix++}";

            // 版本和加载器直接信 Modrinth 的版本信息，不为了一句预览把整个 mrpack 再下一遍
            var mcText = version.GameVersions.Count > 0 ? version.GameVersions[0] : "见整合包内声明";
            var loaderText = version.Loaders.Count > 0 ? string.Join(" / ", version.Loaders) : "原版";

            var confirm = await ShowDialogAsync("安装整合包",
                $"将把整合包安装成新实例：\n\n{name}\n\n" +
                $"Minecraft：{mcText}\n加载器：{loaderText}\n包大小：{FormatSize(file.Size)}\n\n" +
                "下载和安装进度会显示在「下载管理」页，完成后可在「实例管理」里启动。",
                true);

            if (confirm != ContentDialogResult.Primary) return;

            DownloadCenter.Begin(name);
            Frame?.Navigate(typeof(Page8));

            try
            {
                var progress = new Progress<ModpackProgress>(p => DownloadCenter.Report(p.Status, null, p.Percent));

                await ModpackInstallService.InstallFromUrlAsync(
                    file.Url, file.FileName, name, root, progress, DownloadCenter.Token);

                DownloadCenter.Complete($"整合包 {name} 安装完成");
            }
            catch (OperationCanceledException)
            {
                DownloadCenter.Fail("已取消安装");
            }
            catch (Exception ex)
            {
                DownloadCenter.Fail("整合包安装失败：" + ex.Message);
            }
        }

        private static string FormatSize(long bytes)
        {
            if (bytes <= 0) return "未知";
            double mb = bytes / 1024.0 / 1024.0;
            return mb >= 1 ? $"{mb:F1} MB" : $"{bytes / 1024.0:F0} KB";
        }

        // ---------------- 下载 ----------------

        private async void DownloadVersion_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not MrVersion version) return;
            if (_project == null) return;

            var isModpack = _args.ProjectType == "modpack";

            // 整合包不再往 modpacks 里扔个 mrpack 完事，直接建成一个能启动的实例
            if (isModpack)
            {
                btn.IsEnabled = false;
                try { await InstallModpackAsync(version); }
                finally { btn.IsEnabled = true; }
                return;
            }

            string targetDir;
            InstalledVersionItem? instance = null;

            if (_args.ProjectType == "datapack")
            {
                var root = ConfigService.Load().ActiveFolderPath;
                if (string.IsNullOrEmpty(root))
                {
                    await ShowDialogAsync("提示", "还没有选择 .minecraft 目录。");
                    return;
                }

                if (SaveCombo.SelectedItem is not string save || string.IsNullOrWhiteSpace(save))
                {
                    await ShowDialogAsync("提示", "数据包要装进某个存档里。\n\n请先在上方选择存档；如果还没有存档，进游戏创建一个再回来。");
                    return;
                }

                targetDir = Path.Combine(root, "saves", save, "datapacks");
                Directory.CreateDirectory(targetDir);
            }
            else
            {
                instance = InstanceCombo.SelectedItem as InstalledVersionItem;
                if (instance == null)
                {
                    await ShowDialogAsync("提示", "请先在右上角选择要安装到的实例。");
                    return;
                }

                var root = ConfigService.Load().ActiveFolderPath;
                var instanceDir = Path.Combine(root ?? "", "versions", instance.Name);
                targetDir = ModrinthService.GetTargetDir(instanceDir, _args.ProjectType);

                // 版本兼容性提示，和 PCL 一样先问一句
                if (version.GameVersions.Count > 0 && !version.GameVersions.Contains(instance.McVersion))
                {
                    var result = await ShowDialogAsync("版本不匹配",
                        $"这个文件是为 {string.Join(", ", version.GameVersions.Take(4))} 做的，\n" +
                        $"但目标实例是 {instance.McVersion}。\n\n仍然继续下载吗？", true);
                    if (result != ContentDialogResult.Primary) return;
                }
            }

            btn.IsEnabled = false;
            StatusText.Text = "正在解析下载地址…";

            var cts = new CancellationTokenSource();
            try
            {
                var queue = await ModrinthService.BuildQueueAsync(
                    version, _project, targetDir,
                    withDependencies: _args.ProjectType == "mod",
                    gameVersion: instance?.McVersion,
                    loader: instance?.Loader,
                    ct: cts.Token);

                if (queue.Count == 0)
                {
                    StatusText.Text = "这个版本没有可下载的文件。";
                    return;
                }

                StatusText.Text = $"开始下载 {queue.Count} 个文件…";

                // 下载在后台跑，进度显示在「下载管理」页和标题栏
                var outcome = await Task.Run(() => ModrinthService.RunQueueAsync(queue, _project.Title, DownloadCenter.Token), cts.Token);

                DownloadCenter.Complete("下载完成");
                StatusText.Text = $"完成：{outcome.Saved.Count} 个文件" +
                                  (outcome.Skipped.Count > 0 ? $"，跳过 {outcome.Skipped.Count} 个已存在" : "") +
                                  (outcome.Failed.Count > 0 ? $"，失败 {outcome.Failed.Count} 个" : "");

                if (outcome.Failed.Count > 0)
                {
                    await ShowDialogAsync("部分文件下载失败", string.Join("\n", outcome.Failed.Take(8)));
                }
            }
            catch (OperationCanceledException)
            {
                DownloadCenter.Fail("已取消下载");
                StatusText.Text = "已取消下载。";
            }
            catch (Exception ex)
            {
                DownloadCenter.Fail("下载失败");
                StatusText.Text = $"下载失败：{ex.Message}";
            }
            finally
            {
                cts.Dispose();
                btn.IsEnabled = true;
            }
        }

        private void Back_Click(object sender, RoutedEventArgs e)
        {
            if (Frame != null && Frame.CanGoBack) Frame.GoBack();
            else Frame?.Navigate(typeof(Page2));
        }

        private async Task<ContentDialogResult> ShowDialogAsync(string title, string message, bool askToContinue = false)
        {
            var dialog = new ContentDialog
            {
                Title = title,
                Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                CloseButtonText = askToContinue ? "取消" : "知道了",
                PrimaryButtonText = askToContinue ? "继续" : "",
                DefaultButton = askToContinue ? ContentDialogButton.Primary : ContentDialogButton.Close,
                XamlRoot = this.XamlRoot
            };

            try { return await dialog.ShowAsync(); }
            catch { return ContentDialogResult.None; }
        }
    }
}
