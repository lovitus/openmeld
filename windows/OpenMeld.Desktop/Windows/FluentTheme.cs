using System.IO;
using System.IO.Packaging;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using OpenMeld.Desktop.Services;

namespace OpenMeld.Desktop.Windows;

public enum FluentIconKind
{
    AppLogo,
    Phone,
    WindowFusion,
    Camera,
    FlyoutDock,
    Pin,
    Back,
    Home,
    Recents,
    MoreHorizontal,
    Rotate,
    Moon,
    Sun,
    Keyboard,
    Screenshot,
    Record,
    Stop,
    Fullscreen,
    Volume,
    VolumeOff,
    Bolt,
    Refresh,
    Search,
    Sparkles,
    Trash,
    Folder,
    Package,
    Edit,
    Copy,
    Globe,
    Call,
    Plus,
    Minus,
    Minimize,
    Maximize,
    Restore,
    Close,
    Clipboard,
    PeelWindow,
    BotMcp,
    Gamepad,
    AppsGrid,
    Play,
    Pause,
    SkipPrev,
    SkipNext,
    Mic,
    MicOff,
    CallHangup,
    Person,
    Shield,
    CheckCircle,
    AlertTriangle,
    MusicNote,
    Bell,
    BellOff,
    ClockSnooze,
    History,
    HardDrive,
    Eject,
    Send,
    LinkExternal,
    ChevronDown,
    ChevronRight,
    Sliders,
    Info,
    DesktopShortcut,
    Briefcase,
    Lock,
    Unlock,
    Battery,
    BatteryCharging
}

/// <summary>
/// Pure WPF Fluent Design System theme &amp; crisp vector Path icon library working identically on
/// Windows 10 (19041+) and Windows 11 without external NuGet bloat or missing Unicode 13+ emoji glyphs.
/// </summary>
public static class FluentTheme
{
    public static readonly SolidColorBrush CanvasBrush = Freeze(new SolidColorBrush(Color.FromRgb(12, 16, 24)));
    public static readonly SolidColorBrush HeaderBrush = Freeze(new SolidColorBrush(Color.FromRgb(16, 22, 34)));
    public static readonly SolidColorBrush SurfaceBrush = Freeze(new SolidColorBrush(Color.FromRgb(21, 28, 43)));
    public static readonly SolidColorBrush CardBrush = Freeze(new SolidColorBrush(Color.FromRgb(26, 35, 53)));
    public static readonly SolidColorBrush ElevatedBrush = Freeze(new SolidColorBrush(Color.FromRgb(35, 47, 70)));
    public static readonly SolidColorBrush BorderBrushSubtle = Freeze(new SolidColorBrush(Color.FromArgb(46, 148, 163, 184)));
    public static readonly SolidColorBrush BorderBrushStrong = Freeze(new SolidColorBrush(Color.FromArgb(78, 148, 163, 184)));
    public static readonly SolidColorBrush AccentBrush = Freeze(new SolidColorBrush(Color.FromRgb(59, 130, 246)));
    public static readonly SolidColorBrush AccentSoftBrush = Freeze(new SolidColorBrush(Color.FromArgb(56, 59, 130, 246)));
    public static readonly SolidColorBrush SuccessBrush = Freeze(new SolidColorBrush(Color.FromRgb(34, 197, 94)));
    public static readonly SolidColorBrush DangerBrush = Freeze(new SolidColorBrush(Color.FromRgb(239, 68, 68)));
    public static readonly SolidColorBrush TextPrimaryBrush = Freeze(new SolidColorBrush(Color.FromRgb(245, 247, 250)));
    public static readonly SolidColorBrush TextSecondaryBrush = Freeze(new SolidColorBrush(Color.FromRgb(148, 163, 184)));
    public static readonly SolidColorBrush TextMutedBrush = Freeze(new SolidColorBrush(Color.FromRgb(100, 116, 139)));
    public static readonly SolidColorBrush WorkBadgeBgBrush = Freeze(new SolidColorBrush(Color.FromRgb(5, 150, 105)));
    public static readonly SolidColorBrush WorkBadgeBorderBrush = Freeze(new SolidColorBrush(Color.FromRgb(110, 231, 183)));

    private static ImageSource? _brandAppIconImageSource;

    /// <summary>
    /// Cached, frozen Green Penguin + 4-Pane Frosted Glass brand icon ImageSource
    /// (pack://application:,,,/Assets/openmeld_icon_128.png, with pure-vector fallback so it NEVER fails!).
    /// </summary>
    public static ImageSource BrandAppIconImageSource
    {
        get
        {
            if (_brandAppIconImageSource != null) return _brandAppIconImageSource;
            _ = PackUriHelper.UriSchemePack;

            foreach (string uriStr in new[]
            {
                "pack://application:,,,/Assets/openmeld_icon_128.png",
                "pack://application:,,,/OpenMeld;component/Assets/openmeld_icon_128.png"
            })
            {
                try
                {
                    var bi = new BitmapImage();
                    bi.BeginInit();
                    bi.UriSource = new Uri(uriStr, UriKind.Absolute);
                    bi.CacheOption = BitmapCacheOption.OnLoad;
                    bi.EndInit();
                    bi.Freeze();
                    _brandAppIconImageSource = bi;
                    return bi;
                }
                catch { }
            }

            var fallback = CreateVectorBrandDrawingImage();
            _brandAppIconImageSource = fallback;
            return fallback;
        }
    }

    public static FrameworkElement CreateBrandLogoElement(double sizeDip = 20.0)
    {
        var img = new Image
        {
            Source = BrandAppIconImageSource,
            Width = sizeDip,
            Height = sizeDip,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            SnapsToDevicePixels = true
        };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
        return img;
    }

    /// <summary>
    /// Loads Assets/openmeld.ico for WinForms System Tray NotifyIcon via Application.GetResourceStream,
    /// with a vector-rendered Green-Penguin-on-4-Pane-Glass fallback so the Tray icon NEVER fails!
    /// </summary>
    public static System.Drawing.Icon LoadBrandTrayIcon()
    {
        _ = PackUriHelper.UriSchemePack;
        foreach (string uriStr in new[]
        {
            "pack://application:,,,/Assets/openmeld.ico",
            "pack://application:,,,/OpenMeld;component/Assets/openmeld.ico"
        })
        {
            try
            {
                var res = Application.GetResourceStream(new Uri(uriStr, UriKind.Absolute));
                if (res?.Stream != null)
                {
                    using (res.Stream)
                    {
                        return new System.Drawing.Icon(res.Stream, new System.Drawing.Size(32, 32));
                    }
                }
            }
            catch { }
        }

        try
        {
            var rtb = new RenderTargetBitmap(32, 32, 96, 96, PixelFormats.Pbgra32);
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.DrawImage(CreateVectorBrandDrawingImage(), new Rect(0, 0, 32, 32));
            }
            rtb.Render(dv);
            byte[] png;
            using (var ms = new MemoryStream())
            {
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(rtb));
                enc.Save(ms);
                png = ms.ToArray();
            }
            byte[]? icoBytes = PngIconConverter.BuildIcoFromPng(png);
            if (icoBytes != null)
            {
                using var icoStream = new MemoryStream(icoBytes, writable: false);
                return new System.Drawing.Icon(icoStream);
            }
        }
        catch { }

        return System.Drawing.SystemIcons.Application;
    }

    public static DrawingImage CreateVectorBrandDrawingImage()
    {
        var group = new DrawingGroup();
        var paneFill = Freeze(new LinearGradientBrush(Color.FromRgb(30, 46, 68), Color.FromRgb(18, 28, 44), 45.0));
        var panePen = Freeze(new Pen(Freeze(new SolidColorBrush(Color.FromRgb(103, 232, 249))), 1.6));

        // 2x2 Four-Pane Frosted Glass Squircle
        group.Children.Add(new GeometryDrawing(paneFill, panePen, new RectangleGeometry(new Rect(2, 2, 27, 27), 7, 7)));
        group.Children.Add(new GeometryDrawing(paneFill, panePen, new RectangleGeometry(new Rect(35, 2, 27, 27), 7, 7)));
        group.Children.Add(new GeometryDrawing(paneFill, panePen, new RectangleGeometry(new Rect(2, 35, 27, 27), 7, 7)));
        group.Children.Add(new GeometryDrawing(paneFill, panePen, new RectangleGeometry(new Rect(35, 35, 27, 27), 7, 7)));

        // Green Penguin body, white belly, eyes, orange beak & feet
        var greenFill = Freeze(new LinearGradientBrush(Color.FromRgb(52, 211, 153), Color.FromRgb(16, 185, 129), 90.0));
        var orangeFill = Freeze(new SolidColorBrush(Color.FromRgb(245, 158, 11)));
        var eyeFill = Freeze(new SolidColorBrush(Color.FromRgb(15, 23, 42)));

        group.Children.Add(new GeometryDrawing(orangeFill, null, new EllipseGeometry(new Point(25, 51), 4.2, 2.4)));
        group.Children.Add(new GeometryDrawing(orangeFill, null, new EllipseGeometry(new Point(39, 51), 4.2, 2.4)));
        group.Children.Add(new GeometryDrawing(greenFill, null, new EllipseGeometry(new Point(17, 34), 5.0, 2.8)));
        group.Children.Add(new GeometryDrawing(greenFill, null, new EllipseGeometry(new Point(47, 34), 5.0, 2.8)));
        group.Children.Add(new GeometryDrawing(greenFill, null, new EllipseGeometry(new Point(32, 34), 13.5, 17.5)));
        group.Children.Add(new GeometryDrawing(Brushes.White, null, new EllipseGeometry(new Point(32, 37), 9.2, 11.8)));
        group.Children.Add(new GeometryDrawing(Brushes.White, null, new EllipseGeometry(new Point(27.5, 25.5), 4.2, 4.8)));
        group.Children.Add(new GeometryDrawing(Brushes.White, null, new EllipseGeometry(new Point(36.5, 25.5), 4.2, 4.8)));
        group.Children.Add(new GeometryDrawing(eyeFill, null, new EllipseGeometry(new Point(28, 25.5), 1.8, 2.1)));
        group.Children.Add(new GeometryDrawing(eyeFill, null, new EllipseGeometry(new Point(36, 25.5), 1.8, 2.1)));
        group.Children.Add(new GeometryDrawing(orangeFill, null, Geometry.Parse("M 28.5,28.5 L 35.5,28.5 L 32.0,32.5 Z")));

        group.Freeze();
        return Freeze(new DrawingImage(group));
    }

    /// <summary>
    /// Overlays a crisp 16x16 dark-emerald rounded briefcase badge pill on bottom-right of Work Profile app icons.
    /// </summary>
    public static FrameworkElement CreateWorkProfileBadgedIcon(
        FrameworkElement baseIconBox,
        double boxSizeDip,
        bool isWorkProfile,
        string? profileName = null)
    {
        if (!isWorkProfile) return baseIconBox;

        string tag = string.IsNullOrWhiteSpace(profileName) ? "工作资料" : profileName.Trim();
        var host = new Grid
        {
            Width = boxSizeDip,
            Height = boxSizeDip,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        host.Children.Add(baseIconBox);
        host.Children.Add(new Border
        {
            Width = 16,
            Height = 16,
            CornerRadius = new CornerRadius(5),
            Background = WorkBadgeBgBrush,
            BorderBrush = WorkBadgeBorderBrush,
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, -2, -2),
            ToolTip = $"[工作资料: {tag}]",
            Child = Icon(FluentIconKind.Briefcase, 9.5, Brushes.White)
        });
        return host;
    }

    private static T Freeze<T>(T freezable) where T : Freezable
    {
        if (freezable.CanFreeze) freezable.Freeze();
        return freezable;
    }

    private const string ThemeXaml = """
<ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">

    <!-- Crisp Tooltip -->
    <Style TargetType="{x:Type ToolTip}">
        <Setter Property="Background" Value="#F2161E2E"/>
        <Setter Property="Foreground" Value="#F5F7FA"/>
        <Setter Property="BorderBrush" Value="#4094A3B8"/>
        <Setter Property="BorderThickness" Value="1"/>
        <Setter Property="Padding" Value="9,5"/>
        <Setter Property="FontSize" Value="11.5"/>
        <Setter Property="HasDropShadow" Value="True"/>
        <Setter Property="Template">
            <Setter.Value>
                <ControlTemplate TargetType="{x:Type ToolTip}">
                    <Border Background="{TemplateBinding Background}"
                            BorderBrush="{TemplateBinding BorderBrush}"
                            BorderThickness="{TemplateBinding BorderThickness}"
                            Padding="{TemplateBinding Padding}"
                            CornerRadius="7">
                        <ContentPresenter/>
                    </Border>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <!-- Slim Modern Pill ScrollBar -->
    <Style TargetType="{x:Type ScrollBar}">
        <Setter Property="Background" Value="Transparent"/>
        <Setter Property="Width" Value="7"/>
        <Setter Property="MinWidth" Value="7"/>
        <Setter Property="Template">
            <Setter.Value>
                <ControlTemplate TargetType="{x:Type ScrollBar}">
                    <Grid Background="Transparent" Width="7" Margin="0,2">
                        <Track x:Name="PART_Track" IsDirectionReversed="True">
                            <Track.Thumb>
                                <Thumb>
                                    <Thumb.Template>
                                        <ControlTemplate TargetType="{x:Type Thumb}">
                                            <Border x:Name="ThumbBar"
                                                    CornerRadius="3.5"
                                                    Width="5"
                                                    Background="#4494A3B8"/>
                                            <ControlTemplate.Triggers>
                                                <Trigger Property="IsMouseOver" Value="True">
                                                    <Setter TargetName="ThumbBar" Property="Background" Value="#8094A3B8"/>
                                                </Trigger>
                                                <Trigger Property="IsDragging" Value="True">
                                                    <Setter TargetName="ThumbBar" Property="Background" Value="#AA3B82F6"/>
                                                </Trigger>
                                            </ControlTemplate.Triggers>
                                        </ControlTemplate>
                                    </Thumb.Template>
                                </Thumb>
                            </Track.Thumb>
                        </Track>
                    </Grid>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <!-- Default Rounded Subtle Button -->
    <Style TargetType="{x:Type Button}">
        <Setter Property="Foreground" Value="#F5F7FA"/>
        <Setter Property="Background" Value="#24FFFFFF"/>
        <Setter Property="BorderBrush" Value="#2E94A3B8"/>
        <Setter Property="BorderThickness" Value="1"/>
        <Setter Property="Padding" Value="10,5"/>
        <Setter Property="FontSize" Value="12"/>
        <Setter Property="FocusVisualStyle" Value="{x:Null}"/>
        <Setter Property="Cursor" Value="Hand"/>
        <Setter Property="Template">
            <Setter.Value>
                <ControlTemplate TargetType="{x:Type Button}">
                    <Border x:Name="Bd"
                            CornerRadius="8"
                            Background="{TemplateBinding Background}"
                            BorderBrush="{TemplateBinding BorderBrush}"
                            BorderThickness="{TemplateBinding BorderThickness}"
                            Padding="{TemplateBinding Padding}"
                            SnapsToDevicePixels="True">
                        <ContentPresenter HorizontalAlignment="{TemplateBinding HorizontalContentAlignment}"
                                          VerticalAlignment="{TemplateBinding VerticalContentAlignment}"
                                          RecognizesAccessKey="True"/>
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property="IsMouseOver" Value="True">
                            <Setter TargetName="Bd" Property="Background" Value="#38FFFFFF"/>
                            <Setter TargetName="Bd" Property="BorderBrush" Value="#5594A3B8"/>
                        </Trigger>
                        <Trigger Property="IsPressed" Value="True">
                            <Setter TargetName="Bd" Property="Background" Value="#1AFFFFFF"/>
                        </Trigger>
                        <Trigger Property="IsEnabled" Value="False">
                            <Setter TargetName="Bd" Property="Opacity" Value="0.45"/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <!-- Fluent Primary Accent Button -->
    <Style x:Key="FluentPrimaryButton" TargetType="{x:Type Button}">
        <Setter Property="Foreground" Value="#FFFFFF"/>
        <Setter Property="Background" Value="#3B82F6"/>
        <Setter Property="BorderBrush" Value="#35FFFFFF"/>
        <Setter Property="BorderThickness" Value="1"/>
        <Setter Property="Padding" Value="12,6"/>
        <Setter Property="FontSize" Value="12"/>
        <Setter Property="FontWeight" Value="SemiBold"/>
        <Setter Property="FocusVisualStyle" Value="{x:Null}"/>
        <Setter Property="Cursor" Value="Hand"/>
        <Setter Property="Template">
            <Setter.Value>
                <ControlTemplate TargetType="{x:Type Button}">
                    <Border x:Name="Bd"
                            CornerRadius="8"
                            Background="{TemplateBinding Background}"
                            BorderBrush="{TemplateBinding BorderBrush}"
                            BorderThickness="{TemplateBinding BorderThickness}"
                            Padding="{TemplateBinding Padding}"
                            SnapsToDevicePixels="True">
                        <ContentPresenter HorizontalAlignment="{TemplateBinding HorizontalContentAlignment}"
                                          VerticalAlignment="{TemplateBinding VerticalContentAlignment}"
                                          RecognizesAccessKey="True"/>
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property="IsMouseOver" Value="True">
                            <Setter TargetName="Bd" Property="Background" Value="#2563EB"/>
                        </Trigger>
                        <Trigger Property="IsPressed" Value="True">
                            <Setter TargetName="Bd" Property="Background" Value="#1D4ED8"/>
                        </Trigger>
                        <Trigger Property="IsEnabled" Value="False">
                            <Setter TargetName="Bd" Property="Opacity" Value="0.45"/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <!-- FluentTitlebarCapsule -->
    <Style x:Key="FluentCapsuleButton" TargetType="{x:Type Button}">
        <Setter Property="Foreground" Value="#F1F5F9"/>
        <Setter Property="Background" Value="#1FFFFFFF"/>
        <Setter Property="BorderBrush" Value="#2AFFFFFF"/>
        <Setter Property="BorderThickness" Value="1"/>
        <Setter Property="Padding" Value="9,3"/>
        <Setter Property="Height" Value="24"/>
        <Setter Property="FontSize" Value="11.5"/>
        <Setter Property="FontWeight" Value="SemiBold"/>
        <Setter Property="FocusVisualStyle" Value="{x:Null}"/>
        <Setter Property="Cursor" Value="Hand"/>
        <Setter Property="Template">
            <Setter.Value>
                <ControlTemplate TargetType="{x:Type Button}">
                    <Border x:Name="Bd"
                            CornerRadius="12"
                            Background="{TemplateBinding Background}"
                            BorderBrush="{TemplateBinding BorderBrush}"
                            BorderThickness="{TemplateBinding BorderThickness}"
                            Padding="{TemplateBinding Padding}"
                            SnapsToDevicePixels="True">
                        <ContentPresenter HorizontalAlignment="Center"
                                          VerticalAlignment="Center"/>
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property="IsMouseOver" Value="True">
                            <Setter TargetName="Bd" Property="Background" Value="#34FFFFFF"/>
                            <Setter TargetName="Bd" Property="BorderBrush" Value="#48FFFFFF"/>
                        </Trigger>
                        <Trigger Property="IsPressed" Value="True">
                            <Setter TargetName="Bd" Property="Background" Value="#48FFFFFF"/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <!-- Fluent Side-Rail Vector Icon Button (1:1 PhoneScreenWindow RailButton) -->
    <Style x:Key="FluentRailButton" TargetType="{x:Type Button}">
        <Setter Property="Foreground" Value="#E2E8F0"/>
        <Setter Property="Background" Value="Transparent"/>
        <Setter Property="BorderThickness" Value="0"/>
        <Setter Property="Width" Value="36"/>
        <Setter Property="Height" Value="34"/>
        <Setter Property="FocusVisualStyle" Value="{x:Null}"/>
        <Setter Property="Cursor" Value="Hand"/>
        <Setter Property="Template">
            <Setter.Value>
                <ControlTemplate TargetType="{x:Type Button}">
                    <Border x:Name="Bd"
                            CornerRadius="9"
                            Background="{TemplateBinding Background}"
                            SnapsToDevicePixels="True">
                        <ContentPresenter HorizontalAlignment="Center"
                                          VerticalAlignment="Center"/>
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property="IsMouseOver" Value="True">
                            <Setter TargetName="Bd" Property="Background" Value="#28FFFFFF"/>
                        </Trigger>
                        <Trigger Property="IsPressed" Value="True">
                            <Setter TargetName="Bd" Property="Background" Value="#3EFFFFFF"/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <!-- Fluent Segmented Tab Button -->
    <Style x:Key="FluentTabButton" TargetType="{x:Type Button}">
        <Setter Property="Foreground" Value="#94A3B8"/>
        <Setter Property="Background" Value="Transparent"/>
        <Setter Property="BorderThickness" Value="0"/>
        <Setter Property="Padding" Value="6,6"/>
        <Setter Property="FontSize" Value="12"/>
        <Setter Property="FocusVisualStyle" Value="{x:Null}"/>
        <Setter Property="Cursor" Value="Hand"/>
        <Setter Property="Template">
            <Setter.Value>
                <ControlTemplate TargetType="{x:Type Button}">
                    <Border x:Name="Bd"
                            CornerRadius="7"
                            Background="{TemplateBinding Background}"
                            Padding="{TemplateBinding Padding}"
                            SnapsToDevicePixels="True">
                        <ContentPresenter HorizontalAlignment="Center"
                                          VerticalAlignment="Center"/>
                    </Border>
                    <ControlTemplate.Triggers>
                        <MultiTrigger>
                            <MultiTrigger.Conditions>
                                <Condition Property="IsMouseOver" Value="True"/>
                                <Condition Property="FontWeight" Value="Normal"/>
                            </MultiTrigger.Conditions>
                            <Setter TargetName="Bd" Property="Background" Value="#18FFFFFF"/>
                            <Setter Property="Foreground" Value="#E2E8F0"/>
                        </MultiTrigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <!-- AppTile Hover Button -->
    <Style x:Key="FluentTileButton" TargetType="{x:Type Button}">
        <Setter Property="Background" Value="#151C2B"/>
        <Setter Property="BorderBrush" Value="#2694A3B8"/>
        <Setter Property="BorderThickness" Value="1"/>
        <Setter Property="FocusVisualStyle" Value="{x:Null}"/>
        <Setter Property="Cursor" Value="Hand"/>
        <Setter Property="Template">
            <Setter.Value>
                <ControlTemplate TargetType="{x:Type Button}">
                    <Border x:Name="Bd"
                            CornerRadius="11"
                            Background="{TemplateBinding Background}"
                            BorderBrush="{TemplateBinding BorderBrush}"
                            BorderThickness="{TemplateBinding BorderThickness}"
                            Padding="3,6,3,5"
                            SnapsToDevicePixels="True">
                        <ContentPresenter HorizontalAlignment="Center"
                                          VerticalAlignment="Center"/>
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property="IsMouseOver" Value="True">
                            <Setter TargetName="Bd" Property="Background" Value="#202B42"/>
                            <Setter TargetName="Bd" Property="BorderBrush" Value="#663B82F6"/>
                        </Trigger>
                        <Trigger Property="IsPressed" Value="True">
                            <Setter TargetName="Bd" Property="Background" Value="#182236"/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <!-- Window Caption Minimize/Maximize Button -->
    <Style x:Key="FluentCaptionButton" TargetType="{x:Type Button}">
        <Setter Property="Foreground" Value="#CBD5E1"/>
        <Setter Property="Background" Value="Transparent"/>
        <Setter Property="BorderThickness" Value="0"/>
        <Setter Property="Width" Value="42"/>
        <Setter Property="Height" Value="34"/>
        <Setter Property="FocusVisualStyle" Value="{x:Null}"/>
        <Setter Property="IsTabStop" Value="False"/>
        <Setter Property="Template">
            <Setter.Value>
                <ControlTemplate TargetType="{x:Type Button}">
                    <Border x:Name="Bd" Background="{TemplateBinding Background}">
                        <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center"/>
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property="IsMouseOver" Value="True">
                            <Setter TargetName="Bd" Property="Background" Value="#22FFFFFF"/>
                            <Setter Property="Foreground" Value="#FFFFFF"/>
                        </Trigger>
                        <Trigger Property="IsPressed" Value="True">
                            <Setter TargetName="Bd" Property="Background" Value="#35FFFFFF"/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <!-- Window Caption Close Button (Native Red Hover) -->
    <Style x:Key="FluentCloseButton" TargetType="{x:Type Button}">
        <Setter Property="Foreground" Value="#CBD5E1"/>
        <Setter Property="Background" Value="Transparent"/>
        <Setter Property="BorderThickness" Value="0"/>
        <Setter Property="Width" Value="44"/>
        <Setter Property="Height" Value="34"/>
        <Setter Property="FocusVisualStyle" Value="{x:Null}"/>
        <Setter Property="IsTabStop" Value="False"/>
        <Setter Property="Template">
            <Setter.Value>
                <ControlTemplate TargetType="{x:Type Button}">
                    <Border x:Name="Bd" Background="{TemplateBinding Background}">
                        <ContentPresenter HorizontalAlignment="Center" VerticalAlignment="Center"/>
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property="IsMouseOver" Value="True">
                            <Setter TargetName="Bd" Property="Background" Value="#E81123"/>
                            <Setter Property="Foreground" Value="#FFFFFF"/>
                        </Trigger>
                        <Trigger Property="IsPressed" Value="True">
                            <Setter TargetName="Bd" Property="Background" Value="#C50F1F"/>
                            <Setter Property="Foreground" Value="#FFFFFF"/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <!-- Dark Rounded TextBox -->
    <Style TargetType="{x:Type TextBox}">
        <Setter Property="Background" Value="#141B29"/>
        <Setter Property="Foreground" Value="#F5F7FA"/>
        <Setter Property="CaretBrush" Value="#60A5FA"/>
        <Setter Property="SelectionBrush" Value="#3B82F6"/>
        <Setter Property="BorderBrush" Value="#3294A3B8"/>
        <Setter Property="BorderThickness" Value="1"/>
        <Setter Property="Padding" Value="9,6"/>
        <Setter Property="FontSize" Value="12"/>
        <Setter Property="Template">
            <Setter.Value>
                <ControlTemplate TargetType="{x:Type TextBox}">
                    <Border x:Name="Bd"
                            CornerRadius="8"
                            Background="{TemplateBinding Background}"
                            BorderBrush="{TemplateBinding BorderBrush}"
                            BorderThickness="{TemplateBinding BorderThickness}"
                            SnapsToDevicePixels="True">
                        <ScrollViewer x:Name="PART_ContentHost"
                                      Focusable="False"
                                      HorizontalScrollBarVisibility="Hidden"
                                      VerticalScrollBarVisibility="Hidden"/>
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property="IsMouseOver" Value="True">
                            <Setter TargetName="Bd" Property="BorderBrush" Value="#5894A3B8"/>
                        </Trigger>
                        <Trigger Property="IsKeyboardFocused" Value="True">
                            <Setter TargetName="Bd" Property="BorderBrush" Value="#3B82F6"/>
                            <Setter TargetName="Bd" Property="Background" Value="#182132"/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <!-- Dark Rounded CheckBox -->
    <Style TargetType="{x:Type CheckBox}">
        <Setter Property="Foreground" Value="#E2E8F0"/>
        <Setter Property="FocusVisualStyle" Value="{x:Null}"/>
        <Setter Property="Cursor" Value="Hand"/>
        <Setter Property="Template">
            <Setter.Value>
                <ControlTemplate TargetType="{x:Type CheckBox}">
                    <Grid Background="Transparent">
                        <Grid.ColumnDefinitions>
                            <ColumnDefinition Width="Auto"/>
                            <ColumnDefinition Width="*"/>
                        </Grid.ColumnDefinitions>
                        <Border x:Name="Box"
                                Width="16"
                                Height="16"
                                CornerRadius="4.5"
                                VerticalAlignment="Center"
                                Background="#151C2B"
                                BorderBrush="#5594A3B8"
                                BorderThickness="1.2">
                            <Path x:Name="Mark"
                                  Data="M 3,8.2 L 6.4,11.5 L 13,4.5"
                                  Stroke="#FFFFFF"
                                  StrokeThickness="1.8"
                                  StrokeStartLineCap="Round"
                                  StrokeEndLineCap="Round"
                                  StrokeLineJoin="Round"
                                  Visibility="Collapsed"/>
                        </Border>
                        <ContentPresenter Grid.Column="1"
                                          Margin="7,0,0,0"
                                          VerticalAlignment="Center"
                                          RecognizesAccessKey="True"/>
                    </Grid>
                    <ControlTemplate.Triggers>
                        <Trigger Property="IsMouseOver" Value="True">
                            <Setter TargetName="Box" Property="BorderBrush" Value="#94A3B8"/>
                        </Trigger>
                        <Trigger Property="IsChecked" Value="True">
                            <Setter TargetName="Box" Property="Background" Value="#3B82F6"/>
                            <Setter TargetName="Box" Property="BorderBrush" Value="#3B82F6"/>
                            <Setter TargetName="Mark" Property="Visibility" Value="Visible"/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <!-- Dark Fluent ComboBoxItem & Zero-Clip ComboBox -->
    <Style TargetType="{x:Type ComboBoxItem}">
        <Setter Property="Foreground" Value="#F1F5F9"/>
        <Setter Property="Background" Value="Transparent"/>
        <Setter Property="Padding" Value="10,6"/>
        <Setter Property="FontSize" Value="12"/>
        <Setter Property="Cursor" Value="Hand"/>
        <Setter Property="Template">
            <Setter.Value>
                <ControlTemplate TargetType="{x:Type ComboBoxItem}">
                    <Border x:Name="Bd"
                            CornerRadius="6"
                            Margin="3,1"
                            Padding="{TemplateBinding Padding}"
                            Background="{TemplateBinding Background}">
                        <ContentPresenter VerticalAlignment="Center"/>
                    </Border>
                    <ControlTemplate.Triggers>
                        <Trigger Property="IsHighlighted" Value="True">
                            <Setter TargetName="Bd" Property="Background" Value="#2A3B59"/>
                        </Trigger>
                        <Trigger Property="IsSelected" Value="True">
                            <Setter TargetName="Bd" Property="Background" Value="#333B82F6"/>
                            <Setter Property="Foreground" Value="#FFFFFF"/>
                            <Setter Property="FontWeight" Value="SemiBold"/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <Style TargetType="{x:Type ComboBox}">
        <Setter Property="Foreground" Value="#F5F7FA"/>
        <Setter Property="Background" Value="#141C2B"/>
        <Setter Property="BorderBrush" Value="#3894A3B8"/>
        <Setter Property="BorderThickness" Value="1"/>
        <Setter Property="MinHeight" Value="32"/>
        <Setter Property="Padding" Value="11,4,32,4"/>
        <Setter Property="FontSize" Value="12"/>
        <Setter Property="FocusVisualStyle" Value="{x:Null}"/>
        <Setter Property="Cursor" Value="Hand"/>
        <Setter Property="Template">
            <Setter.Value>
                <ControlTemplate TargetType="{x:Type ComboBox}">
                    <Grid SnapsToDevicePixels="True">
                        <ToggleButton x:Name="ToggleButton"
                                      OverridesDefaultStyle="True"
                                      HorizontalAlignment="Stretch"
                                      VerticalAlignment="Stretch"
                                      Focusable="False"
                                      ClickMode="Press"
                                      IsChecked="{Binding IsDropDownOpen, Mode=TwoWay, RelativeSource={RelativeSource TemplatedParent}}">
                            <ToggleButton.Template>
                                <ControlTemplate TargetType="{x:Type ToggleButton}">
                                    <Border x:Name="Bd"
                                            CornerRadius="8"
                                            Background="{Binding Background, RelativeSource={RelativeSource AncestorType=ComboBox}}"
                                            BorderBrush="{Binding BorderBrush, RelativeSource={RelativeSource AncestorType=ComboBox}}"
                                            BorderThickness="{Binding BorderThickness, RelativeSource={RelativeSource AncestorType=ComboBox}}">
                                        <Grid>
                                            <Grid.ColumnDefinitions>
                                                <ColumnDefinition Width="*"/>
                                                <ColumnDefinition Width="30"/>
                                            </Grid.ColumnDefinitions>
                                            <Canvas Grid.Column="1"
                                                    Width="10"
                                                    Height="6"
                                                    HorizontalAlignment="Center"
                                                    VerticalAlignment="Center"
                                                    IsHitTestVisible="False">
                                                <Path x:Name="ChevronPath"
                                                      Data="M 0.5,0.8 L 5.0,5.2 L 9.5,0.8"
                                                      Stroke="#94A3B8"
                                                      StrokeThickness="1.65"
                                                      StrokeStartLineCap="Round"
                                                      StrokeEndLineCap="Round"
                                                      StrokeLineJoin="Round"/>
                                            </Canvas>
                                        </Grid>
                                    </Border>
                                    <ControlTemplate.Triggers>
                                        <Trigger Property="IsMouseOver" Value="True">
                                            <Setter TargetName="Bd" Property="Background" Value="#1C273C"/>
                                            <Setter TargetName="Bd" Property="BorderBrush" Value="#6694A3B8"/>
                                            <Setter TargetName="ChevronPath" Property="Stroke" Value="#E2E8F0"/>
                                        </Trigger>
                                        <Trigger Property="IsPressed" Value="True">
                                            <Setter TargetName="Bd" Property="Background" Value="#172033"/>
                                        </Trigger>
                                        <Trigger Property="IsChecked" Value="True">
                                            <Setter TargetName="Bd" Property="BorderBrush" Value="#3B82F6"/>
                                            <Setter TargetName="Bd" Property="Background" Value="#192338"/>
                                            <Setter TargetName="ChevronPath" Property="Stroke" Value="#60A5FA"/>
                                        </Trigger>
                                    </ControlTemplate.Triggers>
                                </ControlTemplate>
                            </ToggleButton.Template>
                        </ToggleButton>

                        <ContentPresenter x:Name="ContentSite"
                                          IsHitTestVisible="False"
                                          Content="{TemplateBinding SelectionBoxItem}"
                                          ContentTemplate="{TemplateBinding SelectionBoxItemTemplate}"
                                          ContentTemplateSelector="{TemplateBinding ItemTemplateSelector}"
                                          Margin="{TemplateBinding Padding}"
                                          VerticalAlignment="Center"
                                          HorizontalAlignment="Left"/>

                        <Popup x:Name="Popup"
                               Placement="Bottom"
                               IsOpen="{TemplateBinding IsDropDownOpen}"
                               AllowsTransparency="True"
                               Focusable="False"
                               PopupAnimation="Fade">
                            <Grid MinWidth="{TemplateBinding ActualWidth}"
                                  MaxHeight="{TemplateBinding MaxDropDownHeight}"
                                  Margin="0,4,0,10">
                                <Border CornerRadius="10"
                                        Background="#FA172033"
                                        BorderBrush="#5294A3B8"
                                        BorderThickness="1"
                                        Padding="3,4">
                                    <Border.Effect>
                                        <DropShadowEffect BlurRadius="16" ShadowDepth="5" Opacity="0.44" Color="#000000"/>
                                    </Border.Effect>
                                    <ScrollViewer SnapsToDevicePixels="True"
                                                  VerticalScrollBarVisibility="Auto"
                                                  HorizontalScrollBarVisibility="Disabled">
                                        <StackPanel IsItemsHost="True"
                                                    KeyboardNavigation.DirectionalNavigation="Contained"/>
                                    </ScrollViewer>
                                </Border>
                            </Grid>
                        </Popup>
                    </Grid>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <!-- Sleek Dark Floating ContextMenu & MenuItem -->
    <Style TargetType="{x:Type Separator}">
        <Setter Property="Height" Value="1"/>
        <Setter Property="Margin" Value="6,4"/>
        <Setter Property="Background" Value="#2A94A3B8"/>
        <Setter Property="Template">
            <Setter.Value>
                <ControlTemplate TargetType="{x:Type Separator}">
                    <Border Height="1" Background="{TemplateBinding Background}"/>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <Style TargetType="{x:Type ContextMenu}">
        <Setter Property="Background" Value="#F6161F30"/>
        <Setter Property="Foreground" Value="#F5F7FA"/>
        <Setter Property="BorderBrush" Value="#4894A3B8"/>
        <Setter Property="BorderThickness" Value="1"/>
        <Setter Property="Padding" Value="4"/>
        <Setter Property="HasDropShadow" Value="True"/>
        <Setter Property="Template">
            <Setter.Value>
                <ControlTemplate TargetType="{x:Type ContextMenu}">
                    <Border Margin="6,4,10,10"
                            CornerRadius="10"
                            Background="{TemplateBinding Background}"
                            BorderBrush="{TemplateBinding BorderBrush}"
                            BorderThickness="{TemplateBinding BorderThickness}"
                            Padding="{TemplateBinding Padding}">
                        <Border.Effect>
                            <DropShadowEffect BlurRadius="16" ShadowDepth="4" Opacity="0.42" Color="#000000"/>
                        </Border.Effect>
                        <StackPanel IsItemsHost="True"
                                    KeyboardNavigation.DirectionalNavigation="Cycle"/>
                    </Border>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <Style TargetType="{x:Type MenuItem}">
        <Setter Property="Foreground" Value="#F1F5F9"/>
        <Setter Property="Background" Value="Transparent"/>
        <Setter Property="FontSize" Value="12"/>
        <Setter Property="Padding" Value="10,6"/>
        <Setter Property="Template">
            <Setter.Value>
                <ControlTemplate TargetType="{x:Type MenuItem}">
                    <Grid SnapsToDevicePixels="True">
                        <Border x:Name="Bd"
                                CornerRadius="6"
                                Margin="1"
                                Padding="{TemplateBinding Padding}"
                                Background="{TemplateBinding Background}">
                            <Grid>
                                <Grid.ColumnDefinitions>
                                    <ColumnDefinition Width="20"/>
                                    <ColumnDefinition Width="*"/>
                                    <ColumnDefinition Width="Auto"/>
                                    <ColumnDefinition Width="16"/>
                                </Grid.ColumnDefinitions>

                                <Path x:Name="CheckMark"
                                      Grid.Column="0"
                                      Data="M 2,7 L 5.5,10.5 L 12,3.5"
                                      Stroke="#60A5FA"
                                      StrokeThickness="1.8"
                                      StrokeStartLineCap="Round"
                                      StrokeEndLineCap="Round"
                                      StrokeLineJoin="Round"
                                      VerticalAlignment="Center"
                                      HorizontalAlignment="Left"
                                      Visibility="Collapsed"/>

                                <ContentPresenter Grid.Column="0"
                                                  x:Name="IconHost"
                                                  ContentSource="Icon"
                                                  Width="15"
                                                  Height="15"
                                                  VerticalAlignment="Center"
                                                  HorizontalAlignment="Left"/>

                                <ContentPresenter Grid.Column="1"
                                                  ContentSource="Header"
                                                  RecognizesAccessKey="True"
                                                  VerticalAlignment="Center"
                                                  Margin="2,0,12,0"/>

                                <TextBlock Grid.Column="2"
                                           Text="{TemplateBinding InputGestureText}"
                                           Foreground="#94A3B8"
                                           FontSize="11"
                                           VerticalAlignment="Center"
                                           Margin="8,0,4,0"/>

                                <Path x:Name="SubArrow"
                                      Grid.Column="3"
                                      Data="M 4,2 L 9,7 L 4,12"
                                      Stroke="#94A3B8"
                                      StrokeThickness="1.5"
                                      StrokeStartLineCap="Round"
                                      StrokeEndLineCap="Round"
                                      StrokeLineJoin="Round"
                                      VerticalAlignment="Center"
                                      HorizontalAlignment="Right"
                                      Visibility="Collapsed"/>
                            </Grid>
                        </Border>

                        <Popup x:Name="PART_Popup"
                               AllowsTransparency="True"
                               Focusable="False"
                               IsOpen="{Binding IsSubmenuOpen, RelativeSource={RelativeSource TemplatedParent}}"
                               Placement="Right"
                               PopupAnimation="Fade">
                            <Border Margin="2,0,10,10"
                                    CornerRadius="10"
                                    Background="#F8161F30"
                                    BorderBrush="#4894A3B8"
                                    BorderThickness="1"
                                    Padding="4">
                                <Border.Effect>
                                    <DropShadowEffect BlurRadius="16" ShadowDepth="4" Opacity="0.42" Color="#000000"/>
                                </Border.Effect>
                                <StackPanel IsItemsHost="True"
                                            KeyboardNavigation.DirectionalNavigation="Cycle"/>
                            </Border>
                        </Popup>
                    </Grid>
                    <ControlTemplate.Triggers>
                        <Trigger Property="IsChecked" Value="True">
                            <Setter TargetName="CheckMark" Property="Visibility" Value="Visible"/>
                            <Setter TargetName="IconHost" Property="Visibility" Value="Collapsed"/>
                        </Trigger>
                        <Trigger Property="Role" Value="SubmenuHeader">
                            <Setter TargetName="SubArrow" Property="Visibility" Value="Visible"/>
                        </Trigger>
                        <Trigger Property="IsHighlighted" Value="True">
                            <Setter TargetName="Bd" Property="Background" Value="#2A3B59"/>
                        </Trigger>
                        <Trigger Property="IsEnabled" Value="False">
                            <Setter Property="Foreground" Value="#64748B"/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>

    <!-- Dark Fluent Expander -->
    <Style TargetType="{x:Type Expander}">
        <Setter Property="Foreground" Value="#F5F7FA"/>
        <Setter Property="Background" Value="Transparent"/>
        <Setter Property="BorderThickness" Value="0"/>
        <Setter Property="Template">
            <Setter.Value>
                <ControlTemplate TargetType="{x:Type Expander}">
                    <StackPanel>
                        <ToggleButton x:Name="ExpanderHeader"
                                      IsChecked="{Binding IsExpanded, Mode=TwoWay, RelativeSource={RelativeSource TemplatedParent}}"
                                      OverridesDefaultStyle="True"
                                      Cursor="Hand">
                            <ToggleButton.Template>
                                <ControlTemplate TargetType="{x:Type ToggleButton}">
                                    <Border x:Name="HdrBd"
                                            CornerRadius="8"
                                            Background="#172033"
                                            BorderBrush="#2C94A3B8"
                                            BorderThickness="1"
                                            Padding="10,6"
                                            Margin="0,0,0,5">
                                        <Grid>
                                            <Grid.ColumnDefinitions>
                                                <ColumnDefinition Width="*"/>
                                                <ColumnDefinition Width="Auto"/>
                                            </Grid.ColumnDefinitions>
                                            <ContentPresenter Grid.Column="0" VerticalAlignment="Center"/>
                                            <Path x:Name="Arrow"
                                                  Grid.Column="1"
                                                  Data="M 1,3 L 5,7 L 9,3"
                                                  Stroke="#94A3B8"
                                                  StrokeThickness="1.6"
                                                  StrokeStartLineCap="Round"
                                                  StrokeEndLineCap="Round"
                                                  StrokeLineJoin="Round"
                                                  VerticalAlignment="Center"
                                                  Margin="8,0,2,0"
                                                  RenderTransformOrigin="0.5,0.5">
                                                <Path.RenderTransform>
                                                    <RotateTransform Angle="-90"/>
                                                </Path.RenderTransform>
                                            </Path>
                                        </Grid>
                                    </Border>
                                    <ControlTemplate.Triggers>
                                        <Trigger Property="IsMouseOver" Value="True">
                                            <Setter TargetName="HdrBd" Property="Background" Value="#1E2B44"/>
                                        </Trigger>
                                        <Trigger Property="IsChecked" Value="True">
                                            <Setter TargetName="Arrow" Property="RenderTransform">
                                                <Setter.Value>
                                                    <RotateTransform Angle="0"/>
                                                </Setter.Value>
                                            </Setter>
                                        </Trigger>
                                    </ControlTemplate.Triggers>
                                </ControlTemplate>
                            </ToggleButton.Template>
                            <ContentPresenter ContentSource="Header"/>
                        </ToggleButton>
                        <ContentPresenter x:Name="ExpandSite"
                                          ContentSource="Content"
                                          Visibility="Collapsed"
                                          Margin="0,0,0,4"/>
                    </StackPanel>
                    <ControlTemplate.Triggers>
                        <Trigger Property="IsExpanded" Value="True">
                            <Setter TargetName="ExpandSite" Property="Visibility" Value="Visible"/>
                        </Trigger>
                    </ControlTemplate.Triggers>
                </ControlTemplate>
            </Setter.Value>
        </Setter>
    </Style>
</ResourceDictionary>
""";

    public static void ApplyGlobalResources(ResourceDictionary appResources)
    {
        try
        {
            if (XamlReader.Parse(ThemeXaml) is ResourceDictionary dict)
            {
                appResources.MergedDictionaries.Add(dict);
            }
        }
        catch
        {
        }
    }

    public static Style? TryGetStyle(string key) =>
        Application.Current?.TryFindResource(key) as Style;

    /// <summary>
    /// Creates a crisp, resolution-independent 16x16 vector icon rendered identically on Windows 10 and Windows 11.
    /// </summary>
    public static FrameworkElement Icon(FluentIconKind kind, double size = 14.0, Brush? brush = null)
    {
        Brush strokeOrFill = brush ?? TextPrimaryBrush;
        var (data, filled, strokeWidth) = GetIconPathSpec(kind);
        var path = new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse(data),
            Stretch = Stretch.None,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            SnapsToDevicePixels = false
        };
        if (filled)
        {
            path.Fill = strokeOrFill;
        }
        else
        {
            path.Stroke = strokeOrFill;
            path.StrokeThickness = strokeWidth;
        }

        var canvas = new Canvas { Width = 16, Height = 16 };
        canvas.Children.Add(path);
        return new Viewbox
        {
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = canvas
        };
    }

    public static StackPanel IconLabel(FluentIconKind kind, string label, double iconSize = 13.5, Brush? brush = null, double gap = 5.5, double fontSize = 12.0)
    {
        Brush fg = brush ?? TextPrimaryBrush;
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        var ic = Icon(kind, iconSize, fg);
        ic.Margin = new Thickness(0, 0, gap, 0);
        row.Children.Add(ic);
        row.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = fontSize,
            Foreground = fg,
            VerticalAlignment = VerticalAlignment.Center
        });
        return row;
    }

    public static Grid CreateSearchInputBox(TextBox innerTextBox, string placeholder)
    {
        innerTextBox.Height = 32;
        innerTextBox.Padding = new Thickness(28, 5, 26, 5);
        innerTextBox.VerticalContentAlignment = VerticalAlignment.Center;

        var watermark = new TextBlock
        {
            Name = "PART_SearchWatermark",
            Text = placeholder,
            Foreground = TextMutedBrush,
            FontSize = 12,
            IsHitTestVisible = false,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(30, 0, 26, 0)
        };

        var searchIcon = Icon(FluentIconKind.Search, 13.5, TextSecondaryBrush);
        searchIcon.HorizontalAlignment = HorizontalAlignment.Left;
        searchIcon.VerticalAlignment = VerticalAlignment.Center;
        searchIcon.Margin = new Thickness(9, 0, 0, 0);
        searchIcon.IsHitTestVisible = false;

        var clearBtn = new Button
        {
            Name = "PART_SearchClearButton",
            Style = TryGetStyle("FluentRailButton"),
            Width = 22,
            Height = 22,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            Cursor = Cursors.Hand,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0),
            Content = Icon(FluentIconKind.Close, 9.5, TextSecondaryBrush),
            ToolTip = "清空搜索内容 (Esc)",
            Visibility = Visibility.Collapsed,
            Focusable = false
        };
        clearBtn.Click += (_, _) =>
        {
            innerTextBox.Clear();
            innerTextBox.Focus();
        };

        var hostGrid = new Grid { Height = 32 };
        hostGrid.Children.Add(innerTextBox);
        hostGrid.Children.Add(watermark);
        hostGrid.Children.Add(searchIcon);
        hostGrid.Children.Add(clearBtn);

        void SyncWatermark()
        {
            bool empty = string.IsNullOrEmpty(innerTextBox.Text);
            watermark.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            clearBtn.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        }

        innerTextBox.TextChanged += (_, _) => SyncWatermark();
        SyncWatermark();
        return hostGrid;
    }

    public static string GetIconGeometryData(FluentIconKind kind) =>
        GetIconPathSpec(kind).PathData;

    private static (string PathData, bool Filled, double StrokeWidth) GetIconPathSpec(FluentIconKind kind) =>
        kind switch
        {
            FluentIconKind.AppLogo => (
                "M 2.5,4.5 C 2.5,3.4 3.4,2.5 4.5,2.5 L 9.5,2.5 C 10.6,2.5 11.5,3.4 11.5,4.5 L 11.5,9.5 C 11.5,10.6 10.6,11.5 9.5,11.5 L 4.5,11.5 C 3.4,11.5 2.5,10.6 2.5,9.5 Z M 6.5,4.5 L 12,4.5 C 13.1,4.5 14,5.4 14,6.5 L 14,12 C 14,13.1 13.1,14 12,14 L 6.5,14 C 5.4,14 4.5,13.1 4.5,12",
                false, 1.5),
            FluentIconKind.Phone => (
                "M 4.5,1.8 L 11.5,1.8 C 12.2,1.8 12.8,2.4 12.8,3.1 L 12.8,12.9 C 12.8,13.6 12.2,14.2 11.5,14.2 L 4.5,14.2 C 3.8,14.2 3.2,13.6 3.2,12.9 L 3.2,3.1 C 3.2,2.4 3.8,1.8 4.5,1.8 Z M 6.8,12.2 L 9.2,12.2",
                false, 1.45),
            FluentIconKind.WindowFusion => (
                "M 2,4.2 C 2,3.3 2.7,2.6 3.6,2.6 L 10.2,2.6 C 11.1,2.6 11.8,3.3 11.8,4.2 L 11.8,10.2 C 11.8,11.1 11.1,11.8 10.2,11.8 L 3.6,11.8 C 2.7,11.8 2,11.1 2,10.2 Z M 5.4,11.8 L 5.4,12.4 C 5.4,13.2 6.0,13.8 6.8,13.8 L 12.6,13.8 C 13.4,13.8 14.0,13.2 14.0,12.4 L 14.0,6.6 C 14.0,5.8 13.4,5.2 12.6,5.2 L 11.8,5.2",
                false, 1.4),
            FluentIconKind.Camera => (
                "M 2,5.2 C 2,4.4 2.6,3.8 3.4,3.8 L 5,3.8 L 6,2.5 L 10,2.5 L 11,3.8 L 12.6,3.8 C 13.4,3.8 14,4.4 14,5.2 L 14,12.2 C 14,13 13.4,13.6 12.6,13.6 L 3.4,13.6 C 2.6,13.6 2,13 2,12.2 Z M 8,6.2 A 2.4,2.4 0 1 1 7.99,6.2",
                false, 1.4),
            FluentIconKind.FlyoutDock => (
                "M 2.2,3.2 L 13.8,3.2 L 13.8,12.8 L 2.2,12.8 Z M 9.5,3.2 L 9.5,12.8",
                false, 1.4),
            FluentIconKind.Pin => (
                "M 5.2,2.5 L 10.8,2.5 L 10.2,7.2 L 12,9 L 4,9 L 5.8,7.2 Z M 8,9 L 8,14",
                false, 1.4),
            FluentIconKind.Back => (
                "M 10.2,3.0 L 5.0,8.0 L 10.2,13.0",
                false, 1.7),
            FluentIconKind.Home => (
                "M 8,2.5 L 13.8,7.4 L 12.3,7.4 L 12.3,13.4 L 3.7,13.4 L 3.7,7.4 L 2.2,7.4 Z",
                false, 1.45),
            FluentIconKind.Recents => (
                "M 3,4.2 L 10.8,4.2 L 10.8,12 L 3,12 Z M 5.4,4.2 L 5.4,2.6 L 13.2,2.6 L 13.2,10.2 L 10.8,10.2",
                false, 1.4),
            FluentIconKind.MoreHorizontal => (
                "M 4,8 A 1.25,1.25 0 1 1 3.99,8 Z M 8,8 A 1.25,1.25 0 1 1 7.99,8 Z M 12,8 A 1.25,1.25 0 1 1 11.99,8 Z",
                true, 0),
            FluentIconKind.Rotate => (
                "M 12.8,5.2 A 5.2,5.2 0 1 0 13.1,9.5 M 13.2,2.4 L 13.2,5.5 L 10.1,5.5",
                false, 1.5),
            FluentIconKind.Moon => (
                "M 11.8,10.6 A 5.2,5.2 0 0 1 5.4,4.2 A 5.2,5.2 0 1 0 11.8,10.6 Z",
                false, 1.45),
            FluentIconKind.Sun => (
                "M 8,5 A 3,3 0 1 1 7.99,5 M 8,1.6 L 8,3.1 M 8,12.9 L 8,14.4 M 1.6,8 L 3.1,8 M 12.9,8 L 14.4,8 M 3.5,3.5 L 4.6,4.6 M 11.4,11.4 L 12.5,12.5 M 12.5,3.5 L 11.4,4.6 M 4.6,11.4 L 3.5,12.5",
                false, 1.4),
            FluentIconKind.Keyboard => (
                "M 1.8,4.2 L 14.2,4.2 L 14.2,11.8 L 1.8,11.8 Z M 4.2,6.6 L 5.2,6.6 M 7.5,6.6 L 8.5,6.6 M 10.8,6.6 L 11.8,6.6 M 4.8,9.5 L 11.2,9.5",
                false, 1.4),
            FluentIconKind.Screenshot => (
                "M 2.5,5.5 L 2.5,3 L 5,3 M 11,3 L 13.5,3 L 13.5,5.5 M 13.5,10.5 L 13.5,13 L 11,13 M 5,13 L 2.5,13 L 2.5,10.5 M 8,5.8 A 2.2,2.2 0 1 1 7.99,5.8",
                false, 1.45),
            FluentIconKind.Record => (
                "M 8,3.5 A 4.5,4.5 0 1 1 7.99,3.5 Z",
                true, 0),
            FluentIconKind.Stop => (
                "M 4.2,4.2 L 11.8,4.2 L 11.8,11.8 L 4.2,11.8 Z",
                true, 0),
            FluentIconKind.Fullscreen => (
                "M 2.5,6 L 2.5,2.5 L 6,2.5 M 10,2.5 L 13.5,2.5 L 13.5,6 M 13.5,10 L 13.5,13.5 L 10,13.5 M 6,13.5 L 2.5,13.5 L 2.5,10",
                false, 1.5),
            FluentIconKind.Volume => (
                "M 2.5,6.2 L 5.2,6.2 L 8.8,3.2 L 8.8,12.8 L 5.2,9.8 L 2.5,9.8 Z M 11.2,5.6 A 3.4,3.4 0 0 1 11.2,10.4 M 12.8,3.8 A 5.8,5.8 0 0 1 12.8,12.2",
                false, 1.4),
            FluentIconKind.VolumeOff => (
                "M 2.5,6.2 L 5.2,6.2 L 8.8,3.2 L 8.8,12.8 L 5.2,9.8 L 2.5,9.8 Z M 11,6 L 14,10 M 14,6 L 11,10",
                false, 1.45),
            FluentIconKind.Bolt => (
                "M 9.2,1.8 L 3.8,8.8 L 7.8,8.8 L 6.8,14.2 L 12.2,7.2 L 8.2,7.2 Z",
                false, 1.4),
            FluentIconKind.Refresh => (
                "M 13,5.2 A 5.2,5.2 0 1 0 13.2,9.6 M 13.3,2.3 L 13.3,5.4 L 10.2,5.4",
                false, 1.5),
            FluentIconKind.Search => (
                "M 7.2,2.5 A 4.7,4.7 0 1 1 7.19,2.5 M 10.6,10.6 L 13.8,13.8",
                false, 1.5),
            FluentIconKind.Sparkles => (
                "M 8,2 L 9.4,6.6 L 14,8 L 9.4,9.4 L 8,14 L 6.6,9.4 L 2,8 L 6.6,6.6 Z",
                false, 1.35),
            FluentIconKind.Trash => (
                "M 3,4.2 L 13,4.2 M 6,4.2 L 6,2.6 L 10,2.6 L 10,4.2 M 4.4,4.2 L 5,13.4 L 11,13.4 L 11.6,4.2",
                false, 1.4),
            FluentIconKind.Folder => (
                "M 2,4.2 L 6.4,4.2 L 7.8,5.8 L 14,5.8 L 14,12.8 L 2,12.8 Z",
                false, 1.4),
            FluentIconKind.Package => (
                "M 8,1.8 L 13.6,4.8 L 13.6,11.2 L 8,14.2 L 2.4,11.2 L 2.4,4.8 Z M 2.4,4.8 L 8,7.8 L 13.6,4.8 M 8,7.8 L 8,14.2",
                false, 1.35),
            FluentIconKind.Edit => (
                "M 10.8,2.6 L 13.4,5.2 L 5.6,13 L 2.6,13.4 L 3,10.4 Z",
                false, 1.4),
            FluentIconKind.Copy => (
                "M 5.2,5.2 L 13.2,5.2 L 13.2,13.2 L 5.2,13.2 Z M 2.8,10.8 L 2.8,2.8 L 10.8,2.8",
                false, 1.4),
            FluentIconKind.Globe => (
                "M 8,2 A 6,6 0 1 1 7.99,2 M 2,8 L 14,8 M 8,2 C 9.8,4 9.8,12 8,14 C 6.2,12 6.2,4 8,2",
                false, 1.35),
            FluentIconKind.Call => (
                "M 3.2,3.4 L 5.8,2.6 L 7.2,5.6 L 5.6,6.8 C 6.4,8.5 7.5,9.6 9.2,10.4 L 10.4,8.8 L 13.4,10.2 L 12.6,12.8 C 8.4,13.6 2.4,7.6 3.2,3.4 Z",
                false, 1.35),
            FluentIconKind.Plus => (
                "M 8,3.2 L 8,12.8 M 3.2,8 L 12.8,8",
                false, 1.6),
            FluentIconKind.Minus => (
                "M 3.2,8 L 12.8,8",
                false, 1.6),
            FluentIconKind.Minimize => (
                "M 3.5,8 L 12.5,8",
                false, 1.35),
            FluentIconKind.Maximize => (
                "M 3.5,3.5 L 12.5,3.5 L 12.5,12.5 L 3.5,12.5 Z",
                false, 1.25),
            FluentIconKind.Restore => (
                "M 3.2,5.4 L 10.6,5.4 L 10.6,12.8 L 3.2,12.8 Z M 5.4,5.4 L 5.4,3.2 L 12.8,3.2 L 12.8,10.6 L 10.6,10.6",
                false, 1.2),
            FluentIconKind.Clipboard => (
                "M 5.5,2.2 L 10.5,2.2 L 10.5,4.0 L 5.5,4.0 Z M 5.5,3.1 L 3.6,3.1 C 3.0,3.1 2.6,3.5 2.6,4.1 L 2.6,13.2 C 2.6,13.8 3.0,14.2 3.6,14.2 L 12.4,14.2 C 13.0,14.2 13.4,13.8 13.4,13.2 L 13.4,4.1 C 13.4,3.5 13.0,3.1 12.4,3.1 L 10.5,3.1",
                false, 1.4),
            FluentIconKind.PeelWindow => (
                "M 2.4,4.4 L 2.4,13.4 L 11.4,13.4 L 11.4,9.6 M 7.2,2.4 L 13.6,2.4 L 13.6,8.8 M 13.4,2.6 L 6.6,9.4",
                false, 1.5),
            FluentIconKind.BotMcp => (
                "M 8,1.8 L 8,3.8 M 3.2,5.0 C 3.2,4.3 3.8,3.8 4.5,3.8 L 11.5,3.8 C 12.2,3.8 12.8,4.3 12.8,5.0 L 12.8,11.8 C 12.8,12.5 12.2,13.0 11.5,13.0 L 4.5,13.0 C 3.8,13.0 3.2,12.5 3.2,11.8 Z M 5.8,7.4 L 5.8,8.4 M 10.2,7.4 L 10.2,8.4 M 5.8,10.6 L 10.2,10.6",
                false, 1.4),
            FluentIconKind.Gamepad => (
                "M 3.2,5.2 L 12.8,5.2 C 13.8,5.2 14.4,6.2 14.2,7.4 L 13.6,11.4 C 13.4,12.4 12.4,12.8 11.6,12.0 L 10.0,10.4 L 6.0,10.4 L 4.4,12.0 C 3.6,12.8 2.6,12.4 2.4,11.4 L 1.8,7.4 C 1.6,6.2 2.2,5.2 3.2,5.2 Z M 5.2,6.8 L 5.2,9.2 M 4.0,8.0 L 6.4,8.0 M 10.6,7.4 L 10.7,7.4 M 12.0,8.6 L 12.1,8.6",
                false, 1.35),
            FluentIconKind.AppsGrid => (
                "M 2.6,2.6 L 6.8,2.6 L 6.8,6.8 L 2.6,6.8 Z M 9.2,2.6 L 13.4,2.6 L 13.4,6.8 L 9.2,6.8 Z M 2.6,9.2 L 6.8,9.2 L 6.8,13.4 L 2.6,13.4 Z M 9.2,9.2 L 13.4,9.2 L 13.4,13.4 L 9.2,13.4 Z",
                false, 1.35),
            FluentIconKind.Play => (
                "M 4.5,2.8 L 13.2,8.0 L 4.5,13.2 Z",
                true, 0),
            FluentIconKind.Pause => (
                "M 4.2,3.0 L 6.8,3.0 L 6.8,13.0 L 4.2,13.0 Z M 9.2,3.0 L 11.8,3.0 L 11.8,13.0 L 9.2,13.0 Z",
                true, 0),
            FluentIconKind.SkipPrev => (
                "M 3.2,3.2 L 4.8,3.2 L 4.8,12.8 L 3.2,12.8 Z M 12.8,3.2 L 5.8,8.0 L 12.8,12.8 Z",
                true, 0),
            FluentIconKind.SkipNext => (
                "M 11.2,3.2 L 12.8,3.2 L 12.8,12.8 L 11.2,12.8 Z M 3.2,3.2 L 10.2,8.0 L 3.2,12.8 Z",
                true, 0),
            FluentIconKind.Mic => (
                "M 8,2.0 C 6.6,2.0 5.6,3.0 5.6,4.4 L 5.6,8.0 C 5.6,9.4 6.6,10.4 8,10.4 C 9.4,10.4 10.4,9.4 10.4,8.0 L 10.4,4.4 C 10.4,3.0 9.4,2.0 8,2.0 Z M 3.6,7.8 A 4.4,4.4 0 0 0 12.4,7.8 M 8,12.2 L 8,14.2 M 5.6,14.2 L 10.4,14.2",
                false, 1.4),
            FluentIconKind.MicOff => (
                "M 2.4,2.4 L 13.6,13.6 M 5.6,5.6 L 5.6,8.0 C 5.6,9.4 6.6,10.4 8,10.4 C 8.7,10.4 9.3,10.1 9.7,9.7 M 10.4,7.2 L 10.4,4.4 C 10.4,3.0 9.4,2.0 8,2.0 C 7.2,2.0 6.5,2.4 6.1,3.0 M 3.6,7.8 A 4.4,4.4 0 0 0 11.2,10.8 M 8,12.2 L 8,14.2",
                false, 1.4),
            FluentIconKind.CallHangup => (
                "M 1.8,9.6 C 4.8,6.2 11.2,6.2 14.2,9.6 L 12.8,11.6 L 10.4,10.4 L 10.0,8.6 C 8.8,8.2 7.2,8.2 6.0,8.6 L 5.6,10.4 L 3.2,11.6 Z",
                false, 1.4),
            FluentIconKind.Person => (
                "M 8,2.6 A 2.6,2.6 0 1 1 7.99,2.6 M 3.2,13.6 C 3.2,10.8 5.2,9.2 8,9.2 C 10.8,9.2 12.8,10.8 12.8,13.6",
                false, 1.45),
            FluentIconKind.Shield => (
                "M 8,1.8 L 13.2,3.8 L 13.2,8.0 C 13.2,11.2 11.0,13.4 8,14.4 C 5.0,13.4 2.8,11.2 2.8,8.0 L 2.8,3.8 Z",
                false, 1.4),
            FluentIconKind.CheckCircle => (
                "M 8,2.0 A 6.0,6.0 0 1 1 7.99,2.0 M 5.2,8.2 L 7.2,10.2 L 11.0,6.0",
                false, 1.45),
            FluentIconKind.AlertTriangle => (
                "M 8,2.2 L 14.2,13.2 L 1.8,13.2 Z M 8,6.4 L 8,9.4 M 8,11.4 L 8.05,11.4",
                false, 1.4),
            FluentIconKind.MusicNote => (
                "M 6.2,11.8 L 6.2,3.8 L 12.8,2.4 L 12.8,10.4 M 4.6,10.4 A 1.6,1.6 0 1 1 4.59,10.4 M 11.2,9.0 A 1.6,1.6 0 1 1 11.19,9.0",
                false, 1.4),
            FluentIconKind.Bell => (
                "M 8,2.2 C 5.6,2.2 4.2,3.8 4.2,6.4 L 4.2,9.8 L 2.8,11.4 L 13.2,11.4 L 11.8,9.8 L 11.8,6.4 C 11.8,3.8 10.4,2.2 8,2.2 Z M 6.6,12.8 C 7.0,13.6 9.0,13.6 9.4,12.8",
                false, 1.4),
            FluentIconKind.BellOff => (
                "M 2.4,2.4 L 13.6,13.6 M 5.2,3.4 C 5.9,2.6 6.8,2.2 8,2.2 C 10.4,2.2 11.8,3.8 11.8,6.4 L 11.8,9.2 M 4.2,6.4 L 4.2,9.8 L 2.8,11.4 L 11.4,11.4 M 6.6,12.8 C 7.0,13.6 9.0,13.6 9.4,12.8",
                false, 1.4),
            FluentIconKind.ClockSnooze => (
                "M 8,2.2 A 5.8,5.8 0 1 1 7.99,2.2 M 8,5.0 L 8,8.2 L 10.4,9.6",
                false, 1.4),
            FluentIconKind.History => (
                "M 3.0,5.2 A 5.6,5.6 0 1 1 2.6,8.8 M 2.6,2.6 L 2.6,5.6 L 5.6,5.6 M 8,5.2 L 8,8.2 L 10.4,9.6",
                false, 1.4),
            FluentIconKind.HardDrive => (
                "M 2.2,4.4 L 13.8,4.4 L 13.8,11.6 L 2.2,11.6 Z M 2.2,8.4 L 13.8,8.4 M 11.2,10.0 L 11.4,10.0",
                false, 1.4),
            FluentIconKind.Eject => (
                "M 8,3.2 L 13.0,9.4 L 3.0,9.4 Z M 3.2,12.2 L 12.8,12.2",
                false, 1.45),
            FluentIconKind.Send => (
                "M 2.2,7.6 L 13.8,2.4 L 10.2,13.8 L 7.6,9.2 Z M 13.6,2.6 L 7.6,9.2",
                false, 1.35),
            FluentIconKind.LinkExternal => (
                "M 6.4,3.4 L 3.2,3.4 L 3.2,12.8 L 12.6,12.8 L 12.6,9.6 M 8.8,2.4 L 13.6,2.4 L 13.6,7.2 M 13.4,2.6 L 7.4,8.6",
                false, 1.4),
            FluentIconKind.ChevronDown => (
                "M 3.4,5.8 L 8.0,10.4 L 12.6,5.8",
                false, 1.6),
            FluentIconKind.ChevronRight => (
                "M 5.8,3.4 L 10.4,8.0 L 5.8,12.6",
                false, 1.6),
            FluentIconKind.Sliders => (
                "M 2.4,4.4 L 13.6,4.4 M 2.4,8.0 L 13.6,8.0 M 2.4,11.6 L 13.6,11.6 M 5.8,3.0 L 5.8,5.8 M 10.6,6.6 L 10.6,9.4 M 7.2,10.2 L 7.2,13.0",
                false, 1.4),
            FluentIconKind.Info => (
                "M 8,2.0 A 6.0,6.0 0 1 1 7.99,2.0 M 8,7.2 L 8,11.4 M 8,4.8 L 8.05,4.8",
                false, 1.45),
            FluentIconKind.DesktopShortcut => (
                "M 2.2,3.0 L 13.8,3.0 L 13.8,10.8 L 2.2,10.8 Z M 5.6,13.2 L 10.4,13.2 M 8,10.8 L 8,13.2 M 6.4,8.4 L 10.0,4.8 M 7.4,4.8 L 10.0,4.8 L 10.0,7.4",
                false, 1.35),
            FluentIconKind.Briefcase => (
                "M 5.6,4.4 L 5.6,3.0 C 5.6,2.4 6.0,2.0 6.6,2.0 L 9.4,2.0 C 10.0,2.0 10.4,2.4 10.4,3.0 L 10.4,4.4 M 2.2,5.2 C 2.2,4.6 2.6,4.4 3.2,4.4 L 12.8,4.4 C 13.4,4.4 13.8,4.6 13.8,5.2 L 13.8,12.6 C 13.8,13.2 13.4,13.5 12.8,13.5 L 3.2,13.5 C 2.6,13.5 2.2,13.2 2.2,12.6 Z M 2.2,8.4 L 6.6,8.4 M 9.4,8.4 L 13.8,8.4 M 6.6,7.6 L 9.4,7.6 L 9.4,9.2 L 6.6,9.2 Z",
                false, 1.35),
            FluentIconKind.Lock => (
                "M 5.2,7.2 L 5.2,5.0 C 5.2,3.3 6.4,2.1 8.0,2.1 C 9.6,2.1 10.8,3.3 10.8,5.0 L 10.8,7.2 M 4.2,7.2 L 11.8,7.2 C 12.5,7.2 13.0,7.7 13.0,8.4 L 13.0,12.8 C 13.0,13.5 12.5,14.0 11.8,14.0 L 4.2,14.0 C 3.5,14.0 3.0,13.5 3.0,12.8 L 3.0,8.4 C 3.0,7.7 3.5,7.2 4.2,7.2 Z M 8.0,9.8 L 8.0,11.6",
                false, 1.4),
            FluentIconKind.Unlock => (
                "M 5.2,7.2 L 5.2,4.6 C 5.2,2.9 6.4,1.8 8.0,1.8 C 9.5,1.8 10.6,2.7 10.8,4.2 M 4.2,7.2 L 11.8,7.2 C 12.5,7.2 13.0,7.7 13.0,8.4 L 13.0,12.8 C 13.0,13.5 12.5,14.0 11.8,14.0 L 4.2,14.0 C 3.5,14.0 3.0,13.5 3.0,12.8 L 3.0,8.4 C 3.0,7.7 3.5,7.2 4.2,7.2 Z M 8.0,9.8 L 8.0,11.6",
                false, 1.4),
            FluentIconKind.Battery => (
                "M 2.8,4.4 L 11.4,4.4 C 12.1,4.4 12.6,4.9 12.6,5.6 L 12.6,10.4 C 12.6,11.1 12.1,11.6 11.4,11.6 L 2.8,11.6 C 2.1,11.6 1.6,11.1 1.6,10.4 L 1.6,5.6 C 1.6,4.9 2.1,4.4 2.8,4.4 Z M 14.2,6.7 L 14.2,9.3 M 4.3,6.7 L 4.3,9.3 M 7.0,6.7 L 7.0,9.3 M 9.7,6.7 L 9.7,9.3",
                false, 1.35),
            FluentIconKind.BatteryCharging => (
                "M 2.8,4.4 L 6.0,4.4 M 9.8,4.4 L 11.4,4.4 C 12.1,4.4 12.6,4.9 12.6,5.6 L 12.6,10.4 C 12.6,11.1 12.1,11.6 11.4,11.6 L 8.4,11.6 M 4.6,11.6 L 2.8,11.6 C 2.1,11.6 1.6,11.1 1.6,10.4 L 1.6,5.6 C 1.6,4.9 2.1,4.4 2.8,4.4 M 14.2,6.7 L 14.2,9.3 M 8.2,3.4 L 5.6,7.8 L 8.4,7.8 L 6.4,12.6",
                false, 1.35),
            _ => ( // Close
                "M 3.6,3.6 L 12.4,12.4 M 12.4,3.6 L 3.6,12.4",
                false, 1.35)
        };
}
