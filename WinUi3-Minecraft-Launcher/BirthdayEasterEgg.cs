using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.UI;

namespace WinUi3_Minecraft_Launcher
{
    /// <summary>
    /// 12 月 8 日彩蛋：启动后铺一层彩带 + 一张生日卡，卡上可以真的给开发者写愿望。
    /// 正式版只在 12/8 出现；F5 调试时随时能看。
    /// 愿望的收件箱是 GitHub Issues —— 不架服务器也能真收到。
    /// </summary>
    public static class BirthdayEasterEgg
    {
        public const int BirthdayMonth = 12;
        public const int BirthdayDay = 8;

        /// <summary>收愿望的仓库（直接开预填好的 issue 新建页）。</summary>
        private const string RepositoryUrl = "https://github.com/CETROVO/WinUi3-Minecraft-Launcher";

        private const string OverlayTag = "WML_BIRTHDAY_OVERLAY";

        private static readonly Color[] ConfettiColors =
        {
            Color.FromArgb(255, 0x6E, 0xA8, 0xFF),
            Color.FromArgb(255, 0x66, 0xD9, 0xC3),
            Color.FromArgb(255, 0xFF, 0xD1, 0x66),
            Color.FromArgb(255, 0xFF, 0x8A, 0x8A),
            Color.FromArgb(255, 0xC9, 0x9B, 0xFF),
            Color.FromArgb(255, 0xFF, 0xFF, 0xFF)
        };

        public static bool IsBirthday(DateTime now)
            => now.Month == BirthdayMonth && now.Day == BirthdayDay;

        /// <summary>符合条件就在 host 上铺彩蛋层；重复调用只会有一层。</summary>
        public static void TryShow(Panel host)
        {
            if (host == null) return;

            if (host.Children.OfType<FrameworkElement>().Any(c => (c.Tag as string) == OverlayTag))
                return;

            var isRealBirthday = IsBirthday(DateTime.Now);
            var debugPreview = Debugger.IsAttached;

            if (!isRealBirthday && !debugPreview) return;

            var overlay = Build(host, isRealBirthday);
            overlay.Tag = OverlayTag;
            host.Children.Add(overlay);
        }

        // ================= 构建 =================

        private static Grid Build(Panel host, bool isRealBirthday)
        {
            var overlay = new Grid
            {
                Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x07, 0x0C, 0x16))
            };

            var confetti = new Canvas { IsHitTestVisible = false };
            overlay.Children.Add(confetti);

            var card = BuildCard(overlay, isRealBirthday);
            overlay.Children.Add(card);

            // 尺寸要等布局完成，Loaded 时才拿得到 ActualWidth
            overlay.Loaded += (_, __) =>
            {
                if (confetti.Children.Count > 0) return;
                SpawnConfetti(confetti, overlay.ActualWidth, overlay.ActualHeight);
            };

            return overlay;
        }

        private static Border BuildCard(Grid overlay, bool isRealBirthday)
        {
            var content = new StackPanel { Spacing = 12 };

            content.Children.Add(new TextBlock
            {
                Text = "🎂",
                FontSize = 50,
                HorizontalAlignment = HorizontalAlignment.Center
            });

            content.Children.Add(new TextBlock
            {
                Text = "生日快乐",
                FontSize = 32,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(Colors.White),
                HorizontalAlignment = HorizontalAlignment.Center
            });

            var subtitle = new TextBlock
            {
                Text = "12 月 8 日，生日快乐。\n今天许的愿，开发者真的能看到 —— 写下来，我照单全收。",
                FontSize = 13,
                LineHeight = 21,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.FromArgb(0xD0, 0xE6, 0xEE, 0xFF)),
                HorizontalAlignment = HorizontalAlignment.Center
            };
            content.Children.Add(subtitle);

            var wishBox = new TextBox
            {
                PlaceholderText = "写下想对开发者说的话，比如「希望下次更新别再内存泄漏」…",
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                Height = 86,
                MaxLength = 800,
                FontSize = 13,
                Margin = new Thickness(0, 4, 0, 0),
                Background = new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x44, 0x6E, 0xA8, 0xFF)),
                BorderThickness = new Thickness(1),
                Foreground = new SolidColorBrush(Colors.White),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12, 10, 12, 10)
            };
            content.Children.Add(wishBox);

            var actionButton = new Button
            {
                Content = "寄给开发者",
                Height = 38,
                MinWidth = 150,
                Padding = new Thickness(22, 0, 22, 0),
                CornerRadius = new CornerRadius(19),
                Background = new SolidColorBrush(Color.FromArgb(255, 0x00, 0x78, 0xD4)),
                BorderThickness = new Thickness(0),
                Foreground = new SolidColorBrush(Colors.White),
                HorizontalAlignment = HorizontalAlignment.Center
            };
            content.Children.Add(actionButton);

            var sendButton = new Button
            {
                Content = "打开 GitHub 发给我",
                Height = 34,
                Padding = new Thickness(18, 0, 18, 0),
                CornerRadius = new CornerRadius(17),
                Background = new SolidColorBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x55, 0x6E, 0xA8, 0xFF)),
                Foreground = new SolidColorBrush(Color.FromArgb(0xE0, 0xE6, 0xEE, 0xFF)),
                HorizontalAlignment = HorizontalAlignment.Center,
                Visibility = Visibility.Collapsed
            };
            content.Children.Add(sendButton);

            var hint = new TextBlock
            {
                Text = isRealBirthday ? "彩蛋一年一次，专属 12 月 8 日。" : "调试预览：正式版只在 12 月 8 日出现。",
                FontSize = 11,
                TextAlignment = TextAlignment.Center,
                Foreground = new SolidColorBrush(Color.FromArgb(0x66, 0xE6, 0xEE, 0xFF)),
                HorizontalAlignment = HorizontalAlignment.Center
            };
            content.Children.Add(hint);

            content.Children.Add(new TextBlock
            {
                Text = "—— WML",
                FontSize = 11,
                HorizontalAlignment = HorizontalAlignment.Right,
                Foreground = new SolidColorBrush(Color.FromArgb(0x55, 0xE6, 0xEE, 0xFF)),
                Margin = new Thickness(0, 0, 2, 0)
            });

            var submitted = false;
            var wishText = "";

            actionButton.Click += (_, __) =>
            {
                if (submitted)
                {
                    Close(overlay);
                    return;
                }

                var wish = (wishBox.Text ?? "").Trim();

                if (wish.Length == 0)
                {
                    subtitle.Text = "愿望还是空的 —— 写点什么吧，\n哪怕只写一句「希望下次更新别崩」。";
                    return;
                }

                if (wish.Length > 800) wish = wish.Substring(0, 800);

                wishText = wish;
                submitted = true;

                var savedPath = SaveWishLocally(wish);
                CopyToClipboard(wish);

                subtitle.Text = savedPath == null
                    ? "愿望已收好，也复制到剪贴板了。\n点下面的按钮发给我，我会看到。"
                    : $"愿望已收好，也复制到剪贴板了。\n本地留档：{savedPath}\n点下面的按钮发给我，我会看到。";

                wishBox.IsEnabled = false;
                wishBox.Visibility = Visibility.Collapsed;

                actionButton.Content = "关掉";
                sendButton.Visibility = Visibility.Visible;

                var pulse = new DoubleAnimation
                {
                    From = 1.0,
                    To = 0.4,
                    Duration = TimeSpan.FromMilliseconds(140),
                    AutoReverse = true,
                    EnableDependentAnimation = true
                };
                Storyboard.SetTarget(pulse, subtitle);
                Storyboard.SetTargetProperty(pulse, "Opacity");

                var sb = new Storyboard();
                sb.Children.Add(pulse);
                sb.Begin();
            };

            sendButton.Click += (_, __) => OpenWishIssue(wishText);

            var card = new Border
            {
                MaxWidth = 480,
                Margin = new Thickness(24),
                Padding = new Thickness(32, 26, 32, 24),
                CornerRadius = new CornerRadius(20),
                Background = new SolidColorBrush(Color.FromArgb(0xF2, 0x12, 0x1A, 0x2B)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x45, 0x6E, 0xA8, 0xFF)),
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Child = content,
                Opacity = 0,
                RenderTransform = new CompositeTransform { ScaleX = 0.94, ScaleY = 0.94 },
                RenderTransformOrigin = new Point(0.5, 0.5)
            };

            // 入场：淡入 + 轻微放大
            card.Loaded += (_, __) =>
            {
                var fade = new DoubleAnimation
                {
                    To = 1,
                    Duration = TimeSpan.FromMilliseconds(320),
                    EnableDependentAnimation = true
                };
                Storyboard.SetTarget(fade, card);
                Storyboard.SetTargetProperty(fade, "Opacity");

                var scaleX = new DoubleAnimation
                {
                    To = 1,
                    Duration = TimeSpan.FromMilliseconds(320),
                    EnableDependentAnimation = true,
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                Storyboard.SetTarget(scaleX, card);
                Storyboard.SetTargetProperty(scaleX, "(UIElement.RenderTransform).(CompositeTransform.ScaleX)");

                var scaleY = new DoubleAnimation
                {
                    To = 1,
                    Duration = TimeSpan.FromMilliseconds(320),
                    EnableDependentAnimation = true,
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                Storyboard.SetTarget(scaleY, card);
                Storyboard.SetTargetProperty(scaleY, "(UIElement.RenderTransform).(CompositeTransform.ScaleY)");

                var sb = new Storyboard();
                sb.Children.Add(fade);
                sb.Children.Add(scaleX);
                sb.Children.Add(scaleY);
                sb.Begin();
            };

            return card;
        }

        // ================= 愿望投递 =================

        /// <summary>本地留一份，方便开发者自己在机器上翻；返回路径，失败返回 null。</summary>
        private static string? SaveWishLocally(string wish)
        {
            try
            {
                var dir = System.IO.Path.Combine(AppPaths.Root, "Logs", "wishes");
                Directory.CreateDirectory(dir);

                var file = System.IO.Path.Combine(dir, $"wish-{DateTime.Now:yyyyMMdd-HHmmss}.txt");

                File.WriteAllText(file,
                    $"时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}\n" +
                    $"版本：{CurrentVersion()}\n" +
                    $"来源：12 月 8 日生日彩蛋\n\n" +
                    wish);

                return file;
            }
            catch
            {
                return null;
            }
        }

        private static void CopyToClipboard(string text)
        {
            try
            {
                var package = new DataPackage();
                package.SetText(text);
                Clipboard.SetContent(package);
            }
            catch { }
        }

        /// <summary>打开预填好的 issue 新建页，用户点一下 Submit 就到我这儿了。</summary>
        private static void OpenWishIssue(string wish)
        {
            try
            {
                var title = Uri.EscapeDataString("【12.8 生日许愿】");
                var body = Uri.EscapeDataString(
                    $"来自 12 月 8 日生日彩蛋的愿望：\n\n{wish}\n\n---\n时间：{DateTime.Now:yyyy-MM-dd HH:mm}\n版本：{CurrentVersion()}");

                var url = $"{RepositoryUrl}/issues/new?title={title}&body={body}";

                // URL 太长浏览器会截断，这种时候退回仓库主页，让用户自己粘贴剪贴板
                if (url.Length > 7500)
                    url = RepositoryUrl;

                // 绿色版是 unpackaged，LaunchUriAsync 偶尔会被系统拦，直接交给 shell 更稳
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch { }
        }

        private static string CurrentVersion()
        {
            try
            {
                var version = typeof(App).Assembly.GetName().Version;
                return version == null ? "unknown" : version.ToString();
            }
            catch
            {
                return "unknown";
            }
        }

        // ================= 彩带 =================

        private static void SpawnConfetti(Canvas canvas, double width, double height)
        {
            if (width <= 0 || height <= 0) return;

            var random = new Random();

            for (var i = 0; i < 54; i++)
            {
                var w = random.Next(4, 8);
                var h = random.Next(9, 16);

                var piece = new Rectangle
                {
                    Width = w,
                    Height = h,
                    RadiusX = 2,
                    RadiusY = 2,
                    Fill = new SolidColorBrush(ConfettiColors[random.Next(ConfettiColors.Length)]),
                    Opacity = 0.7
                };

                Canvas.SetLeft(piece, random.NextDouble() * width);
                Canvas.SetTop(piece, -30);
                canvas.Children.Add(piece);

                var duration = TimeSpan.FromSeconds(4.5 + random.NextDouble() * 5.5);

                var fall = new DoubleAnimation
                {
                    From = -30,
                    To = height + 40,
                    Duration = new Duration(duration),
                    BeginTime = TimeSpan.FromSeconds(random.NextDouble() * 4),
                    RepeatBehavior = RepeatBehavior.Forever,
                    EnableDependentAnimation = true
                };
                Storyboard.SetTarget(fall, piece);
                Storyboard.SetTargetProperty(fall, "(Canvas.Top)");

                // 左右轻微飘：让彩带不是直上直下的塑料感
                var sway = new DoubleAnimation
                {
                    From = random.NextDouble() * width,
                    To = random.NextDouble() * width,
                    Duration = new Duration(duration),
                    BeginTime = fall.BeginTime,
                    RepeatBehavior = RepeatBehavior.Forever,
                    EnableDependentAnimation = true,
                    AutoReverse = true
                };
                Storyboard.SetTarget(sway, piece);
                Storyboard.SetTargetProperty(sway, "(Canvas.Left)");

                var sb = new Storyboard();
                sb.Children.Add(fall);
                sb.Children.Add(sway);
                sb.Begin();
            }
        }

        // ================= 关闭 =================

        private static void Close(Grid overlay)
        {
            var fade = new DoubleAnimation
            {
                To = 0,
                Duration = TimeSpan.FromMilliseconds(260),
                EnableDependentAnimation = true
            };
            Storyboard.SetTarget(fade, overlay);
            Storyboard.SetTargetProperty(fade, "Opacity");

            var sb = new Storyboard();
            sb.Children.Add(fade);

            sb.Completed += (_, __) =>
            {
                if (overlay.Parent is Panel panel)
                    panel.Children.Remove(overlay);
            };

            sb.Begin();
        }
    }
}
