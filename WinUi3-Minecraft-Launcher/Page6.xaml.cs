using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Windows.UI;

namespace WinUi3_Minecraft_Launcher
{
    public sealed partial class Page6 : Page
    {
        public Page6()
        {
            this.InitializeComponent();
            this.Loaded += Page6_Loaded;
        }

        private void Page6_Loaded(object sender, RoutedEventArgs e)
        {
            RefreshBegButtonText();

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

        }

        private void ShowTreasure()
        {
            MoreContentScroll.Visibility = Visibility.Collapsed;
            TreasurePanel.Visibility = Visibility.Visible;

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

        // ================= 清理游戏日志 =================

        /// <summary>
        /// 收集所有需要清理的日志目录（白名单，只认 logs / crash-reports）：
        /// - 每个 .minecraft 根下的 logs、crash-reports
        /// - versions/*/logs、versions/*/crash-reports
        /// 不碰 saves / mods / config，也不碰启动器自己的 Logs。
        /// </summary>
        private static List<string> CollectGameLogDirs()
        {
            var roots = new List<string>();

            void AddRoot(string? dir)
            {
                if (string.IsNullOrWhiteSpace(dir)) return;
                if (!roots.Any(p => string.Equals(p, dir, StringComparison.OrdinalIgnoreCase)))
                    roots.Add(dir);
            }

            try
            {
                var cfg = ConfigService.Load();
                AddRoot(cfg.ActiveFolderPath);
                foreach (var f in cfg.Folders) AddRoot(f.Path);
            }
            catch { }

            AddRoot(LauncherState.CurrentMinecraftPath);

            var targets = new List<string>();

            foreach (var root in roots.Where(Directory.Exists))
            {
                targets.Add(Path.Combine(root, "logs"));
                targets.Add(Path.Combine(root, "crash-reports"));

                var versionsDir = Path.Combine(root, "versions");
                if (!Directory.Exists(versionsDir)) continue;

                foreach (var versionDir in Directory.GetDirectories(versionsDir))
                {
                    targets.Add(Path.Combine(versionDir, "logs"));
                    targets.Add(Path.Combine(versionDir, "crash-reports"));
                }
            }

            return targets
                .Where(Directory.Exists)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private async void CleanGameLogs_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                var dirs = CollectGameLogDirs();

                long totalBytes = 0;
                var files = new List<string>();

                foreach (var dir in dirs)
                {
                    try
                    {
                        foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
                        {
                            try
                            {
                                files.Add(f);
                                totalBytes += new FileInfo(f).Length;
                            }
                            catch { }
                        }
                    }
                    catch { }
                }

                CleanLogsResultText.Visibility = Visibility.Visible;

                if (files.Count == 0)
                {
                    CleanLogsResultText.Text = "没找到可清理的日志，目录都是干净的。";
                    return;
                }

                var confirm = new ContentDialog
                {
                    Title = "清理游戏日志",
                    Content = new TextBlock
                    {
                        Text = $"将删除 {files.Count} 个文件，共 {FormatSize(totalBytes)}。\n\n" +
                               "范围：.minecraft 与所有版本目录下的 logs、crash-reports。\n" +
                               "不碰 saves、mods、config，也不删启动器日志。",
                        TextWrapping = TextWrapping.Wrap
                    },
                    PrimaryButtonText = "删除",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Close,
                    XamlRoot = this.XamlRoot
                };

                if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

                int deleted = 0;
                var failed = new List<string>();

                foreach (var file in files)
                {
                    try
                    {
                        File.Delete(file);
                        deleted++;
                    }
                    catch (Exception ex)
                    {
                        failed.Add($"{file}（{ex.Message}）");
                    }
                }

                if (failed.Count == 0)
                {
                    CleanLogsResultText.Text = $"清理完成：删掉 {deleted} 个文件，释放 {FormatSize(totalBytes)}。";
                }
                else
                {
                    var head = string.Join("\n", failed.Take(5).Select(f => "· " + f));
                    var more = failed.Count > 5 ? $"\n……还有 {failed.Count - 5} 个" : "";
                    CleanLogsResultText.Text = $"清理完成：删除 {deleted} 个，失败 {failed.Count} 个（多半是被占用了）。\n{head}{more}";
                }

                LogService.Info($"清理游戏日志：删除 {deleted} 个文件，失败 {failed.Count} 个");
            }
            catch (Exception ex)
            {
                CleanLogsResultText.Visibility = Visibility.Visible;
                CleanLogsResultText.Text = "清理失败：" + ex.Message;
                LogService.Error("清理游戏日志失败", ex);
            }
        }

        private void OpenLauncherLogs_Click(object sender, RoutedEventArgs e)
            => OpenFolder(LogService.LogDirectory);

        /// <summary>
        /// 导出诊断包：日志 + 配置（脱敏）+ 实例清单 + 环境信息。
        /// 用户只要说一句「帮我看看」，把这个 zip 发过来就够了。
        /// </summary>
        private async void ExportDiagnostics_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                ExportDiagnosticsButton.IsEnabled = false;

                var zip = DiagnosticsService.Export(LauncherState.CurrentMinecraftPath);
                LogService.Info($"诊断包已导出：{zip}");

                CleanLogsResultText.Text = $"已导出：\n{zip}";
                CleanLogsResultText.Visibility = Visibility.Visible;

                await new ContentDialog
                {
                    Title = "诊断包已导出",
                    Content = new TextBlock
                    {
                        Text = $"{zip}\n\n已经打开所在文件夹。\n配置里的 token 已打码，可以放心发出去。",
                        TextWrapping = TextWrapping.Wrap
                    },
                    CloseButtonText = "好的",
                    XamlRoot = this.XamlRoot
                }.ShowAsync();

                OpenFolder(Path.GetDirectoryName(zip) ?? DiagnosticsService.ExportDirectory);
            }
            catch (Exception ex)
            {
                LogService.Error("导出诊断包失败", ex);

                await new ContentDialog
                {
                    Title = "导出失败",
                    Content = new TextBlock
                    {
                        Text = $"没导出来：{ex.Message}\n\n日志目录：{LogService.LogDirectory}",
                        TextWrapping = TextWrapping.Wrap
                    },
                    CloseButtonText = "关闭",
                    XamlRoot = this.XamlRoot
                }.ShowAsync();
            }
            finally
            {
                ExportDiagnosticsButton.IsEnabled = true;
            }
        }

        private static string FormatSize(long bytes)
        {
            double size = bytes;
            string[] units = { "B", "KB", "MB", "GB" };
            int i = 0;
            while (size >= 1024 && i < units.Length - 1) { size /= 1024; i++; }
            return $"{size:0.#} {units[i]}";
        }

        // ================= 催更 =================

        private const int BegTargetCount = 20;

        /// <summary>只放播放器，不要评论区、不要弹幕，弹幕默认关。</summary>
        private const string BegVideoUrl =
            "https://player.bilibili.com/player.html?bvid=BV1eTkxzQEo7&autoplay=0&danmaku=0&high_quality=1&as_wide=1";

        /// <summary>催更次数落盘，关掉启动器再开也记得你催了多少次。</summary>
        private static string BegCountPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WML", "beg-count.txt");

        private static int LoadBegCount()
        {
            try { return int.TryParse(File.ReadAllText(BegCountPath), out var n) ? n : 0; }
            catch { return 0; }
        }

        private static void SaveBegCount(int count)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(BegCountPath)!);
                File.WriteAllText(BegCountPath, count.ToString());
            }
            catch { }
        }

        private void RefreshBegButtonText()
        {
            var count = LoadBegCount();
            BegForUpdateButton.Content = count > 0 ? $"催更（{count}/{BegTargetCount}）" : "催更";
            ToolTipService.SetToolTip(BegForUpdateButton,
                count > 0 ? $"已经催了 {count} 次，还差 {BegTargetCount - count} 次" : "点 20 次有惊喜");
        }

        private async void BegForUpdate_Click(object sender, RoutedEventArgs e)
        {
            var count = LoadBegCount() + 1;

            if (count < BegTargetCount)
            {
                SaveBegCount(count);
                RefreshBegButtonText();

                var dialog = new ContentDialog
                {
                    Title = "收到了收到了",
                    Content = new TextBlock
                    {
                        Text = "开发者在写了，真的。\n\n" +
                               $"还差 {BegTargetCount - count} 次，会有惊喜。",
                        TextWrapping = TextWrapping.Wrap
                    },
                    CloseButtonText = "好的",
                    XamlRoot = this.XamlRoot
                };

                await dialog.ShowAsync();
                LogService.Info($"催更：第 {count} 次");
                return;
            }

            // 第 20 次：放视频
            SaveBegCount(0);
            RefreshBegButtonText();
            LogService.Info("彩蛋：催更满 20 次，播放视频");

            await ShowBegVideoAsync();
        }

        private async Task ShowBegVideoAsync()
        {
            try
            {
                BegOverlay.Visibility = Visibility.Visible;

                // 先让布局跑一帧再初始化 WebView2：控件刚从 Collapsed 变 Visible 时
                // 直接 Ensure 有可能拿不到内核（日志里那个 NullReference 就是它）。
                await Task.Delay(60);

                await BegWebView.EnsureCoreWebView2Async();

                var core = BegWebView.CoreWebView2;
                if (core == null)
                    throw new InvalidOperationException("WebView2 没有初始化成功，可能缺少 WebView2 运行时。");

                // 只留画面：关掉右键菜单、状态栏、开发者工具
                core.Settings.AreDefaultContextMenusEnabled = false;
                core.Settings.IsStatusBarEnabled = false;
                core.Settings.AreDevToolsEnabled = false;

                BegWebView.Source = new Uri(BegVideoUrl);
            }
            catch (Exception ex)
            {
                BegOverlay.Visibility = Visibility.Collapsed;
                LogService.Warn($"催更彩蛋视频加载失败：{ex.Message}");

                await new ContentDialog
                {
                    Title = "叫你催更~~~",
                    Content = new TextBlock
                    {
                        Text = "视频加载失败了，可能是网络，或者这台机器缺 WebView2 运行时。\n\n" +
                               "装一下「Microsoft Edge WebView2 Runtime」（微软官网免费），再点一次就行。\n\n" +
                               "实在不想装，直接去 B 站看：BV1eTkxzQEo7",
                        TextWrapping = TextWrapping.Wrap
                    },
                    CloseButtonText = "关闭",
                    XamlRoot = this.XamlRoot
                }.ShowAsync();
            }
        }

        private void CloseBegOverlay_Click(object sender, RoutedEventArgs e)
        {
            try { BegWebView.CoreWebView2?.Navigate("about:blank"); } catch { }
            BegOverlay.Visibility = Visibility.Collapsed;
        }

        // ================= 千万别点 =================

        private bool _dontClickRunning;

        private async void DontClick_Click(object sender, RoutedEventArgs e)
        {
            if (_dontClickRunning) return;

            _dontClickRunning = true;
            DontClickButton.IsEnabled = false;
            DontClickButton.Content = "你点了…";

            try
            {
                await ShakeRootAsync();
                await FlashBlackoutAsync();
                await ShowFakeCrashAsync();

                var egg = new ContentDialog
                {
                    Title = "你点了，勇气可嘉",
                    Content = new TextBlock
                    {
                        Text = "按钮上写着「千万别点」，你还是点了。\n\n" +
                               "行吧，那就送你一句：\n" +
                               "「只要不放弃，风会一直吹向你。」\n\n" +
                               "—— 风神大人说的，不是我说的。",
                        TextWrapping = TextWrapping.Wrap
                    },
                    CloseButtonText = "我记住了",
                    XamlRoot = this.XamlRoot
                };
                await egg.ShowAsync();

                LogService.Info("彩蛋：用户点了千万别点");
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"彩蛋执行失败: {ex.Message}");
            }
            finally
            {
                DontClickButton.IsEnabled = true;
                DontClickButton.Content = "千万别点（真的）";
                _dontClickRunning = false;
            }
        }

        private Task ShakeRootAsync()
        {
            if (this.Content is not FrameworkElement root) return Task.CompletedTask;

            var tf = new TranslateTransform();
            root.RenderTransform = tf;

            var shake = new DoubleAnimationUsingKeyFrames();
            double ms = 0;
            foreach (var v in new[] { 18.0, -15, 12, -10, 8, -5, 0 })
            {
                ms += 45;
                shake.KeyFrames.Add(new LinearDoubleKeyFrame
                {
                    KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(ms)),
                    Value = v
                });
            }

            Storyboard.SetTarget(shake, tf);
            Storyboard.SetTargetProperty(shake, "X");

            var sb = new Storyboard();
            sb.Children.Add(shake);

            var tcs = new TaskCompletionSource();
            sb.Completed += (_, __) =>
            {
                root.RenderTransform = null;
                tcs.TrySetResult();
            };
            sb.Begin();

            return tcs.Task;
        }

        private Task FlashBlackoutAsync()
        {
            var anim = new DoubleAnimationUsingKeyFrames();
            anim.KeyFrames.Add(new LinearDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(110)), Value = 1 });
            anim.KeyFrames.Add(new LinearDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(520)), Value = 1 });
            anim.KeyFrames.Add(new LinearDoubleKeyFrame { KeyTime = KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(800)), Value = 0 });

            Storyboard.SetTarget(anim, DontClickBlackout);
            Storyboard.SetTargetProperty(anim, "Opacity");

            var sb = new Storyboard();
            sb.Children.Add(anim);

            var tcs = new TaskCompletionSource();
            sb.Completed += (_, __) => tcs.TrySetResult();
            sb.Begin();

            return tcs.Task;
        }

        private async Task ShowFakeCrashAsync()
        {
            var crashLog = new TextBlock
            {
                FontFamily = new FontFamily("Consolas"),
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 0xC8, 0x50, 0x50)),
                Text = "java.lang.UnsatisfiedLinkError: no lwjgl in java.library.path\n" +
                       "\tat org.lwjgl.Sys.loadLibrary(Sys.java:98)\n" +
                       "\tat net.minecraft.client.Minecraft.<init>(Minecraft.java:428)\n" +
                       "\tat net.minecraft.client.main.Main.main(Main.java:189)\n" +
                       "\n# A fatal error has been detected by the Java Runtime Environment\n" +
                       "#  EXCEPTION_ACCESS_VIOLATION (0xc0000005)\n" +
                       "#  Problematic frame: C  [lwjgl.dll+0x1f3a]"
            };

            var panel = new StackPanel { Spacing = 10 };
            panel.Children.Add(new TextBlock
            {
                Text = "游戏进程已崩溃 —— 别慌，这只是个彩蛋，你的 WML 好好的。",
                TextWrapping = TextWrapping.Wrap
            });
            panel.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(0x22, 0, 0, 0)),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12),
                Child = crashLog
            });

            var dialog = new ContentDialog
            {
                Title = "Minecraft 已崩溃（假）",
                Content = panel,
                CloseButtonText = "……好吧",
                XamlRoot = this.XamlRoot
            };

            await dialog.ShowAsync();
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
