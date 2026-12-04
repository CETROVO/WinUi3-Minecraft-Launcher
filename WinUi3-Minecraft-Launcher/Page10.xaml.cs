using CmlLib.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Windows.Storage.Pickers;

namespace WinUi3_Minecraft_Launcher
{
    public sealed partial class Page10 : Page
    {
        public ObservableCollection<GameVersion> Versions { get; set; } = new();
        public ObservableCollection<MinecraftFolder> Folders { get; set; } = new();

        private string? _currentMinecraftPath;
        private bool _isLoaded = false;
        private bool _isInstallingLatest = false;

        public Page10()
        {
            this.InitializeComponent();
            VersionListView.ItemsSource = Versions;
            FolderListView.ItemsSource = Folders;

            this.Loaded += Page1_Loaded;
        }

        private void Back_Click(object sender, RoutedEventArgs e)
        {
            if (Frame != null && Frame.CanGoBack) Frame.GoBack();
            else Frame?.Navigate(typeof(Page1));
        }

        private void ShowVersionEmptyHint(string text)
        {
            Versions.Clear();
            VersionListView.Visibility = Visibility.Collapsed;
            VersionEmptyHint.Text = text;
            VersionEmptyPanel.Visibility = Visibility.Visible;

            // 有可用的 .minecraft 目录才给「立即下载最新版」，否则点了也没地方装
            var canDownload = !string.IsNullOrEmpty(_currentMinecraftPath)
                              && Directory.Exists(_currentMinecraftPath)
                              && !_isInstallingLatest;

            DownloadLatestVersionButton.Visibility = canDownload ? Visibility.Visible : Visibility.Collapsed;
            if (!canDownload)
                DownloadLatestProgressPanel.Visibility = Visibility.Collapsed;
        }

        private void HideVersionEmptyHint()
        {
            VersionListView.Visibility = Visibility.Visible;
            VersionEmptyPanel.Visibility = Visibility.Collapsed;
        }

        private void ShowFolderEmptyHint(string text)
        {
            Folders.Clear();
            FolderListView.Visibility = Visibility.Collapsed;
            FolderEmptyHint.Text = text;
            FolderEmptyHint.Visibility = Visibility.Visible;
        }

        private void HideFolderEmptyHint()
        {
            FolderListView.Visibility = Visibility.Visible;
            FolderEmptyHint.Visibility = Visibility.Collapsed;
        }

        private async void Page1_Loaded(object sender, RoutedEventArgs e)
        {
            if (_isLoaded) return;
            _isLoaded = true;

            var cfg = ConfigService.Load();

            foreach (var entry in cfg.Folders)
            {
                if (!Directory.Exists(entry.Path)) continue;
                Folders.Add(new MinecraftFolder
                {
                    Path = entry.Path,
                    DisplayName = string.IsNullOrEmpty(entry.DisplayName) ? Path.GetFileName(entry.Path) : entry.DisplayName,
                    IsActive = false
                });
            }

            if (Folders.Any())
            {
                HideFolderEmptyHint();

                var target = Folders.FirstOrDefault(f =>
                    string.Equals(f.Path, cfg.ActiveFolderPath, StringComparison.OrdinalIgnoreCase))
                    ?? Folders.First();

                foreach (var f in Folders) f.IsActive = false;
                target.IsActive = true;
                _currentMinecraftPath = target.Path;

                await LoadRealVersionsAsync(cfg.ActiveVersionName);
            }
            else
            {
                ShowFolderEmptyHint("📂 还没有添加任何 .minecraft 文件夹，点击上方「添加文件夹」开始");
                ShowVersionEmptyHint("👋 添加文件夹后，这里会显示已安装的游戏版本");
            }
        }

        private void SaveConfig()
        {
            var cfg = ConfigService.Load();
            cfg.Folders = Folders.Select(f => new FolderEntry
            {
                Path = f.Path,
                DisplayName = f.DisplayName
            }).ToList();

            cfg.ActiveFolderPath = Folders.FirstOrDefault(f => f.IsActive)?.Path;
            cfg.ActiveVersionName = LauncherState.CurrentVersionName;

            cfg.JavaPath = LauncherState.JavaPath;
            cfg.MaxRamMb = LauncherState.MaxRamMb;
            cfg.AutoMemory = LauncherState.AutoMemory;
            cfg.VersionIsolation = LauncherState.VersionIsolation;
            cfg.AutoIsolation = LauncherState.AutoIsolation;

            ConfigService.Save(cfg);
        }

        /// <summary>
        /// 空列表时的一键安装：拉版本清单，取最新的正式版（release），装上再刷新列表。
        /// </summary>
        private async void DownloadLatestVersion_Click(object sender, RoutedEventArgs e)
        {
            if (_isInstallingLatest) return;

            var path = _currentMinecraftPath;
            if (string.IsNullOrEmpty(path) || !Directory.Exists(path))
            {
                await ShowDialogAsync("提示", "还没有可用的 .minecraft 文件夹，请先用「添加文件夹」选一个。");
                return;
            }

            _isInstallingLatest = true;
            DownloadLatestVersionButton.IsEnabled = false;
            DownloadLatestProgressPanel.Visibility = Visibility.Visible;
            DownloadLatestProgressBar.Value = 0;
            DownloadLatestStatusText.Text = "正在获取版本清单…";

            try
            {
                var manifest = await DownloadService.GetVersionManifestAsync();

                // 清单本身就是按时间倒序排的，第一个 release 就是最新正式版
                var latest = manifest.FirstOrDefault(v => v.Type == "release");
                if (latest == null || string.IsNullOrEmpty(latest.Id))
                {
                    DownloadLatestStatusText.Text = "❌ 没能从版本清单里找到正式版";
                    return;
                }

                DownloadLatestStatusText.Text = $"正在下载 Minecraft {latest.Id}…";

                var launcher = new MinecraftLauncher(new MinecraftPath(path));

                launcher.FileProgressChanged += (_, args) =>
                {
                    try
                    {
                        if (args.TotalTasks <= 0) return;
                        var pct = 80.0 * args.ProgressedTasks / args.TotalTasks;
                        DispatcherQueue.TryEnqueue(() =>
                        {
                            DownloadLatestProgressBar.Value = pct;
                            DownloadLatestStatusText.Text = $"{args.EventType}：{args.Name}";
                        });
                    }
                    catch { }
                };

                launcher.ByteProgressChanged += (_, args) =>
                {
                    try
                    {
                        if (args.TotalBytes <= 0) return;
                        var pct = 80 + 20.0 * args.ProgressedBytes / args.TotalBytes;
                        DispatcherQueue.TryEnqueue(() => DownloadLatestProgressBar.Value = pct);
                    }
                    catch { }
                };

                await launcher.InstallAsync(latest.Id);

                DispatcherQueue.TryEnqueue(() =>
                {
                    DownloadLatestProgressBar.Value = 100;
                    DownloadLatestStatusText.Text = $"✅ Minecraft {latest.Id} 已安装";
                });

                await LoadRealVersionsAsync(latest.Id);
                SaveConfig();
            }
            catch (Exception ex)
            {
                DownloadLatestStatusText.Text = "❌ 下载失败：" + ex.Message;
            }
            finally
            {
                _isInstallingLatest = false;
                DownloadLatestVersionButton.IsEnabled = true;

                // 装好了列表就有东西了，空面板会被收起来；没装成则按钮留在原地方便重试
                if (Versions.Count > 0)
                    DownloadLatestProgressPanel.Visibility = Visibility.Collapsed;
            }
        }

        private async void AddFolder_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var picker = new FolderPicker();
                picker.SuggestedStartLocation = PickerLocationId.ComputerFolder;
                picker.FileTypeFilter.Add("*");
                picker.CommitButtonText = "选择此文件夹";

                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
                WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);

                var folder = await picker.PickSingleFolderAsync();
                if (folder == null) return;

                if (Folders.Any(f => string.Equals(f.Path, folder.Path, StringComparison.OrdinalIgnoreCase)))
                {
                    await ShowDialogAsync("提示", "这个文件夹已经在列表里了。");
                    return;
                }

                var newFolder = new MinecraftFolder
                {
                    DisplayName = folder.Name,
                    Path = folder.Path,
                    IsActive = false
                };
                Folders.Add(newFolder);
                HideFolderEmptyHint();

                foreach (var f in Folders) f.IsActive = false;
                newFolder.IsActive = true;
                _currentMinecraftPath = folder.Path;

                await LoadRealVersionsAsync();
                SaveConfig();
            }
            catch (Exception ex)
            {
                await ShowDialogAsync("错误", ex.Message);
            }
        }

        private async Task LoadRealVersionsAsync(string? restoreActiveVersion = null)
        {
            Versions.Clear();
            LauncherState.CurrentMinecraftPath = _currentMinecraftPath;
            LauncherState.CurrentVersionName = null;

            if (string.IsNullOrEmpty(_currentMinecraftPath))
            {
                ShowVersionEmptyHint("请先选择一个 .minecraft 文件夹");
                return;
            }

            try
            {
                if (!Directory.Exists(_currentMinecraftPath))
                {
                    ShowVersionEmptyHint($"⚠️ 目录不存在：{_currentMinecraftPath}");
                    return;
                }

                var versionsDir = Path.Combine(_currentMinecraftPath, "versions");
                if (!Directory.Exists(versionsDir))
                {
                    ShowVersionEmptyHint("📭 此目录下没有 versions 文件夹");
                    return;
                }

                // 🚨 启动页只读本地，不联网、也不经过 CmlLib：
                // 走 CmlLib 的 GetAllVersionsAsync() 时会去解析 .minecraft\versions\version_manifest_v2.json，
                // 只要那个文件被 PCL/HMCL 之类的进程占着写权限，就会整个抛 "being used by another process"，
                // 列表直接空白。这里改成纯文件系统扫描。
                var localVersions = await Task.Run(() => ScanLocalVersions(versionsDir));

                if (localVersions.Count == 0)
                {
                    ShowVersionEmptyHint("📭 没有找到任何完整的已安装版本");
                    return;
                }

                // 🚨 智能过滤：找出所有被用作“底包依赖”的原版版本
                var parentVersionsUsed = new HashSet<string>(
                    localVersions.Where(v => !string.IsNullOrEmpty(v.Parent)).Select(v => v.Parent!));

                // 🚨 执行过滤
                var displayVersions = localVersions.Where(v =>
                {
                    // 如果它是某个版本的底包
                    if (parentVersionsUsed.Contains(v.Name))
                    {
                        var vDir = Path.Combine(versionsDir, v.Name);
                        bool hasMods = Directory.Exists(Path.Combine(vDir, "mods")) && Directory.GetFiles(Path.Combine(vDir, "mods"), "*.*", SearchOption.TopDirectoryOnly).Length > 0;
                        bool hasSaves = Directory.Exists(Path.Combine(vDir, "saves")) && Directory.GetDirectories(Path.Combine(vDir, "saves")).Length > 0;

                        // 如果没 mods、没存档，也不是当前正在使用的激活版本，就把它隐藏掉
                        if (!hasMods && !hasSaves && v.Name != restoreActiveVersion && v.Name != LauncherState.CurrentVersionName)
                        {
                            return false; // 隐藏纯底包
                        }
                    }
                    return true;
                }).ToList();

                if (displayVersions.Count == 0)
                {
                    ShowVersionEmptyHint("📭 没有找到任何完整的已安装版本");
                    return;
                }

                string? activeName = restoreActiveVersion;
                if (string.IsNullOrEmpty(activeName) || !displayVersions.Any(v => v.Name == activeName))
                {
                    activeName = displayVersions.First().Name;
                }

                HideVersionEmptyHint();
                foreach (var v in displayVersions)
                {
                    bool active = (v.Name == activeName);
                    Versions.Add(new GameVersion
                    {
                        Id = v.Name,
                        DisplayName = v.Name,
                        Path = Path.Combine(versionsDir, v.Name),
                        IsActive = active
                    });

                    if (active)
                    {
                        LauncherState.CurrentVersionName = v.Name;
                        LauncherState.CurrentMinecraftPath = _currentMinecraftPath;
                    }
                }
            }
            catch (UnauthorizedAccessException)
            {
                ShowVersionEmptyHint("🚫 权限被拒绝，请尝试重新选择文件夹");
            }
            catch (Exception ex)
            {
                ShowVersionEmptyHint($"❌ 读取失败：{ex.Message}");
            }
        }

        private sealed class LocalVersion
        {
            public string Name = "";
            public string? Parent;
            public string? ReleaseTime;
        }

        /// <summary>
        /// 纯本地扫描 versions 目录：xxx.json 存在，并且「有 jar」或「inheritsFrom 指向别的版本」才算可用。
        /// 完全不联网、不碰 CmlLib，所以不会再被别的进程锁住 manifest 拖崩。
        /// </summary>
        private static List<LocalVersion> ScanLocalVersions(string versionsDir)
        {
            var list = new List<LocalVersion>();

            string[] dirs;
            try { dirs = Directory.GetDirectories(versionsDir); }
            catch { return list; }

            foreach (var dir in dirs)
            {
                var name = Path.GetFileName(dir);
                var jsonFile = Path.Combine(dir, name + ".json");
                if (!File.Exists(jsonFile)) continue;

                string json;
                try { json = ReadAllTextShared(jsonFile); }
                catch { continue; }   // 被别的进程锁着就先跳过这个版本，不影响整页

                if (string.IsNullOrWhiteSpace(json)) continue;

                string? parent = null;
                string? releaseTime = null;

                try
                {
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("inheritsFrom", out var inherit))
                        parent = inherit.GetString();
                    if (doc.RootElement.TryGetProperty("releaseTime", out var rt))
                        releaseTime = rt.GetString();
                }
                catch { continue; }   // json 写坏了就当这个版本不存在

                bool hasJar = File.Exists(Path.Combine(dir, name + ".jar"));
                if (!hasJar && string.IsNullOrEmpty(parent)) continue;   // 没 jar 又不继承 = 安装不完整

                list.Add(new LocalVersion { Name = name, Parent = parent, ReleaseTime = releaseTime });
            }

            // 新的排前面：优先 releaseTime（ISO 时间字符串可直接比较），没有就按名字倒序
            list.Sort((a, b) =>
            {
                var cmp = string.CompareOrdinal(b.ReleaseTime ?? "", a.ReleaseTime ?? "");
                return cmp != 0 ? cmp : string.CompareOrdinal(b.Name, a.Name);
            });

            return list;
        }

        /// <summary>以「允许其他进程同时读写」的方式打开文件，绕开 sharing violation。</summary>
        private static string ReadAllTextShared(string path)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs);
            return sr.ReadToEnd();
        }

        private async Task ShowDialogAsync(string title, string message)
        {
            if (this.XamlRoot == null) return;
            var dialog = new ContentDialog
            {
                Title = title,
                Content = message,
                CloseButtonText = "确定",
                XamlRoot = this.XamlRoot
            };
            try { await dialog.ShowAsync(); } catch { }
        }

        private void ActivateVersion_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is GameVersion ver)
            {
                foreach (var v in Versions) v.IsActive = false;
                ver.IsActive = true;
                LauncherState.CurrentVersionName = ver.Id;
                LauncherState.CurrentMinecraftPath = _currentMinecraftPath;
                SaveConfig();

                // 左上角「当前版本」跟着刷新
                (App.MainWindow as MainWindow)?.UpdateVersionDisplay();
            }
        }

        private void VersionDetail_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is GameVersion ver)
            {
                this.Frame?.Navigate(typeof(Page4), ver.Id);
            }
        }

        private void AddVersion_Click(object sender, RoutedEventArgs e)
        {
            // Page2 现在是资源下载面板了，「添加版本」直接进安装页
            this.Frame?.Navigate(typeof(Page5));
        }

        private async void SwitchFolder_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is MinecraftFolder folder)
            {
                foreach (var f in Folders) f.IsActive = false;
                folder.IsActive = true;
                _currentMinecraftPath = folder.Path;
                await LoadRealVersionsAsync();
                SaveConfig();
            }
        }

        private async void RenameFolder_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is MinecraftFolder folder)
            {
                if (this.XamlRoot == null) return;
                var dialog = new ContentDialog
                {
                    Title = "重命名文件夹",
                    Content = new TextBox { Text = folder.DisplayName },
                    PrimaryButtonText = "确定",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = this.XamlRoot
                };
                try
                {
                    if (await dialog.ShowAsync() == ContentDialogResult.Primary)
                    {
                        folder.DisplayName = ((TextBox)dialog.Content).Text;
                        SaveConfig();
                    }
                }
                catch { }
            }
        }

        private async void DeleteFolder_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not MinecraftFolder folder) return;

            if (this.XamlRoot == null) return;
            var confirm = new ContentDialog
            {
                Title = "从列表中移除？",
                Content = new TextBlock
                {
                    Text = $"将把以下文件夹从启动器列表中移除：\n\n{folder.Path}\n\n⚠️ 不会删除你磁盘上的任何文件。",
                    TextWrapping = TextWrapping.Wrap
                },
                PrimaryButtonText = "移除",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = this.XamlRoot
            };

            ContentDialogResult result;
            try { result = await confirm.ShowAsync(); } catch { return; }
            if (result != ContentDialogResult.Primary) return;

            Folders.Remove(folder);
            if (!Folders.Any())
                ShowFolderEmptyHint("📂 还没有添加任何 .minecraft 文件夹，点击上方「添加文件夹」开始");

            if (folder.IsActive)
            {
                _currentMinecraftPath = null;
                LauncherState.CurrentMinecraftPath = null;
                LauncherState.CurrentVersionName = null;

                if (Folders.Any())
                {
                    var next = Folders.First();
                    next.IsActive = true;
                    _currentMinecraftPath = next.Path;
                    await LoadRealVersionsAsync();
                }
                else
                {
                    ShowVersionEmptyHint("👋 添加文件夹后，这里会显示已安装的游戏版本");
                }
            }
            SaveConfig();
        }
    }
}