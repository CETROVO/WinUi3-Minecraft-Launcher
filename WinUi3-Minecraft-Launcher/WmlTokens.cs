using System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Markup;

namespace WinUi3_Minecraft_Launcher
{
    /// <summary>
    /// 0.2.3-alpha.3 设计令牌（Modrinth 风）。
    ///
    /// 为什么不用 .xaml 字典文件、也不放 App.xaml：
    ///   1) 独立 ResourceDictionary 文件容易被当成 Page 编译，没有配套 code-behind 就
    ///      报 CS0103（"InitializeComponent 不存在"）或者干脆"生成失败但错误列表是空的"。
    ///   2) 令牌挂在 App.xaml 上会让那里越来越臃肿，出问题很难定位。
    ///
    /// 现在的做法：令牌文本还是 XAML（好改、好抄），但用 XamlReader 在代码里加载，
    /// 注册到 Application.Resources。这样：
    ///   · 所有 Page / ContentDialog 都能查到（Page 在 Frame 里初始化时只认 Application.Resources，
    ///     查不到 MainWindow 那一层，这是 MtSurfaceBrush 找不到的真正原因）；
    ///   · 不参与 XAML 编译，不会有 x:Class / InitializeComponent 那一堆事故；
    ///   · App.xaml 保持干净，只留玻璃材质。
    ///
    /// 必须在任何 InitializeComponent() 之前调用（MainWindow 构造函数第一行）。
    /// </summary>
    public static class WmlTokens
    {
        private static bool _installed;

        public static void Install()
        {
            if (_installed) return;

            var app = Application.Current;
            if (app == null) return;

            var dict = (ResourceDictionary)XamlReader.Load(TokenXaml);
            app.Resources.MergedDictionaries.Add(dict);

            _installed = true;
        }

        private const string TokenXaml = @"<ResourceDictionary xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                    xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>

    <ResourceDictionary.ThemeDictionaries>

        <ResourceDictionary x:Key='Light'>
            <SolidColorBrush x:Key='MtCanvasBrush' Color='#F5F6F8' />
            <SolidColorBrush x:Key='MtSurfaceBrush' Color='#CCFFFFFF' />
            <SolidColorBrush x:Key='MtSurfaceHoverBrush' Color='#D9FFFFFF' />
            <SolidColorBrush x:Key='MtSurfaceAltBrush' Color='#99E4E7ED' />
            <SolidColorBrush x:Key='MtBorderBrush' Color='#26000000' />
            <SolidColorBrush x:Key='MtBorderStrongBrush' Color='#40000000' />
            <SolidColorBrush x:Key='MtTextPrimaryBrush' Color='#14161A' />
            <SolidColorBrush x:Key='MtTextSecondaryBrush' Color='#6C6F79' />
            <SolidColorBrush x:Key='MtTextTertiaryBrush' Color='#8E919B' />
            <SolidColorBrush x:Key='MtAccentBrush' Color='#00A64B' />
            <SolidColorBrush x:Key='MtAccentHoverBrush' Color='#008F41' />
            <SolidColorBrush x:Key='MtAccentTextBrush' Color='#00853C' />
            <SolidColorBrush x:Key='MtOnAccentBrush' Color='#FFFFFF' />
            <SolidColorBrush x:Key='MtPurpleBrush' Color='#7E3FD1' />
            <SolidColorBrush x:Key='MtPurpleTextBrush' Color='#6B2FBF' />
            <SolidColorBrush x:Key='MtDangerBrush' Color='#D32F2F' />
            <SolidColorBrush x:Key='MtWarnBrush' Color='#B26A00' />
            <SolidColorBrush x:Key='MtChipBrush' Color='#B3EBEDF2' />
            <SolidColorBrush x:Key='MtNavActiveBrush' Color='#1A00A64B' />
        </ResourceDictionary>

        <ResourceDictionary x:Key='Dark'>
            <SolidColorBrush x:Key='MtCanvasBrush' Color='#16181C' />
            <SolidColorBrush x:Key='MtSurfaceBrush' Color='#B3212227' />
            <SolidColorBrush x:Key='MtSurfaceHoverBrush' Color='#CC292B31' />
            <SolidColorBrush x:Key='MtSurfaceAltBrush' Color='#992E3037' />
            <SolidColorBrush x:Key='MtBorderBrush' Color='#2EFFFFFF' />
            <SolidColorBrush x:Key='MtBorderStrongBrush' Color='#59FFFFFF' />
            <SolidColorBrush x:Key='MtTextPrimaryBrush' Color='#EEF0F4' />
            <SolidColorBrush x:Key='MtTextSecondaryBrush' Color='#9A9CA6' />
            <SolidColorBrush x:Key='MtTextTertiaryBrush' Color='#777A84' />
            <SolidColorBrush x:Key='MtAccentBrush' Color='#1BD96A' />
            <SolidColorBrush x:Key='MtAccentHoverBrush' Color='#25E574' />
            <SolidColorBrush x:Key='MtAccentTextBrush' Color='#1BD96A' />
            <SolidColorBrush x:Key='MtOnAccentBrush' Color='#0B120E' />
            <SolidColorBrush x:Key='MtPurpleBrush' Color='#C78AFF' />
            <SolidColorBrush x:Key='MtPurpleTextBrush' Color='#C78AFF' />
            <SolidColorBrush x:Key='MtDangerBrush' Color='#FF5C5C' />
            <SolidColorBrush x:Key='MtWarnBrush' Color='#FFB020' />
            <SolidColorBrush x:Key='MtChipBrush' Color='#B32E3037' />
            <SolidColorBrush x:Key='MtNavActiveBrush' Color='#221BD96A' />
        </ResourceDictionary>

    </ResourceDictionary.ThemeDictionaries>

    <CornerRadius x:Key='MtCardCorner'>14</CornerRadius>
    <CornerRadius x:Key='MtButtonCorner'>8</CornerRadius>
    <CornerRadius x:Key='MtSmallCorner'>6</CornerRadius>
    <CornerRadius x:Key='MtPillCorner'>999</CornerRadius>

    <x:Double x:Key='MtSectionTitleSize'>20</x:Double>
    <x:Double x:Key='MtCardTitleSize'>15</x:Double>
    <x:Double x:Key='MtBodySize'>13</x:Double>
    <x:Double x:Key='MtCaptionSize'>12</x:Double>

    <Style x:Key='MtSectionTitleStyle' TargetType='TextBlock'>
        <Setter Property='FontSize' Value='20' />
        <Setter Property='FontWeight' Value='Bold' />
        <Setter Property='Foreground' Value='{ThemeResource MtTextPrimaryBrush}' />
        <Setter Property='TextTrimming' Value='CharacterEllipsis' />
    </Style>

    <Style x:Key='MtCardTitleStyle' TargetType='TextBlock'>
        <Setter Property='FontSize' Value='15' />
        <Setter Property='FontWeight' Value='SemiBold' />
        <Setter Property='Foreground' Value='{ThemeResource MtTextPrimaryBrush}' />
        <Setter Property='TextTrimming' Value='CharacterEllipsis' />
    </Style>

    <Style x:Key='MtBodyStyle' TargetType='TextBlock'>
        <Setter Property='FontSize' Value='13' />
        <Setter Property='Foreground' Value='{ThemeResource MtTextPrimaryBrush}' />
        <Setter Property='TextWrapping' Value='Wrap' />
    </Style>

    <Style x:Key='MtCaptionStyle' TargetType='TextBlock'>
        <Setter Property='FontSize' Value='12' />
        <Setter Property='Foreground' Value='{ThemeResource MtTextSecondaryBrush}' />
        <Setter Property='TextTrimming' Value='CharacterEllipsis' />
    </Style>

    <Style x:Key='MtCardStyle' TargetType='Border'>
        <Setter Property='Background' Value='{ThemeResource MtSurfaceBrush}' />
        <Setter Property='BorderThickness' Value='1' />
        <Setter Property='BorderBrush' Value='{ThemeResource MtBorderBrush}' />
        <Setter Property='CornerRadius' Value='14' />
    </Style>

    <Style x:Key='MtPillStyle' TargetType='Border'>
        <Setter Property='Background' Value='{ThemeResource MtChipBrush}' />
        <Setter Property='CornerRadius' Value='999' />
        <Setter Property='Padding' Value='9,3' />
        <Setter Property='VerticalAlignment' Value='Center' />
    </Style>

    <Style x:Key='MtPrimaryButtonStyle' TargetType='Button'>
        <Setter Property='Background' Value='{ThemeResource MtAccentBrush}' />
        <Setter Property='Foreground' Value='{ThemeResource MtOnAccentBrush}' />
        <Setter Property='BorderThickness' Value='0' />
        <Setter Property='CornerRadius' Value='8' />
        <Setter Property='Padding' Value='16,0' />
        <Setter Property='Height' Value='34' />
        <Setter Property='FontSize' Value='13' />
        <Setter Property='FontWeight' Value='SemiBold' />
        <Setter Property='HorizontalContentAlignment' Value='Center' />
        <Setter Property='VerticalContentAlignment' Value='Center' />
        <Setter Property='Template'>
            <Setter.Value>
                <ControlTemplate TargetType='Button'>
                    <Grid>
                        <VisualStateManager.VisualStateGroups>
                            <VisualStateGroup x:Name='CommonStates'>
                                <VisualState x:Name='Normal' />
                                <VisualState x:Name='PointerOver'>
                                    <VisualState.Setters>
                                        <Setter Target='BgBorder.Background' Value='{ThemeResource MtAccentHoverBrush}' />
                                    </VisualState.Setters>
                                </VisualState>
                                <VisualState x:Name='Pressed'>
                                    <VisualState.Setters>
                                        <Setter Target='BgBorder.Opacity' Value='0.82' />
                                    </VisualState.Setters>
                                </VisualState>
                                <VisualState x:Name='Disabled'>
                                    <VisualState.Setters>
                                        <Setter Target='BgBorder.Opacity' Value='0.38' />
                                    </VisualState.Setters>
                                </VisualState>
                            </VisualStateGroup>
                        </VisualStateManager.VisualStateGroups>
                        <Border x:Name='BgBorder' Background='{TemplateBinding Background}' BorderBrush='{TemplateBinding BorderBrush}' BorderThickness='{TemplateBinding BorderThickness}' CornerRadius='{TemplateBinding CornerRadius}' />
                        <ContentPresenter x:Name='Presenter' Content='{TemplateBinding Content}' ContentTemplate='{TemplateBinding ContentTemplate}' Padding='{TemplateBinding Padding}' HorizontalContentAlignment='{TemplateBinding HorizontalContentAlignment}' VerticalContentAlignment='{TemplateBinding VerticalContentAlignment}' Foreground='{TemplateBinding Foreground}' />
                    </Grid>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <Style x:Key='MtSecondaryButtonStyle' TargetType='Button'>
        <Setter Property='Background' Value='Transparent' />
        <Setter Property='Foreground' Value='{ThemeResource MtTextPrimaryBrush}' />
        <Setter Property='BorderThickness' Value='1' />
        <Setter Property='BorderBrush' Value='{ThemeResource MtBorderBrush}' />
        <Setter Property='CornerRadius' Value='8' />
        <Setter Property='Padding' Value='14,0' />
        <Setter Property='Height' Value='32' />
        <Setter Property='FontSize' Value='12' />
        <Setter Property='HorizontalContentAlignment' Value='Center' />
        <Setter Property='VerticalContentAlignment' Value='Center' />
        <Setter Property='Template'>
            <Setter.Value>
                <ControlTemplate TargetType='Button'>
                    <Grid>
                        <VisualStateManager.VisualStateGroups>
                            <VisualStateGroup x:Name='CommonStates'>
                                <VisualState x:Name='Normal' />
                                <VisualState x:Name='PointerOver'>
                                    <VisualState.Setters>
                                        <Setter Target='BgBorder.Background' Value='{ThemeResource MtSurfaceHoverBrush}' />
                                    </VisualState.Setters>
                                </VisualState>
                                <VisualState x:Name='Pressed'>
                                    <VisualState.Setters>
                                        <Setter Target='BgBorder.Background' Value='{ThemeResource MtSurfaceAltBrush}' />
                                    </VisualState.Setters>
                                </VisualState>
                                <VisualState x:Name='Disabled'>
                                    <VisualState.Setters>
                                        <Setter Target='BgBorder.Opacity' Value='0.4' />
                                    </VisualState.Setters>
                                </VisualState>
                            </VisualStateGroup>
                        </VisualStateManager.VisualStateGroups>
                        <Border x:Name='BgBorder' Background='{TemplateBinding Background}' BorderBrush='{TemplateBinding BorderBrush}' BorderThickness='{TemplateBinding BorderThickness}' CornerRadius='{TemplateBinding CornerRadius}' />
                        <ContentPresenter x:Name='Presenter2' Content='{TemplateBinding Content}' ContentTemplate='{TemplateBinding ContentTemplate}' Padding='{TemplateBinding Padding}' HorizontalContentAlignment='{TemplateBinding HorizontalContentAlignment}' VerticalContentAlignment='{TemplateBinding VerticalContentAlignment}' Foreground='{TemplateBinding Foreground}' />
                    </Grid>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <Style x:Key='MtIconButtonStyle' TargetType='Button'>
        <Setter Property='Background' Value='Transparent' />
        <Setter Property='Foreground' Value='{ThemeResource MtTextSecondaryBrush}' />
        <Setter Property='BorderThickness' Value='0' />
        <Setter Property='CornerRadius' Value='8' />
        <Setter Property='Width' Value='34' />
        <Setter Property='Height' Value='34' />
        <Setter Property='Padding' Value='0' />
        <Setter Property='HorizontalContentAlignment' Value='Center' />
        <Setter Property='VerticalContentAlignment' Value='Center' />
        <Setter Property='Template'>
            <Setter.Value>
                <ControlTemplate TargetType='Button'>
                    <Grid>
                        <VisualStateManager.VisualStateGroups>
                            <VisualStateGroup x:Name='CommonStates'>
                                <VisualState x:Name='Normal' />
                                <VisualState x:Name='PointerOver'>
                                    <VisualState.Setters>
                                        <Setter Target='BgBorder.Background' Value='{ThemeResource MtSurfaceHoverBrush}' />
                                        <Setter Target='Presenter3.Foreground' Value='{ThemeResource MtTextPrimaryBrush}' />
                                    </VisualState.Setters>
                                </VisualState>
                                <VisualState x:Name='Pressed'>
                                    <VisualState.Setters>
                                        <Setter Target='BgBorder.Background' Value='{ThemeResource MtSurfaceAltBrush}' />
                                    </VisualState.Setters>
                                </VisualState>
                            </VisualStateGroup>
                        </VisualStateManager.VisualStateGroups>
                        <Border x:Name='BgBorder' Background='{TemplateBinding Background}' CornerRadius='{TemplateBinding CornerRadius}' />
                        <ContentPresenter x:Name='Presenter3' Content='{TemplateBinding Content}' ContentTemplate='{TemplateBinding ContentTemplate}' HorizontalContentAlignment='Center' VerticalContentAlignment='Center' Foreground='{TemplateBinding Foreground}' />
                    </Grid>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <Style x:Key='MtNavRailStyle' TargetType='Button'>
        <Setter Property='Width' Value='44' />
        <Setter Property='Height' Value='44' />
        <Setter Property='Background' Value='Transparent' />
        <Setter Property='Foreground' Value='{ThemeResource MtTextSecondaryBrush}' />
        <Setter Property='BorderThickness' Value='0' />
        <Setter Property='CornerRadius' Value='10' />
        <Setter Property='Padding' Value='0' />
        <Setter Property='HorizontalContentAlignment' Value='Center' />
        <Setter Property='VerticalContentAlignment' Value='Center' />
        <Setter Property='Template'>
            <Setter.Value>
                <ControlTemplate TargetType='Button'>
                    <Grid>
                        <VisualStateManager.VisualStateGroups>
                            <VisualStateGroup x:Name='CommonStates'>
                                <VisualState x:Name='Normal' />
                                <VisualState x:Name='PointerOver'>
                                    <VisualState.Setters>
                                        <Setter Target='BgBorder.Background' Value='{ThemeResource MtSurfaceHoverBrush}' />
                                        <Setter Target='Presenter4.Foreground' Value='{ThemeResource MtTextPrimaryBrush}' />
                                    </VisualState.Setters>
                                </VisualState>
                                <VisualState x:Name='Pressed'>
                                    <VisualState.Setters>
                                        <Setter Target='BgBorder.Background' Value='{ThemeResource MtSurfaceAltBrush}' />
                                    </VisualState.Setters>
                                </VisualState>
                            </VisualStateGroup>
                        </VisualStateManager.VisualStateGroups>
                        <Border x:Name='BgBorder' Background='{TemplateBinding Background}' CornerRadius='{TemplateBinding CornerRadius}' />
                        <ContentPresenter x:Name='Presenter4' Content='{TemplateBinding Content}' ContentTemplate='{TemplateBinding ContentTemplate}' HorizontalContentAlignment='Center' VerticalContentAlignment='Center' Foreground='{TemplateBinding Foreground}' />
                    </Grid>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

</ResourceDictionary>
";
    }
}
