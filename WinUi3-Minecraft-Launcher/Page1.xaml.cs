using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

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

        private async void Page1_Loaded(object sender, RoutedEventArgs e)
        {
            UpdateCurrentVersion();

            if (_loadedOnce) return;
            _loadedOnce = true;
            await LoadNewsAsync(false);
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            UpdateCurrentVersion();
        }

        private void UpdateCurrentVersion()
        {
            try
            {
                var cfg = ConfigService.Load();
                var name = cfg.ActiveVersionName;
                CurrentVersionText.Text = string.IsNullOrEmpty(name) ? "当前版本：未选择" : $"当前版本：{name}";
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

            // 接口的 intro / translator 经常是 null，空着就别留一行空白
            ReleaseIntroText.Text = card.Intro;
            ReleaseIntroText.Visibility = string.IsNullOrEmpty(card.Intro)
                ? Visibility.Collapsed : Visibility.Visible;

            var meta = $"Minecraft {card.VersionId}";
            if (!string.IsNullOrEmpty(card.Translator)) meta += $" · 翻译：{card.Translator}";
            ReleaseMetaText.Text = meta;

            FillVersionInfo(card);

            ReleaseOfficialButton.IsEnabled = !string.IsNullOrEmpty(card.OfficialLink);
            ReleaseWikiButton.IsEnabled = !string.IsNullOrEmpty(card.WikiLink);
            ReleaseInstallButton.IsEnabled = !string.IsNullOrEmpty(card.VersionId);

            if (!string.IsNullOrEmpty(card.ImageUrl))
            {
                var img = await ModrinthService.LoadImageAsync(card.ImageUrl);
                if (img != null) ReleaseImage.Source = img;
            }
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
            SnapshotCard.Visibility = Visibility.Collapsed;
            _snapshotUrl = null;

            try
            {
                var latest = await MojangVersionService.GetLatestAsync();
                if (latest == null || !latest.SnapshotIsNewer || latest.Snapshot == null) return;

                var snap = latest.Snapshot;

                // 顺手拿 Wiki 的要点和配图（可能没有页面，失败就算了）
                WikiUpdateSummary? wiki = null;
                try { wiki = await WikiVersionService.GetAsync(snap.Id); } catch { }

                SnapshotCard.Visibility = Visibility.Visible;
                SnapshotBadgeText.Text = BadgeFor(snap.Id);
                SnapshotTitleText.Text = snap.Id;

                var points = wiki?.Highlights?.Take(2).ToList() ?? new List<string>();
                SnapshotIntroText.Text = points.Count > 0
                    ? string.Join("；", points)
                    : "预览版本，具体改动见 Wiki。";
                SnapshotIntroText.Visibility = Visibility.Visible;

                var date = snap.ReleaseTime == default ? "" : $"发布于 {snap.ReleaseTime:yyyy-MM-dd HH:mm}";
                SnapshotMetaText.Text = date;

                _snapshotUrl = wiki?.Url ?? WikiVersionService.PageUrl(snap.Id);
                SnapshotOpenButton.IsEnabled = true;
                SnapshotInstallButton.IsEnabled = true;

                if (!string.IsNullOrEmpty(wiki?.ImageUrl))
                {
                    var img = await ModrinthService.LoadImageAsync(wiki!.ImageUrl);
                    if (img != null) SnapshotImage.Source = img;
                }
            }
            catch
            {
                SnapshotCard.Visibility = Visibility.Collapsed;
            }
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

        private async Task FillSnapshotAsync(NewsCardInfo? card)
        {
            if (card == null)
            {
                SnapshotCard.Visibility = Visibility.Collapsed;
                return;
            }

            SnapshotCard.Visibility = Visibility.Visible;
            _snapshotUrl = string.IsNullOrEmpty(card.OfficialLink) ? WikiVersionService.PageUrl(card.VersionId) : card.OfficialLink;
            SnapshotInstallButton.IsEnabled = !string.IsNullOrEmpty(card.VersionId);
            SnapshotBadgeText.Text = card.TypeBadge;
            SnapshotTitleText.Text = string.IsNullOrEmpty(card.Title) ? card.VersionId : card.Title;
            SnapshotIntroText.Text = card.Intro;

            var meta = $"Minecraft {card.VersionId}";
            if (!string.IsNullOrEmpty(card.Translator)) meta += $" · 翻译：{card.Translator}";
            SnapshotMetaText.Text = meta;

            SnapshotOpenButton.IsEnabled = !string.IsNullOrEmpty(card.OfficialLink);

            if (!string.IsNullOrEmpty(card.ImageUrl))
            {
                var img = await ModrinthService.LoadImageAsync(card.ImageUrl);
                if (img != null) SnapshotImage.Source = img;
            }
        }

        // ---------------- 交互 ----------------

        private async void RefreshNews_Click(object sender, RoutedEventArgs e) => await LoadNewsAsync(true);

        private async void RetryNews_Click(object sender, RoutedEventArgs e) => await LoadNewsAsync(true);

        private void ReleaseOfficial_Click(object sender, RoutedEventArgs e) => OpenUrl(_release?.OfficialLink);

        private void ReleaseWiki_Click(object sender, RoutedEventArgs e) => OpenUrl(_release?.WikiLink);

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
