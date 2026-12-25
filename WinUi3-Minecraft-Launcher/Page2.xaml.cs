using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Windows.UI;

namespace WinUi3_Minecraft_Launcher
{
    public class InstalledVersionItem
    {
        public string Name { get; set; } = "";
        public string McVersion { get; set; } = "";
        public string Loader { get; set; } = "";
        public override string ToString() => Name;
    }

    public sealed partial class Page2 : Page
    {
        private List<RemoteVersion> _allVersions = new();
        private string _latestReleaseId = "";
        private string _latestSnapshotId = "";
        private bool _isDataLoaded = false;
        private bool _isJavaListLoaded = false;
        private string _resourceType = "mod";
        private bool _resourceWorldgen = false;
        private List<MrProject> _resourceHits = new();
        private int _resourceOffset = 0;
        private int _resourceTotal = 0;
        private bool _resourceLoading = false;
        private bool _fillGuard = false;
        private string _resourceQuery = "";
        private readonly HttpClient Http = new HttpClient();

        // Oracle 的下载页对「非常用软件」不友好，问直链时按浏览器握手
        private static readonly HttpClient JavaHttp = CreateJavaHttp();

        private static HttpClient CreateJavaHttp()
        {
            var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = true })
            {
                Timeout = TimeSpan.FromSeconds(30)
            };
            http.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
            http.DefaultRequestHeaders.Accept.ParseAdd("*/*");
            return http;
        }
        private CancellationTokenSource? _javaDownloadCts;

        // 页面是否还活着：导航走了以后的 UI 更新一律跳过，别再戳已卸载的控件
        private bool _isActive = true;

        // 圆点笔刷全页共用这 4 个，别给 900 个版本对象各造一个 Brush（既慢又容易在 COM 层炸）
        private SolidColorBrush? _dotRelease;
        private SolidColorBrush? _dotSnapshot;
        private SolidColorBrush? _dotOld;
        private SolidColorBrush? _dotApril;

        // 目录和当前版本一律从 ConfigService 读，避开 LauncherState 的二义性问题
        private static string RootPath => ConfigService.Load().ActiveFolderPath ?? "";
        private static string? ActiveVersionName => ConfigService.Load().ActiveVersionName;

        public Page2()
        {
            this.InitializeComponent();
            Http.Timeout = TimeSpan.FromSeconds(60);
            Http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36");
            this.Loaded += Page2_Loaded;
            this.Unloaded += (_, __) => _isActive = false;
        }

        protected override async void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);

            if (e.Parameter is string param && param == "Java_Force")
            {
                if (!_isDataLoaded)
                {
                    DownloadCategoryList.ItemsSource = new List<string> { "游戏", "Java", "模组", "整合包", "数据包", "资源包", "光影包", "世界" };
                    await LoadVersionsAsync();
                }

                DownloadCategoryList.SelectedIndex = 1;
                await ShowDialogAsync("缺少 Java 运行环境", "检测到当前版本所需的 Java 缺失或版本不匹配。\n\n这意味着您将无法正常游玩 Minecraft Java Edition。\n\n请在此页面下载并安装。");
            }
        }

        private async void Page2_Loaded(object sender, RoutedEventArgs e)
        {
            if (!_isDataLoaded && (DownloadCategoryList.ItemsSource == null))
            {
                DownloadCategoryList.ItemsSource = new List<string> { "游戏", "Java", "模组", "整合包", "数据包", "资源包", "光影包", "世界" };
                DownloadCategoryList.SelectedIndex = 0;

                await LoadVersionsAsync();
            }
        }

        private async void DownloadCategoryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (DownloadCategoryList.SelectedItem is not string category) return;

            GamePanel.Visibility = Visibility.Collapsed;
            ResourcePanel.Visibility = Visibility.Collapsed;
            JavaPanel.Visibility = Visibility.Collapsed;

            // 默认把两处合规提示收起来，游戏面板恢复可用
            ResourceBanWarning.Visibility = Visibility.Collapsed;
            GameBanWarning.Visibility = Visibility.Collapsed;
            GameDownloadContent.IsEnabled = true;
            GameDownloadContent.Opacity = 1.0;

            if (category == "游戏")
            {
                GamePanel.Visibility = Visibility.Visible;
            }
            else if (category == "Java")
            {
                JavaPanel.Visibility = Visibility.Visible;
                if (!_isJavaListLoaded)
                {
                    await LoadJavaVersionsAsync();
                }
            }
            else
            {
                ResourcePanel.Visibility = Visibility.Visible;

                _resourceType = category switch
                {
                    "模组" => "mod",
                    "整合包" => "modpack",
                    "数据包" => "datapack",
                    "资源包" => "resourcepack",
                    "光影包" => "shader",
                    "世界" => "datapack",
                    _ => "mod"
                };

                // 「世界」是数据包里的 worldgen 分支（Modrinth 没有独立的 world 类型）
                _resourceWorldgen = category == "世界";

                // 资源包、光影包没有加载器概念
                var hasLoader = _resourceType == "mod" || _resourceType == "modpack";
                FilterLoaderCombo.Visibility = hasLoader ? Visibility.Visible : Visibility.Collapsed;

                SearchResourceBox.IsEnabled = true;
                SearchResourceButton.IsEnabled = true;
                SearchResourceBox.Text = "";
                _resourceQuery = "";
                ResourceBanWarning.Visibility = Visibility.Collapsed;

                FillResourceFilters();
                await LoadResourceListAsync(true);
            }
        }

        // ================= 资源下载（Modrinth，PCL 式） =================

        private void FillResourceFilters()
        {
            _fillGuard = true;
            try
            {
                FilterVersionCombo.Items.Clear();
                FilterVersionCombo.Items.Add("全部版本");

                // 用游戏面板已经拉到的清单，省一次网络请求
                foreach (var id in _allVersions.Select(v => v.Id).Distinct().Take(300))
                    FilterVersionCombo.Items.Add(id);
                FilterVersionCombo.SelectedIndex = 0;

                FilterLoaderCombo.Items.Clear();
                FilterLoaderCombo.Items.Add("全部");
                foreach (var l in new[] { "fabric", "forge", "neoforge", "quilt" })
                    FilterLoaderCombo.Items.Add(l);
                FilterLoaderCombo.SelectedIndex = 0;

                FilterSortCombo.Items.Clear();
                FilterSortCombo.Items.Add("相关度");
                FilterSortCombo.Items.Add("下载量");
                FilterSortCombo.Items.Add("最新");

                // 恢复上次用过的筛选，省得每次进来都重选一遍
                var cfg = ConfigService.Load();
                SelectFilterItem(FilterVersionCombo, cfg.ResourceFilterVersion);
                SelectFilterItem(FilterLoaderCombo, cfg.ResourceFilterLoader);
                FilterSortCombo.SelectedIndex = Math.Clamp(cfg.ResourceFilterSort, 0, 2);
            }
            finally
            {
                _fillGuard = false;
            }
        }

        private string GetSortIndex() => FilterSortCombo.SelectedIndex switch
        {
            1 => "downloads",
            2 => "newest",
            _ => "relevance"
        };

        private async Task LoadResourceListAsync(bool reset)
        {
            if (_resourceLoading) return;
            _resourceLoading = true;

            if (reset)
            {
                _resourceOffset = 0;
                _resourceHits.Clear();
                ResourceList.ItemsSource = null;
                ResourceEmptyPanel.Visibility = Visibility.Collapsed;
                ResourceMoreButton.Visibility = Visibility.Collapsed;
                ResourceLoadingPanel.Visibility = Visibility.Visible;
            }

            try
            {
                var gameVersion = FilterVersionCombo.SelectedItem as string;
                var loader = FilterLoaderCombo.Visibility == Visibility.Visible
                    ? FilterLoaderCombo.SelectedItem as string
                    : null;

                var (hits, total) = await ModrinthService.SearchAsync(
                    _resourceType, _resourceQuery, gameVersion, loader,
                    _resourceOffset, 20, GetSortIndex(), worldgenOnly: _resourceWorldgen);

                _resourceTotal = total;
                if (reset) _resourceHits = hits;
                else _resourceHits.AddRange(hits);

                // 直接改 ItemsSource 会导致列表重建闪烁，这里用 ObservableCollection 更平滑
                ResourceList.ItemsSource = null;
                ResourceList.ItemsSource = _resourceHits;

                _resourceOffset = _resourceHits.Count;
                var shownQuery = string.IsNullOrEmpty(ModrinthService.LastQueryTranslation)
                    ? ""
                    : $"（关键词：{ModrinthService.LastQueryTranslation}）";
                ResourceCountText.Text = $"共 {_resourceTotal} 个结果{shownQuery}";

                // 图标单独下载后灌进去，直接绑 URL 在 WinUI 里经常是空白
                _ = ModrinthService.LoadIconsAsync(_resourceHits);

                ResourceLoadingPanel.Visibility = Visibility.Collapsed;
                ResourceList.Visibility = _resourceHits.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                ResourceEmptyPanel.Visibility = _resourceHits.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                ResourceMoreButton.Visibility = _resourceHits.Count < _resourceTotal ? Visibility.Visible : Visibility.Collapsed;

                if (_resourceHits.Count == 0)
                    ResourceCountText.Text = "没有匹配的结果";
            }
            catch (Exception ex)
            {
                ResourceLoadingPanel.Visibility = Visibility.Collapsed;
                if (_resourceHits.Count == 0)
                {
                    ResourceEmptyPanel.Visibility = Visibility.Visible;
                    ResourceCountText.Text = $"搜索失败：{ex.Message}";
                }
            }
            finally
            {
                _resourceLoading = false;
            }
        }

        private async void SearchResource_Click(object sender, RoutedEventArgs e)
        {
            _resourceQuery = SearchResourceBox.Text.Trim();
            await LoadResourceListAsync(true);
        }

        private async void SearchResourceBox_KeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
        {
            if (e.Key == Windows.System.VirtualKey.Enter)
            {
                _resourceQuery = SearchResourceBox.Text.Trim();
                await LoadResourceListAsync(true);
            }
        }

        private async void ResourceFilter_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_fillGuard) return;

            SaveResourceFilters();

            if (ResourcePanel.Visibility != Visibility.Visible) return;
            await LoadResourceListAsync(true);
        }

        /// <summary>下拉里找得到就选中，找不到回到第一项（版本清单可能还没拉全）。</summary>
        private static void SelectFilterItem(ComboBox combo, string? value)
        {
            if (!string.IsNullOrEmpty(value))
            {
                for (int i = 0; i < combo.Items.Count; i++)
                {
                    if (string.Equals(combo.Items[i] as string, value, StringComparison.Ordinal))
                    {
                        combo.SelectedIndex = i;
                        return;
                    }
                }
            }

            if (combo.Items.Count > 0) combo.SelectedIndex = 0;
        }

        private void SaveResourceFilters()
        {
            try
            {
                var cfg = ConfigService.Load();
                cfg.ResourceFilterVersion = FilterVersionCombo.SelectedItem as string ?? "全部版本";
                cfg.ResourceFilterLoader = FilterLoaderCombo.SelectedItem as string ?? "全部";
                cfg.ResourceFilterSort = FilterSortCombo.SelectedIndex < 0 ? 0 : FilterSortCombo.SelectedIndex;
                ConfigService.Save(cfg);
            }
            catch { }
        }

        private async void ResourceMore_Click(object sender, RoutedEventArgs e)
        {
            await LoadResourceListAsync(false);
        }

        private void ResourceList_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is not MrProject project) return;

            // 类型以左侧分类为准：数据包项目的 project_type 往往也标成 mod，不能被它带偏
            Frame?.Navigate(typeof(Page9), new ResourceNavArgs
            {
                ProjectId = project.ProjectId,
                ProjectType = _resourceType,
                WorldgenOnly = _resourceWorldgen,
                Title = project.Title
            });
        }

        private async Task LoadJavaVersionsAsync()
        {
            try
            {
                JavaVersionCombo.IsEnabled = false;
                var response = await Http.GetStringAsync("https://api.adoptium.net/v3/info/available_releases");
                using var doc = JsonDocument.Parse(response);

                var availableReleases = doc.RootElement.GetProperty("available_releases").EnumerateArray().Select(x => x.GetInt32()).ToList();
                var ltsReleases = doc.RootElement.GetProperty("available_lts_releases").EnumerateArray().Select(x => x.GetInt32()).ToList();

                availableReleases.Sort((a, b) => b.CompareTo(a));

                JavaVersionCombo.Items.Clear();
                foreach (var ver in availableReleases)
                {
                    string display = $"Java {ver}";
                    if (ltsReleases.Contains(ver)) display += " (LTS 长期支持版)";
                    JavaVersionCombo.Items.Add(new ComboBoxItem { Content = display, Tag = ver.ToString() });
                }

                var defaultItem = JavaVersionCombo.Items.Cast<ComboBoxItem>().FirstOrDefault(x => (string)x.Tag == "21");
                JavaVersionCombo.SelectedItem = defaultItem ?? JavaVersionCombo.Items[0];

                _isJavaListLoaded = true;
            }
            catch (Exception)
            {
                JavaVersionCombo.Items.Clear();
                JavaVersionCombo.Items.Add(new ComboBoxItem { Content = "Java 21 (LTS 长期支持版)", Tag = "21" });
                JavaVersionCombo.Items.Add(new ComboBoxItem { Content = "Java 17 (LTS 长期支持版)", Tag = "17" });
                JavaVersionCombo.Items.Add(new ComboBoxItem { Content = "Java 8 (LTS 长期支持版)", Tag = "8" });
                JavaVersionCombo.SelectedIndex = 0;
            }
            finally
            {
                JavaVersionCombo.IsEnabled = true;
            }
        }

        private async Task<(string url, string fileName)> GetDownloadUrlAsync(string javaVer, string imageType)
        {
            // Oracle 只发 JDK，且 download.oracle.com/java/<ver>/latest/ 仅对当前 GA 与最新 LTS 有效，
            // 8 / 17 / 21 全是 404 —— 选 JRE 时直接跳过，不再白等一轮 HEAD 超时
            if (imageType == "jdk")
            {
                try
                {
                    string oracleUrl = $"https://download.oracle.com/java/{javaVer}/latest/jdk-{javaVer}_windows-x64_bin.zip";
                    string oracleFileName = $"jdk-{javaVer}_windows-x64_bin.zip";

                    using var request = new HttpRequestMessage(HttpMethod.Head, oracleUrl);
                    using var response = await Http.SendAsync(request);

                    if (response.IsSuccessStatusCode)
                    {
                        return (oracleUrl, oracleFileName);
                    }
                }
                catch { }
            }

            string os = "windows";
            string arch = "x64";
            string adoptiumUrl = $"https://api.adoptium.net/v3/binary/latest/{javaVer}/ga/{os}/{arch}/{imageType}/hotspot/normal/eclipse";
            string adoptiumFileName = $"OpenJDK{javaVer}U-{imageType}_x64_{os}.zip";

            return (adoptiumUrl, adoptiumFileName);
        }

        private void CancelJavaButton_Click(object sender, RoutedEventArgs e)
        {
            _javaDownloadCts?.Cancel();
        }

        /// <summary>快速下载要装的四个大版本：8 / 17 / 21 / 25。</summary>
        private static readonly int[] QuickJavaMajors = { 8, 17, 21, 25 };

        /// <summary>
        /// 一键把 8 / 17 / 21 / 25 补齐，已存在的版本自动跳过。
        /// 25 走 Oracle 官方直链；8 / 17 / 21 的 Oracle 直链要登录才给，退回 Adoptium Temurin。
        /// </summary>
        private async void QuickJavaButton_Click(object sender, RoutedEventArgs e)
        {
            if (_javaDownloadCts != null) return;

            var ask = new ContentDialog
            {
                Title = "快速下载所需 Java",
                Content = new ScrollViewer
                {
                    MaxHeight = 420,
                    Content = new TextBlock
                    {
                        TextWrapping = TextWrapping.Wrap,
                        Text = "将依次安装 Java 8 / 17 / 21 / 25，本机已有的版本自动跳过。\n\n" +
                               "· Java 25：Oracle 官方直链\n" +
                               "· Java 8 / 17 / 21：Oracle 的旧版直链必须先登录 oracle.com 才给，所以走 Adoptium Temurin（同为 OpenJDK 官方构建，游戏用完全一致）\n\n" +
                               "四个全部下载约 600–800 MB，装到 系统盘\\WML\\Java 下，不写注册表、不改 PATH。",
                    }
                },
                PrimaryButtonText = "开始",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary,
                XamlRoot = this.XamlRoot
            };

            if (await ask.ShowAsync() != ContentDialogResult.Primary) return;

            QuickJavaButton.IsEnabled = false;
            DownloadJavaButton.IsEnabled = false;
            DownloadJavaButton.Visibility = Visibility.Collapsed;
            QuickJavaButton.Visibility = Visibility.Collapsed;
            CancelJavaButton.Visibility = Visibility.Visible;
            JavaDownloadProgress.Visibility = Visibility.Visible;
            JavaDownloadSpeedText.Visibility = Visibility.Collapsed;
            JavaStatusText.Visibility = Visibility.Visible;
            JavaDownloadProgress.IsIndeterminate = false;
            JavaDownloadProgress.Value = 0;

            _javaDownloadCts = new CancellationTokenSource();
            var token = _javaDownloadCts.Token;

            var summary = new List<string>();
            int ok = 0, skipped = 0, failed = 0;

            try
            {
                for (int i = 0; i < QuickJavaMajors.Length; i++)
                {
                    int major = QuickJavaMajors[i];
                    token.ThrowIfCancellationRequested();

                    // 已有就不重复下
                    string? existing = null;
                    try
                    {
                        existing = await Task.Run(() => JavaFinder.FindAllJavas()
                            .FirstOrDefault(j => JavaFinder.GetJavaMajorVersion(j) == major));
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { }

                    if (!string.IsNullOrEmpty(existing))
                    {
                        skipped++;
                        summary.Add($"Java {major}：本机已有，跳过");
                        SetJavaStatus($"（{i + 1}/{QuickJavaMajors.Length}）Java {major} 已存在，跳过");
                        continue;
                    }

                    SetJavaStatus($"（{i + 1}/{QuickJavaMajors.Length}）正在解析 Java {major} 下载地址…");

                    var (url, fromOracle) = await ResolveQuickJavaUrlAsync(major, token);
                    var source = fromOracle ? "Oracle" : "Temurin";

                    SetJavaStatus($"（{i + 1}/{QuickJavaMajors.Length}）正在下载 Java {major}（{source}）…");
                    JavaDownloadProgress.Value = 0;

                    var zip = Path.Combine(Path.GetTempPath(), $"wml-jdk{major}-{Guid.NewGuid():N}.zip");

                    try
                    {
                        await MultiThreadDownloader.DownloadAsync(url, zip, 0, (done, total) =>
                        {
                            if (total <= 0) return;
                            var pct = Math.Min(100.0, done * 100.0 / total);
                            DispatcherQueue.TryEnqueue(() =>
                            {
                                JavaDownloadProgress.Value = pct;
                                JavaStatusText.Text = $"（{i + 1}/{QuickJavaMajors.Length}）正在下载 Java {major}… {pct:F1}%";
                            });
                        }, token);

                        var size = 0L;
                        try { size = new FileInfo(zip).Length; } catch { }
                        if (size < 20L * 1024 * 1024)
                            throw new Exception($"只下到 {size / 1024 / 1024} MB，不像是完整 JDK（可能被拦成了网页）。");

                        SetJavaStatus($"（{i + 1}/{QuickJavaMajors.Length}）正在解压 Java {major}…");
                        JavaDownloadProgress.IsIndeterminate = true;

                        var dir = Path.Combine(AppPaths.JavaDir, $"jdk-{major}");
                        await Task.Run(() =>
                        {
                            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
                            Directory.CreateDirectory(dir);
                            ZipFile.ExtractToDirectory(zip, dir, true);
                        }, token);

                        JavaFinder.InvalidateCache();

                        ok++;
                        summary.Add($"Java {major}：安装完成（{source}）");
                        JavaDownloadProgress.IsIndeterminate = false;
                        JavaDownloadProgress.Value = 100;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        failed++;
                        summary.Add($"Java {major}：失败 —— {ex.Message}");
                        LogService.Warn($"[Java] 快速下载 Java {major} 失败：{ex.Message}");
                    }
                    finally
                    {
                        try { if (File.Exists(zip)) File.Delete(zip); } catch { }
                    }
                }

                SetJavaStatus($"完成：成功 {ok}，跳过 {skipped}，失败 {failed}");
                JavaDownloadProgress.IsIndeterminate = false;
                JavaDownloadProgress.Value = 100;

                await ShowDialogAsync("Java 安装结果",
                    $"成功 {ok} 个，跳过 {skipped} 个，失败 {failed} 个。\n\n" + string.Join("\n", summary));
            }
            catch (OperationCanceledException)
            {
                JavaStatusText.Text = "❌ 已取消。已装好的版本保留。";
                JavaDownloadProgress.Visibility = Visibility.Collapsed;
            }
            catch (Exception ex)
            {
                JavaStatusText.Text = $"❌ 失败：{ex.Message}";
                await ShowDialogAsync("下载失败", ex.Message);
            }
            finally
            {
                _javaDownloadCts?.Dispose();
                _javaDownloadCts = null;

                QuickJavaButton.IsEnabled = true;
                DownloadJavaButton.IsEnabled = true;
                CancelJavaButton.Visibility = Visibility.Collapsed;
                DownloadJavaButton.Visibility = Visibility.Visible;
                QuickJavaButton.Visibility = Visibility.Visible;
                JavaDownloadProgress.IsIndeterminate = false;
            }
        }

        private void SetJavaStatus(string text)
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                JavaStatusText.Visibility = Visibility.Visible;
                JavaStatusText.Text = text;
            });
        }

        /// <summary>Oracle 直链可用就用 Oracle，否则退回 Adoptium。</summary>
        private static async Task<(string url, bool fromOracle)> ResolveQuickJavaUrlAsync(int major, CancellationToken ct)
        {
            var oracle = $"https://download.oracle.com/java/{major}/latest/jdk-{major}_windows-x64_bin.zip";
            try
            {
                using var head = new HttpRequestMessage(HttpMethod.Head, oracle);
                using var resp = await JavaHttp.SendAsync(head, HttpCompletionOption.ResponseHeadersRead, ct);
                if (resp.IsSuccessStatusCode && string.Equals(resp.Content.Headers.ContentType?.MediaType, "application/zip", StringComparison.OrdinalIgnoreCase))
                    return (oracle, true);
            }
            catch (OperationCanceledException) { throw; }
            catch { }

            var adoptium = $"https://api.adoptium.net/v3/binary/latest/{major}/ga/windows/x64/jdk/hotspot/normal/eclipse";
            return (adoptium, false);
        }

        private async void DownloadJavaButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn) return;

            var selectedItem = JavaVersionCombo.SelectedItem as ComboBoxItem;
            if (selectedItem == null || selectedItem.Tag == null) return;
            string javaVer = selectedItem.Tag.ToString()!;

            string imageType = JreRadio.IsChecked == true ? "jre" : "jdk";

            btn.IsEnabled = false;
            DownloadJavaButton.Visibility = Visibility.Collapsed;
            QuickJavaButton.Visibility = Visibility.Collapsed;
            CancelJavaButton.Visibility = Visibility.Visible;
            JavaDownloadProgress.Visibility = Visibility.Visible;
            JavaDownloadSpeedText.Visibility = Visibility.Visible;
            JavaStatusText.Visibility = Visibility.Visible;
            JavaDownloadProgress.Value = 0;
            JavaDownloadSpeedText.Text = "0 KB/s";

            _javaDownloadCts = new CancellationTokenSource();
            var token = _javaDownloadCts.Token;

            try
            {
                string extractDir = Path.Combine(AppPaths.JavaDir, $"{javaVer}-{imageType}");
                Directory.CreateDirectory(Path.GetDirectoryName(extractDir)!);
                Directory.CreateDirectory(extractDir);

                JavaStatusText.Text = $"正在获取 Java {javaVer} 下载链接...\n路径将保存在: {extractDir}";

                var (downloadUrl, fileName) = await GetDownloadUrlAsync(javaVer, imageType);

                if (string.IsNullOrEmpty(downloadUrl) || string.IsNullOrEmpty(fileName))
                    throw new Exception("未能获取到有效的下载链接。");

                JavaStatusText.Text = $"正在下载 Java {javaVer} ({imageType.ToUpper()})...";

                var response = await Http.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, token);
                response.EnsureSuccessStatusCode();

                var totalBytes = response.Content.Headers.ContentLength ?? -1L;
                using var contentStream = await response.Content.ReadAsStreamAsync(token);

                string tempDir = Path.Combine(Path.GetTempPath(), "WML_Java_Download");
                Directory.CreateDirectory(tempDir);
                string zipPath = Path.Combine(tempDir, fileName);

                using (var fileStream = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    var buffer = new byte[81920];
                    long totalRead = 0;
                    int bytesRead;

                    long lastRead = 0;
                    var stopwatch = Stopwatch.StartNew();
                    long lastUpdateTime = 0;

                    while ((bytesRead = await contentStream.ReadAsync(buffer, 0, buffer.Length, token)) > 0)
                    {
                        await fileStream.WriteAsync(buffer, 0, bytesRead, token);
                        totalRead += bytesRead;

                        if (stopwatch.ElapsedMilliseconds - lastUpdateTime > 500)
                        {
                            long bytesSinceLastUpdate = totalRead - lastRead;
                            double secondsSinceLastUpdate = (stopwatch.ElapsedMilliseconds - lastUpdateTime) / 1000.0;
                            double speedBps = bytesSinceLastUpdate / secondsSinceLastUpdate;

                            string speedStr = speedBps > 1024 * 1024
                                ? $"{speedBps / 1024 / 1024:F2} MB/s"
                                : $"{speedBps / 1024:F1} KB/s";

                            double percentage = totalBytes > 0 ? (double)totalRead / totalBytes * 100 : 0;

                            DispatcherQueue.TryEnqueue(() =>
                            {
                                if (totalBytes > 0) JavaDownloadProgress.Value = percentage;
                                JavaStatusText.Text = $"正在下载... {percentage:F1}%";
                                JavaDownloadSpeedText.Text = speedStr;
                            });

                            lastRead = totalRead;
                            lastUpdateTime = stopwatch.ElapsedMilliseconds;
                        }
                    }
                }

                JavaStatusText.Text = "正在解压 Java 运行环境...";
                JavaDownloadSpeedText.Visibility = Visibility.Collapsed;
                JavaDownloadProgress.IsIndeterminate = true;

                if (Directory.Exists(extractDir))
                {
                    try { Directory.Delete(extractDir, true); } catch { }
                }
                Directory.CreateDirectory(extractDir);

                ZipFile.ExtractToDirectory(zipPath, extractDir, true);
                try { File.Delete(zipPath); } catch { }

                JavaStatusText.Text = "✅ Java 安装完成！";
                JavaDownloadProgress.Value = 100;
                JavaDownloadProgress.IsIndeterminate = false;

                // 新装的 Java 落在 AppPaths.JavaDir（跟着系统盘走，不一定是 C 盘）。
                // 立刻作废扫描缓存，否则 5 分钟缓存期内一律报「找不到 Java」。
                JavaFinder.InvalidateCache();

                int detected = 0;
                try { detected = await Task.Run(() => JavaFinder.FindAllJavas().Count); } catch { }

                JavaStatusText.Text = detected > 0
                    ? $"✅ Java 安装完成！当前共检测到 {detected} 个 Java。"
                    : "✅ Java 安装完成！（暂未自动识别，请重启启动器）";

                var result = await ShowDialogAsync("安装成功", $"Java {javaVer} 已经成功安装！\n\n完整路径: {extractDir}\n\n已检测到 {detected} 个可用 Java。\n\n是否打开该文件夹查看？", true);
                if (result == ContentDialogResult.Primary)
                {
                    Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"\"{extractDir}\"", UseShellExecute = true });
                }
            }
            catch (OperationCanceledException)
            {
                JavaStatusText.Text = "❌ 下载已取消。";
                JavaDownloadProgress.Visibility = Visibility.Collapsed;
                JavaDownloadSpeedText.Visibility = Visibility.Collapsed;

                try
                {
                    string tempDir = Path.Combine(Path.GetTempPath(), "WML_Java_Download");
                    if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
                }
                catch { }
            }
            catch (Exception ex)
            {
                JavaStatusText.Text = $"❌ 下载或解压失败：{ex.Message}";
                JavaDownloadProgress.Visibility = Visibility.Collapsed;
                JavaDownloadSpeedText.Visibility = Visibility.Collapsed;
                await ShowDialogAsync("下载失败", ex.Message);
            }
            finally
            {
                _javaDownloadCts?.Dispose();
                _javaDownloadCts = null;

                btn.IsEnabled = true;
                CancelJavaButton.Visibility = Visibility.Collapsed;
                DownloadJavaButton.Visibility = Visibility.Visible;
                QuickJavaButton.Visibility = Visibility.Visible;
            }
        }

        private bool IsAprilFools(RemoteVersion version)
        {
            if (string.IsNullOrEmpty(version.Id) || string.IsNullOrEmpty(version.ReleaseTime)) return false;
            if (version.Type == "release") return false;
            if (version.ReleaseTime.Contains("-04-01T")) return true;
            var keywords = new[] { "3D Shareware", "_a_or_b", "potato", "oneblockatatime", "infinite", "1.RV", "love-and-hugs" };
            return keywords.Any(k => version.Id.Contains(k, StringComparison.OrdinalIgnoreCase));
        }

        private async void RefreshButton_Click(object sender, RoutedEventArgs e)
        {
            _isDataLoaded = false;
            await LoadVersionsAsync();
        }

        private void BackToLaunch_Click(object sender, RoutedEventArgs e)
        {
            Frame?.Navigate(typeof(Page1));
        }

        private void LatestVersion_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn) return;

            var id = (btn.Tag as string) == "snapshot" ? _latestSnapshotId : _latestReleaseId;
            if (string.IsNullOrEmpty(id)) return;

            Frame?.Navigate(typeof(Page5), id);
        }

        private async Task LoadVersionsAsync()
        {
            if (_isActive)
            {
                LoadingPanel.Visibility = Visibility.Visible;
                VersionGroupsScroll.Visibility = Visibility.Collapsed;
            }

            try
            {
                _allVersions = await DownloadService.GetVersionManifestAsync();
                _isDataLoaded = true;

                // 清单是在后台线程解析的，回来的时候页面可能已经被导航走了
                if (!_isActive) return;

                FillVersionGroups();
                FillLatestCard();

                LoadingPanel.Visibility = Visibility.Collapsed;
                VersionGroupsScroll.Visibility = Visibility.Visible;
            }
            catch (Exception ex)
            {
                LogService.Warn($"获取版本列表失败：{ex.Message}");

                if (!_isActive) return;

                LoadingPanel.Visibility = Visibility.Collapsed;
                await ShowDialogAsync("网络错误", $"获取版本列表失败：\n{ex.Message}");
            }
        }

        /// <summary>按 PCL 的分法把清单拆成 正式 / 预览 / 远古 / 愚人节 四组。</summary>
        /// <summary>
        /// 圆点笔刷只在 UI 线程造一次，之后所有条目共用。
        /// 以前这里是 900 个 new SolidColorBrush(...)，每个都是一次 COM 调用，
        /// 在调试器里随便一个失败就是 0x8000FFFF。
        /// </summary>
        private void EnsureDotBrushes()
        {
            if (_dotRelease != null) return;

            _dotRelease = new SolidColorBrush(Colors.DodgerBlue);
            _dotSnapshot = new SolidColorBrush(Colors.OrangeRed);
            _dotOld = new SolidColorBrush(Colors.Gray);
            _dotApril = new SolidColorBrush(Colors.Purple);
        }

        private void FillVersionGroups()
        {
            try
            {
                EnsureDotBrushes();

                var release = _allVersions.Where(v => v.Type == "release")
                                          .OrderByDescending(v => v.ReleaseTime).ToList();
                var april = _allVersions.Where(v => IsAprilFools(v))
                                        .OrderByDescending(v => v.ReleaseTime).ToList();
                var snapshot = _allVersions.Where(v => v.Type == "snapshot" && !IsAprilFools(v))
                                           .OrderByDescending(v => v.ReleaseTime).ToList();
                var old = _allVersions.Where(v => v.Type == "old_beta" || v.Type == "old_alpha")
                                      .OrderByDescending(v => v.ReleaseTime).ToList();

                foreach (var v in release) v.DotColor = _dotRelease;
                foreach (var v in snapshot) v.DotColor = _dotSnapshot;
                foreach (var v in old) v.DotColor = _dotOld;
                foreach (var v in april) v.DotColor = _dotApril;

                ReleaseVersionList.ItemsSource = release;
                SnapshotVersionList.ItemsSource = snapshot;
                OldVersionList.ItemsSource = old;
                AprilFoolsVersionList.ItemsSource = april;

                ReleaseGroupHeader.Text = $"正式版（{release.Count}）";
                SnapshotGroupHeader.Text = $"预览版（{snapshot.Count}）";
                OldGroupHeader.Text = $"远古版（{old.Count}）";
                AprilFoolsGroupHeader.Text = $"愚人节版（{april.Count}）";

                // 空组直接收起来，省得点开一片空白
                OldGroup.Visibility = old.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                AprilFoolsGroup.Visibility = april.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            catch (Exception ex)
            {
                // 以前是 catch {}，出了问题连日志都没有，只剩调试器弹窗
                LogService.Warn($"填充版本列表失败：{ex.Message}");
            }
        }

        private void FillLatestCard()
        {
            try
            {
                var latestRelease = _allVersions.Where(v => v.Type == "release")
                                                .OrderByDescending(v => v.ReleaseTime)
                                                .FirstOrDefault();
                var latestSnapshot = _allVersions.Where(v => v.Type == "snapshot" && !IsAprilFools(v))
                                                 .OrderByDescending(v => v.ReleaseTime)
                                                 .FirstOrDefault();

                if (latestRelease != null)
                {
                    _latestReleaseId = latestRelease.Id;
                    LatestReleaseName.Text = latestRelease.Id;
                    LatestReleaseInfo.Text = "最新正式版，发布于 " + FormatTime(latestRelease.ReleaseTime);
                    LatestReleaseButton.IsEnabled = true;
                }
                else
                {
                    LatestReleaseName.Text = "暂无";
                    LatestReleaseButton.IsEnabled = false;
                }

                if (latestSnapshot != null)
                {
                    _latestSnapshotId = latestSnapshot.Id;
                    LatestSnapshotName.Text = latestSnapshot.Id;
                    LatestSnapshotInfo.Text = "最新预览版，发布于 " + FormatTime(latestSnapshot.ReleaseTime);
                    LatestSnapshotButton.IsEnabled = true;
                }
                else
                {
                    LatestSnapshotName.Text = "暂无";
                    LatestSnapshotButton.IsEnabled = false;
                }
            }
            catch { }
        }

        /// <summary>2026-12-05T09:30:00+00:00 -> 2026/12/05 17:30</summary>
        private static string FormatTime(string iso)
        {
            if (string.IsNullOrWhiteSpace(iso)) return "未知时间";
            return DateTimeOffset.TryParse(iso, out var dt)
                ? dt.ToLocalTime().ToString("yyyy/MM/dd HH:mm")
                : iso;
        }

        private async void VersionListView_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is RemoteVersion selectedVersion)
                this.Frame.Navigate(typeof(Page5), selectedVersion.Id);
        }

        private async Task<ContentDialogResult> ShowDialogAsync(string title, string message, bool askToOpen = false)
        {
            if (this.XamlRoot == null) return ContentDialogResult.None;
            var dialog = new ContentDialog { Title = title, Content = new ScrollViewer { Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }, MaxHeight = 400 }, XamlRoot = this.XamlRoot };
            if (askToOpen) { dialog.PrimaryButtonText = "打开文件夹"; dialog.CloseButtonText = "关闭"; }
            else dialog.CloseButtonText = "确定";
            try { return await dialog.ShowAsync(); } catch { return ContentDialogResult.None; }
        }
    }

    public static class VersionComparer
    {
        public static int Compare(string v1, string v2)
        {
            if (v1 == v2) return 0;
            try
            {
                var cleanV1 = Regex.Match(v1, @"^\d+(\.\d+)*").Value;
                var cleanV2 = Regex.Match(v2, @"^\d+(\.\d+)*").Value;
                if (Version.TryParse(cleanV1, out var ver1) && Version.TryParse(cleanV2, out var ver2)) return ver1.CompareTo(ver2);
            }
            catch { }
            return string.Compare(v1, v2, StringComparison.OrdinalIgnoreCase);
        }
    }
}