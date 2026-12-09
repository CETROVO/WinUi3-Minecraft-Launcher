using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Windows.Graphics.Imaging;

namespace WinUi3_Minecraft_Launcher
{
    public sealed partial class Page4 : Page
    {
        private string _versionName = "";
        private string _minecraftPath = "";
        private string _versionDir = "";
        private string _gameVersion = "";
        private InstanceSettings _instance = new();
        private bool _loadingInstance;

        private readonly HttpClient Http = new HttpClient();
        private int _packsLoadToken = 0;

        private List<string> _mainCategories = new() { "设置", "实例设置", "模组", "资源包", "光影包" };
        public ObservableCollection<ModItem> Mods { get; set; } = new();
        public ObservableCollection<PackItem> Resourcepacks { get; set; } = new();
        public ObservableCollection<PackItem> Shaders { get; set; } = new();

        public Page4()
        {
            this.InitializeComponent();
            Http.Timeout = TimeSpan.FromSeconds(15);
            Http.DefaultRequestHeaders.UserAgent.ParseAdd("WML-Launcher/1.0");
            ResourcepackListView.ItemsSource = Resourcepacks;
            ShaderListView.ItemsSource = Shaders;
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            _versionName = e.Parameter as string ?? LauncherState.CurrentVersionName ?? "";
            _minecraftPath = LauncherState.CurrentMinecraftPath ?? "";
            _versionDir = Path.Combine(_minecraftPath, "versions", _versionName);

            MainCategoryList.ItemsSource = _mainCategories;
            MainCategoryList.SelectedIndex = 0;

            LoadVersionInfo();
        }

        private void MainCategoryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (MainCategoryList.SelectedItem is not string category) return;

            SetupPanel.Visibility = Visibility.Collapsed;
            InstancePanel.Visibility = Visibility.Collapsed;
            ModsPanel.Visibility = Visibility.Collapsed;
            ResourcepacksPanel.Visibility = Visibility.Collapsed;
            ShaderpacksPanel.Visibility = Visibility.Collapsed;

            if (category == "设置")
            {
                SetupPanel.Visibility = Visibility.Visible;
            }
            else if (category == "实例设置")
            {
                InstancePanel.Visibility = Visibility.Visible;
                LoadInstanceSettings();
            }
            else if (category == "模组")
            {
                ModsPanel.Visibility = Visibility.Visible;
                _ = LoadInstalledModsAsync();
            }
            else if (category == "资源包")
            {
                ResourcepacksPanel.Visibility = Visibility.Visible;
                _ = LoadPacksAsync("resourcepacks");
            }
            else if (category == "光影包")
            {
                ShaderpacksPanel.Visibility = Visibility.Visible;
                _ = LoadPacksAsync("shaderpacks");
            }
        }

        private void LoadVersionInfo()
        {
            VersionTitleText.Text = _versionName;
            VersionPathText.Text = _versionDir;

            string gameVersion = "";
            string loaderInfo = "原版 (Vanilla)";
            string javaVersion = "未指定";

            var mcMatch = Regex.Match(_versionName, @"(1\.\d+(\.\d+)?)");
            if (mcMatch.Success) gameVersion = mcMatch.Value;

            try
            {
                var jsonPath = Path.Combine(_versionDir, $"{_versionName}.json");
                if (File.Exists(jsonPath))
                {
                    var json = JsonDocument.Parse(File.ReadAllText(jsonPath));
                    var root = json.RootElement;

                    if (string.IsNullOrEmpty(gameVersion))
                    {
                        if (root.TryGetProperty("inheritsFrom", out var inheritProp) && inheritProp.ValueKind == JsonValueKind.String)
                            gameVersion = inheritProp.GetString() ?? "";
                    }

                    if (root.TryGetProperty("libraries", out var libs))
                    {
                        foreach (var lib in libs.EnumerateArray())
                        {
                            if (!lib.TryGetProperty("name", out var nameProp)) continue;

                            var libName = nameProp.GetString() ?? "";
                            var parts = libName.Split(':');

                            if (libName.StartsWith("net.fabricmc:fabric-loader", StringComparison.OrdinalIgnoreCase))
                                loaderInfo = parts.Length >= 3 ? $"Fabric {parts[2]}" : "Fabric";
                            else if (libName.StartsWith("org.quiltmc:quilt-loader", StringComparison.OrdinalIgnoreCase))
                                loaderInfo = parts.Length >= 3 ? $"Quilt {parts[2]}" : "Quilt";
                            else if (libName.StartsWith("net.minecraftforge:forge", StringComparison.OrdinalIgnoreCase))
                                loaderInfo = parts.Length >= 3 ? $"Forge {parts[2]}" : "Forge";
                            else if (libName.StartsWith("net.neoforged:neoforge", StringComparison.OrdinalIgnoreCase))
                                loaderInfo = parts.Length >= 3 ? $"NeoForge {parts[2]}" : "NeoForge";
                            else if (libName.StartsWith("optifine:OptiFine", StringComparison.OrdinalIgnoreCase))
                                loaderInfo = parts.Length >= 3 ? $"OptiFine {parts[2]}" : "OptiFine";
                        }
                    }

                    if (root.TryGetProperty("javaVersion", out var jv) && jv.TryGetProperty("majorVersion", out var mv))
                        javaVersion = $"Java {mv.GetInt32()}";
                }
            }
            catch { }

            if (string.IsNullOrEmpty(gameVersion)) gameVersion = _versionName;
            _gameVersion = gameVersion;

            VersionIdInfoText.Text = _versionName;
            GameVersionInfoText.Text = string.IsNullOrEmpty(gameVersion) ? "-" : gameVersion;
            LoaderInfoText.Text = loaderInfo;
            JavaInfoText.Text = javaVersion;
            InfoPathText.Text = _versionDir;
            VersionSubtitleText.Text = $"{gameVersion} · {loaderInfo}";

            UpdateContentCounts();
        }

        /// <summary>统计模组 / 存档 / 资源包 / 光影数量（版本隔离目录优先，没有再回落到 .minecraft 根）。</summary>
        private void UpdateContentCounts()
        {
            ModsCountText.Text = CountItems("mods", "*.jar").ToString();
            SavesCountText.Text = CountDirs("saves").ToString();
            ResourcepackCountText.Text = CountItems("resourcepacks", "*").ToString();
            ShaderCountText.Text = CountItems("shaderpacks", "*").ToString();
        }

        private int CountItems(string sub, string pattern)
        {
            try
            {
                var dir = Path.Combine(_versionDir, sub);
                if (!Directory.Exists(dir)) dir = Path.Combine(_minecraftPath, sub);
                if (!Directory.Exists(dir)) return 0;

                return Directory.GetFiles(dir, pattern, SearchOption.TopDirectoryOnly)
                    .Count(f => !f.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) &&
                                !f.EndsWith(".disabled", StringComparison.OrdinalIgnoreCase));
            }
            catch { return 0; }
        }

        private int CountDirs(string sub)
        {
            try
            {
                var dir = Path.Combine(_versionDir, sub);
                if (!Directory.Exists(dir)) dir = Path.Combine(_minecraftPath, sub);
                if (!Directory.Exists(dir)) return 0;

                return Directory.GetDirectories(dir).Length;
            }
            catch { return 0; }
        }

        private async Task LoadInstalledModsAsync()
        {
            Mods.Clear();
            var modsPath = Path.Combine(_versionDir, "mods");

            if (!Directory.Exists(modsPath))
            {
                modsPath = Path.Combine(_minecraftPath, "mods");
                if (!Directory.Exists(modsPath)) return;
            }

            var jarFiles = Directory.GetFiles(modsPath, "*.jar");
            foreach (var jar in jarFiles)
            {
                var modInfo = await ParseModInfoAsync(jar);
                if (modInfo != null) Mods.Add(modInfo);
            }

            ModListView.ItemsSource = Mods;
        }

        private async Task<ModItem?> ParseModInfoAsync(string jarPath)
        {
            try
            {
                using var archive = ZipFile.OpenRead(jarPath);
                string modId = "", name = "", version = "";
                string? iconPath = null;

                var fabricJson = archive.GetEntry("fabric.mod.json");
                if (fabricJson != null)
                {
                    using var stream = fabricJson.Open();
                    using var reader = new StreamReader(stream);
                    using var doc = JsonDocument.Parse(reader.ReadToEnd());
                    var root = doc.RootElement;

                    modId = root.TryGetProperty("id", out var idP) ? idP.GetString() ?? "" : "";
                    name = root.TryGetProperty("name", out var nP) ? nP.GetString() ?? modId : modId;
                    version = root.TryGetProperty("version", out var vP) ? vP.GetString() ?? "unknown" : "unknown";

                    if (root.TryGetProperty("icon", out var iconP))
                    {
                        if (iconP.ValueKind == JsonValueKind.String)
                            iconPath = iconP.GetString();
                        else if (iconP.ValueKind == JsonValueKind.Object)
                            iconPath = iconP.EnumerateObject().FirstOrDefault().Value.GetString();
                    }
                }
                else
                {
                    var tomlEntry = archive.GetEntry("META-INF/mods.toml");
                    if (tomlEntry != null)
                    {
                        using var stream = tomlEntry.Open();
                        using var reader = new StreamReader(stream);
                        var toml = reader.ReadToEnd();
                        var lines = toml.Split('\n');
                        foreach (var line in lines)
                        {
                            var l = line.Trim();
                            if (l.StartsWith("modId=")) modId = l.Split('=')[1].Trim().Trim('"', '\'');
                            if (l.StartsWith("version=")) version = l.Split('=')[1].Trim().Trim('"', '\'');
                            if (l.StartsWith("logoFile=")) iconPath = l.Split('=')[1].Trim().Trim('"', '\'');
                        }
                        if (string.IsNullOrEmpty(modId)) return null;
                        name = modId;
                    }
                    else return null;
                }

                Microsoft.UI.Xaml.Media.ImageSource? imageSource = null;
                if (!string.IsNullOrEmpty(iconPath))
                {
                    var iconEntry = archive.GetEntry(iconPath);
                    if (iconEntry != null)
                    {
                        using var stream = iconEntry.Open();
                        using var ms = new MemoryStream();
                        await stream.CopyToAsync(ms);
                        ms.Seek(0, SeekOrigin.Begin);

                        var bitmap = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage();
                        bitmap.DecodePixelWidth = 80;
                        await bitmap.SetSourceAsync(ms.AsRandomAccessStream());
                        imageSource = bitmap;
                    }
                }

                return new ModItem { FilePath = jarPath, ModId = modId, Name = name, CurrentVersion = version, ImageSource = imageSource };
            }
            catch { }
            return null;
        }

        private async void CheckModsUpdate_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn) return;

            if (Mods.Count == 0)
            {
                await ShowDialogAsync("提示", "当前列表没有模组，请先点击左侧的“模组”加载列表。");
                return;
            }

            btn.IsEnabled = false;
            btn.Content = "正在检查...";

            int checkCount = 0;
            int foundUpdateCount = 0;
            int errorCount = 0;

            foreach (var mod in Mods)
            {
                mod.UpdateStatus = "查询中...";
                mod.UpdateBtnVisibility = Visibility.Collapsed;
                mod.LatestDownloadUrl = "";
                mod.LatestFileName = "";

                await Task.Delay(20);

                try
                {
                    string query = Uri.EscapeDataString(mod.ModId);
                    string url = $"https://api.modrinth.com/v2/search?query={query}&limit=1";
                    var res = await Http.GetStringAsync(url);

                    using var doc = JsonDocument.Parse(res);
                    var hits = doc.RootElement.GetProperty("hits");

                    if (hits.GetArrayLength() > 0)
                    {
                        var projectId = hits[0].GetProperty("project_id").GetString();

                        string gameVer = _gameVersion;
                        if (gameVer == "未知" || string.IsNullOrEmpty(gameVer)) gameVer = "";

                        string verUrl = $"https://api.modrinth.com/v2/project/{projectId}/version?game_versions=%5B%22{gameVer}%22%5D";
                        var verRes = await Http.GetStringAsync(verUrl);
                        using var verDoc = JsonDocument.Parse(verRes);

                        if (verDoc.RootElement.GetArrayLength() > 0)
                        {
                            var latestVersionObj = verDoc.RootElement[0];
                            var latestVer = latestVersionObj.GetProperty("version_number").GetString();

                            if (latestVer != mod.CurrentVersion)
                            {
                                // 🚨 提取下载链接
                                var files = latestVersionObj.GetProperty("files");
                                string downloadUrl = "";
                                string fileName = "";

                                if (files.GetArrayLength() > 0)
                                {
                                    downloadUrl = files[0].GetProperty("url").GetString() ?? "";
                                    fileName = files[0].GetProperty("filename").GetString() ?? "";
                                }

                                if (!string.IsNullOrEmpty(downloadUrl))
                                {
                                    mod.LatestVersion = latestVer;
                                    mod.LatestDownloadUrl = downloadUrl;
                                    mod.LatestFileName = fileName;
                                    mod.UpdateStatus = $"可更新至 {latestVer}";
                                    mod.UpdateBtnVisibility = Visibility.Visible;
                                    foundUpdateCount++;
                                }
                                else
                                {
                                    mod.UpdateStatus = "无下载链接";
                                }
                            }
                            else
                            {
                                mod.UpdateStatus = "已是最新";
                            }
                        }
                        else
                        {
                            mod.UpdateStatus = "无当前版本";
                        }
                    }
                    else
                    {
                        mod.UpdateStatus = "未收录";
                    }
                }
                catch (Exception ex)
                {
                    mod.UpdateStatus = "网络错误";
                    System.Diagnostics.Debug.WriteLine($"[Update] {mod.ModId} 失败: {ex.Message}");
                    errorCount++;
                }

                checkCount++;
            }

            btn.Content = "检查更新";
            btn.IsEnabled = true;

            await ShowDialogAsync("检查完毕", $"共检查了 {checkCount} 个模组。\n\n✅ 发现 {foundUpdateCount} 个可更新。\n❌ 失败 {errorCount} 个。");
        }

        // 🚨 核心更新：下载并替换
        private async void UpdateMod_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not ModItem mod) return;

            if (string.IsNullOrEmpty(mod.LatestDownloadUrl))
            {
                await ShowDialogAsync("提示", "下载链接无效，请重新点击上方【检查更新】。");
                return;
            }

            btn.IsEnabled = false;
            btn.Content = "更新中...";
            mod.UpdateStatus = "下载中...";

            try
            {
                // 1. 下载新文件
                var bytes = await Http.GetByteArrayAsync(mod.LatestDownloadUrl);

                // 2. 确定保存路径
                string dir = Path.GetDirectoryName(mod.FilePath) ?? "";
                string newFilePath = Path.Combine(dir, string.IsNullOrEmpty(mod.LatestFileName) ? Path.GetFileName(mod.FilePath) : mod.LatestFileName);

                // 3. 如果文件名不同，先删旧文件，再存新文件
                if (mod.FilePath != newFilePath && File.Exists(mod.FilePath))
                {
                    File.Delete(mod.FilePath);
                }

                await File.WriteAllBytesAsync(newFilePath, bytes);

                // 4. 更新 UI 和数据
                mod.FilePath = newFilePath;
                mod.CurrentVersion = mod.LatestVersion;
                mod.UpdateStatus = "已是最新";
                mod.UpdateBtnVisibility = Visibility.Collapsed;

                btn.Content = "更新";
                btn.IsEnabled = true;

                await ShowDialogAsync("更新成功", $"模组 {mod.Name} 已更新至 {mod.LatestVersion}！\n\n建议重启游戏加载。");
            }
            catch (Exception ex)
            {
                mod.UpdateStatus = "更新失败";
                btn.Content = "重试";
                btn.IsEnabled = true;
                await ShowDialogAsync("更新失败", $"下载或替换文件失败：\n{ex.Message}\n\n如果是网络问题，请检查代理。如果文件被占用，请关闭游戏。");
            }
        }

        private void BackButton_Click(object? sender, RoutedEventArgs? e)
        {
            if (this.Frame.CanGoBack) this.Frame.GoBack();
            else this.Frame.Navigate(typeof(Page1));
        }

        // ==================== 实例设置：读写 ====================

        private void LoadInstanceSettings()
        {
            _loadingInstance = true;
            try
            {
                _instance = InstanceSettings.Load(_versionDir);

                InstanceEnabledCheckBox.IsChecked = _instance.Enabled;
                InstanceCustomMemoryCheckBox.IsChecked = _instance.UseCustomMemory;
                InstanceMemorySlider.Value = Math.Clamp(_instance.MaxRamMb, 1024, 32768);
                InstanceMemoryText.Text = $"{(int)InstanceMemorySlider.Value} MB";
                InstanceMemorySlider.IsEnabled = _instance.UseCustomMemory;
                InstanceJvmArgsBox.Text = _instance.JvmArgs;
                InstanceGameArgsBox.Text = _instance.GameArgs;
                InstanceIsolationCheckBox.IsChecked = _instance.VersionIsolation;

                FillInstanceJavaList(_instance.JavaPath);

                InstanceBody.Opacity = _instance.Enabled ? 1 : 0.45;
                InstanceBody.IsHitTestVisible = _instance.Enabled;

                InstanceStateText.Text = _instance.Enabled
                    ? "已启用：启动本版本时按这里的设置来。"
                    : "未启用：使用「设置」页里的全局配置。";
            }
            catch { }
            finally
            {
                _loadingInstance = false;
            }
        }

        private void FillInstanceJavaList(string selected)
        {
            InstanceJavaComboBox.Items.Clear();
            InstanceJavaComboBox.Items.Add(new ComboBoxItem { Content = "跟随全局设置", Tag = "" });

            var javas = JavaFinder.FindAllJavas();
            foreach (var java in javas)
                InstanceJavaComboBox.Items.Add(new ComboBoxItem { Content = java, Tag = java });

            var index = 0;
            for (var i = 1; i < InstanceJavaComboBox.Items.Count; i++)
            {
                if (InstanceJavaComboBox.Items[i] is ComboBoxItem item &&
                    string.Equals(item.Tag as string, selected, StringComparison.OrdinalIgnoreCase))
                {
                    index = i;
                    break;
                }
            }

            InstanceJavaComboBox.SelectedIndex = index;
        }

        private void Instance_Changed(object sender, RoutedEventArgs e) => SaveInstanceFromUI();

        private void InstanceText_Changed(object sender, TextChangedEventArgs e) => SaveInstanceFromUI();

        private void InstanceMemorySlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        {
            // XAML 解析阶段就会触发一次，此时后面的控件还没创建，必须判空
            if (InstanceMemoryText is null || InstanceEnabledCheckBox is null) return;

            InstanceMemoryText.Text = $"{(int)e.NewValue} MB";
            SaveInstanceFromUI();
        }

        private void SaveInstanceFromUI()
        {
            if (_loadingInstance) return;
            if (string.IsNullOrEmpty(_versionDir)) return;

            // 控件可能还没初始化完（XAML 解析期就会触发 ValueChanged/Checked）
            if (InstanceEnabledCheckBox is null || InstanceCustomMemoryCheckBox is null ||
                InstanceMemorySlider is null || InstanceJvmArgsBox is null ||
                InstanceGameArgsBox is null || InstanceIsolationCheckBox is null ||
                InstanceJavaComboBox is null || InstanceBody is null) return;

            try
            {
                _instance.Enabled = InstanceEnabledCheckBox.IsChecked == true;
                _instance.UseCustomMemory = InstanceCustomMemoryCheckBox.IsChecked == true;
                _instance.MaxRamMb = (int)InstanceMemorySlider.Value;
                _instance.JvmArgs = InstanceJvmArgsBox.Text.Trim();
                _instance.GameArgs = InstanceGameArgsBox.Text.Trim();
                _instance.VersionIsolation = InstanceIsolationCheckBox.IsChecked == true;
                _instance.JavaPath = (InstanceJavaComboBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";

                _instance.Save(_versionDir);

                InstanceMemorySlider.IsEnabled = _instance.UseCustomMemory;
                InstanceBody.Opacity = _instance.Enabled ? 1 : 0.45;
                InstanceBody.IsHitTestVisible = _instance.Enabled;

                InstanceStateText.Text = _instance.Enabled ? "已保存（已启用）" : "已保存（未启用）";
            }
            catch { }
        }

        private void LaunchButton_Click(object sender, RoutedEventArgs e)
        {
            LauncherState.CurrentVersionName = _versionName;
            LauncherState.CurrentMinecraftPath = _minecraftPath;
            if (App.MainWindow is MainWindow mw) mw.TriggerLaunch();
        }

        private async void SetActive_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var cfg = ConfigService.Load();
                cfg.ActiveFolderPath = _minecraftPath;
                cfg.ActiveVersionName = _versionName;
                ConfigService.Save(cfg);

                LauncherState.CurrentMinecraftPath = _minecraftPath;
                LauncherState.CurrentVersionName = _versionName;

                if (App.MainWindow is MainWindow mw) mw.UpdateVersionDisplay();

                await ShowDialogAsync("已设为当前版本", $"{_versionName} 现在是启动页使用的版本。");
            }
            catch (Exception ex)
            {
                await ShowDialogAsync("设置失败", ex.Message);
            }
        }

        private void OpenFolder_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not string tag) return;
            string path = tag == "versions" ? _versionDir : Path.Combine(_versionDir, tag);
            try
            {
                if (!Directory.Exists(path)) Directory.CreateDirectory(path);
                Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true, Verb = "open" });
            }
            catch (Exception ex) { _ = ShowDialogAsync("打开失败", ex.Message); }
        }

        private async void RenameVersion_Click(object sender, RoutedEventArgs e)
        {
            if (this.XamlRoot == null) return;
            var input = new TextBox { Text = _versionName };
            var dialog = new ContentDialog { Title = "重命名显示名", Content = input, PrimaryButtonText = "确定", CloseButtonText = "取消", XamlRoot = this.XamlRoot };
            try
            {
                if (await dialog.ShowAsync() == ContentDialogResult.Primary)
                {
                    var newName = input.Text?.Trim();
                    if (!string.IsNullOrEmpty(newName)) VersionTitleText.Text = newName;
                }
            }
            catch { }
        }

        private async void DeleteVersion_Click(object sender, RoutedEventArgs e)
        {
            if (this.XamlRoot == null) return;
            var confirm = new ContentDialog { Title = "确认删除版本？", Content = new TextBlock { Text = $"将永久删除以下文件夹：\n\n{_versionDir}\n\n此操作不可恢复！", TextWrapping = TextWrapping.Wrap }, PrimaryButtonText = "永久删除", CloseButtonText = "取消", DefaultButton = ContentDialogButton.Close, XamlRoot = this.XamlRoot };
            try
            {
                if (await confirm.ShowAsync() == ContentDialogResult.Primary)
                {
                    try
                    {
                        if (Directory.Exists(_versionDir)) Directory.Delete(_versionDir, true);

                        // 删掉的是当前版本：状态和配置一起清，并让侧栏立刻刷新，
                        // 不然启动页还挂着已经不存在的版本名。
                        if (LauncherState.CurrentVersionName == _versionName)
                        {
                            LauncherState.CurrentVersionName = null;

                            try
                            {
                                var cfg = ConfigService.Load();
                                cfg.ActiveVersionName = "";
                                ConfigService.Save(cfg);
                            }
                            catch { }
                        }

                        if (App.MainWindow is MainWindow mw) mw.UpdateVersionDisplay();

                        BackButton_Click(null, null);
                    }
                    catch (Exception ex) { await ShowDialogAsync("删除失败", ex.Message); }
                }
            }
            catch { }
        }

        // ================= 资源包 / 光影包 =================

        private void RefreshPacks_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is string kind) _ = LoadPacksAsync(kind);
        }

        private async Task LoadPacksAsync(string kind)
        {
            int token = ++_packsLoadToken;
            bool isResourcepack = kind == "resourcepacks";
            var list = isResourcepack ? Resourcepacks : Shaders;
            var countText = isResourcepack ? ResourcepackListCount : ShaderListCount;

            list.Clear();
            countText.Text = "…";

            string dir = Path.Combine(_versionDir, kind);
            if (!Directory.Exists(dir)) dir = Path.Combine(_minecraftPath, kind);
            if (!Directory.Exists(dir))
            {
                countText.Text = "0";
                return;
            }

            // 1. 后台扫目录（含描述、体积）
            var entries = await Task.Run(() =>
            {
                var result = new List<PackEntry>();
                try
                {
                    foreach (var d in Directory.GetDirectories(dir))
                    {
                        var name = Path.GetFileName(d);
                        if (name.StartsWith(".")) continue;
                        result.Add(new PackEntry
                        {
                            Name = name,
                            Path = d,
                            IsDir = true,
                            Size = DirSize(d),
                            Description = ReadPackDescription(d, true) ?? "文件夹"
                        });
                    }
                    foreach (var f in Directory.GetFiles(dir))
                    {
                        var ext = Path.GetExtension(f).ToLowerInvariant();
                        if (ext != ".zip" && ext != ".jar") continue;
                        result.Add(new PackEntry
                        {
                            Name = Path.GetFileNameWithoutExtension(f),
                            Path = f,
                            IsDir = false,
                            Size = new FileInfo(f).Length,
                            Description = ReadPackDescription(f, false) ?? ext.TrimStart('.').ToUpperInvariant() + " 压缩包"
                        });
                    }
                }
                catch { }
                return result.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            });

            if (token != _packsLoadToken) return;

            // 2. 先把条目全部铺上去（名称/描述/体积立刻可见）
            foreach (var e in entries)
            {
                list.Add(new PackItem
                {
                    Name = e.Name,
                    FilePath = e.Path,
                    SizeText = FormatSize(e.Size),
                    Description = e.Description
                });
            }
            countText.Text = list.Count.ToString();
            UpdateContentCounts();

            // 3. 图标：本地 pack.png 优先，没有的走 Modrinth 图标
            var pending = new List<(PackEntry Entry, PackItem Item)>();

            foreach (var e in entries)
            {
                if (token != _packsLoadToken) return;

                byte[]? bytes = await Task.Run(() => ReadPackIconBytes(e.Path, e.IsDir));
                var item = list.FirstOrDefault(x => x.FilePath == e.Path);
                if (item == null) continue;

                if (bytes != null)
                {
                    var img = await DecodeThumbnailAsync(bytes);
                    if (img != null)
                    {
                        item.ImageSource = img;
                        continue;
                    }
                }
                pending.Add((e, item));
            }

            // 4. 本地没有图标的（光影包几乎都没 pack.png），从 Modrinth 取
            if (pending.Count > 0 && token == _packsLoadToken)
                await FillModrinthIconsAsync(pending, token, kind == "shaderpacks");
        }

        /// <summary>
        /// 本地包内没有图标时，用 SHA1 去 Modrinth 查项目图标；查不到再按名字搜索兜底。
        /// 光影包（Iris/OptiFine）文件里本来就不带 pack.png，图标只存在 Modrinth 项目里。
        /// </summary>
        private async Task FillModrinthIconsAsync(List<(PackEntry Entry, PackItem Item)> pending, int token, bool isShader)
        {
            try
            {
                // ---- 1. 批量算 SHA1，命中版本文件拿 project_id ----
                var hashList = new List<string>();
                var hashToEntry = new Dictionary<string, PackEntry>(StringComparer.OrdinalIgnoreCase);

                foreach (var (entry, _) in pending)
                {
                    if (entry.IsDir) continue;
                    string? sha1 = await Task.Run(() => TrySha1(entry.Path));
                    if (sha1 == null) continue;
                    hashList.Add(sha1);
                    hashToEntry[sha1] = entry;
                }

                var projectByPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                if (hashList.Count > 0)
                {
                    using var content = new StringContent(
                        JsonSerializer.Serialize(new { algorithm = "sha1", hashes = hashList }),
                        Encoding.UTF8, "application/json");
                    using var resp = await Http.PostAsync("https://api.modrinth.com/v2/version_files", content);

                    if (resp.IsSuccessStatusCode)
                    {
                        var json = await resp.Content.ReadAsStringAsync();
                        using var doc = JsonDocument.Parse(json);
                        foreach (var prop in doc.RootElement.EnumerateObject())
                        {
                            if (!prop.Value.TryGetProperty("project_id", out var pid)) continue;
                            var id = pid.GetString();
                            if (string.IsNullOrEmpty(id)) continue;
                            if (hashToEntry.TryGetValue(prop.Name.ToLowerInvariant(), out var entry))
                                projectByPath[entry.Path] = id!;
                        }
                    }
                }

                // ---- 2. project_id -> 项目详情（icon_url / title / description）----
                var infoById = new Dictionary<string, (string Icon, string Title, string Desc)>(StringComparer.OrdinalIgnoreCase);

                if (projectByPath.Count > 0)
                {
                    var idsParam = Uri.EscapeDataString(JsonSerializer.Serialize(projectByPath.Values.Distinct().ToList()));
                    using var resp = await Http.GetAsync($"https://api.modrinth.com/v2/projects?ids={idsParam}");

                    if (resp.IsSuccessStatusCode)
                    {
                        var json = await resp.Content.ReadAsStringAsync();
                        using var doc = JsonDocument.Parse(json);
                        foreach (var project in doc.RootElement.EnumerateArray())
                        {
                            var id = project.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
                            if (string.IsNullOrEmpty(id)) continue;

                            var icon = project.TryGetProperty("icon_url", out var iEl) ? iEl.GetString() ?? "" : "";
                            var title = project.TryGetProperty("title", out var tEl) ? tEl.GetString() ?? "" : "";
                            var desc = project.TryGetProperty("description", out var dEl) ? dEl.GetString() ?? "" : "";
                            infoById[id!] = (icon, title, desc);
                        }
                    }
                }

                // ---- 3. 回填 ----
                foreach (var (entry, item) in pending)
                {
                    if (token != _packsLoadToken) return;

                    if (!projectByPath.TryGetValue(entry.Path, out var pid)) continue;
                    if (!infoById.TryGetValue(pid, out var info)) continue;

                    if (!string.IsNullOrWhiteSpace(info.Title))
                        item.Name = info.Title;

                    if (!string.IsNullOrWhiteSpace(info.Desc) &&
                        (item.Description == "文件夹" || item.Description.EndsWith("压缩包", StringComparison.Ordinal)))
                    {
                        var desc = Regex.Replace(info.Desc, "§.", "").Trim();
                        item.Description = desc.Length > 80 ? desc[..80] + "…" : desc;
                    }

                    if (string.IsNullOrWhiteSpace(info.Icon)) continue;

                    var img = await DownloadIconAsync(info.Icon);
                    if (img != null && token == _packsLoadToken) item.ImageSource = img;
                }

                // ---- 4. 还没图标的，按名字搜索兜底 ----
                var stillMissing = pending.Where(x => x.Item.ImageSource == null).ToList();
                if (stillMissing.Count == 0) return;

                var facet = isShader ? "shader" : "resourcepack";
                var facets = Uri.EscapeDataString($"[[\"project_type:{facet}\"]]");

                foreach (var (entry, item) in stillMissing)
                {
                    if (token != _packsLoadToken) return;

                    try
                    {
                        var url = $"https://api.modrinth.com/v2/search?query={Uri.EscapeDataString(item.Name)}&limit=1&facets={facets}";
                        using var resp = await Http.GetAsync(url);
                        if (!resp.IsSuccessStatusCode) continue;

                        var json = await resp.Content.ReadAsStringAsync();
                        using var doc = JsonDocument.Parse(json);
                        if (!doc.RootElement.TryGetProperty("hits", out var hits) || hits.GetArrayLength() == 0) continue;

                        var hit = hits[0];
                        var icon = hit.TryGetProperty("icon_url", out var iEl) ? iEl.GetString() : null;
                        if (string.IsNullOrWhiteSpace(icon)) continue;

                        var img = await DownloadIconAsync(icon!);
                        if (img != null && token == _packsLoadToken) item.ImageSource = img;
                    }
                    catch { }
                }
            }
            catch { }
        }

        private async Task<ImageSource?> DownloadIconAsync(string url)
        {
            try
            {
                var bytes = await Http.GetByteArrayAsync(url);
                return await DecodeThumbnailAsync(bytes);
            }
            catch { return null; }
        }

        private static string? TrySha1(string path)
        {
            try
            {
                using var fs = File.OpenRead(path);
                using var sha = SHA1.Create();
                return Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
            }
            catch { return null; }
        }

        /// <summary>把 pack.png 读成 byte[]（文件夹或压缩包都支持）。</summary>
        private static byte[]? ReadPackIconBytes(string path, bool isDir)
        {
            try
            {
                if (isDir)
                {
                    var png = Path.Combine(path, "pack.png");
                    return File.Exists(png) ? File.ReadAllBytes(png) : null;
                }

                using var zip = ZipFile.OpenRead(path);
                var entry = zip.GetEntry("pack.png");
                if (entry == null) return null;

                using var es = entry.Open();
                using var ms = new MemoryStream();
                es.CopyTo(ms);
                return ms.ToArray();
            }
            catch { return null; }
        }

        /// <summary>
        /// 用 BitmapDecoder 一次性解码成 SoftwareBitmapSource。
        /// 不走 BitmapImage 的延迟解码，避免流释放后图标变空白。
        /// </summary>
        private static async Task<ImageSource?> DecodeThumbnailAsync(byte[] bytes)
        {
            try
            {
                using var stream = new MemoryStream(bytes);
                using var ras = stream.AsRandomAccessStream();

                var decoder = await BitmapDecoder.CreateAsync(ras);
                uint w = decoder.PixelWidth, h = decoder.PixelHeight;
                if (w == 0 || h == 0) return null;

                uint maxSide = Math.Max(w, h);
                uint side = 96;
                if (maxSide > side)
                {
                    double scale = (double)side / maxSide;
                    w = Math.Max(1u, (uint)Math.Round(decoder.PixelWidth * scale));
                    h = Math.Max(1u, (uint)Math.Round(decoder.PixelHeight * scale));
                }

                var transform = new BitmapTransform { ScaledWidth = w, ScaledHeight = h, InterpolationMode = BitmapInterpolationMode.Fant };
                var softwareBitmap = await decoder.GetSoftwareBitmapAsync(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Premultiplied,
                    transform,
                    ExifOrientationMode.IgnoreExifOrientation,
                    ColorManagementMode.DoNotColorManage);

                var source = new SoftwareBitmapSource();
                await source.SetBitmapAsync(softwareBitmap);
                return source;
            }
            catch { return null; }
        }

        private static long DirSize(string dir)
        {
            try
            {
                return Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
                    .Sum(f => { try { return new FileInfo(f).Length; } catch { return 0L; } });
            }
            catch { return 0; }
        }

        private static string FormatSize(long bytes)
        {
            if (bytes <= 0) return "";
            string[] units = { "B", "KB", "MB", "GB" };
            double v = bytes; int u = 0;
            while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
            return u == 0 ? $"{bytes} B" : $"{v:0.#} {units[u]}";
        }

        /// <summary>读 pack.mcmeta 里的 description，顺手去掉 § 颜色码。</summary>
        private static string? ReadPackDescription(string path, bool isDir)
        {
            try
            {
                string? text = null;

                if (isDir)
                {
                    var mcmeta = Path.Combine(path, "pack.mcmeta");
                    if (File.Exists(mcmeta)) text = File.ReadAllText(mcmeta);
                }
                else
                {
                    using var zip = ZipFile.OpenRead(path);
                    var entry = zip.GetEntry("pack.mcmeta");
                    if (entry != null)
                    {
                        using var es = entry.Open();
                        using var sr = new StreamReader(es);
                        text = sr.ReadToEnd();
                    }
                }

                if (string.IsNullOrWhiteSpace(text)) return null;

                using var doc = JsonDocument.Parse(text);
                if (!doc.RootElement.TryGetProperty("pack", out var pack)) return null;
                if (!pack.TryGetProperty("description", out var descEl)) return null;

                string? raw = descEl.ValueKind switch
                {
                    JsonValueKind.String => descEl.GetString(),
                    JsonValueKind.Object when descEl.TryGetProperty("text", out var t) => t.GetString(),
                    _ => null
                };

                if (string.IsNullOrWhiteSpace(raw)) return null;

                // 去掉 §x 格式码
                raw = Regex.Replace(raw, "§.", "").Replace("\n", " ").Trim();
                return raw.Length > 80 ? raw[..80] + "…" : raw;
            }
            catch { return null; }
        }

        private void OpenPackItem_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not string path) return;
            try
            {
                if (Directory.Exists(path))
                    Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true, Verb = "open" });
                else if (File.Exists(path))
                    Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"/select,\"{path}\"", UseShellExecute = true });
            }
            catch (Exception ex) { _ = ShowDialogAsync("打开失败", ex.Message); }
        }

        /// <summary>进安装页的「修改模式」：原地换加载器，实例名不变。</summary>
        private async void ModifyInstall_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(_minecraftPath) || string.IsNullOrEmpty(_versionName))
            {
                await ShowDialogAsync("提示", "还没选版本呢，先在列表里点一个。");
                return;
            }

            Frame?.Navigate(typeof(Page5), new ModifyInstallArgs
            {
                MinecraftPath = _minecraftPath,
                InstanceName = _versionName
            });
        }

        private async Task ShowDialogAsync(string title, string message)
        {
            if (this.XamlRoot == null) return;
            var dialog = new ContentDialog { Title = title, Content = message, CloseButtonText = "确定", XamlRoot = this.XamlRoot };
            try { await dialog.ShowAsync(); } catch { }
        }
    }

    /// <summary>扫描阶段用的中间条目。</summary>
    // ==================== 实例设置（只对单个版本生效） ====================

    /// <summary>
    /// 单个实例的设置，落在版本目录的 wml.instance.json。
    /// 存在这个文件且 Enabled=true 时，启动会用它覆盖全局设置。
    /// </summary>
    public class InstanceSettings
    {
        public bool Enabled { get; set; }
        public bool UseCustomMemory { get; set; }
        public int MaxRamMb { get; set; } = 4096;
        public string JavaPath { get; set; } = "";
        public string JvmArgs { get; set; } = "";
        public string GameArgs { get; set; } = "";
        public bool VersionIsolation { get; set; } = true;

        public static string FilePath(string versionDir) => Path.Combine(versionDir, "wml.instance.json");

        public static InstanceSettings Load(string versionDir)
        {
            try
            {
                var path = FilePath(versionDir);
                if (!File.Exists(path)) return new InstanceSettings();
                return JsonSerializer.Deserialize<InstanceSettings>(File.ReadAllText(path)) ?? new InstanceSettings();
            }
            catch
            {
                return new InstanceSettings();
            }
        }

        public void Save(string versionDir)
        {
            try
            {
                File.WriteAllText(FilePath(versionDir),
                    JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            }
            catch
            {
                // 写不进去就算了，不影响启动
            }
        }
    }

    public sealed class PackEntry
    {
        public string Name { get; set; } = "";
        public string Path { get; set; } = "";
        public bool IsDir { get; set; }
        public long Size { get; set; }
        public string Description { get; set; } = "";
    }

    /// <summary>资源包 / 光影包列表项。</summary>
    public class PackItem : INotifyPropertyChanged
    {
        private string _name = "";
        private string _description = "";
        private string _sizeText = "";
        private ImageSource? _imageSource;

        public string Name { get => _name; set { _name = value; OnPropertyChanged(); } }
        public string FilePath { get; set; } = "";
        public string Description { get => _description; set { _description = value; OnPropertyChanged(); } }
        public string SizeText { get => _sizeText; set { _sizeText = value; OnPropertyChanged(); } }
        public ImageSource? ImageSource { get => _imageSource; set { _imageSource = value; OnPropertyChanged(); } }

        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged([CallerMemberName] string? name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
