using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Windows.UI;

namespace WinUi3_Minecraft_Launcher
{
    /// <summary>
    /// 启动页 = 仿新闻主页（纯原生控件，不走 WebView2）。
    /// 数据来自「最亮的信标」的 PCL2 新闻主页 API，本地缓存 30 分钟。
    /// </summary>
    public sealed partial class Page1 : Page
    {
        private NewsCardInfo? _release;
        private NewsCardInfo? _snapshot;
        private string? _wikiUrl;
        private string? _snapshotUrl;
        private List<string> _updateItems = new();
        private bool _updateExpanded;
        private const int UpdatePreviewCount = 12;
        private bool _isLoading;
        private bool _loadedOnce;

        public Page1()
        {
            this.InitializeComponent();
            this.Loaded += Page1_Loaded;
        }

        private bool _avatarHooked;

        private async void Page1_Loaded(object sender, RoutedEventArgs e)
        {
            // 头像是主窗口异步拉的，拉完再同步过来，别在页面里再实现一遍皮肤站逻辑。
            // 这里才订阅是因为本页在 MainWindow 构造里就被 Navigate 出来，那时 App.MainWindow 还没赋值。
            if (!_avatarHooked && App.MainWindow is MainWindow mw)
            {
                _avatarHooked = true;
                mw.AvatarUpdated += () => DispatcherQueue.TryEnqueue(RefreshWorkbenchAccount);
            }

            ApplyWorkbenchLayout();
            UpdateCurrentVersion();

            if (!_runningHooked)
            {
                _runningHooked = true;
                RunningInstanceService.Instance.Changed += () =>
                    DispatcherQueue.TryEnqueue(RefreshLaunchButton);
            }
            RefreshLaunchButton();

            if (_loadedOnce) return;
            _loadedOnce = true;
            await LoadNewsAsync(false);
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            ApplyWorkbenchLayout();
            UpdateCurrentVersion();
        }

        private void UpdateCurrentVersion()
        {
            try
            {
                var cfg = ConfigService.Load();
                var name = cfg.ActiveVersionName;
                CurrentVersionText.Text = string.IsNullOrEmpty(name) ? "当前版本：未选择" : $"当前版本：{name}";

                if (_workbenchMode)
                    WorkbenchVersionText.Text = string.IsNullOrEmpty(name) ? "未选择版本" : name;
            }
            catch { }
        }

        // ---------------- 新闻加载 ----------------

        private async Task LoadNewsAsync(bool force)
        {
            if (_isLoading) return;
            _isLoading = true;

            LoadingPanel.Visibility = Visibility.Visible;
            EmptyPanel.Visibility = Visibility.Collapsed;
            RefreshNewsButton.IsEnabled = false;
            NewsStatusText.Text = "正在获取…";

            try
            {
                var feed = await NewsService.LoadAsync(force);
                _release = feed.Release;
                _snapshot = feed.Snapshot;

                var source = feed.FromCache ? "缓存" : "在线";
                NewsStatusText.Text = feed.HasAny
                    ? $"数据更新于 {NewsService.FormatFetchedAt(feed.FetchedAt)}（{source}）"
                    : "";

                await FillReleaseAsync(feed.Release);
                await FillSnapshotAsync(feed.Snapshot);

                // 信标在「最新是正式版」时不给快照，这里用 Mojang 清单补一张最新预览版卡
                if (feed.Snapshot == null)
                    await FillSnapshotFromMojangAsync();

                // Wiki 正文单独拉，失败不影响上面两张卡
                await FillUpdateAsync(feed.Release?.VersionId ?? feed.Snapshot?.VersionId);

                // 往期更新（最近几个正式版，逐条取 Wiki 摘要）
                await FillHistoryAsync();

                LoadingPanel.Visibility = Visibility.Collapsed;

                if (!feed.HasAny)
                {
                    EmptyText.Text = "接口没有返回版本信息，稍后再试试。";
                    EmptyPanel.Visibility = Visibility.Visible;
                }
            }
            catch (Exception ex)
            {
                LoadingPanel.Visibility = Visibility.Collapsed;
                EmptyText.Text = $"没能获取到新闻：{ex.Message}";
                EmptyPanel.Visibility = Visibility.Visible;
                NewsStatusText.Text = "获取失败";
            }
            finally
            {
                _isLoading = false;
                RefreshNewsButton.IsEnabled = true;
            }
        }

        private async Task FillReleaseAsync(NewsCardInfo? card)
        {
            if (card == null)
            {
                ReleaseCard.Visibility = Visibility.Collapsed;
                return;
            }

            ReleaseCard.Visibility = Visibility.Visible;
            ReleaseBadgeText.Text = card.TypeBadge;
            ReleaseTitleText.Text = string.IsNullOrEmpty(card.Title) ? card.VersionId : card.Title;
            ReleasePlaceholderText.Text = string.IsNullOrEmpty(card.VersionId) ? "Minecraft" : card.VersionId;

            // 接口的 intro / translator 经常是 null，空着就别留一行空白
            ReleaseIntroText.Text = card.Intro;
            ReleaseIntroText.Visibility = string.IsNullOrEmpty(card.Intro)
                ? Visibility.Collapsed : Visibility.Visible;

            var meta = $"Minecraft {card.VersionId}";
            if (!string.IsNullOrEmpty(card.Translator)) meta += $" · 翻译：{card.Translator}";
            ReleaseMetaText.Text = meta;

            FillVersionInfo(card);

            ReleaseWikiButton.IsEnabled = !string.IsNullOrEmpty(card.WikiLink) || !string.IsNullOrEmpty(card.OfficialLink);
            ReleaseInstallButton.IsEnabled = !string.IsNullOrEmpty(card.VersionId);

            // 图片走后台：文字先上屏，图回来自动补
            if (!string.IsNullOrEmpty(card.ImageUrl))
                _ = LoadImageIntoAsync(card.ImageUrl, ReleaseImage);
        }

        /// <summary>把图片装到指定 Image 上。失败静默，卡片先有文字比先有图重要。</summary>
        private async Task LoadImageIntoAsync(string url, Image target)
        {
            try
            {
                var img = await ModrinthService.LoadImageAsync(url);
                if (img == null) return;

                DispatcherQueue.TryEnqueue(() =>
                {
                    // 图到了再淡入，占位的渐变和版本号就自然被盖住
                    target.OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(220) };
                    target.Source = img;
                    target.Opacity = 1;
                });
            }
            catch { }
        }

        private void FillVersionInfo(NewsCardInfo? card)
        {
            if (card == null)
            {
                VersionInfoCard.Visibility = Visibility.Collapsed;
                return;
            }

            VersionInfoCard.Visibility = Visibility.Visible;
            InfoVersionText.Text = string.IsNullOrEmpty(card.VersionId) ? "-" : card.VersionId;
            InfoTypeText.Text = card.TypeBadge;
            InfoTranslatorText.Text = string.IsNullOrEmpty(card.Translator) ? "未标注" : card.Translator;
            ServerJarButton.IsEnabled = !string.IsNullOrEmpty(card.ServerJar);
        }

        private async Task FillSnapshotFromMojangAsync()
        {
            SetSnapshotVisible(false);
            _snapshotUrl = null;

            try
            {
                var latest = await MojangVersionService.GetLatestAsync();
                if (latest?.Snapshot == null) return;

                var snap = latest.Snapshot;

                var date = snap.ReleaseTime == default ? "" : $"发布于 {snap.ReleaseTime:yyyy-MM-dd HH:mm}";

                // 刚发正式版时，最新快照通常早它一天（比如 26.4.1-rc-4 → 26.4.1），如实标出来
                if (latest.Release != null && snap.ReleaseTime != default && snap.ReleaseTime <= latest.Release.ReleaseTime)
                    date += " · 早于当前正式版";

                // 先用清单里就有的信息把卡打出来，别等 Wiki（那边 15 秒超时，等它整张卡都白了）
                SetSnapshotVisible(true);
                SnapshotBadgeText.Text = BadgeFor(snap.Id);
                SnapshotTitleText.Text = snap.Id;
                SnapshotPlaceholderText.Text = snap.Id;
                SnapshotIntroText.Text = "正在从 Wiki 获取改动要点…";
                SnapshotMetaText.Text = date;
                _snapshotUrl = WikiVersionService.PageUrl(snap.Id);
                SnapshotOpenButton.IsEnabled = true;
                SnapshotInstallButton.IsEnabled = true;

                // Wiki 要点 + 配图后台补
                _ = LoadSnapshotExtrasAsync(snap.Id);
            }
            catch
            {
                SetSnapshotVisible(false);
            }
        }

        /// <summary>Wiki 的要点与配图是后补的，慢也不影响卡片先显示。</summary>
        private async Task LoadSnapshotExtrasAsync(string versionId)
        {
            try
            {
                var wiki = await WikiVersionService.GetAsync(versionId);

                var points = wiki?.Highlights?.Take(2).ToList() ?? new List<string>();
                if (points.Count > 0)
                {
                    var text = string.Join("；", points);
                    DispatcherQueue.TryEnqueue(() => SnapshotIntroText.Text = text);
                }
                else
                {
                    DispatcherQueue.TryEnqueue(() => SnapshotIntroText.Text = "预览版本，具体改动见 Wiki。");
                }

                if (!string.IsNullOrEmpty(wiki?.Url))
                    _snapshotUrl = wiki.Url;

                if (!string.IsNullOrEmpty(wiki?.ImageUrl))
                    await LoadImageIntoAsync(wiki!.ImageUrl, SnapshotImage);
            }
            catch { }
        }

        private static string BadgeFor(string versionId)
        {
            var id = versionId.ToLowerInvariant();
            if (id.Contains("-rc")) return "发布候选";
            if (id.Contains("-pre")) return "预发布版";
            if (id.Contains("snapshot")) return "快照版";
            if (id.Contains("april")) return "愚人节版";
            return "预览版";
        }

        private async Task FillHistoryAsync()
        {
            HistoryPanel.Children.Clear();
            HistoryCard.Visibility = Visibility.Collapsed;

            try
            {
                var latest = await MojangVersionService.GetLatestAsync();
                if (latest == null || latest.RecentReleases.Count <= 1) return;

                var past = latest.RecentReleases.Skip(1).Take(4).ToList();
                if (past.Count == 0) return;

                HistoryCard.Visibility = Visibility.Visible;

                foreach (var entry in past)
                {
                    var wiki = await WikiVersionService.GetAsync(entry.Id);
                    var summary = wiki.Highlights.FirstOrDefault() ?? "查看该版本的完整更新内容";

                    HistoryPanel.Children.Add(BuildHistoryRow(entry.Id, summary, wiki.Url));
                }
            }
            catch
            {
                HistoryCard.Visibility = Visibility.Collapsed;
            }
        }

        private UIElement BuildHistoryRow(string versionId, string summary, string url)
        {
            var grid = new Grid { ColumnSpacing = 12, Padding = new Thickness(8, 7, 8, 7) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var ver = new TextBlock
            {
                Text = versionId,
                FontSize = 13,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                MinWidth = 72,
                Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 0xE8, 0xE8, 0xE8))
            };

            var desc = new TextBlock
            {
                Text = summary,
                FontSize = 12,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextWrapping = TextWrapping.NoWrap,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 0x9A, 0x9A, 0x9A))
            };

            var arrow = new FontIcon
            {
                Glyph = "\uE76C",
                FontSize = 10,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 0x80, 0x80, 0x80))
            };

            Grid.SetColumn(ver, 0);
            Grid.SetColumn(desc, 1);
            Grid.SetColumn(arrow, 2);
            grid.Children.Add(ver);
            grid.Children.Add(desc);
            grid.Children.Add(arrow);

            var button = new Button
            {
                Content = grid,
                Tag = url,
                Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.Colors.Transparent),
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            button.Click += (s, e) => OpenUrl((s as Button)?.Tag as string);

            return button;
        }

        private async Task FillUpdateAsync(string? versionId)
        {
            HighlightsPanel.Children.Clear();
            UpdateFootText.Text = "";
            ExpandUpdateButton.Visibility = Visibility.Collapsed;
            _updateItems = new List<string>();
            _updateExpanded = false;
            _wikiUrl = null;

            if (string.IsNullOrEmpty(versionId))
            {
                UpdateCard.Visibility = Visibility.Collapsed;
                return;
            }

            UpdateCard.Visibility = Visibility.Visible;

            try
            {
                var summary = await WikiVersionService.GetAsync(versionId);

                if (!summary.HasAny)
                {
                    UpdateCard.Visibility = Visibility.Collapsed;
                    return;
                }

                _wikiUrl = summary.Url;
                _updateItems = summary.Highlights;

                RenderUpdateItems();

                var foot = $"共 {_updateItems.Count} 项改动";
                if (summary.FixCount > 0) foot += $"，修复 {summary.FixCount} 个漏洞";
                UpdateFootText.Text = foot;
            }
            catch
            {
                UpdateCard.Visibility = Visibility.Collapsed;
            }
        }

        private void RenderUpdateItems()
        {
            HighlightsPanel.Children.Clear();

            var take = _updateExpanded ? _updateItems.Count : Math.Min(UpdatePreviewCount, _updateItems.Count);

            for (int i = 0; i < take; i++)
            {
                var row = new Grid { ColumnSpacing = 8 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var dot = new TextBlock
                {
                    Text = "·",
                    FontSize = 13,
                    VerticalAlignment = VerticalAlignment.Top,
                    Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 0x9A, 0x9A, 0x9A))
                };

                var text = new TextBlock
                {
                    Text = _updateItems[i],
                    FontSize = 12.5,
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 18,
                    Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 0xD0, 0xD0, 0xD0))
                };

                Grid.SetColumn(dot, 0);
                Grid.SetColumn(text, 1);
                row.Children.Add(dot);
                row.Children.Add(text);
                HighlightsPanel.Children.Add(row);
            }

            if (_updateItems.Count > UpdatePreviewCount)
            {
                ExpandUpdateButton.Visibility = Visibility.Visible;
                ExpandUpdateText.Text = _updateExpanded
                    ? "收起"
                    : $"展开全部 {_updateItems.Count} 条";
            }
            else
            {
                ExpandUpdateButton.Visibility = Visibility.Collapsed;
            }
        }

        private void ExpandUpdate_Click(object sender, RoutedEventArgs e)
        {
            _updateExpanded = !_updateExpanded;
            RenderUpdateItems();
        }

        /// <summary>
        /// 快照卡有没有内容决定正式版占半栏还是整行。
        /// 接口不给快照时，右边留一个大空洞很难看，干脆让正式版铺满。
        /// </summary>
        private void SetSnapshotVisible(bool visible)
        {
            SnapshotCard.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
            Grid.SetColumnSpan(ReleaseCard, visible ? 1 : 2);
        }

        private async Task FillSnapshotAsync(NewsCardInfo? card)
        {
            if (card == null)
            {
                SetSnapshotVisible(false);
                return;
            }

            SetSnapshotVisible(true);
            _snapshotUrl = string.IsNullOrEmpty(card.OfficialLink) ? WikiVersionService.PageUrl(card.VersionId) : card.OfficialLink;
            SnapshotInstallButton.IsEnabled = !string.IsNullOrEmpty(card.VersionId);
            SnapshotBadgeText.Text = card.TypeBadge;
            SnapshotTitleText.Text = string.IsNullOrEmpty(card.Title) ? card.VersionId : card.Title;
            SnapshotPlaceholderText.Text = card.VersionId ?? "";
            SnapshotIntroText.Text = card.Intro;

            var meta = $"Minecraft {card.VersionId}";
            if (!string.IsNullOrEmpty(card.Translator)) meta += $" · 翻译：{card.Translator}";
            SnapshotMetaText.Text = meta;

            SnapshotOpenButton.IsEnabled = !string.IsNullOrEmpty(card.OfficialLink);

            if (!string.IsNullOrEmpty(card.ImageUrl))
                _ = LoadImageIntoAsync(card.ImageUrl, SnapshotImage);
        }

        // ---------------- 交互 ----------------

        private async void RefreshNews_Click(object sender, RoutedEventArgs e) => await LoadNewsAsync(true);

        private async void RetryNews_Click(object sender, RoutedEventArgs e) => await LoadNewsAsync(true);

        /// <summary>
        /// 离谱功能：启动基岩版。基岩版是商店里的 UWP 应用，这里只负责找包、拉起来。
        /// </summary>
        private async void LaunchBedrock_Click(object sender, RoutedEventArgs e)
            => await LaunchBedrockFlowAsync(sender as Button);

        private async Task LaunchBedrockFlowAsync(Button? trigger)
        {
            if (trigger != null) trigger.IsEnabled = false;

            try
            {
                var list = await BedrockService.DetectAsync();

                if (list.Count == 0)
                {
                    var r = await ShowBedrockDialogAsync(
                        "没找到基岩版",
                        "这台电脑上没有安装 Minecraft 基岩版（Windows 版）。\n\n"
                        + "你可以从微软商店安装；如果已经有合法的 .msixbundle / .appx 安装包，也可以直接选择本地包旁加载。",
                        primary: "选择本地安装包",
                        secondary: "打开微软商店");
                    if (r == ContentDialogResult.Primary)
                        await InstallBedrockFromLocalPackageAsync();
                    else if (r == ContentDialogResult.Secondary)
                        BedrockService.OpenStore();
                    return;
                }

                BedrockInstall? target = null;

                if (list.Count == 1)
                {
                    target = list[0];
                }
                else
                {
                    // 正式 + 预览都装了，让用户自己挑
                    var combo = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0 };
                    foreach (var item in list)
                        combo.Items.Add(new ComboBoxItem
                        {
                            Content = string.IsNullOrEmpty(item.Version)
                                ? item.DisplayName
                                : $"{item.DisplayName}　{item.Version}",
                            Tag = item
                        });

                    var pick = new ContentDialog
                    {
                        Title = "要启动哪一个",
                        Content = combo,
                        PrimaryButtonText = "启动",
                        CloseButtonText = "取消",
                        DefaultButton = ContentDialogButton.Primary,
                        XamlRoot = this.XamlRoot
                    };

                    if (await pick.ShowAsync() != ContentDialogResult.Primary) return;
                    if (combo.SelectedItem is ComboBoxItem selected && selected.Tag is BedrockInstall picked)
                        target = picked;
                }

                if (target == null) return;

                var (ok, message) = BedrockService.Launch(target);
                if (ok)
                {
                    NewsStatusText.Text = $"已请求启动 {target.DisplayName}，首次打开可能要等几秒。";
                }
                else
                {
                    await ShowBedrockDialogAsync("启动失败", message);
                }
            }
            catch (Exception ex)
            {
                LogService.Warn($"[Bedrock] 启动流程异常：{ex.Message}");
                await ShowBedrockDialogAsync("启动失败", ex.Message);
            }
            finally
            {
                if (trigger != null) trigger.IsEnabled = true;
            }
        }

        private async Task<ContentDialogResult> ShowBedrockDialogAsync(
            string title, string message, string primary = "", string close = "知道了", string secondary = "")
        {
            var dialog = new ContentDialog
            {
                Title = title,
                Content = new ScrollViewer
                {
                    MaxHeight = 400,
                    Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }
                },
                XamlRoot = this.XamlRoot
            };

            if (!string.IsNullOrEmpty(primary)) dialog.PrimaryButtonText = primary;
            if (!string.IsNullOrEmpty(secondary)) dialog.SecondaryButtonText = secondary;
            dialog.CloseButtonText = close;

            try { return await dialog.ShowAsync(); }
            catch { return ContentDialogResult.None; }
        }

        /// <summary>选择本地 MSIX 包并调用 Add-AppxPackage 旁加载安装基岩版。</summary>
        private async Task InstallBedrockFromLocalPackageAsync()
        {
            try
            {
                var picker = new Windows.Storage.Pickers.FileOpenPicker
                {
                    ViewMode = Windows.Storage.Pickers.PickerViewMode.List,
                    SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.Downloads
                };
                picker.FileTypeFilter.Add(".msixbundle");
                picker.FileTypeFilter.Add(".appxbundle");
                picker.FileTypeFilter.Add(".msix");
                picker.FileTypeFilter.Add(".appx");

                if (App.MainWindow is Window mw)
                {
                    var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(mw);
                    WinRT.Interop.InitializeWithWindow.Initialize(picker, hwnd);
                }

                var file = await picker.PickSingleFileAsync();
                if (file == null) return;

                NewsStatusText.Text = $"正在安装 {file.Name} …";

                var progress = new Progress<string>(line =>
                {
                    if (!string.IsNullOrWhiteSpace(line))
                        NewsStatusText.Text = line.Length > 120 ? line[^120..] : line;
                });

                var (ok, message) = await BedrockSideloadService.InstallAsync(file.Path, progress);

                await ShowBedrockDialogAsync(
                    ok ? "安装完成" : "安装失败",
                    message,
                    primary: ok ? "重新检测启动" : "知道了");

                if (ok)
                {
                    // 直接再走一遍启动流程，让用户选版本/拉起
                    await LaunchBedrockFlowAsync(null);
                }
            }
            catch (Exception ex)
            {
                await ShowBedrockDialogAsync("安装出错", ex.Message);
            }
        }

        // ---------------- 工作台布局 ----------------

        private bool _workbenchMode;
        private bool _bedrockEdition;

        /// <summary>
        /// 工作台模式：主页左边立起一列（账户卡 + 版本卡），右边照旧是新闻；
        /// 经典模式把这一列宽度收成 0，整页和以前一模一样。切换只改宽度和可见性，页面不重建。
        /// </summary>
        private void ApplyWorkbenchLayout()
        {
            try
            {
                // 优先用主窗口记着的模式（设置页刚切完，配置可能还没落盘）
                _workbenchMode = MainWindow.CurrentUiMode >= 0
                    ? MainWindow.CurrentUiMode == 1
                    : ConfigService.Load().UiMode == 1;

                WorkbenchColumn.Width = _workbenchMode ? new GridLength(340) : new GridLength(0);
                WorkbenchLeftPanel.Visibility = _workbenchMode ? Visibility.Visible : Visibility.Collapsed;
                HomeFooter.Visibility = _workbenchMode ? Visibility.Collapsed : Visibility.Visible;

                if (_workbenchMode)
                {
                    RefreshWorkbenchAccount();
                    RefreshWorkbenchVersion();
                }
            }
            catch (Exception ex)
            {
                LogService.Warn($"[UI] 工作台布局应用失败：{ex.Message}");
            }
        }

        /// <summary>主窗口切模式时直接喊一声，不用等导航。</summary>
        public void RefreshWorkbenchLayout() => ApplyWorkbenchLayout();

        private void RefreshWorkbenchAccount()
        {
            if (!_workbenchMode || WorkbenchPlayerName == null) return;

            try
            {
                var acc = AccountService.Current;
                WorkbenchPlayerName.Text = string.IsNullOrWhiteSpace(acc.Username) ? "未登录" : acc.Username;
                WorkbenchAccountType.Text = AccountService.GetTypeDisplayName();

                var src = (App.MainWindow as MainWindow)?.TryGetAvatarSource();
                WorkbenchAvatarImage.Source = src;
                WorkbenchAvatarImage.Visibility = src != null ? Visibility.Visible : Visibility.Collapsed;
                WorkbenchDefaultAvatarIcon.Visibility = src != null ? Visibility.Collapsed : Visibility.Visible;
            }
            catch { }
        }

        private void RefreshWorkbenchVersion()
        {
            if (WorkbenchVersionText == null) return;

            try
            {
                var name = ConfigService.Load().ActiveVersionName;
                WorkbenchVersionText.Text = string.IsNullOrEmpty(name) ? "未选择版本" : name;
            }
            catch { }
        }

        private void WorkbenchAccount_Tapped(object sender, TappedRoutedEventArgs e)
        {
            (App.MainWindow as MainWindow)?.OpenAccountDialog();
        }

        private void WorkbenchInstanceManager_Click(object sender, RoutedEventArgs e)
        {
            (App.MainWindow as MainWindow)?.OpenInstanceManager();
        }

        /// <summary>Java 版 / 基岩版 两个小胶囊，选中那个是蓝底白字。</summary>
        private void WorkbenchEdition_Click(object sender, RoutedEventArgs e)
        {
            _bedrockEdition = (sender as FrameworkElement)?.Tag as string == "Bedrock";

            var accent = new SolidColorBrush(Color.FromArgb(0xFF, 0x00, 0x78, 0xD4));
            var clear = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
            var white = new SolidColorBrush(Microsoft.UI.Colors.White);
            var gray = new SolidColorBrush(Color.FromArgb(0xCC, 0x90, 0x90, 0x90));

            WorkbenchJavaChip.Background = _bedrockEdition ? clear : accent;
            WorkbenchBedrockChip.Background = _bedrockEdition ? accent : clear;
            WorkbenchJavaChip.Foreground = _bedrockEdition ? gray : white;
            WorkbenchBedrockChip.Foreground = _bedrockEdition ? white : gray;

            WorkbenchLaunchButton.Content = _bedrockEdition ? "启动基岩版" : "启动游戏";
        }

        private bool _runningHooked;

        /// <summary>按正在运行的实例数刷新启动按钮：0=启动游戏，1=实例名，多=N 个实例。</summary>
        private void RefreshLaunchButton()
        {
            try
            {
                if (_bedrockEdition || WorkbenchLaunchButton == null) return;

                var svc = RunningInstanceService.Instance;
                if (svc.Count == 0)
                {
                    WorkbenchLaunchButton.Content = "启动游戏";
                }
                else if (svc.Count == 1)
                {
                    var t = svc.Single?.Title ?? "Minecraft";
                    WorkbenchLaunchButton.Content = $"正在运行 · {t}";
                }
                else
                {
                    WorkbenchLaunchButton.Content = $"正在运行 · {svc.Count} 个实例";
                }
            }
            catch { }
        }

        /// <summary>多个实例时弹下拉，选一个把窗口提到最前。</summary>
        private void ShowRunningInstancesMenu()
        {
            try
            {
                var menu = new MenuFlyout();
                foreach (var inst in RunningInstanceService.Instance.Items)
                {
                    var item = new MenuFlyoutItem
                    {
                        Text = $"{inst.Title}（PID {inst.Pid}）"
                    };
                    var target = inst;
                    item.Click += (_, _) =>
                    {
                        if (!target.FocusWindow())
                            NewsStatusText.Text = "没能把该窗口提到前台，它可能还在加载或已经退出。";
                    };
                    menu.Items.Add(item);
                }

                menu.ShowAt(WorkbenchLaunchButton,
                    new Windows.Foundation.Point(0, WorkbenchLaunchButton.ActualHeight + 4));
            }
            catch { }
        }

        private async void WorkbenchLaunch_Click(object sender, RoutedEventArgs e)
        {
            if (_bedrockEdition)
            {
                await LaunchBedrockFlowAsync(sender as Button);
                return;
            }

            // 已有运行实例时，这个按钮变成“实例切换器”，而不是再开一个
            var running = RunningInstanceService.Instance;
            if (running.Count == 1)
            {
                running.Single?.FocusWindow();
                return;
            }
            if (running.Count > 1)
            {
                ShowRunningInstancesMenu();
                return;
            }

            (App.MainWindow as MainWindow)?.TriggerLaunch();
        }

        private void ReleaseWiki_Click(object sender, RoutedEventArgs e)
        {
            // R wiki：优先 Wiki 页面，没给就退回官方更新日志
            OpenUrl(_release?.WikiLink ?? _release?.OfficialLink);
        }

        private void SnapshotOpen_Click(object sender, RoutedEventArgs e) => OpenUrl(_snapshotUrl ?? _snapshot?.OfficialLink);

        private void SnapshotInstall_Click(object sender, RoutedEventArgs e)
        {
            var id = _snapshot?.VersionId;
            if (string.IsNullOrEmpty(id)) id = SnapshotTitleText.Text;
            if (string.IsNullOrEmpty(id)) return;
            Frame?.Navigate(typeof(Page5), id);
        }

        private void ReleaseInstall_Click(object sender, RoutedEventArgs e)
        {
            var id = _release?.VersionId;
            if (string.IsNullOrEmpty(id)) return;
            Frame?.Navigate(typeof(Page5), id);
        }

        private void OpenVersionSelect_Click(object sender, RoutedEventArgs e) => Frame?.Navigate(typeof(Page10));

        private void ServerJar_Click(object sender, RoutedEventArgs e) => OpenUrl(_release?.ServerJar);

        private void MoreNews_Click(object sender, RoutedEventArgs e) => OpenUrl("https://news.bugjump.net/");

        private void WikiPage_Click(object sender, RoutedEventArgs e) => OpenUrl(_wikiUrl ?? (_release != null ? WikiVersionService.PageUrl(_release.VersionId) : null));

        private static void OpenUrl(string? url)
        {
            if (string.IsNullOrEmpty(url)) return;
            try { Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true }); }
            catch { }
        }
    }
}
