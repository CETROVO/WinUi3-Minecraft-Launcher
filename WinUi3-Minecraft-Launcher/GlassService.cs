using System;
using System.Collections.Generic;
using System.Numerics;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace WinUi3_Minecraft_Launcher
{
    /// <summary>
    /// 真·液态玻璃。
    ///
    /// 两个坑都得绕开：
    /// 1) AcrylicBrush 一进 ScrollViewer 滚动就停止绘制（整块变全透明），已弃用；
    ///    这里改成 CompositionBackdropBrush + Win2D 高斯模糊，合成层不受滚动影响。
    /// 2) 往元素自己的 visual 里塞子视觉，永远画在 XAML 内容【上面】（InsertAtBottom 也没用），
    ///    会把文字按钮全盖住。所以先给控件掏出一个「垫底层」——内部空 Grid 或外部包一层 Grid，
    ///    再把模糊视觉挂到这个空 Grid 上，它天然位于内容下方。
    ///
    /// 用法：XAML 给元素加 Tag="glass"（圆角 16）、"glass0"（直角）、"glass12"（圆角 12），
    /// 再 ApplyToTree(root, true / false) 整树批量开关。
    /// </summary>
    public static class GlassService
    {
        private sealed class GlassState
        {
            public ContainerVisual Root = null!;
            public SpriteVisual Blur = null!;
            public SpriteVisual Tint = null!;
            public SpriteVisual Sheen = null!;
            public CompositionRoundedRectangleGeometry Geometry = null!;
            public FrameworkElement LayerHost = null!;
            public Brush? OriginalBackground;
            public double CornerRadius;
        }

        private const string TagPrefix = "glass";

        private static readonly Dictionary<FrameworkElement, GlassState> States = new();

        /// <summary>宿主 → 它内部那个空的垫底 Grid。结构只掏一次，反复开关都复用。</summary>
        private static readonly Dictionary<FrameworkElement, FrameworkElement> LayerHosts = new();

        public static bool IsEnabled { get; private set; }

        // ---------------- 对外入口 ----------------

        public static void ApplyToTree(DependencyObject? root, bool enable)
        {
            IsEnabled = enable;
            if (root == null) return;

            try
            {
                ApplyRecursive(root, enable);
            }
            catch (Exception ex)
            {
                LogService.Warn($"[Glass] 遍历视觉树失败：{ex.Message}");
            }
        }

        public static void Attach(FrameworkElement host, double cornerRadius = 16, float blur = 26f)
        {
            if (host == null) return;
            if (States.ContainsKey(host)) return;

            try
            {
                var layerHost = GetOrCreateLayerHost(host);
                if (layerHost == null)
                {
                    LogService.Warn($"[Glass] 无法为 {host.GetType().Name} 造垫底层，跳过");
                    return;
                }

                var visual = (ContainerVisual)ElementCompositionPreview.GetElementVisual(layerHost);
                var compositor = visual.Compositor;

                var size = SizeOf(layerHost);
                var radius = new Vector2((float)Math.Max(cornerRadius, 0));
                var dark = IsDarkTheme();

                // 1) 背景模糊
                var blurEffect = new GaussianBlurEffect
                {
                    Name = "Blur",
                    BlurAmount = blur,
                    BorderMode = EffectBorderMode.Hard,
                    Optimization = EffectOptimization.Speed,
                    Source = new CompositionEffectSourceParameter("Backdrop")
                };

                var factory = compositor.CreateEffectFactory(blurEffect, new[] { "Blur.BlurAmount" });
                var blurBrush = factory.CreateBrush();
                blurBrush.SetSourceParameter("Backdrop", compositor.CreateBackdropBrush());

                var blurSprite = compositor.CreateSpriteVisual();
                blurSprite.Brush = blurBrush;
                blurSprite.Size = size;

                // 2) 色调层：让玻璃有厚度，深色下也压得住背景
                var tintSprite = compositor.CreateSpriteVisual();
                tintSprite.Brush = compositor.CreateColorBrush(dark
                    ? Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF)
                    : Color.FromArgb(0xA8, 0xFF, 0xFF, 0xFF));
                tintSprite.Size = size;

                // 3) 顶部高光：光从上面打下来
                var sheenBrush = compositor.CreateLinearGradientBrush();
                sheenBrush.StartPoint = new Vector2(0f, 0f);
                sheenBrush.EndPoint = new Vector2(0f, 1f);
                sheenBrush.ColorStops.Add(compositor.CreateColorGradientStop(0f,
                    Color.FromArgb(dark ? (byte)0x26 : (byte)0x40, 0xFF, 0xFF, 0xFF)));
                sheenBrush.ColorStops.Add(compositor.CreateColorGradientStop(0.55f, Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF)));

                var sheenSprite = compositor.CreateSpriteVisual();
                sheenSprite.Brush = sheenBrush;
                sheenSprite.Size = size;

                // 圆角裁剪（合成层不吃 XAML 的 CornerRadius）
                var geometry = compositor.CreateRoundedRectangleGeometry();
                geometry.Size = size;
                geometry.CornerRadius = radius;

                var root = compositor.CreateContainerVisual();
                root.Size = size;
                root.Clip = compositor.CreateGeometricClip(geometry);
                root.Children.InsertAtTop(tintSprite);
                root.Children.InsertAtTop(sheenSprite);
                root.Children.InsertAtTop(blurSprite);

                ElementCompositionPreview.SetElementChildVisual(layerHost, root);

                var state = new GlassState
                {
                    Root = root,
                    Blur = blurSprite,
                    Tint = tintSprite,
                    Sheen = sheenSprite,
                    Geometry = geometry,
                    LayerHost = layerHost,
                    OriginalBackground = GetHostBackground(host),
                    CornerRadius = cornerRadius
                };

                // XAML 背景让开，不然剩下的渐变会把玻璃压死；经典模式会还原
                SetHostBackground(host, new SolidColorBrush(Microsoft.UI.Colors.Transparent));
                layerHost.SizeChanged += LayerHost_SizeChanged;

                States[host] = state;
                UpdateSize(host, state);
            }
            catch (Exception ex)
            {
                LogService.Warn($"[Glass] 创建玻璃层失败（{host.GetType().Name}）：{ex.Message}");
            }
        }

        public static void Detach(FrameworkElement host)
        {
            if (host == null) return;
            if (!States.TryGetValue(host, out var state)) return;

            try
            {
                state.LayerHost.SizeChanged -= LayerHost_SizeChanged;
                ElementCompositionPreview.SetElementChildVisual(state.LayerHost, null);
                state.Root.Dispose();
            }
            catch (Exception ex)
            {
                LogService.Warn($"[Glass] 移除玻璃层失败：{ex.Message}");
            }

            try
            {
                SetHostBackground(host, state.OriginalBackground);
            }
            catch { }

            States.Remove(host);
        }

        public static void DetachAll()
        {
            foreach (var host in new List<FrameworkElement>(States.Keys))
                Detach(host);
        }

        // ---------------- 垫底层：把玻璃塞到内容下面 ----------------

        private static FrameworkElement? GetOrCreateLayerHost(FrameworkElement host)
        {
            if (LayerHosts.TryGetValue(host, out var cached)) return cached;

            FrameworkElement? layer;

            switch (host)
            {
                case Border border:
                {
                    // Border 只能有一个孩子：掏成 Grid{ 空玻璃层, 原内容 }
                    var wrap = MakeOverlayGrid();
                    var glass = new Grid { IsHitTestVisible = false };
                    Grid.SetRowSpan(glass, 99);
                    Grid.SetColumnSpan(glass, 99);

                    var child = border.Child;
                    border.Child = null;
                    wrap.Children.Add(glass);
                    if (child != null) wrap.Children.Add(child);
                    border.Child = wrap;

                    layer = glass;
                    break;
                }

                case Grid grid:
                {
                    // Grid 天然能堆叠，插到第 0 个就是最底层
                    var glass = new Grid { IsHitTestVisible = false };
                    Grid.SetRowSpan(glass, 99);
                    Grid.SetColumnSpan(glass, 99);
                    grid.Children.Insert(0, glass);
                    layer = glass;
                    break;
                }

                default:
                {
                    // 其它控件（Expander、StackPanel…）在父容器里整体包一层 Grid
                    layer = WrapInParentGrid(host);
                    break;
                }
            }

            if (layer != null) LayerHosts[host] = layer;
            return layer;
        }

        private static Grid MakeOverlayGrid()
        {
            var grid = new Grid();
            Grid.SetRowSpan(grid, 99);
            Grid.SetColumnSpan(grid, 99);
            return grid;
        }

        private static FrameworkElement? WrapInParentGrid(FrameworkElement host)
        {
            if (VisualTreeHelper.GetParent(host) is not Panel parent) return null;

            var index = parent.Children.IndexOf(host);
            if (index < 0) return null;

            var wrap = MakeOverlayGrid();
            var glass = new Grid { IsHitTestVisible = false };
            Grid.SetRowSpan(glass, 99);
            Grid.SetColumnSpan(glass, 99);

            // 原来的定位/尺寸从 host 挪到外壳上，host 在新 Grid 里撑满
            wrap.HorizontalAlignment = host.HorizontalAlignment;
            wrap.VerticalAlignment = host.VerticalAlignment;
            wrap.Margin = host.Margin;
            wrap.Width = host.Width;
            wrap.Height = host.Height;

            host.HorizontalAlignment = HorizontalAlignment.Stretch;
            host.VerticalAlignment = VerticalAlignment.Stretch;
            host.Margin = new Thickness(0);
            host.Width = double.NaN;
            host.Height = double.NaN;

            wrap.Children.Add(glass);
            wrap.Children.Add(host);

            parent.Children.RemoveAt(index);
            parent.Children.Insert(index, wrap);
            return glass;
        }

        // ---------------- 内部 ----------------

        private static void ApplyRecursive(DependencyObject node, bool enable)
        {
            var count = VisualTreeHelper.GetChildrenCount(node);

            if (node is FrameworkElement fe && fe.Tag is string tag
                && tag.StartsWith(TagPrefix, StringComparison.OrdinalIgnoreCase))
            {
                if (enable) Attach(fe, RadiusOf(fe));
                else Detach(fe);
            }

            for (var i = 0; i < count; i++)
                ApplyRecursive(VisualTreeHelper.GetChild(node, i), enable);
        }

        private static double RadiusOf(FrameworkElement fe)
        {
            if (fe.Tag is string tag && tag.Length > TagPrefix.Length
                && double.TryParse(tag.Substring(TagPrefix.Length), out var r))
                return r;

            return 16;
        }

        private static void LayerHost_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (sender is not FrameworkElement layerHost) return;

            foreach (var pair in States)
            {
                if (ReferenceEquals(pair.Value.LayerHost, layerHost))
                {
                    UpdateSize(pair.Key, pair.Value);
                    return;
                }
            }
        }

        private static void UpdateSize(FrameworkElement host, GlassState state)
        {
            try
            {
                var size = SizeOf(state.LayerHost);
                state.Root.Size = size;
                state.Blur.Size = size;
                state.Tint.Size = size;
                state.Sheen.Size = size;
                state.Geometry.Size = size;
                state.Geometry.CornerRadius = new Vector2((float)Math.Max(state.CornerRadius, 0));
            }
            catch { }
        }

        private static Vector2 SizeOf(FrameworkElement element)
        {
            var w = (float)Math.Max(element.ActualWidth, 1);
            var h = (float)Math.Max(element.ActualHeight, 1);
            return new Vector2(w, h);
        }

        // FrameworkElement 自己没有 Background，只有 Panel / Border / Control 有
        private static Brush? GetHostBackground(FrameworkElement host) => host switch
        {
            Panel panel => panel.Background,
            Border border => border.Background,
            Control control => control.Background,
            _ => null
        };

        private static void SetHostBackground(FrameworkElement host, Brush? brush)
        {
            switch (host)
            {
                case Panel panel: panel.Background = brush; break;
                case Border border: border.Background = brush; break;
                case Control control: control.Background = brush; break;
            }
        }

        private static bool IsDarkTheme()
        {
            try
            {
                return Application.Current.RequestedTheme == ApplicationTheme.Dark;
            }
            catch
            {
                return true;
            }
        }
    }
}
