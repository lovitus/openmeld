using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using OpenMeld.Desktop.Interop;
using OpenMeld.Desktop.Services;

namespace OpenMeld.Desktop.Windows;

/// <summary>
/// Compact 352 x 664 DIP Fluent Utility Panel &amp; Tray-Anchored Flyout (zero commercial quotas, pure-vector icons).
/// 5 Top Tabs:
/// - 应用 (Apps): Smart OpenContent search bar, Foreground App Handoff, Pinned Apps &amp; 4x74-DIP AppTile grid.
/// - 通知 (Notifications): Dynamic-accent Bezier-wave MediaCardControl + 4 collapsible sections
///   (重要通知, 次要/静默 with per-app mute filter, 稍后提醒 Snoozed, 历史记录), inline reply &amp; OTP HUD pill.
/// - 存储 (Storage): Mount cards (Camera DCIM, SD Card, Downloads), live transfer status, "释放本地缓存"
///   (om_cf_dehydrate_placeholder), and interactive StorageRing donut drilling down into StorageDrillDownControl.
/// - 设备 (Devices): Connected DeviceCards with inline rename, Wireless ADB QR pairing, and 12-char ConnectCode.
/// - 设置 (Settings): Fusion/Compatibility/Right-Click/Calls/Continuity, Camera, Win+D Widgets, PackageBatch, MCP JSON.
/// </summary>
public enum HeaderStatusTone
{
    Muted,
    Progress,
    Connected,
    Warning
}

public readonly record struct HeaderStatusDotSpec(string Text, HeaderStatusTone Tone, string? ToolTip);

public enum TelemetryPillTone
{
    Neutral,
    ScreenAwakeAmber,
    ScreenOffAccent,
    UnlockedEmerald,
    LockedAmber,
    ChargingEmerald,
    BatteryLowRed
}

public enum LockPillClickAction
{
    None,
    LockMainDisplay,
    UnlockMainDisplayWithBouncerFallback
}

public readonly record struct TelemetryPillSpec(
    FluentIconKind Icon,
    string Text,
    TelemetryPillTone Tone,
    string ToolTip);

public readonly record struct DeviceTelemetryBarSpec(
    bool IsVisible,
    TelemetryPillSpec ScreenPill,
    TelemetryPillSpec LockPill,
    TelemetryPillSpec BatteryPill);

public enum AppsEmptyStateKind
{
    Hidden,
    LoadingApps,
    DisconnectedGuide,
    NoSearchMatch
}

public sealed class MainWindow : Window
{
    private const double PanelClientWidthDip = 352.0;
    private const double PanelClientHeightDip = 664.0;

    private static readonly SolidColorBrush BgCanvas = new(Color.FromRgb(13, 17, 26));
    private static readonly SolidColorBrush BgSurface = new(Color.FromRgb(21, 28, 42));
    private static readonly SolidColorBrush BgCard = new(Color.FromRgb(29, 39, 58));
    private static readonly SolidColorBrush BgElevated = new(Color.FromRgb(38, 50, 74));
    private static readonly SolidColorBrush BorderSubtle = new(Color.FromArgb(52, 148, 163, 184));
    private static readonly SolidColorBrush AccentBlue = new(Color.FromRgb(59, 130, 246));
    private static readonly SolidColorBrush SuccessGreen = new(Color.FromRgb(34, 197, 94));
    private static readonly SolidColorBrush TextPrimary = new(Color.FromRgb(248, 250, 252));
    private static readonly SolidColorBrush TextSecondary = new(Color.FromRgb(148, 163, 184));
    private static readonly SolidColorBrush PillAmberIcon = FreezeBrush(new SolidColorBrush(Color.FromRgb(251, 191, 36)));
    private static readonly SolidColorBrush PillAmberText = FreezeBrush(new SolidColorBrush(Color.FromRgb(254, 243, 199)));
    private static readonly SolidColorBrush PillAmberBg = FreezeBrush(new SolidColorBrush(Color.FromArgb(34, 245, 158, 11)));
    private static readonly SolidColorBrush PillAmberBorder = FreezeBrush(new SolidColorBrush(Color.FromArgb(110, 245, 158, 11)));
    private static readonly SolidColorBrush PillAmberSubtleBorder = FreezeBrush(new SolidColorBrush(Color.FromArgb(68, 251, 191, 36)));
    private static readonly SolidColorBrush PillSkyIcon = FreezeBrush(new SolidColorBrush(Color.FromRgb(96, 165, 250)));
    private static readonly SolidColorBrush PillSkyText = FreezeBrush(new SolidColorBrush(Color.FromRgb(219, 234, 254)));
    private static readonly SolidColorBrush PillSkyBg = FreezeBrush(new SolidColorBrush(Color.FromArgb(40, 59, 130, 246)));
    private static readonly SolidColorBrush PillSkyBorder = FreezeBrush(new SolidColorBrush(Color.FromArgb(115, 59, 130, 246)));
    private static readonly SolidColorBrush PillEmeraldIcon = FreezeBrush(new SolidColorBrush(Color.FromRgb(52, 211, 153)));
    private static readonly SolidColorBrush PillEmeraldText = FreezeBrush(new SolidColorBrush(Color.FromRgb(209, 250, 229)));
    private static readonly SolidColorBrush PillEmeraldBg = FreezeBrush(new SolidColorBrush(Color.FromArgb(32, 16, 185, 129)));
    private static readonly SolidColorBrush PillEmeraldBorder = FreezeBrush(new SolidColorBrush(Color.FromArgb(95, 52, 211, 153)));
    private static readonly SolidColorBrush PillEmeraldSubtleBorder = FreezeBrush(new SolidColorBrush(Color.FromArgb(68, 52, 211, 153)));
    private static readonly SolidColorBrush PillCoralIcon = FreezeBrush(new SolidColorBrush(Color.FromRgb(248, 113, 113)));
    private static readonly SolidColorBrush PillCoralText = FreezeBrush(new SolidColorBrush(Color.FromRgb(254, 202, 202)));
    private static readonly SolidColorBrush PillCoralBg = FreezeBrush(new SolidColorBrush(Color.FromArgb(34, 239, 68, 68)));
    private static readonly SolidColorBrush PillCoralBorder = FreezeBrush(new SolidColorBrush(Color.FromArgb(105, 248, 113, 113)));

    private static SolidColorBrush FreezeBrush(SolidColorBrush brush)
    {
        if (brush.CanFreeze) brush.Freeze();
        return brush;
    }

    private static readonly Color[] StoragePalette =
    {
        Color.FromRgb(59, 130, 246),
        Color.FromRgb(168, 85, 247),
        Color.FromRgb(245, 158, 11),
        Color.FromRgb(16, 185, 129),
        Color.FromRgb(236, 72, 153),
        Color.FromRgb(100, 116, 139)
    };

    private bool _isFlyoutMode;
    private bool _isHistoryMenuOpen;
    private long _flyoutHiddenTick;
    private int _activeTabIndex;
    private bool _autoConnectedOnce;
    private bool _suppressDeviceComboSelectionChanged;
    private bool _scanDevicesInFlight;
    private bool _isAdbListScanPhase;
    private bool _hasCompletedScanWithZeroDevices;
    private string _activeRenderedSerial = "";
    private readonly HashSet<string> _appsLoadingSerials = new(StringComparer.Ordinal);
    private readonly HashSet<string> _connectingSerials = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _lastAppsRequestTickBySerial = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Pkg, string Label, int UserId)> _foregroundHandoffBySerial = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonNode> _storageAnalysisBySerial = new(StringComparer.Ordinal);
    private readonly HashSet<string> _autoReconnectingSerials = new(StringComparer.Ordinal);

    // Header & Navigation
    private readonly Border _outerFrame;
    private readonly Button _flyoutModeBtn;
    private Button? _historyDevicesTopBtn;
    private Button? _scanDevicesTopBtn;
    private readonly ComboBox _deviceCombo = new()
    {
        Height = 32,
        Padding = new Thickness(8, 4, 24, 4),
        VerticalContentAlignment = VerticalAlignment.Center
    };
    private readonly TextBlock _statusDotText = new() { Text = "● 未连接", FontSize = 11, Foreground = TextSecondary, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly ContentControl _deviceRightAccessory = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _deviceTelemetryBar;
    private readonly Button _screenStatePillBtn;
    private readonly Button _lockStatePillBtn;
    private readonly Border _batteryStatePillBorder;
    private DeviceTelemetryBarSpec _lastRenderedTelemetrySpec;
    private bool _hasRenderedTelemetrySpec;
    private readonly List<Button> _tabButtons = new();
    private readonly ContentControl _pageHost = new();
    private readonly FrameworkElement[] _pages;
    private readonly Border _packageDropOverlay;

    // Tab 0: Apps (应用 + Work Profile Segmented Filter)
    private readonly TextBox _appSearchBox = new() { Padding = new Thickness(9, 6, 9, 6), FontSize = 12.5 };
    private readonly Border _profileFilterBar;
    private readonly UniformGrid _profileFilterGrid = new() { Rows = 1, Columns = 3 };
    private int _activeProfileFilter; // 0 = 全部, 1 = 个人, 2 = 工作
    private readonly StackPanel _smartOpenContentPanel = new();
    private readonly Border _handoffCard;
    private readonly TextBlock _handoffText = new() { FontSize = 12, Foreground = TextPrimary, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private string _currentHandoffPackage = "";
    private string _currentHandoffLabel = "";
    private int _currentHandoffUserId;
    private readonly Border _pinnedSectionCard;
    private readonly UniformGrid _pinnedAppsGrid = new() { Columns = 4 };
    private readonly UniformGrid _allAppsGrid = new() { Columns = 4 };
    private readonly Border _appsEmptyStateCard = CreateCard(new Thickness(14, 14, 14, 14));
    private readonly CheckBox _showSystemAppsCheck = new() { Content = "系统应用", FontSize = 11, Foreground = TextSecondary, VerticalAlignment = VerticalAlignment.Center };
    private JsonArray _cachedApps = new();

    // Tab 1: Notifications (通知 — 4 collapsible sections + MediaCardControl)
    private readonly MediaCardControl _mediaCard;
    private readonly StackPanel _activeNotificationsPanel = new();
    private readonly StackPanel _silentNotificationsPanel = new();
    private readonly StackPanel _snoozedNotificationsPanel = new();
    private readonly StackPanel _historyNotificationsPanel = new();
    private Expander _activeSectionExpander = null!;
    private Expander _silentSectionExpander = null!;
    private Expander _snoozedSectionExpander = null!;
    private Expander _historySectionExpander = null!;
    private TextBlock _activeCountLabel = null!;
    private TextBlock _silentCountLabel = null!;
    private TextBlock _snoozedCountLabel = null!;
    private TextBlock _historyCountLabel = null!;
    private TextBlock _mutedFilterSummaryText = null!;
    private readonly TextBlock _emptyNotificationsHint = new()
    {
        Text = "暂无新通知 — 手机收到验证码、消息与媒体播放时将实时同步至此",
        Foreground = TextSecondary,
        FontSize = 12,
        TextWrapping = TextWrapping.Wrap,
        TextAlignment = TextAlignment.Center,
        Margin = new Thickness(18, 28, 18, 16)
    };
    private readonly Dictionary<string, Border> _notificationCardsByKey = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonNode> _notificationPayloadsByKey = new(StringComparer.Ordinal);
    private DateTimeOffset _clearAllConfirmArmedUntil = DateTimeOffset.MinValue;
    private Button? _clearAllNotifsBtn;

    // Tab 2: Storage (存储 — Mounts + Transfer bar + Dehydrate Cache + Interactive StorageRing -> StorageDrillDownControl)
    private readonly Border _transferStatusBar;
    private readonly TextBlock _transferStatusText;
    private readonly TextBlock _cacheReleaseStatusText = new() { FontSize = 11, Foreground = TextSecondary, Margin = new Thickness(2, 4, 2, 0), Visibility = Visibility.Collapsed };
    private readonly ContentControl _storageDynamicHost = new();
    private JsonNode? _lastStorageAnalyzeNode;

    // Tab 3: Devices (设备)
    public const string WadbConnectingHandshakeStatusText =
        "正在连接并完成 ADB 握手（首次连接请留意手机屏幕弹出的「允许调试」授权框）...";
    private readonly StackPanel _deviceCardsPanel = new();
    private readonly Dictionary<string, (bool IsProgress, string Message)> _deviceCardStatusBySerial = new(StringComparer.Ordinal);
    private TextBox? _wadbEndpointInputBox;
    private Button? _wadbConnectBtn;
    private TextBlock? _wadbStatusText;
    private bool _wadbConnectInFlight;
    private readonly Image _wifiQrImage = new() { Width = 144, Height = 144, Stretch = Stretch.Uniform };
    private readonly TextBlock _wifiQrPayloadLabel = new() { FontSize = 10.5, Foreground = TextSecondary, FontFamily = new FontFamily("Consolas"), TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _connectCodeLabel = new() { FontSize = 15, FontWeight = FontWeights.Bold, Foreground = AccentBlue, FontFamily = new FontFamily("Consolas"), VerticalAlignment = VerticalAlignment.Center };

    // Tab 4: Settings (设置)
    private readonly WrapPanel _widgetsWrapPanel = new() { Margin = new Thickness(0, 6, 0, 2) };
    private readonly TextBox _mcpConfigBox = new() { IsReadOnly = true, Height = 86, FontFamily = new FontFamily("Consolas"), FontSize = 10.5, Padding = new Thickness(6) };
    private readonly TextBox _logBox = new() { IsReadOnly = true, Height = 76, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontFamily = new FontFamily("Consolas"), FontSize = 10.5 };
    private readonly TextBlock _webHostStatusText = new() { Foreground = AccentBlue, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };

    private CallOverlayWindow? _callOverlay;
    private CameraPreviewWindow? _cameraWindow;
    private HwndSource? _hwndSource;
    private byte[]? _latestCallNotificationAvatar;

    public string SelectedSerial => (_deviceCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";

    public MainWindow()
    {
        Title = "OpenMeld";
        Icon = FluentTheme.BrandAppIconImageSource;
        Width = 372;
        Height = 696;
        MinWidth = 356;
        MaxWidth = 420;
        MinHeight = 540;
        AllowDrop = true;
        Background = BgCanvas;
        Foreground = TextPrimary;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        WindowStyle = WindowStyle.SingleBorderWindow;
        ResizeMode = ResizeMode.CanMinimize;
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 40,
            CornerRadius = new CornerRadius(11),
            GlassFrameThickness = new Thickness(1),
            ResizeBorderThickness = new Thickness(4),
            UseAeroCaptionButtons = false
        });

        _mediaCard = new MediaCardControl(SendMediaCommand);
        _profileFilterBar = new Border
        {
            Background = BgSurface,
            BorderBrush = BorderSubtle,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(2.5),
            Margin = new Thickness(0, 6, 0, 0),
            Visibility = Visibility.Collapsed,
            Child = _profileFilterGrid
        };
        _handoffCard = BuildHandoffCardControl();
        _pinnedSectionCard = BuildPinnedAppsSectionControl();

        _transferStatusText = new TextBlock
        {
            FontSize = 11,
            Foreground = Brushes.White,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        _transferStatusBar = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(Color.FromArgb(48, 59, 130, 246)),
            BorderBrush = AccentBlue,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(9, 5, 9, 5),
            Margin = new Thickness(0, 0, 0, 6),
            Visibility = Visibility.Collapsed,
            Child = _transferStatusText
        };

        _pages = new FrameworkElement[]
        {
            BuildAppsTabPage(),
            BuildNotificationsTabPage(),
            BuildStorageTabPage(),
            BuildDevicesTabPage(),
            BuildSettingsTabPage()
        };

        var mainLayout = new Grid();
        mainLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 0: Header
        mainLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 1: 5-Tab Strip
        mainLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 2: DeviceSwitcher
        mainLayout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 3: Live Device Telemetry & Quick Control Strip
        mainLayout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 4: PageHost

        // Row 0: Unified 40px Custom WindowChrome Header
        var headerBar = new Border
        {
            Height = 40,
            Background = FluentTheme.HeaderBrush,
            BorderBrush = BorderSubtle,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(10, 0, 0, 0),
            Margin = new Thickness(0, 0, 0, 6)
        };
        var headerDock = new DockPanel();
        var quickIcons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        var phoneQuickBtn = MakeVectorHeaderButton(FluentIconKind.Phone, "打开手机主屏镜像 (Phone Screen)", OpenMainScreenForSelectedDevice);
        var lockQuickBtn = MakeVectorHeaderButton(FluentIconKind.Lock, "一键锁定当前设备物理主屏幕（融合窗口可继续安全使用）", LockMainScreenForSelectedDevice);
        var camQuickBtn = MakeVectorHeaderButton(FluentIconKind.Camera, "打开手机高清摄像头监视器", () => OpenLiveCameraMonitor(frontFacing: false));
        _flyoutModeBtn = MakeVectorHeaderButton(FluentIconKind.FlyoutDock, "切换托盘悬浮窗 / 独立桌面窗口", () =>
        {
            if (_isFlyoutMode) PresentStandaloneWindow();
            else ToggleTrayFlyout(forceShowFlyout: true);
        });
        quickIcons.Children.Add(phoneQuickBtn);
        quickIcons.Children.Add(lockQuickBtn);
        quickIcons.Children.Add(camQuickBtn);
        quickIcons.Children.Add(_flyoutModeBtn);

        var minCapBtn = new Button
        {
            Style = FluentTheme.TryGetStyle("FluentCaptionButton"),
            Width = 32,
            Height = 40,
            Content = FluentTheme.Icon(FluentIconKind.Minimize, 11.0, TextSecondary),
            ToolTip = "最小化"
        };
        WindowChrome.SetIsHitTestVisibleInChrome(minCapBtn, true);
        minCapBtn.Click += (_, _) => WindowState = WindowState.Minimized;
        quickIcons.Children.Add(minCapBtn);

        var closeCapBtn = new Button
        {
            Style = FluentTheme.TryGetStyle("FluentCloseButton"),
            Width = 36,
            Height = 40,
            Content = FluentTheme.Icon(FluentIconKind.Close, 11.0, TextSecondary),
            ToolTip = "收起到系统托盘"
        };
        WindowChrome.SetIsHitTestVisibleInChrome(closeCapBtn, true);
        closeCapBtn.Click += (_, _) => Close();
        quickIcons.Children.Add(closeCapBtn);

        DockPanel.SetDock(quickIcons, Dock.Right);
        headerDock.Children.Add(quickIcons);

        var leftHeaderGrid = new Grid { VerticalAlignment = VerticalAlignment.Center };
        leftHeaderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        leftHeaderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var brandRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        var logoIcon = FluentTheme.CreateBrandLogoElement(19.0);
        logoIcon.Margin = new Thickness(0, 0, 5, 0);
        brandRow.Children.Add(logoIcon);
        brandRow.Children.Add(new TextBlock
        {
            Text = "OpenMeld",
            FontSize = 14,
            FontWeight = FontWeights.Bold,
            Foreground = TextPrimary,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0)
        });
        Grid.SetColumn(brandRow, 0);
        leftHeaderGrid.Children.Add(brandRow);

        _statusDotText.Margin = new Thickness(0, 0, 4, 0);
        WindowChrome.SetIsHitTestVisibleInChrome(_statusDotText, true);
        Grid.SetColumn(_statusDotText, 1);
        leftHeaderGrid.Children.Add(_statusDotText);

        headerDock.Children.Add(leftHeaderGrid);
        headerBar.Child = headerDock;
        Grid.SetRow(headerBar, 0);
        mainLayout.Children.Add(headerBar);

        // Row 1: 5-Tab Segmented TabStrip (应用 | 通知 | 存储 | 设备 | 设置)
        var tabBarBorder = new Border
        {
            Background = BgSurface,
            BorderBrush = BorderSubtle,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(3),
            Margin = new Thickness(12, 2, 12, 6)
        };
        var tabGrid = new UniformGrid { Columns = 5 };
        AddTopTabButton(tabGrid, "应用", 0);
        AddTopTabButton(tabGrid, "通知", 1);
        AddTopTabButton(tabGrid, "存储", 2);
        AddTopTabButton(tabGrid, "设备", 3);
        AddTopTabButton(tabGrid, "设置", 4);
        tabBarBorder.Child = tabGrid;
        Grid.SetRow(tabBarBorder, 1);
        mainLayout.Children.Add(tabBarBorder);

        // Row 2: DeviceSwitcher + History + Scan + Connect + Context-Sensitive Right Accessory
        var switcherBorder = new Border
        {
            Background = BgSurface,
            BorderBrush = BorderSubtle,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(6, 5, 6, 5),
            Margin = new Thickness(12, 0, 12, 6)
        };
        var switcherGrid = new Grid();
        switcherGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        switcherGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        switcherGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        switcherGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        switcherGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _deviceCombo.SelectionChanged += (_, _) =>
        {
            if (_suppressDeviceComboSelectionChanged) return;
            HandleSelectedDeviceSwitched();
        };
        Grid.SetColumn(_deviceCombo, 0);
        switcherGrid.Children.Add(_deviceCombo);

        _historyDevicesTopBtn = new Button
        {
            Style = FluentTheme.TryGetStyle("FluentCapsuleButton"),
            Height = 30,
            Padding = new Thickness(6, 3, 7, 3),
            Margin = new Thickness(4, 0, 0, 0),
            Content = FluentTheme.IconLabel(FluentIconKind.History, "历史设备", 11.5, TextPrimary, 3.0, 11.2),
            ToolTip = "历史连接设备（设备不在列表或无线离线时，可一键重连）"
        };
        _historyDevicesTopBtn.Click += (_, _) => OpenDeviceHistoryFlyout(_historyDevicesTopBtn);
        Grid.SetColumn(_historyDevicesTopBtn, 1);
        switcherGrid.Children.Add(_historyDevicesTopBtn);

        _scanDevicesTopBtn = new Button
        {
            Style = FluentTheme.TryGetStyle("FluentCapsuleButton"),
            Height = 30,
            Padding = new Thickness(6, 3, 7, 3),
            Margin = new Thickness(3, 0, 0, 0),
            Content = FluentTheme.IconLabel(FluentIconKind.Refresh, "扫描", 11.5, TextPrimary, 3.0, 11.2),
            ToolTip = "扫描已连接的 USB / 无线 ADB 设备"
        };
        _scanDevicesTopBtn.Click += (_, _) => _ = ScanAndConnectDevicesFromUiAsync();
        Grid.SetColumn(_scanDevicesTopBtn, 2);
        switcherGrid.Children.Add(_scanDevicesTopBtn);

        var reconnectBtn = MakeVectorPillButton(FluentIconKind.Bolt, "连接或刷新当前设备", () =>
        {
            if (!string.IsNullOrEmpty(SelectedSerial))
            {
                _deviceCardStatusBySerial.Remove(SelectedSerial);
            }
            ConnectSelectedDevice(fetchApps: true);
        });
        reconnectBtn.Width = 28;
        reconnectBtn.Margin = new Thickness(3, 0, 0, 0);
        Grid.SetColumn(reconnectBtn, 3);
        switcherGrid.Children.Add(reconnectBtn);

        _deviceRightAccessory.Margin = new Thickness(3, 0, 0, 0);
        Grid.SetColumn(_deviceRightAccessory, 4);
        switcherGrid.Children.Add(_deviceRightAccessory);

        switcherBorder.Child = switcherGrid;
        Grid.SetRow(switcherBorder, 2);
        mainLayout.Children.Add(switcherBorder);

        // Row 3: Compact 3-Pill Live Device Telemetry & Quick Control Strip (Screen | Lock | Battery)
        _screenStatePillBtn = new Button
        {
            Height = 28,
            Padding = new Thickness(6, 3, 6, 3),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = BgSurface,
            BorderBrush = BorderSubtle,
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand
        };
        _screenStatePillBtn.Click += (_, _) => OnScreenStatePillClicked();

        _lockStatePillBtn = new Button
        {
            Height = 28,
            Padding = new Thickness(6, 3, 6, 3),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Background = BgSurface,
            BorderBrush = BorderSubtle,
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand
        };
        _lockStatePillBtn.Click += (_, _) => _ = OnLockStatePillClickedAsync();

        _batteryStatePillBorder = new Border
        {
            Height = 28,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(6, 3, 6, 3),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Background = BgSurface,
            BorderBrush = BorderSubtle,
            BorderThickness = new Thickness(1),
            SnapsToDevicePixels = true
        };

        var telemetryGrid = new Grid();
        telemetryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        telemetryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4, GridUnitType.Pixel) });
        telemetryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        telemetryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4, GridUnitType.Pixel) });
        telemetryGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        Grid.SetColumn(_screenStatePillBtn, 0);
        telemetryGrid.Children.Add(_screenStatePillBtn);
        Grid.SetColumn(_lockStatePillBtn, 2);
        telemetryGrid.Children.Add(_lockStatePillBtn);
        Grid.SetColumn(_batteryStatePillBorder, 4);
        telemetryGrid.Children.Add(_batteryStatePillBorder);

        _deviceTelemetryBar = new Border
        {
            Margin = new Thickness(12, 0, 12, 6),
            Visibility = Visibility.Collapsed,
            Child = telemetryGrid
        };
        Grid.SetRow(_deviceTelemetryBar, 3);
        mainLayout.Children.Add(_deviceTelemetryBar);

        // Row 4: Active Tab Content Host
        _pageHost.Margin = new Thickness(12, 0, 12, 10);
        Grid.SetRow(_pageHost, 4);
        mainLayout.Children.Add(_pageHost);

        // Full-Window APK/XAPK Package Drop Overlay (pure-vector icon)
        _packageDropOverlay = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(232, 13, 17, 26)),
            BorderBrush = AccentBlue,
            BorderThickness = new Thickness(2),
            CornerRadius = new CornerRadius(12),
            Margin = new Thickness(8),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            Child = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    FluentTheme.Icon(FluentIconKind.Package, 40.0, AccentBlue),
                    new TextBlock
                    {
                        Text = "松开以打开安装包检查器或批量队列",
                        FontSize = 14.5,
                        FontWeight = FontWeights.Bold,
                        Foreground = Brushes.White,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Margin = new Thickness(0, 10, 0, 4)
                    },
                    new TextBlock
                    {
                        Text = "单包打开详情检查器 · 多包自动进入顺序批量安装队列",
                        FontSize = 11.5,
                        Foreground = TextSecondary,
                        HorizontalAlignment = HorizontalAlignment.Center
                    }
                }
            }
        };

        var overlayContainer = new Grid();
        overlayContainer.Children.Add(mainLayout);
        overlayContainer.Children.Add(_packageDropOverlay);

        _outerFrame = new Border
        {
            Background = BgCanvas,
            BorderBrush = BorderSubtle,
            BorderThickness = new Thickness(1),
            Child = overlayContainer
        };
        Content = _outerFrame;

        SwitchTab(0);
        RenderAppsGrid();
        SyncHeaderStatusDotForSelectedDevice();
        SyncDeviceTelemetryBarForSelectedDevice();

        MeldClientController.Instance.LogAppended += line =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                _logBox.AppendText(line + Environment.NewLine);
                _logBox.ScrollToEnd();
            });
        };
        MeldClientController.Instance.FileTransferProgressChanged += (ser, fileName, done, total, completed) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (!ShouldApplyDeviceScopedUiEvent(SelectedSerial, ser)) return;
                _transferStatusBar.Visibility = Visibility.Visible;
                _transferStatusText.Text = completed
                    ? $"传输完成：{fileName} ({StorageDrillDownControl.FormatBytes((ulong)Math.Max(0, total))})"
                    : $"正在传输：{fileName} ({StorageDrillDownControl.FormatBytes((ulong)Math.Max(0, done))})";
            });
        };
        MeldClientController.Instance.ControlMessageReceived += OnDeviceControlMessage;
        MeldClientController.Instance.DeviceTelemetryUpdated += (ser, _) => Dispatcher.BeginInvoke(() =>
        {
            if (!ShouldApplyDeviceScopedUiEvent(SelectedSerial, ser)) return;
            SyncDeviceTelemetryBarForSelectedDevice();
        });
        MeldClientController.Instance.ConnectedDevicesChanged += () => Dispatcher.BeginInvoke(() =>
        {
            RenderDeviceCardsFromCache();
            SyncHeaderStatusDotForSelectedDevice();
            SyncDeviceTelemetryBarForSelectedDevice();
        });
        MeldClientController.Instance.AdbDevicesSnapshotChanged += arr => Dispatcher.BeginInvoke(() =>
        {
            if (arr.Count > 0)
            {
                _hasCompletedScanWithZeroDevices = false;
            }
            PopulateDeviceComboFromSnapshot(arr);
            RenderDeviceCardsFromCache();
            SyncHeaderStatusDotForSelectedDevice();

            string sel = SelectedSerial;
            if (!string.IsNullOrEmpty(sel)
                && string.Equals(MeldClientController.Instance.GetCachedAdbDeviceState(sel), "device", StringComparison.OrdinalIgnoreCase)
                && MeldClientController.Instance.GetDeviceInfo(sel) is not { IsSessionActive: true }
                && !_connectingSerials.Contains(sel))
            {
                _deviceCardStatusBySerial.Remove(sel);
                ConnectSelectedDevice(fetchApps: true);
            }
        });
        MeldClientController.Instance.OpenMirrorWindowsChanged += () => Dispatcher.BeginInvoke(RenderAppsGrid);
        MeldClientController.Instance.UnboundWidgetFrameReceived += (ser, wid, w, h, png) =>
        {
            Dispatcher.BeginInvoke(() => new DesktopWidgetWindow(ser, wid, $"Widget #{wid}", png, w, h).Show());
        };
        MeldPreferences.Instance.Changed += () => Dispatcher.BeginInvoke(() =>
        {
            RenderAppsGrid();
            UpdateSwitcherAccessory();
            UpdateNotificationSectionHeaders();
            SyncHeaderStatusDotForSelectedDevice();
        });

        PreviewDragOver += OnWindowPreviewDragOver;
        PreviewDragLeave += (_, _) => _packageDropOverlay.Visibility = Visibility.Collapsed;
        Drop += OnMainWindowPackageDrop;
        PreviewKeyDown += OnWindowPreviewKeyDown;
        Deactivated += OnWindowDeactivated;
        SourceInitialized += OnWindowSourceInitialized;
        Loaded += (_, _) =>
        {
            PopulateMcpConfigSnippet();
            _ = RefreshWirelessQrAndConnectCodeAsync();
            _ = RefreshDevicesAsync(autoConnectFirstOnline: true);
        };
    }

    // ==================== Tray-Anchored Flyout vs Standalone Window Mode ====================
    public void PresentStandaloneWindow()
    {
        if (_isFlyoutMode)
        {
            SetFlyoutChrome(flyout: false);
            var work = SystemParameters.WorkArea;
            Left = Math.Round(work.Left + (work.Width - Width) / 2.0);
            Top = Math.Round(work.Top + (work.Height - Height) / 2.0);
        }
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero) NativeMethods.SetForegroundWindow(hwnd);
    }

    public void ToggleTrayFlyout(bool forceShowFlyout = false)
    {
        if (!forceShowFlyout)
        {
            if (IsVisible && !_isFlyoutMode)
            {
                Activate();
                return;
            }
            if (IsVisible || Environment.TickCount64 - _flyoutHiddenTick < 360)
            {
                HideFlyout();
                return;
            }
        }

        SetFlyoutChrome(flyout: true);
        NativeMethods.GetCursorPos(out var cursorPx);
        var workPx = NativeMethods.GetMonitorWorkAreaForPoint(cursorPx);
        var dpi = VisualTreeHelper.GetDpi(this);
        double sx = dpi.DpiScaleX > 0.1 ? dpi.DpiScaleX : 1.0;
        double sy = dpi.DpiScaleY > 0.1 ? dpi.DpiScaleY : 1.0;

        Rect workDip = new(workPx.Left / sx, workPx.Top / sy, workPx.Width / sx, workPx.Height / sy);
        double cursorDipX = cursorPx.X / sx;
        double cursorDipY = cursorPx.Y / sy;
        const double marginDip = 12.0;

        Width = PanelClientWidthDip + 4.0;
        Height = Math.Min(PanelClientHeightDip + 4.0, Math.Max(540.0, workDip.Height - marginDip * 2));

        Left = Math.Clamp(
            Math.Round(cursorDipX - Width / 2.0),
            workDip.Left + marginDip,
            Math.Max(workDip.Left + marginDip, workDip.Right - Width - marginDip));

        bool topDockedTaskbar = cursorDipY < workDip.Top + 48.0 && workDip.Top > 0;
        Top = topDockedTaskbar
            ? Math.Round(workDip.Top + marginDip)
            : Math.Round(workDip.Bottom - Height - marginDip);

        Show();
        Activate();
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero) NativeMethods.SetForegroundWindow(hwnd);
    }

    private void SetFlyoutChrome(bool flyout)
    {
        _isFlyoutMode = flyout;
        if (flyout)
        {
            WindowChrome.SetWindowChrome(this, null);
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            Topmost = true;
            ShowInTaskbar = false;
            _outerFrame.BorderThickness = new Thickness(1);
            _outerFrame.CornerRadius = new CornerRadius(12);
            _flyoutModeBtn.Content = FluentTheme.Icon(FluentIconKind.Pin, 13.0, AccentBlue);
            _flyoutModeBtn.ToolTip = "固定为普通桌面窗口 (失焦不收起)";
        }
        else
        {
            Topmost = false;
            ShowInTaskbar = true;
            WindowStyle = WindowStyle.SingleBorderWindow;
            ResizeMode = ResizeMode.CanMinimize;
            WindowChrome.SetWindowChrome(this, new WindowChrome
            {
                CaptionHeight = 40,
                CornerRadius = new CornerRadius(11),
                GlassFrameThickness = new Thickness(1),
                ResizeBorderThickness = new Thickness(4),
                UseAeroCaptionButtons = false
            });
            Width = 372;
            Height = 696;
            _outerFrame.BorderThickness = new Thickness(1);
            _outerFrame.CornerRadius = new CornerRadius(0);
            _flyoutModeBtn.Content = FluentTheme.Icon(FluentIconKind.FlyoutDock, 13.0, TextPrimary);
            _flyoutModeBtn.ToolTip = "切换为托盘悬浮面板 (Tray Flyout)";
        }
    }

    private void HideFlyout()
    {
        if (!IsVisible) return;
        Hide();
        _flyoutHiddenTick = Environment.TickCount64;
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        if (_isFlyoutMode && IsVisible && !_isHistoryMenuOpen)
        {
            HideFlyout();
        }
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !string.IsNullOrEmpty(_appSearchBox.Text))
        {
            _appSearchBox.Clear();
            e.Handled = true;
            return;
        }

        if (_isFlyoutMode && e.Key == Key.Escape)
        {
            HideFlyout();
            e.Handled = true;
        }
    }

    // ==================== Top 5-Tab Bar & Switcher Accessory ====================
    private void AddTopTabButton(Panel parent, string label, int index)
    {
        var btn = new Button
        {
            Style = FluentTheme.TryGetStyle("FluentTabButton"),
            Content = label,
            FontSize = 12,
            Padding = new Thickness(4, 6, 4, 6),
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand
        };
        btn.Click += (_, _) => SwitchTab(index);
        _tabButtons.Add(btn);
        parent.Children.Add(btn);
    }

    public void SwitchTab(int index)
    {
        _activeTabIndex = Math.Clamp(index, 0, _pages.Length - 1);
        _pageHost.Content = _pages[_activeTabIndex];
        for (int i = 0; i < _tabButtons.Count; i++)
        {
            bool active = i == _activeTabIndex;
            _tabButtons[i].Background = active ? AccentBlue : Brushes.Transparent;
            _tabButtons[i].Foreground = active ? Brushes.White : TextSecondary;
            _tabButtons[i].FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
        UpdateSwitcherAccessory();
        if (_activeTabIndex == 3)
        {
            RenderDeviceCardsFromCache();
        }
    }

    private void UpdateSwitcherAccessory()
    {
        if (_activeTabIndex == 0)
        {
            bool fusion = MeldPreferences.Instance.FusionModeEnabled;
            var btn = new Button
            {
                Style = FluentTheme.TryGetStyle("FluentCapsuleButton"),
                Height = 30,
                Padding = new Thickness(7, 3, 8, 3),
                Content = FluentTheme.IconLabel(
                    fusion ? FluentIconKind.WindowFusion : FluentIconKind.Phone,
                    fusion ? "融合窗" : "主屏开",
                    12.0,
                    Brushes.White,
                    3.5,
                    11.2),
                ToolTip = "切换点击应用图标时的默认打开方式 (独立融合窗口 vs 手机主屏)",
                Background = fusion
                    ? new SolidColorBrush(Color.FromArgb(95, 59, 130, 246))
                    : new SolidColorBrush(Color.FromArgb(35, 255, 255, 255)),
                BorderBrush = fusion ? AccentBlue : BorderSubtle
            };
            btn.Click += (_, _) => MeldPreferences.Instance.FusionModeEnabled = !MeldPreferences.Instance.FusionModeEnabled;
            _deviceRightAccessory.Content = btn;
        }
        else if (_activeTabIndex == 1)
        {
            _clearAllNotifsBtn = MakeMiniTagButton("清空通知", "连按两次清空全部通知列表", OnClearAllNotificationsTapped);
            _deviceRightAccessory.Content = _clearAllNotifsBtn;
        }
        else
        {
            _deviceRightAccessory.Content = null;
        }
    }

    // ==================== Tab 0: 应用 (AppsView + OpenContent + 4x74 AppTile Grid) ====================
    private FrameworkElement BuildAppsTabPage()
    {
        var dock = new DockPanel();

        var searchStack = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        var searchGrid = new Grid();
        searchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        searchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _appSearchBox.Foreground = TextPrimary;
        _appSearchBox.CaretBrush = Brushes.White;
        _appSearchBox.ToolTip = "搜索应用（支持中文拼音与首字母），或直接输入网址、手机号、文字一键发送到手机（回车直达）";
        _appSearchBox.TextChanged += (_, _) => RenderAppsGrid();
        _appSearchBox.KeyDown += OnAppSearchBoxKeyDown;
        var searchContainer = FluentTheme.CreateSearchInputBox(_appSearchBox, "搜索应用(支持拼音)、网址或手机号...");
        Grid.SetColumn(searchContainer, 0);
        searchGrid.Children.Add(searchContainer);

        var rightTools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(7, 0, 0, 0) };
        _showSystemAppsCheck.Checked += (_, _) => RenderAppsGrid();
        _showSystemAppsCheck.Unchecked += (_, _) => RenderAppsGrid();
        rightTools.Children.Add(_showSystemAppsCheck);
        var refreshBtn = MakeVectorPillButton(FluentIconKind.Refresh, "刷新应用列表与高清图标", () => RequestInstalledApps(bypassDedupe: true));
        refreshBtn.Margin = new Thickness(5, 0, 0, 0);
        rightTools.Children.Add(refreshBtn);
        Grid.SetColumn(rightTools, 1);
        searchGrid.Children.Add(rightTools);

        searchStack.Children.Add(searchGrid);
        searchStack.Children.Add(_profileFilterBar);
        searchStack.Children.Add(_smartOpenContentPanel);
        searchStack.Children.Add(_handoffCard);
        DockPanel.SetDock(searchStack, Dock.Top);
        dock.Children.Add(searchStack);

        _appsEmptyStateCard.Margin = new Thickness(0, 6, 0, 6);
        _appsEmptyStateCard.Visibility = Visibility.Collapsed;

        var bodyStack = new StackPanel();
        bodyStack.Children.Add(_pinnedSectionCard);
        bodyStack.Children.Add(_allAppsGrid);
        bodyStack.Children.Add(_appsEmptyStateCard);

        dock.Children.Add(new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = bodyStack
        });
        return dock;
    }

    private Border BuildHandoffCardControl()
    {
        var dock = new DockPanel();
        var closeBtn = new Button
        {
            Content = FluentTheme.Icon(FluentIconKind.Close, 10.0, TextSecondary),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(5, 2, 5, 2),
            Cursor = Cursors.Hand
        };
        DockPanel.SetDock(closeBtn, Dock.Right);
        dock.Children.Add(closeBtn);

        var openBtn = MakeMiniTagButton("接力打开", "在电脑独立融合窗口继续使用", () =>
        {
            if (!string.IsNullOrEmpty(_currentHandoffPackage))
            {
                OpenAppInMeldWindow(_currentHandoffPackage, _currentHandoffLabel, userId: _currentHandoffUserId);
            }
        });
        openBtn.Background = AccentBlue;
        openBtn.Margin = new Thickness(6, 0, 4, 0);
        DockPanel.SetDock(openBtn, Dock.Right);
        dock.Children.Add(openBtn);
        dock.Children.Add(_handoffText);

        var card = new Border
        {
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(10, 6, 6, 6),
            Margin = new Thickness(0, 6, 0, 0),
            Background = new SolidColorBrush(Color.FromArgb(42, 59, 130, 246)),
            BorderBrush = AccentBlue,
            BorderThickness = new Thickness(1),
            Visibility = Visibility.Collapsed,
            Child = dock
        };
        closeBtn.Click += (_, _) => card.Visibility = Visibility.Collapsed;
        return card;
    }

    private Border BuildPinnedAppsSectionControl()
    {
        var stack = new StackPanel();
        var headerRow = FluentTheme.IconLabel(FluentIconKind.Pin, "常用固定应用", 11.5, TextSecondary, 5.0, 11.0);
        headerRow.HorizontalAlignment = HorizontalAlignment.Left;
        headerRow.Margin = new Thickness(4, 0, 0, 4);
        stack.Children.Add(headerRow);
        stack.Children.Add(_pinnedAppsGrid);
        stack.Children.Add(new Separator { Background = BorderSubtle, Margin = new Thickness(2, 6, 2, 6) });
        return new Border
        {
            Visibility = Visibility.Collapsed,
            Child = stack
        };
    }

    private void OnAppSearchBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        string query = _appSearchBox.Text.Trim();
        if (string.IsNullOrEmpty(query) || string.IsNullOrEmpty(SelectedSerial)) return;

        foreach (var app in _cachedApps)
        {
            string pkg = app?["package_name"]?.GetValue<string>() ?? "";
            string label = app?["label"]?.GetValue<string>() ?? pkg;
            if (string.IsNullOrEmpty(pkg)) continue;
            var (uid, isWork, profName) = WorkProfileAppIdentity.ReadFromJson(app);
            if (_activeProfileFilter == 1 && isWork) continue;
            if (_activeProfileFilter == 2 && !isWork) continue;
            if (AppSearchMatcher.Matches(label, pkg, query, isWork, profName))
            {
                string? b64 = app?["icon_png_b64"]?.GetValue<string>();
                var bmp = MeldClientController.Instance.GetOrDecodeAppIcon(SelectedSerial, pkg, b64, uid);
                OpenAppInMeldWindow(pkg, label, bmp, forceNewSlot: false, userId: uid);
                e.Handled = true;
                return;
            }
        }

        var planned = OpenContent.Plan(query);
        if (planned != null)
        {
            if (planned.Kind == OpenContentKind.PhoneNumber)
            {
                string dialDigits = planned.Uri.StartsWith("tel:", StringComparison.OrdinalIgnoreCase)
                    ? planned.Uri["tel:".Length..]
                    : query;
                DialNumberFromDesktop(dialDigits);
            }
            else
            {
                OpenSmartUriOnPhone(planned);
            }
            e.Handled = true;
        }
    }

    private void RebuildProfileFilterSegmentBar(int personalCount, int workCount, string workProfileName)
    {
        if (workCount <= 0)
        {
            _activeProfileFilter = 0;
            _profileFilterBar.Visibility = Visibility.Collapsed;
            return;
        }

        _profileFilterBar.Visibility = Visibility.Visible;
        _profileFilterGrid.Children.Clear();
        string workTitle = !string.IsNullOrWhiteSpace(workProfileName) && workProfileName != "工作资料"
            ? $"工作 ({workProfileName}) · {workCount}"
            : $"工作 · {workCount}";

        (string Caption, int Mode)[] segments =
        {
            ($"全部 · {personalCount + workCount}", 0),
            ($"个人 · {personalCount}", 1),
            (workTitle, 2)
        };

        foreach (var (caption, mode) in segments)
        {
            bool active = _activeProfileFilter == mode;
            int captured = mode;
            var btn = new Button
            {
                Style = FluentTheme.TryGetStyle("FluentTabButton"),
                Content = caption,
                FontSize = 11,
                Padding = new Thickness(4, 4.5, 4, 4.5),
                BorderThickness = new Thickness(0),
                Background = active ? (mode == 2 ? FluentTheme.WorkBadgeBgBrush : AccentBlue) : Brushes.Transparent,
                Foreground = active ? Brushes.White : TextSecondary,
                FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
                ToolTip = mode switch
                {
                    1 => "仅显示主空间个人应用 (User 0)",
                    2 => $"仅显示工作资料应用 ({(string.IsNullOrWhiteSpace(workProfileName) ? "Work Profile" : workProfileName)})",
                    _ => "同时显示个人应用与工作资料双开应用"
                }
            };
            btn.Click += (_, _) =>
            {
                _activeProfileFilter = captured;
                RenderAppsGrid();
            };
            _profileFilterGrid.Children.Add(btn);
        }
    }

    private void RenderAppsGrid()
    {
        _smartOpenContentPanel.Children.Clear();
        _pinnedAppsGrid.Children.Clear();
        _allAppsGrid.Children.Clear();

        string query = _appSearchBox.Text.Trim();
        bool showSys = _showSystemAppsCheck.IsChecked == true;
        var pinnedSet = MeldPreferences.Instance.PinnedApps.ToHashSet(StringComparer.Ordinal);
        var seenSlots = new HashSet<string>(StringComparer.Ordinal);

        var sorted = _cachedApps
            .Where(a => a != null)
            .OrderBy(a => a?["is_system"]?.GetValue<bool>() ?? false)
            .ThenBy(a => a?["label"]?.GetValue<string>() ?? "")
            .ThenBy(a => a?["user_id"]?.GetValue<int>() ?? 0)
            .ToList();

        int personalTotal = 0;
        int workTotal = 0;
        string detectedWorkName = "";
        var eligibleApps = new List<(JsonNode App, string Pkg, string Label, string SlotKey, int UserId, bool IsWork, string ProfileName)>();

        foreach (var app in sorted)
        {
            bool isSys = app?["is_system"]?.GetValue<bool>() ?? false;
            string pkg = app?["package_name"]?.GetValue<string>() ?? "";
            string label = app?["label"]?.GetValue<string>() ?? pkg;
            var (uid, isWork, profName) = WorkProfileAppIdentity.ReadFromJson(app);
            string slotKey = WorkProfileAppIdentity.AppSlotKey(pkg, uid);
            if (string.IsNullOrEmpty(pkg) || !seenSlots.Add(slotKey)) continue;

            if (!showSys && isSys
                && !pkg.Contains("settings", StringComparison.OrdinalIgnoreCase)
                && !pkg.Contains("gallery", StringComparison.OrdinalIgnoreCase)
                && !pkg.Contains("vending", StringComparison.OrdinalIgnoreCase)
                && !pkg.Contains("files", StringComparison.OrdinalIgnoreCase)
                && !pkg.Contains("camera", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (isWork)
            {
                workTotal++;
                if (string.IsNullOrEmpty(detectedWorkName) && !string.IsNullOrWhiteSpace(profName))
                {
                    detectedWorkName = profName;
                }
            }
            else
            {
                personalTotal++;
            }
            eligibleApps.Add((app!, pkg, label, slotKey, uid, isWork, profName));
        }

        RebuildProfileFilterSegmentBar(personalTotal, workTotal, detectedWorkName);

        int matchedCount = 0;
        foreach (var entry in eligibleApps)
        {
            if (_activeProfileFilter == 1 && entry.IsWork) continue;
            if (_activeProfileFilter == 2 && !entry.IsWork) continue;

            bool isPinned = pinnedSet.Contains(entry.SlotKey);
            if (string.IsNullOrEmpty(query) && isPinned)
            {
                _pinnedAppsGrid.Children.Add(CreateAppTile74Dip(
                    entry.App, entry.Pkg, entry.Label, isPinned: true, entry.UserId, entry.IsWork, entry.ProfileName));
            }

            if (!string.IsNullOrEmpty(query) && !AppSearchMatcher.Matches(entry.Label, entry.Pkg, query, entry.IsWork, entry.ProfileName))
            {
                continue;
            }

            matchedCount++;
            _allAppsGrid.Children.Add(CreateAppTile74Dip(
                entry.App, entry.Pkg, entry.Label, isPinned, entry.UserId, entry.IsWork, entry.ProfileName));
        }

        _pinnedSectionCard.Visibility = _pinnedAppsGrid.Children.Count > 0 && string.IsNullOrEmpty(query)
            ? Visibility.Visible
            : Visibility.Collapsed;

        UpdateAppsEmptyStateCard(query, matchedCount);

        if (!string.IsNullOrEmpty(query))
        {
            var planned = OpenContent.Plan(query);
            if (planned != null)
            {
                switch (planned.Kind)
                {
                    case OpenContentKind.Link:
                    case OpenContentKind.Email:
                    case OpenContentKind.Address:
                        _smartOpenContentPanel.Children.Add(BuildSmartActionRow(
                            FluentIconKind.Globe,
                            $"在手机打开链接：{planned.Uri}",
                            () => OpenSmartUriOnPhone(planned)));
                        break;
                    case OpenContentKind.PhoneNumber:
                        string dialDigits = planned.Uri.StartsWith("tel:", StringComparison.OrdinalIgnoreCase)
                            ? planned.Uri["tel:".Length..]
                            : query;
                        _smartOpenContentPanel.Children.Add(BuildSmartActionRow(
                            FluentIconKind.Call,
                            $"在电脑拨号通话：{dialDigits}",
                            () => DialNumberFromDesktop(dialDigits)));
                        break;
                    case OpenContentKind.TextMessage:
                        _smartOpenContentPanel.Children.Add(BuildSmartActionRow(
                            FluentIconKind.Send,
                            $"在手机发送短信：{planned.Uri}",
                            () => OpenSmartUriOnPhone(planned)));
                        break;
                }
            }

            if (matchedCount == 0 || planned != null)
            {
                _smartOpenContentPanel.Children.Add(BuildSmartActionRow(
                    FluentIconKind.Clipboard,
                    $"发送文字到手机剪贴板：「{(query.Length > 20 ? query[..20] + "…" : query)}」",
                    () =>
                    {
                        if (!string.IsNullOrEmpty(SelectedSerial))
                        {
                            MeldClientController.Instance.PushExplicitTextToPhoneClipboard(SelectedSerial, query);
                            _appSearchBox.Clear();
                        }
                    }));
            }
        }
    }

    public static AppsEmptyStateKind ResolveAppsEmptyStateKind(
        int renderedAppTileCount,
        string? selectedSerial,
        bool isSelectedSessionActive,
        bool isSelectedAppsLoading,
        string? searchQuery)
    {
        if (renderedAppTileCount > 0) return AppsEmptyStateKind.Hidden;
        if (!string.IsNullOrEmpty(selectedSerial) && isSelectedAppsLoading) return AppsEmptyStateKind.LoadingApps;
        if (string.IsNullOrEmpty(selectedSerial) || !isSelectedSessionActive) return AppsEmptyStateKind.DisconnectedGuide;
        if (!string.IsNullOrEmpty(searchQuery)) return AppsEmptyStateKind.NoSearchMatch;
        return AppsEmptyStateKind.LoadingApps;
    }

    private void UpdateAppsEmptyStateCard(string query, int matchedCount)
    {
        string sel = SelectedSerial;
        bool isSessionActive = !string.IsNullOrEmpty(sel)
            && MeldClientController.Instance.GetDeviceInfo(sel) is { IsSessionActive: true };
        bool isLoading = !string.IsNullOrEmpty(sel)
            && (_appsLoadingSerials.Contains(sel) || _connectingSerials.Contains(sel));

        var state = ResolveAppsEmptyStateKind(
            _allAppsGrid.Children.Count,
            sel,
            isSessionActive,
            isLoading,
            matchedCount == 0 ? query : "");

        if (state == AppsEmptyStateKind.Hidden)
        {
            _appsEmptyStateCard.Visibility = Visibility.Collapsed;
            _appsEmptyStateCard.Child = null;
            return;
        }

        _appsEmptyStateCard.Visibility = Visibility.Visible;
        switch (state)
        {
            case AppsEmptyStateKind.LoadingApps:
            {
                string loadingHint = _appsLoadingSerials.Contains(sel) || _connectingSerials.Contains(sel)
                    ? "正在同步应用列表与高清图标..."
                    : "正在准备应用列表（可点击右上角刷新同步）...";
                _appsEmptyStateCard.Background = BgSurface;
                _appsEmptyStateCard.Padding = new Thickness(14, 16, 14, 16);
                _appsEmptyStateCard.Child = new StackPanel
                {
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = loadingHint,
                            FontSize = 12,
                            Foreground = TextSecondary,
                            TextAlignment = TextAlignment.Center,
                            TextWrapping = TextWrapping.Wrap
                        }
                    }
                };
                break;
            }
            case AppsEmptyStateKind.DisconnectedGuide:
            {
                _appsEmptyStateCard.Background = BgCard;
                _appsEmptyStateCard.Padding = new Thickness(14, 14, 14, 12);
                var stack = new StackPanel();
                stack.Children.Add(IconSectionTitle(FluentIconKind.Phone, "尚未连接到手机或平板"));
                stack.Children.Add(new TextBlock
                {
                    Text = "插入 USB 数据线并开启手机「开发者选项 -> USB 调试」（小米机型请同时开启「USB 调试(安全设置)」），或使用无线 ADB 连接。",
                    FontSize = 11.5,
                    Foreground = TextSecondary,
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 17.5,
                    Margin = new Thickness(0, 2, 0, 10)
                });
                var actions = new WrapPanel();
                var scanBtn = MakePrimaryButton("扫描设备", () => _ = ScanAndConnectDevicesFromUiAsync());
                scanBtn.IsEnabled = !_scanDevicesInFlight;
                actions.Children.Add(scanBtn);
                if (MeldPreferences.Instance.GetDeviceHistory().Any(h => h.Serial.Contains(':')))
                {
                    Button historyReconnectBtn = null!;
                    historyReconnectBtn = MakeSubtleButton("从历史设备重连", () => OpenDeviceHistoryFlyout(historyReconnectBtn));
                    historyReconnectBtn.IsEnabled = !_wadbConnectInFlight;
                    actions.Children.Add(historyReconnectBtn);
                }
                actions.Children.Add(MakeSubtleButton("前往「设备」页无线连接", () => SwitchTab(3)));
                stack.Children.Add(actions);
                _appsEmptyStateCard.Child = stack;
                break;
            }
            case AppsEmptyStateKind.NoSearchMatch:
            {
                _appsEmptyStateCard.Background = BgSurface;
                _appsEmptyStateCard.Padding = new Thickness(12, 12, 12, 12);
                _appsEmptyStateCard.Child = new TextBlock
                {
                    Text = "未找到匹配的应用（可使用下方快捷指令直接发送到手机）",
                    FontSize = 11.5,
                    Foreground = TextSecondary,
                    TextAlignment = TextAlignment.Center,
                    TextWrapping = TextWrapping.Wrap
                };
                break;
            }
        }
    }

    private FrameworkElement BuildSmartActionRow(FluentIconKind icon, string caption, Action onInvoke)
    {
        var labelRow = FluentTheme.IconLabel(icon, caption, 13.0, Brushes.White, 6.0, 12.0);
        labelRow.HorizontalAlignment = HorizontalAlignment.Left;
        var btn = new Button
        {
            Content = labelRow,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Foreground = Brushes.White,
            Background = new SolidColorBrush(Color.FromArgb(65, 59, 130, 246)),
            BorderBrush = AccentBlue,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 6, 10, 6),
            Margin = new Thickness(0, 5, 0, 0),
            Cursor = Cursors.Hand
        };
        btn.Click += (_, _) => onInvoke();
        return btn;
    }

    private void OpenSmartUriOnPhone(OpenContent content)
    {
        if (string.IsNullOrEmpty(SelectedSerial)) return;
        MeldClientController.Instance.PushExplicitTextToPhoneClipboard(SelectedSerial, content.Uri);
        OpenMainScreenForSelectedDevice();
        _appSearchBox.Clear();
    }

    private void DialNumberFromDesktop(string number)
    {
        string serial = SelectedSerial;
        if (string.IsNullOrEmpty(serial) || string.IsNullOrWhiteSpace(number)) return;
        if (MeldPreferences.Instance.PhoneCallsEnabled)
        {
            MeldClientController.Instance.DirectCalls.SetHostAudioActive(serial, true, notifyAndroid: true);
        }
        MeldClientController.Instance.SendControl(serial, new { type = "call_command", action = "dial", argument = number });
        EnsureCallOverlay().UpdateCallState(serial, "dialing", number, null, false, "host", isAudioOnHostOpt: true);
        _appSearchBox.Clear();
    }

    private Button CreateAppTile74Dip(
        JsonNode app,
        string pkg,
        string label,
        bool isPinned,
        int userId = 0,
        bool isWorkProfile = false,
        string profileName = "")
    {
        string activeSerial = SelectedSerial;
        string? iconB64 = app["icon_png_b64"]?.GetValue<string>();
        var bmpIcon = MeldClientController.Instance.GetOrDecodeAppIcon(activeSerial, pkg, iconB64, userId);
        bool isRunningFusion = !string.IsNullOrEmpty(activeSerial)
            && MeldClientController.Instance.IsAppOpenInFusion(activeSerial, pkg, userId);

        FrameworkElement baseIconElem = bmpIcon != null
            ? new Border
            {
                Width = 44,
                Height = 44,
                CornerRadius = new CornerRadius(10.5),
                ClipToBounds = true,
                HorizontalAlignment = HorizontalAlignment.Center,
                Child = new Image { Source = bmpIcon, Width = 44, Height = 44, Stretch = Stretch.UniformToFill }
            }
            : new Border
            {
                Width = 44,
                Height = 44,
                CornerRadius = new CornerRadius(10.5),
                Background = AccentBlue,
                HorizontalAlignment = HorizontalAlignment.Center,
                Child = new TextBlock
                {
                    Text = label.Length > 0 ? label[..1].ToUpperInvariant() : "A",
                    Foreground = Brushes.White,
                    FontWeight = FontWeights.Bold,
                    FontSize = 15.5,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
        FrameworkElement iconElem = FluentTheme.CreateWorkProfileBadgedIcon(baseIconElem, 44.0, isWorkProfile, profileName);

        var tileStack = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        tileStack.Children.Add(iconElem);
        tileStack.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = TextPrimary,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis,
            LineHeight = 13.5,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            MaxHeight = 27.5,
            MaxWidth = 72,
            Margin = new Thickness(0, 4, 0, 0)
        });

        var tileRoot = new Grid { Width = 74 };
        tileRoot.Children.Add(tileStack);
        if (isRunningFusion)
        {
            tileRoot.Children.Add(new Border
            {
                Width = 7,
                Height = 7,
                CornerRadius = new CornerRadius(3.5),
                Background = SuccessGreen,
                BorderBrush = BgCanvas,
                BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 1, 3, 0),
                ToolTip = "正在独立融合窗口运行（点击立即聚焦）"
            });
        }

        string profileTag = isWorkProfile
            ? $" [工作资料: {(string.IsNullOrWhiteSpace(profileName) ? "工作" : profileName)}]"
            : "";
        string pkgSubtitle = isWorkProfile ? $"{pkg} (User {userId})" : pkg;
        string tileTooltip = isRunningFusion
            ? $"{label}{profileTag} (融合窗口运行中)\n{pkgSubtitle}"
            : $"{label}{profileTag}\n{pkgSubtitle}";

        var tileBtn = new Button
        {
            Style = FluentTheme.TryGetStyle("FluentTileButton"),
            Height = 88,
            Margin = new Thickness(2.5),
            ToolTip = tileTooltip,
            Content = tileRoot
        };
        if (isRunningFusion)
        {
            tileBtn.BorderBrush = new SolidColorBrush(Color.FromArgb(125, 59, 130, 246));
            tileBtn.Background = new SolidColorBrush(Color.FromArgb(245, 25, 35, 55));
        }

        tileBtn.Click += (_, _) =>
        {
            if (MeldPreferences.Instance.FusionModeEnabled || isRunningFusion)
            {
                OpenAppInMeldWindow(pkg, label, bmpIcon, forceNewSlot: false, userId: userId);
            }
            else if (!string.IsNullOrEmpty(SelectedSerial))
            {
                MeldClientController.Instance.SendControl(SelectedSerial, new
                {
                    type = "launch_app",
                    package_name = pkg,
                    user_id = userId,
                    in_meld_window = false,
                    width = 0,
                    height = 0,
                    dpi = 0
                });
                OpenMainScreenForSelectedDevice();
            }
        };

        var ctx = new ContextMenu();
        var mFusion = new MenuItem
        {
            Header = isRunningFusion ? "切换到已打开的融合窗口" : "在独立融合窗口打开 (Fusion)"
        };
        mFusion.Click += (_, _) => OpenAppInMeldWindow(pkg, label, bmpIcon, forceNewSlot: false, userId: userId);

        var mNewSlot = new MenuItem { Header = "新建多开融合窗口槽位" };
        mNewSlot.Click += (_, _) => OpenAppInMeldWindow(pkg, label, bmpIcon, forceNewSlot: true, userId: userId);

        var mMain = new MenuItem { Header = "在手机物理主屏启动" };
        mMain.Click += (_, _) =>
        {
            if (!string.IsNullOrEmpty(SelectedSerial))
            {
                MeldClientController.Instance.SendControl(SelectedSerial, new
                {
                    type = "launch_app",
                    package_name = pkg,
                    user_id = userId,
                    in_meld_window = false,
                    width = 0,
                    height = 0,
                    dpi = 0
                });
                OpenMainScreenForSelectedDevice();
            }
        };

        string appKey = WorkProfileAppIdentity.FusionAppKey(SelectedSerial, pkg, userId);
        bool compatOn = MeldPreferences.Instance.IsCompatibilityEnabledForApp(appKey);
        var mCompat = new MenuItem
        {
            Header = "兼容分辨率 (锁定手机原生 DPI)",
            IsCheckable = true,
            IsChecked = compatOn
        };
        mCompat.Click += (_, _) =>
        {
            MeldPreferences.Instance.SetAppCompatibilityChoice(
                WorkProfileAppIdentity.FusionAppKey(SelectedSerial, pkg, userId),
                compatOn ? CompatibilityScope.Off : CompatibilityScope.CurrentApp);
        };

        var mPin = new MenuItem { Header = isPinned ? "取消顶部固定" : "固定到顶部常用栏" };
        mPin.Click += (_, _) => MeldPreferences.Instance.TogglePinned(pkg, userId);

        var mDesktopLnk = new MenuItem { Header = "创建桌面快捷方式 (.lnk)" };
        mDesktopLnk.Click += (_, _) =>
        {
            string ser = SelectedSerial;
            _ = Task.Run(() => MeldClientController.Instance.CreateDesktopAppShortcut(ser, pkg, label, userId, profileName));
        };

        var mStartMenu = new MenuItem { Header = "同步全部快捷方式至开始菜单" };
        mStartMenu.Click += (_, _) =>
        {
            string ser = SelectedSerial;
            var snapshot = _cachedApps;
            if (!string.IsNullOrEmpty(ser) && snapshot.Count > 0)
            {
                _ = Task.Run(() => MeldClientController.Instance.SyncStartMenuShortcuts(ser, snapshot));
            }
        };

        var mUninstall = new MenuItem
        {
            Header = isWorkProfile ? $"卸载工作资料应用 (User {userId})..." : "卸载应用...",
            Foreground = new SolidColorBrush(Color.FromRgb(252, 165, 165))
        };
        mUninstall.Click += (_, _) =>
        {
            string ser = SelectedSerial;
            if (string.IsNullOrEmpty(ser)) return;
            string scopeDesc = isWorkProfile
                ? $"「{label}」[工作资料: {(string.IsNullOrWhiteSpace(profileName) ? "工作" : profileName)}, --user {userId}] ({pkg})"
                : $"「{label}」({pkg})";
            var confirm = MessageBox.Show(
                this,
                $"确定要请求手机卸载 {scopeDesc} 吗？",
                "卸载 Android 应用",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (confirm == MessageBoxResult.Yes)
            {
                MeldClientController.Instance.SendControl(ser, new
                {
                    type = "uninstall_app",
                    package_name = pkg,
                    user_id = userId
                });
            }
        };

        ctx.Items.Add(mFusion);
        ctx.Items.Add(mNewSlot);
        ctx.Items.Add(mMain);
        ctx.Items.Add(new Separator());
        ctx.Items.Add(mCompat);
        ctx.Items.Add(mPin);
        ctx.Items.Add(mDesktopLnk);
        ctx.Items.Add(mStartMenu);
        ctx.Items.Add(new Separator());
        ctx.Items.Add(mUninstall);
        tileBtn.ContextMenu = ctx;

        return tileBtn;
    }

    // ==================== Tab 1: 通知 (MediaCardControl + 4 Collapsible Sections + Mute Filter + Snooze + History) ====================
    private FrameworkElement BuildNotificationsTabPage()
    {
        var stack = new StackPanel();
        stack.Children.Add(_mediaCard);
        stack.Children.Add(_emptyNotificationsHint);

        (_activeSectionExpander, _activeCountLabel) = CreateCollapsibleNotifSection(
            FluentIconKind.Bell, "重要通知", _activeNotificationsPanel, initiallyExpanded: true);
        stack.Children.Add(_activeSectionExpander);

        var silentContainer = new StackPanel();
        var muteFilterBar = new Border
        {
            CornerRadius = new CornerRadius(7),
            Background = BgSurface,
            BorderBrush = BorderSubtle,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(9, 5, 8, 5),
            Margin = new Thickness(0, 0, 0, 6)
        };
        var muteDock = new DockPanel();
        var manageMutedBtn = MakeMiniTagButton("恢复全部提醒", "清除所有应用的静默折叠过滤", () =>
        {
            foreach (string mutedPkg in MeldPreferences.Instance.MutedNotificationPackages.ToArray())
            {
                MeldPreferences.Instance.ToggleNotificationPackageMuted(mutedPkg);
            }
            UpdateNotificationSectionHeaders();
        });
        manageMutedBtn.Height = 22;
        manageMutedBtn.FontSize = 10.5;
        DockPanel.SetDock(manageMutedBtn, Dock.Right);
        muteDock.Children.Add(manageMutedBtn);

        _mutedFilterSummaryText = new TextBlock
        {
            Text = "应用静默过滤：点击卡片右上铃铛可将指定应用收入此处",
            FontSize = 10.5,
            Foreground = TextSecondary,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        muteDock.Children.Add(_mutedFilterSummaryText);
        muteFilterBar.Child = muteDock;
        silentContainer.Children.Add(muteFilterBar);
        silentContainer.Children.Add(_silentNotificationsPanel);

        (_silentSectionExpander, _silentCountLabel) = CreateCollapsibleNotifSection(
            FluentIconKind.BellOff, "次要 / 静默", silentContainer, initiallyExpanded: false);
        stack.Children.Add(_silentSectionExpander);

        (_snoozedSectionExpander, _snoozedCountLabel) = CreateCollapsibleNotifSection(
            FluentIconKind.ClockSnooze, "稍后提醒", _snoozedNotificationsPanel, initiallyExpanded: false);
        stack.Children.Add(_snoozedSectionExpander);

        (_historySectionExpander, _historyCountLabel) = CreateCollapsibleNotifSection(
            FluentIconKind.History, "历史记录", _historyNotificationsPanel, initiallyExpanded: false);
        stack.Children.Add(_historySectionExpander);

        UpdateNotificationSectionHeaders();

        return new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = stack
        };
    }

    private static (Expander Section, TextBlock CountLabel) CreateCollapsibleNotifSection(
        FluentIconKind icon,
        string title,
        FrameworkElement content,
        bool initiallyExpanded)
    {
        var countLabel = new TextBlock
        {
            Text = "0",
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = TextSecondary,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0)
        };
        var hdrRow = new StackPanel { Orientation = Orientation.Horizontal };
        var ic = FluentTheme.Icon(icon, 13.0, AccentBlue);
        ic.Margin = new Thickness(0, 0, 7, 0);
        hdrRow.Children.Add(ic);
        hdrRow.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = TextPrimary,
            VerticalAlignment = VerticalAlignment.Center
        });
        hdrRow.Children.Add(countLabel);

        var exp = new Expander
        {
            Header = hdrRow,
            Content = content,
            IsExpanded = initiallyExpanded,
            Margin = new Thickness(0, 0, 0, 4)
        };
        return (exp, countLabel);
    }

    private void UpdateNotificationSectionHeaders()
    {
        if (_activeCountLabel == null) return;
        int cActive = _activeNotificationsPanel.Children.Count;
        int cSilent = _silentNotificationsPanel.Children.Count;
        int cSnoozed = _snoozedNotificationsPanel.Children.Count;
        int cHistory = _historyNotificationsPanel.Children.Count;

        _activeCountLabel.Text = $"({cActive})";
        _silentCountLabel.Text = $"({cSilent})";
        _snoozedCountLabel.Text = $"({cSnoozed})";
        _historyCountLabel.Text = $"({cHistory})";

        int mutedCount = MeldPreferences.Instance.MutedNotificationPackages.Count;
        _mutedFilterSummaryText.Text = mutedCount > 0
            ? $"已对 {mutedCount} 个应用开启免打扰折叠"
            : "点击通知右上铃铛可将对应应用设为静默免打扰";

        bool anyVisible = _mediaCard.Visibility == Visibility.Visible
            || cActive > 0 || cSilent > 0 || cSnoozed > 0 || cHistory > 0;
        _emptyNotificationsHint.Visibility = anyVisible ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SendMediaCommand(string action)
    {
        if (string.IsNullOrEmpty(SelectedSerial)) return;
        MeldClientController.Instance.SendControl(SelectedSerial, new { type = "media_control_command", action });
    }

    private void OnClearAllNotificationsTapped()
    {
        if (DateTimeOffset.UtcNow <= _clearAllConfirmArmedUntil)
        {
            foreach (string key in _notificationCardsByKey.Keys.ToArray())
            {
                if (!string.IsNullOrEmpty(SelectedSerial))
                {
                    MeldClientController.Instance.SendControl(SelectedSerial, new { type = "notification_dismiss", key });
                }
            }
            _activeNotificationsPanel.Children.Clear();
            _silentNotificationsPanel.Children.Clear();
            _snoozedNotificationsPanel.Children.Clear();
            _notificationCardsByKey.Clear();
            _mediaCard.Visibility = Visibility.Collapsed;
            _clearAllConfirmArmedUntil = DateTimeOffset.MinValue;
            if (_clearAllNotifsBtn != null) _clearAllNotifsBtn.Content = "清空通知";
            UpdateNotificationSectionHeaders();
        }
        else
        {
            _clearAllConfirmArmedUntil = DateTimeOffset.UtcNow.AddSeconds(3);
            if (_clearAllNotifsBtn != null) _clearAllNotifsBtn.Content = "确认清空?";
            _ = Task.Delay(3100).ContinueWith(_ => Dispatcher.BeginInvoke(() =>
            {
                if (DateTimeOffset.UtcNow > _clearAllConfirmArmedUntil && _clearAllNotifsBtn != null)
                {
                    _clearAllNotifsBtn.Content = "清空通知";
                }
            }));
        }
    }

    private void AddOrUpdateNotificationCard(string serial, JsonNode node)
    {
        string key = node["key"]?.GetValue<string>() ?? Guid.NewGuid().ToString("N");
        string pkg = node["package_name"]?.GetValue<string>() ?? "";
        string appName = node["app_name"]?.GetValue<string>() ?? "Android";
        string title = node["title"]?.GetValue<string>() ?? "";
        string body = node["body"]?.GetValue<string>() ?? "";
        string category = (node["category"]?.GetValue<string>() ?? "active").ToLowerInvariant();
        string? iconB64 = node["icon_png_b64"]?.GetValue<string>();
        bool canReply = node["can_reply"]?.GetValue<bool>() ?? false;

        int notifUserId = Math.Max(0, node["user_id"]?.GetValue<int>() ?? 0);
        if (category == "call" && !string.IsNullOrEmpty(iconB64))
        {
            try { _latestCallNotificationAvatar = Convert.FromBase64String(iconB64); } catch { }
        }

        var bmpIcon = !string.IsNullOrEmpty(pkg)
            ? MeldClientController.Instance.GetOrDecodeAppIcon(serial, pkg, iconB64, notifUserId)
            : null;

        // Media notification drives rich MediaCardControl
        bool isMedia = category == "media" || node["media_artist"] != null || (node["media_playing"]?.GetValue<bool>() ?? false);
        if (isMedia)
        {
            string mTitle = string.IsNullOrWhiteSpace(title) ? appName : title;
            string artist = node["media_artist"]?.GetValue<string>() ?? body;
            string sub = string.IsNullOrWhiteSpace(artist) ? appName : $"{artist} · {appName}";
            bool playing = node["media_playing"]?.GetValue<bool>() ?? true;
            _mediaCard.UpdateMedia(mTitle, sub, playing, bmpIcon);
            UpdateNotificationSectionHeaders();
            return;
        }

        _notificationPayloadsByKey[key] = JsonNode.Parse(node.ToJsonString())!;

        string? otp = node["otp_code"]?.GetValue<string>();
        var allCodes = VerificationCodeExtractor.ExtractCodes(title, body, category, 3);
        if (string.IsNullOrEmpty(otp) && allCodes.Count > 0)
        {
            otp = allCodes[0];
        }

        if (_notificationCardsByKey.TryGetValue(key, out var existing))
        {
            _activeNotificationsPanel.Children.Remove(existing);
            _silentNotificationsPanel.Children.Remove(existing);
            _snoozedNotificationsPanel.Children.Remove(existing);
        }

        bool isAppMuted = MeldPreferences.Instance.IsNotificationPackageMuted(pkg);
        bool isSilentGroup = category == "silent" || isAppMuted;

        var cardStack = new StackPanel();
        var headerDock = new DockPanel();

        var dismissBtn = new Button
        {
            Style = FluentTheme.TryGetStyle("FluentRailButton"),
            Width = 22,
            Height = 20,
            Content = FluentTheme.Icon(FluentIconKind.Close, 9.5, TextSecondary),
            ToolTip = "移除通知并归档至历史记录"
        };
        DockPanel.SetDock(dismissBtn, Dock.Right);
        headerDock.Children.Add(dismissBtn);

        if (!string.IsNullOrEmpty(pkg))
        {
            var muteAppBtn = new Button
            {
                Style = FluentTheme.TryGetStyle("FluentRailButton"),
                Width = 22,
                Height = 20,
                Margin = new Thickness(0, 0, 2, 0),
                Content = FluentTheme.Icon(isAppMuted ? FluentIconKind.BellOff : FluentIconKind.Bell, 10.5, isAppMuted ? AccentBlue : TextSecondary),
                ToolTip = isAppMuted ? $"取消 {appName} 的静默折叠" : $"将 {appName} 的通知设为静默免打扰"
            };
            muteAppBtn.Click += (_, _) =>
            {
                MeldPreferences.Instance.ToggleNotificationPackageMuted(pkg);
                if (_notificationPayloadsByKey.TryGetValue(key, out var savedNode))
                {
                    AddOrUpdateNotificationCard(serial, savedNode);
                }
            };
            DockPanel.SetDock(muteAppBtn, Dock.Right);
            headerDock.Children.Add(muteAppBtn);
        }

        if (bmpIcon != null)
        {
            var img = new Image { Source = bmpIcon, Width = 16, Height = 16, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(img, Dock.Left);
            headerDock.Children.Add(img);
        }

        long tsMs = node["timestamp_ms"]?.GetValue<long>() ?? 0;
        DateTimeOffset postedAt = tsMs > 1_000_000_000_000L
            ? DateTimeOffset.FromUnixTimeMilliseconds(tsMs)
            : DateTimeOffset.Now;
        string relativeTime = RelativeTimeFormatter.FormatZh(postedAt, DateTimeOffset.Now);

        headerDock.Children.Add(new TextBlock
        {
            Text = $"{appName} · {relativeTime}",
            FontSize = 11,
            Foreground = TextSecondary,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        });
        cardStack.Children.Add(headerDock);

        if (!string.IsNullOrWhiteSpace(title))
        {
            cardStack.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = TextPrimary,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 3, 0, 2)
            });
        }
        if (!string.IsNullOrWhiteSpace(body))
        {
            cardStack.Children.Add(new TextBlock
            {
                Text = body,
                FontSize = 12,
                Foreground = TextSecondary,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 6)
            });
        }

        var actionsWrap = new WrapPanel();
        var codesToRender = new List<string>();
        if (!string.IsNullOrEmpty(otp)) codesToRender.Add(otp);
        foreach (string c in allCodes)
        {
            if (!codesToRender.Contains(c, StringComparer.Ordinal)) codesToRender.Add(c);
        }
        foreach (string codeItem in codesToRender.Take(2))
        {
            string capturedOtp = codeItem;
            var otpBtn = MakePrimaryButton($"复制验证码 {capturedOtp}", () => VerificationCodeFeedbackWindow.ShowCopied(capturedOtp));
            otpBtn.FontSize = 11.5;
            otpBtn.Padding = new Thickness(10, 4, 10, 4);
            actionsWrap.Children.Add(otpBtn);
        }

        if (!string.IsNullOrEmpty(pkg))
        {
            var openBtn = MakeSubtleButton("融合窗打开", () => OpenAppInMeldWindow(pkg, appName, bmpIcon, forceNewSlot: false, userId: notifUserId));
            openBtn.FontSize = 11.5;
            openBtn.Padding = new Thickness(9, 4, 9, 4);
            actionsWrap.Children.Add(openBtn);
        }

        // Snooze Menu Button ("稍后")
        var snoozeBtn = new Button
        {
            Content = "稍后",
            FontSize = 11,
            Padding = new Thickness(8, 3, 8, 3),
            Margin = new Thickness(0, 0, 6, 4)
        };
        snoozeBtn.Click += (_, _) => OpenSnoozeMenu(snoozeBtn, serial, key, appName, title, body);
        actionsWrap.Children.Add(snoozeBtn);

        if (node["actions"] is JsonArray actArr)
        {
            int idx = 0;
            foreach (var act in actArr.Take(3))
            {
                string actLabel = act?.GetValue<string>() ?? "";
                int capturedIdx = idx++;
                if (string.IsNullOrWhiteSpace(actLabel)) continue;
                var aBtn = MakeSubtleButton(actLabel, () =>
                {
                    MeldClientController.Instance.SendControl(serial, new { type = "notification_trigger_action", key, action_index = capturedIdx });
                });
                aBtn.FontSize = 11;
                aBtn.Padding = new Thickness(8, 3, 8, 3);
                actionsWrap.Children.Add(aBtn);
            }
        }
        cardStack.Children.Add(actionsWrap);

        if (canReply)
        {
            var replyGrid = new Grid { Margin = new Thickness(0, 4, 0, 0) };
            replyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            replyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var replyBox = new TextBox
            {
                Background = BgCanvas,
                Foreground = TextPrimary,
                CaretBrush = Brushes.White,
                BorderBrush = BorderSubtle,
                FontSize = 12,
                Padding = new Thickness(7, 4, 7, 4)
            };
            Grid.SetColumn(replyBox, 0);
            replyGrid.Children.Add(replyBox);

            void SendInlineReply()
            {
                string txt = replyBox.Text.Trim();
                if (!string.IsNullOrEmpty(txt))
                {
                    MeldClientController.Instance.SendControl(serial, new { type = "notification_reply", key, reply_text = txt });
                    replyBox.Clear();
                }
            }

            replyBox.KeyDown += (_, ke) => { if (ke.Key == Key.Enter) { SendInlineReply(); ke.Handled = true; } };
            var sendBtn = MakePrimaryButton("发送", SendInlineReply);
            sendBtn.FontSize = 11.5;
            sendBtn.Padding = new Thickness(10, 4, 10, 4);
            sendBtn.Margin = new Thickness(6, 0, 0, 0);
            Grid.SetColumn(sendBtn, 1);
            replyGrid.Children.Add(sendBtn);
            cardStack.Children.Add(replyGrid);
        }

        var border = new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = isSilentGroup ? BgSurface : BgCard,
            BorderBrush = BorderSubtle,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(11, 9, 11, 9),
            Margin = new Thickness(0, 0, 0, 7),
            Child = cardStack
        };

        var targetPanel = isSilentGroup ? _silentNotificationsPanel : _activeNotificationsPanel;
        dismissBtn.Click += (_, _) =>
        {
            targetPanel.Children.Remove(border);
            _snoozedNotificationsPanel.Children.Remove(border);
            _notificationCardsByKey.Remove(key);
            MeldClientController.Instance.SendControl(serial, new { type = "notification_dismiss", key });
            AppendHistoryNotificationEntry(appName, title, body);
            UpdateNotificationSectionHeaders();
        };

        _notificationCardsByKey[key] = border;
        targetPanel.Children.Insert(0, border);
        if (isSilentGroup && _activeNotificationsPanel.Children.Count == 0)
        {
            _silentSectionExpander.IsExpanded = true;
        }

        while (targetPanel.Children.Count > 45)
        {
            targetPanel.Children.RemoveAt(targetPanel.Children.Count - 1);
        }
        UpdateNotificationSectionHeaders();
    }

    private void OpenSnoozeMenu(FrameworkElement anchor, string serial, string key, string appName, string title, string body)
    {
        var menu = new ContextMenu();
        foreach (var (caption, mins) in new[] { ("15 分钟后提醒", 15), ("1 小时后提醒", 60), ("3 小时后提醒", 180) })
        {
            int capturedMins = mins;
            var item = new MenuItem { Header = caption };
            item.Click += (_, _) => SnoozeNotification(serial, key, appName, title, body, TimeSpan.FromMinutes(capturedMins));
            menu.Items.Add(item);
        }
        menu.PlacementTarget = anchor;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void SnoozeNotification(string serial, string key, string appName, string title, string body, TimeSpan duration)
    {
        if (_notificationCardsByKey.TryGetValue(key, out var card))
        {
            _activeNotificationsPanel.Children.Remove(card);
            _silentNotificationsPanel.Children.Remove(card);
            _notificationCardsByKey.Remove(key);
        }

        MeldClientController.Instance.SendControl(serial, new
        {
            type = "notification_snooze",
            key,
            duration_ms = (ulong)duration.TotalMilliseconds
        });

        DateTime wakeTime = DateTime.Now.Add(duration);
        var snoozeCard = new Border
        {
            CornerRadius = new CornerRadius(9),
            Background = BgSurface,
            BorderBrush = BorderSubtle,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 0, 0, 6)
        };
        var dock = new DockPanel();
        var wakeNowBtn = MakeMiniTagButton("立即恢复", "提前移回重要通知", () =>
        {
            _snoozedNotificationsPanel.Children.Remove(snoozeCard);
            if (_notificationPayloadsByKey.TryGetValue(key, out var saved))
            {
                AddOrUpdateNotificationCard(serial, saved);
            }
            UpdateNotificationSectionHeaders();
        });
        wakeNowBtn.Height = 22;
        DockPanel.SetDock(wakeNowBtn, Dock.Right);
        dock.Children.Add(wakeNowBtn);

        dock.Children.Add(new StackPanel
        {
            Children =
            {
                new TextBlock { Text = $"{appName} · 将于 {wakeTime:HH:mm} 提醒", FontSize = 10.5, Foreground = AccentBlue },
                new TextBlock { Text = string.IsNullOrEmpty(title) ? body : title, FontSize = 11.5, Foreground = TextPrimary, TextTrimming = TextTrimming.CharacterEllipsis }
            }
        });
        snoozeCard.Child = dock;
        _snoozedNotificationsPanel.Children.Insert(0, snoozeCard);
        _snoozedSectionExpander.IsExpanded = true;
        UpdateNotificationSectionHeaders();

        var wakeTimer = new DispatcherTimer { Interval = duration };
        wakeTimer.Tick += (_, _) =>
        {
            wakeTimer.Stop();
            if (_snoozedNotificationsPanel.Children.Contains(snoozeCard))
            {
                _snoozedNotificationsPanel.Children.Remove(snoozeCard);
                if (_notificationPayloadsByKey.TryGetValue(key, out var saved))
                {
                    AddOrUpdateNotificationCard(serial, saved);
                }
                UpdateNotificationSectionHeaders();
            }
        };
        wakeTimer.Start();
    }

    private void AppendHistoryNotificationEntry(string appName, string title, string body)
    {
        string summary = !string.IsNullOrWhiteSpace(title) && !string.IsNullOrWhiteSpace(body)
            ? $"{title} — {body}"
            : (!string.IsNullOrWhiteSpace(title) ? title : body);
        if (string.IsNullOrWhiteSpace(summary)) return;

        var row = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = BgSurface,
            BorderBrush = BorderSubtle,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(9, 6, 9, 6),
            Margin = new Thickness(0, 0, 0, 5),
            Child = new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = $"{appName} · {DateTime.Now:HH:mm:ss}", FontSize = 10, Foreground = FluentTheme.TextMutedBrush },
                    new TextBlock { Text = summary, FontSize = 11, Foreground = TextSecondary, TextTrimming = TextTrimming.CharacterEllipsis }
                }
            }
        };
        _historyNotificationsPanel.Children.Insert(0, row);
        while (_historyNotificationsPanel.Children.Count > 30)
        {
            _historyNotificationsPanel.Children.RemoveAt(_historyNotificationsPanel.Children.Count - 1);
        }
    }

    // ==================== Tab 2: 存储 (Mount Cards + Transfer Status + Dehydrate Cache + Interactive StorageRing -> StorageDrillDown) ====================
    private FrameworkElement BuildStorageTabPage()
    {
        var stack = new StackPanel();

        var mountsCard = CreateCard(new Thickness(12, 10, 12, 10));
        mountsCard.Margin = new Thickness(0, 0, 0, 10);
        var mStack = new StackPanel();
        mStack.Children.Add(IconSectionTitle(FluentIconKind.Folder, "资源管理器原生云挂载"));
        mStack.Children.Add(_transferStatusBar);

        mStack.Children.Add(BuildMountLocationTile(FluentIconKind.Camera, "相册与相机 (DCIM)", "浏览手机原图照片与视频缩略图", "DCIM"));
        mStack.Children.Add(BuildMountLocationTile(FluentIconKind.HardDrive, "内部存储 (SD Card)", "双向读写任意深度目录与文档", ""));
        mStack.Children.Add(BuildMountLocationTile(FluentIconKind.Folder, "下载目录 (Download)", "电脑拖入与手机下载文件汇总", "Download"));

        var actionBtns = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        actionBtns.Children.Add(MakePrimaryButton("扫描存储环形图与应用占用", () =>
        {
            if (string.IsNullOrEmpty(SelectedSerial)) return;
            _storageDynamicHost.Content = new TextBlock
            {
                Text = "正在高速扫描手机存储分类、应用占用与大文件树...",
                Foreground = TextSecondary,
                FontSize = 12,
                Margin = new Thickness(4, 12, 4, 12)
            };
            MeldClientController.Instance.SendControl(SelectedSerial, new
            {
                type = "storage_analyze_request",
                req_id = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                root_path = "/storage/emulated/0"
            });
        }));

        var releaseCacheBtn = MakeSubtleButton("释放本地缓存", async () =>
        {
            if (string.IsNullOrEmpty(SelectedSerial)) return;
            _cacheReleaseStatusText.Visibility = Visibility.Visible;
            _cacheReleaseStatusText.Text = "正在释放未固定的本地云同步缓存...";
            var (count, freed) = await MeldClientController.Instance.ReleaseLocalCloudCacheAsync(SelectedSerial);
            _cacheReleaseStatusText.Text = count > 0
                ? $"已释放 {count} 个缓存文件，腾出 {StorageDrillDownControl.FormatBytes((ulong)Math.Max(0, freed))} 本地磁盘空间"
                : "当前本地缓存已处于精简占位符状态 (0 MB 可释放)";
        });
        actionBtns.Children.Add(releaseCacheBtn);

        mStack.Children.Add(actionBtns);
        mStack.Children.Add(_cacheReleaseStatusText);
        mountsCard.Child = mStack;
        stack.Children.Add(mountsCard);

        stack.Children.Add(_storageDynamicHost);

        return new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = stack
        };
    }

    private Border BuildMountLocationTile(FluentIconKind icon, string title, string subtitle, string subFolder)
    {
        var dock = new DockPanel();
        var openBtn = MakeMiniTagButton("打开", "在 Windows 资源管理器打开并刷新目录缓存", () => OpenMountedSubfolder(subFolder));
        openBtn.Background = BgElevated;
        DockPanel.SetDock(openBtn, Dock.Right);
        dock.Children.Add(openBtn);

        var iconView = FluentTheme.Icon(icon, 15.0, AccentBlue);
        iconView.Margin = new Thickness(0, 0, 9, 0);
        DockPanel.SetDock(iconView, Dock.Left);
        dock.Children.Add(iconView);

        dock.Children.Add(new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = title, FontSize = 12.5, FontWeight = FontWeights.SemiBold, Foreground = TextPrimary },
                new TextBlock { Text = subtitle, FontSize = 10.5, Foreground = TextSecondary }
            }
        });

        return new Border
        {
            Background = BgSurface,
            BorderBrush = BorderSubtle,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(10, 7, 8, 7),
            Margin = new Thickness(0, 0, 0, 6),
            Child = dock
        };
    }

    private void OpenMountedSubfolder(string relativeSubFolder)
    {
        string serial = SelectedSerial;
        if (string.IsNullOrEmpty(serial)) return;
        string? root = MeldClientController.Instance.GetMountedPath(serial);
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return;

        string target = string.IsNullOrEmpty(relativeSubFolder) ? root : Path.Combine(root, relativeSubFolder);
        if (!Directory.Exists(target)) target = root;

        MeldClientController.Instance.EnableExplorerDirPopulation(target);
        Process.Start(new ProcessStartInfo("explorer.exe", target) { UseShellExecute = true });
    }

    private void RenderStorageAnalysis(JsonNode node)
    {
        _lastStorageAnalyzeNode = node;
        ulong total = node["total_bytes"]?.GetValue<ulong>() ?? 1;
        ulong free = node["free_bytes"]?.GetValue<ulong>() ?? 0;
        ulong used = total > free ? total - free : 0;
        double usedRatio = Math.Clamp((double)used / Math.Max(1UL, total), 0.0, 1.0);

        var appItems = new List<StorageDrillDownControl.AppStorageItem>();
        if (node["app_stats"] is JsonArray appArr)
        {
            foreach (var a in appArr)
            {
                string pkg = a?["package_name"]?.GetValue<string>() ?? "";
                if (string.IsNullOrEmpty(pkg)) continue;
                string lbl = ResolveFriendlyAppLabel(pkg, a?["label"]?.GetValue<string>());
                ulong ab = a?["app_bytes"]?.GetValue<ulong>() ?? 0;
                ulong db = a?["data_bytes"]?.GetValue<ulong>() ?? 0;
                ulong cb = a?["cache_bytes"]?.GetValue<ulong>() ?? 0;
                if (ab + db + cb > 0)
                {
                    appItems.Add(new StorageDrillDownControl.AppStorageItem(pkg, lbl, ab, db, cb));
                }
            }
        }

        var fileItems = new List<StorageDrillDownControl.FileStorageItem>();
        if (node["largest_files"] is JsonArray fArr)
        {
            foreach (var f in fArr)
            {
                string fp = f?["path"]?.GetValue<string>() ?? "";
                ulong fb = f?["bytes"]?.GetValue<ulong>() ?? 0;
                if (!string.IsNullOrEmpty(fp) && fb > 0)
                {
                    fileItems.Add(new StorageDrillDownControl.FileStorageItem(fp, fb));
                }
            }
        }

        var cats = new List<(string Name, ulong Bytes, Color Color)>();
        if (node["categories"] is JsonArray catArr)
        {
            int idx = 0;
            foreach (var c in catArr)
            {
                string cn = c?["category"]?.GetValue<string>() ?? "其他";
                ulong cb = c?["bytes"]?.GetValue<ulong>() ?? 0;
                if (cb == 0) continue;
                cats.Add((cn, cb, StoragePalette[idx++ % StoragePalette.Length]));
            }
        }
        if (appItems.Count > 0 && !cats.Any(c => c.Name.Contains("应用", StringComparison.Ordinal)))
        {
            ulong sumApps = (ulong)appItems.Sum(a => (decimal)a.TotalBytes);
            if (sumApps > 0)
            {
                cats.Insert(0, ("应用与数据", sumApps, StoragePalette[1]));
            }
        }
        if (cats.Count == 0 && used > 0)
        {
            cats.Add(("已用空间", used, StoragePalette[0]));
        }

        void OpenDrillDown(string catTitle, ulong catBytes)
        {
            var filteredFiles = FilterFilesForCategory(fileItems, catTitle);
            _storageDynamicHost.Content = new StorageDrillDownControl(
                SelectedSerial,
                catTitle,
                catBytes,
                appItems,
                filteredFiles.Count > 0 ? filteredFiles : fileItems,
                onBack: () => { if (_lastStorageAnalyzeNode != null) RenderStorageAnalysis(_lastStorageAnalyzeNode); },
                onRevealInExplorer: RevealRemotePathInExplorer,
                onOpenApp: (pkg, lbl) => OpenAppInMeldWindow(pkg, lbl));
        }

        var overviewStack = new StackPanel();
        var ringCard = CreateCard(new Thickness(12));
        ringCard.Margin = new Thickness(0, 0, 0, 10);
        var ringStack = new StackPanel();
        ringStack.Children.Add(IconSectionTitle(FluentIconKind.HardDrive, "存储占用环形图 (点击任意分类钻取矩形树图)"));

        var ringRow = new Grid { Margin = new Thickness(0, 4, 0, 6) };
        ringRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        ringRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var donut = BuildInteractiveStorageDonutChart(cats, total, usedRatio, OpenDrillDown);
        Grid.SetColumn(donut, 0);
        ringRow.Children.Add(donut);

        var legendStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
        legendStack.Children.Add(new TextBlock
        {
            Text = $"已用 {used / (1024.0 * 1024 * 1024):F1} / {total / (1024.0 * 1024 * 1024):F1} GB",
            FontSize = 12,
            FontWeight = FontWeights.Bold,
            Foreground = TextPrimary,
            Margin = new Thickness(4, 0, 0, 6)
        });

        foreach (var c in cats.Take(6))
        {
            var captured = c;
            var rowDock = new DockPanel();
            var chev = FluentTheme.Icon(FluentIconKind.ChevronRight, 10.0, FluentTheme.TextMutedBrush);
            DockPanel.SetDock(chev, Dock.Right);
            rowDock.Children.Add(chev);
            rowDock.Children.Add(new Border
            {
                Width = 9,
                Height = 9,
                CornerRadius = new CornerRadius(4.5),
                Background = new SolidColorBrush(c.Color),
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            rowDock.Children.Add(new TextBlock
            {
                Text = $"{c.Name} · {StorageDrillDownControl.FormatBytes(c.Bytes)}",
                FontSize = 11,
                Foreground = TextPrimary,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center
            });

            var catBtn = new Button
            {
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(5, 3, 5, 3),
                Margin = new Thickness(0, 0, 0, 2),
                ToolTip = $"点击钻取「{c.Name}」空间树图与明细",
                Content = rowDock
            };
            catBtn.Click += (_, _) => OpenDrillDown(captured.Name, captured.Bytes);
            legendStack.Children.Add(catBtn);
        }

        Grid.SetColumn(legendStack, 1);
        ringRow.Children.Add(legendStack);
        ringStack.Children.Add(ringRow);

        var quickDrillRow = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        if (appItems.Count > 0)
        {
            ulong appSum = (ulong)appItems.Sum(a => (decimal)a.TotalBytes);
            quickDrillRow.Children.Add(MakeSubtleButton($"应用占用明细 ({appItems.Count})", () => OpenDrillDown("应用与数据", appSum)));
        }
        if (fileItems.Count > 0)
        {
            ulong fileSum = (ulong)fileItems.Sum(f => (decimal)f.Bytes);
            quickDrillRow.Children.Add(MakeSubtleButton($"大文件树图 ({fileItems.Count})", () => OpenDrillDown("大文件排行", fileSum)));
        }
        if (quickDrillRow.Children.Count > 0)
        {
            ringStack.Children.Add(quickDrillRow);
        }

        ringCard.Child = ringStack;
        overviewStack.Children.Add(ringCard);
        _storageDynamicHost.Content = overviewStack;
    }

    private static IReadOnlyList<StorageDrillDownControl.FileStorageItem> FilterFilesForCategory(
        IReadOnlyList<StorageDrillDownControl.FileStorageItem> allFiles,
        string categoryName)
    {
        if (categoryName.Contains("视频", StringComparison.OrdinalIgnoreCase) || categoryName.Contains("Video", StringComparison.OrdinalIgnoreCase))
        {
            return allFiles.Where(f => Path.GetExtension(f.RemotePath).ToLowerInvariant() is ".mp4" or ".mkv" or ".mov" or ".webm" or ".avi").ToList();
        }
        if (categoryName.Contains("图片", StringComparison.OrdinalIgnoreCase) || categoryName.Contains("照片", StringComparison.OrdinalIgnoreCase) || categoryName.Contains("Image", StringComparison.OrdinalIgnoreCase))
        {
            return allFiles.Where(f => Path.GetExtension(f.RemotePath).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".webp" or ".heic" or ".gif").ToList();
        }
        if (categoryName.Contains("音频", StringComparison.OrdinalIgnoreCase) || categoryName.Contains("音乐", StringComparison.OrdinalIgnoreCase) || categoryName.Contains("Audio", StringComparison.OrdinalIgnoreCase))
        {
            return allFiles.Where(f => Path.GetExtension(f.RemotePath).ToLowerInvariant() is ".mp3" or ".flac" or ".m4a" or ".wav" or ".ogg").ToList();
        }
        return allFiles;
    }

    private void RevealRemotePathInExplorer(string remotePath)
    {
        string? mountRoot = MeldClientController.Instance.GetMountedPath(SelectedSerial);
        if (string.IsNullOrEmpty(mountRoot)) return;
        const string prefix = "/storage/emulated/0/";
        string rel = remotePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? remotePath[prefix.Length..]
            : remotePath.TrimStart('/');
        string localPath = Path.Combine(mountRoot, rel.Replace('/', Path.DirectorySeparatorChar));
        string? parent = Path.GetDirectoryName(localPath);
        if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent))
        {
            MeldClientController.Instance.EnableExplorerDirPopulation(parent);
            if (File.Exists(localPath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{localPath}\"") { UseShellExecute = true });
                return;
            }
            Process.Start(new ProcessStartInfo("explorer.exe", parent) { UseShellExecute = true });
            return;
        }
        OpenMountedExplorerFolder();
    }

    private static Grid BuildInteractiveStorageDonutChart(
        List<(string Name, ulong Bytes, Color Color)> categories,
        ulong totalBytes,
        double usedRatio,
        Action<string, ulong> onCategoryClick)
    {
        const double size = 116.0;
        const double stroke = 15.0;
        const double radius = (size - stroke) / 2.0;
        Point center = new(size / 2.0, size / 2.0);

        var grid = new Grid { Width = size, Height = size };
        grid.Children.Add(new System.Windows.Shapes.Ellipse
        {
            Width = size,
            Height = size,
            Stroke = new SolidColorBrush(Color.FromArgb(45, 148, 163, 184)),
            StrokeThickness = stroke
        });

        double startDeg = -90.0;
        double safeTotal = Math.Max(1.0, (double)totalBytes);
        foreach (var seg in categories)
        {
            double sweep = Math.Clamp(seg.Bytes / safeTotal * 360.0, 0.0, 359.5);
            if (sweep < 2.0) continue;
            var arc = CreateArcPath(center, radius, startDeg, sweep - 1.0, stroke, seg.Color);
            arc.Cursor = Cursors.Hand;
            arc.ToolTip = $"{seg.Name} · {StorageDrillDownControl.FormatBytes(seg.Bytes)} (点击钻取明细)";
            var captured = seg;
            arc.MouseLeftButtonDown += (_, _) => onCategoryClick(captured.Name, captured.Bytes);
            grid.Children.Add(arc);
            startDeg += sweep;
        }

        grid.Children.Add(new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
            Children =
            {
                new TextBlock
                {
                    Text = $"{(int)Math.Round(usedRatio * 100)}%",
                    FontSize = 17,
                    FontWeight = FontWeights.Bold,
                    Foreground = TextPrimary,
                    HorizontalAlignment = HorizontalAlignment.Center
                },
                new TextBlock
                {
                    Text = "已用空间",
                    FontSize = 10,
                    Foreground = TextSecondary,
                    HorizontalAlignment = HorizontalAlignment.Center
                }
            }
        });
        return grid;
    }

    private static System.Windows.Shapes.Path CreateArcPath(Point center, double radius, double startAngleDeg, double sweepAngleDeg, double thickness, Color color)
    {
        double clampedSweep = Math.Clamp(sweepAngleDeg, 0.5, 359.5);
        double startRad = startAngleDeg * Math.PI / 180.0;
        double endRad = (startAngleDeg + clampedSweep) * Math.PI / 180.0;

        Point pStart = new(center.X + radius * Math.Cos(startRad), center.Y + radius * Math.Sin(startRad));
        Point pEnd = new(center.X + radius * Math.Cos(endRad), center.Y + radius * Math.Sin(endRad));

        var figure = new PathFigure { StartPoint = pStart, IsClosed = false };
        figure.Segments.Add(new ArcSegment
        {
            Point = pEnd,
            Size = new Size(radius, radius),
            IsLargeArc = clampedSweep > 180.0,
            SweepDirection = SweepDirection.Clockwise
        });

        var geo = new PathGeometry();
        geo.Figures.Add(figure);

        return new System.Windows.Shapes.Path
        {
            Data = geo,
            Stroke = new SolidColorBrush(color),
            StrokeThickness = thickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round
        };
    }

    // ==================== Tab 3: 设备 (DeviceCard + Scannable Wireless ADB QR + ConnectCode) ====================
    private FrameworkElement BuildDevicesTabPage()
    {
        var stack = new StackPanel();

        var headerRow = new DockPanel { Margin = new Thickness(2, 0, 2, 6) };
        var refreshBtn = MakeMiniTagButton("扫描设备", "在后台扫描 ADB 已连接的设备", () => _ = ScanAndConnectDevicesFromUiAsync());
        DockPanel.SetDock(refreshBtn, Dock.Right);
        headerRow.Children.Add(refreshBtn);
        headerRow.Children.Add(IconSectionTitle(FluentIconKind.Phone, "已发现与已连接设备"));
        stack.Children.Add(headerRow);

        stack.Children.Add(_deviceCardsPanel);

        // Manual Wireless ADB (WADB) Direct Connect Card (e.g. 192.168.234.135:5555 or 192.168.234.135)
        var wadbCard = CreateCard(new Thickness(12));
        wadbCard.Margin = new Thickness(0, 4, 0, 10);
        var wadbStack = new StackPanel();
        wadbStack.Children.Add(IconSectionTitle(FluentIconKind.Bolt, "无线 ADB 手动连接 (WADB)"));
        wadbStack.Children.Add(new TextBlock
        {
            Text = "输入已开启无线调试或 TCP 5555 的设备 IP:端口（未填端口默认补全 :5555，支持回车直连）：",
            FontSize = 11,
            Foreground = TextSecondary,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 7)
        });

        var wadbInputHost = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        var wadbHostBox = MakeStyledTextBox("");
        _wadbEndpointInputBox = wadbHostBox;
        wadbHostBox.FontFamily = new FontFamily("Consolas, Microsoft YaHei UI");
        wadbHostBox.Padding = new Thickness(8, 5, 8, 5);
        var wadbWatermark = new TextBlock
        {
            Text = "例如 192.168.234.135:5555 或 192.168.234.135",
            Foreground = FluentTheme.TextMutedBrush,
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 8, 0),
            IsHitTestVisible = false
        };
        wadbHostBox.TextChanged += (_, _) =>
        {
            wadbWatermark.Visibility = string.IsNullOrEmpty(wadbHostBox.Text)
                ? Visibility.Visible
                : Visibility.Collapsed;
        };
        wadbHostBox.GotKeyboardFocus += (_, _) =>
        {
            if (!string.IsNullOrEmpty(wadbHostBox.Text))
            {
                wadbHostBox.SelectAll();
            }
        };
        wadbInputHost.Children.Add(wadbHostBox);
        wadbInputHost.Children.Add(wadbWatermark);
        wadbStack.Children.Add(wadbInputHost);

        var wadbStatusText = new TextBlock
        {
            FontSize = 11,
            Foreground = TextSecondary,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0),
            Visibility = Visibility.Collapsed
        };
        _wadbStatusText = wadbStatusText;

        async Task TriggerWadbConnectFromInputAsync()
        {
            if (_wadbConnectInFlight) return;
            string normalized = MeldClientController.NormalizeWirelessAdbEndpoint(wadbHostBox.Text);
            if (string.IsNullOrEmpty(normalized))
            {
                wadbStatusText.Foreground = Brushes.Salmon;
                wadbStatusText.Text = "请输入设备 IP 或 IP:端口（例如 192.168.234.135:5555）";
                wadbStatusText.Visibility = Visibility.Visible;
                wadbHostBox.Focus();
                return;
            }

            wadbHostBox.Text = normalized;
            wadbHostBox.CaretIndex = normalized.Length;
            await ConnectWirelessDeviceFromUiAsync(normalized, fetchApps: true);
        }

        wadbHostBox.KeyDown += (_, ke) =>
        {
            if (ke.Key == Key.Enter)
            {
                ke.Handled = true;
                _ = TriggerWadbConnectFromInputAsync();
            }
        };

        var wadbBtn = MakePrimaryButton("连接无线 ADB", () => _ = TriggerWadbConnectFromInputAsync());
        _wadbConnectBtn = wadbBtn;
        wadbStack.Children.Add(wadbBtn);
        wadbStack.Children.Add(wadbStatusText);
        wadbCard.Child = wadbStack;
        stack.Children.Add(wadbCard);

        // WifiConnectionCard (Scannable QR + 6-digit Wireless ADB Pairing)
        var wifiCard = CreateCard(new Thickness(12));
        wifiCard.Margin = new Thickness(0, 0, 0, 10);
        var wifiStack = new StackPanel();
        wifiStack.Children.Add(IconSectionTitle(FluentIconKind.Bolt, "无线调试扫码与 6 位码配对"));
        wifiStack.Children.Add(new TextBlock
        {
            Text = "手机打开「开发者选项 -> 无线调试 -> 使用二维码配对设备」扫描下方二维码，或输入 6 位配对码：",
            FontSize = 11,
            Foreground = TextSecondary,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        });

        var qrRow = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        qrRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        qrRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var qrBorder = new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = Brushes.White,
            Padding = new Thickness(4),
            Child = _wifiQrImage
        };
        Grid.SetColumn(qrBorder, 0);
        qrRow.Children.Add(qrBorder);

        var qrInfoStack = new StackPanel { Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        qrInfoStack.Children.Add(_wifiQrPayloadLabel);
        var regenQrBtn = MakeSubtleButton("刷新配对二维码", () => _ = RefreshWirelessQrAndConnectCodeAsync());
        regenQrBtn.Margin = new Thickness(0, 6, 0, 0);
        qrInfoStack.Children.Add(regenQrBtn);
        Grid.SetColumn(qrInfoStack, 1);
        qrRow.Children.Add(qrInfoStack);
        wifiStack.Children.Add(qrRow);

        var pairGrid = new Grid { Margin = new Thickness(0, 2, 0, 6) };
        pairGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.4, GridUnitType.Star) });
        pairGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        pairGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.8, GridUnitType.Star) });

        var pairIpBox = MakeStyledTextBox("192.168.1.100:37000");
        var pairCodeBox = MakeStyledTextBox("123456");
        Grid.SetColumn(pairIpBox, 0);
        Grid.SetColumn(pairCodeBox, 2);
        pairGrid.Children.Add(pairIpBox);
        pairGrid.Children.Add(pairCodeBox);
        wifiStack.Children.Add(pairGrid);

        var pairStatusText = new TextBlock
        {
            FontSize = 11,
            Foreground = TextSecondary,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 0),
            Visibility = Visibility.Collapsed
        };

        Button pairBtn = null!;
        pairBtn = MakePrimaryButton("执行 6 位码无线配对", async () =>
        {
            string hp = pairIpBox.Text.Trim();
            string code = pairCodeBox.Text.Trim();
            if (string.IsNullOrEmpty(hp) || string.IsNullOrEmpty(code))
            {
                pairStatusText.Foreground = Brushes.Salmon;
                pairStatusText.Text = "请填写配对 IP:端口 与 6 位配对码";
                pairStatusText.Visibility = Visibility.Visible;
                return;
            }
            pairBtn.IsEnabled = false;
            pairBtn.Content = "正在无线配对...";
            pairStatusText.Foreground = AccentBlue;
            pairStatusText.Text = $"正在向 {hp} 发送 6 位无线配对请求...";
            pairStatusText.Visibility = Visibility.Visible;
            try
            {
                var res = await MeldClientController.Instance.PairWirelessAdbAsync(hp, code);
                MeldClientController.Instance.Log($"无线配对结果: {res}");
                bool ok = res?["ok"]?.GetValue<bool>() == true;
                string outMsg = (res?["data"]?.GetValue<string>() ?? res?["error"]?.GetValue<string>() ?? "").Trim();
                bool pairFailed = !ok
                    || outMsg.Contains("failed", StringComparison.OrdinalIgnoreCase)
                    || outMsg.Contains("cannot", StringComparison.OrdinalIgnoreCase)
                    || outMsg.Contains("refused", StringComparison.OrdinalIgnoreCase)
                    || outMsg.Contains("error", StringComparison.OrdinalIgnoreCase);

                if (!pairFailed)
                {
                    pairStatusText.Foreground = SuccessGreen;
                    pairStatusText.Text = string.IsNullOrEmpty(outMsg)
                        ? "无线配对成功！请在上方输入「无线调试」主界面的 IP:端口并点击「连接无线 ADB」。"
                        : $"配对成功：{outMsg}（请在上方输入无线调试 IP:端口点击连接）";
                }
                else
                {
                    pairStatusText.Foreground = Brushes.Salmon;
                    pairStatusText.Text = $"配对失败：{(string.IsNullOrEmpty(outMsg) ? "请检查配对端口与 6 位码是否仍在有效期内" : outMsg)}";
                }
                await RefreshDevicesAsync(false);
            }
            finally
            {
                pairBtn.IsEnabled = true;
                pairBtn.Content = "执行 6 位码无线配对";
            }
        });
        wifiStack.Children.Add(pairBtn);
        wifiStack.Children.Add(pairStatusText);
        wifiCard.Child = wifiStack;
        stack.Children.Add(wifiCard);

        // RemoteConnectionCard (12-char ConnectCode + LAN/Tailscale TCP P2P)
        var remoteCard = CreateCard(new Thickness(12));
        var remStack = new StackPanel();
        remStack.Children.Add(IconSectionTitle(FluentIconKind.Globe, "远程连接码与 P2P 直连"));

        var codeDock = new DockPanel { Margin = new Thickness(0, 2, 0, 8) };
        var copyCodeBtn = MakeMiniTagButton("复制连接码", "复制 12 位本机校验连接码", () =>
        {
            try
            {
                Clipboard.SetText(_connectCodeLabel.Text);
                MeldClientController.Instance.ClipboardLedger.RecordWrite(NativeMethods.GetClipboardSequenceNumber());
            }
            catch { }
        });
        DockPanel.SetDock(copyCodeBtn, Dock.Right);
        codeDock.Children.Add(copyCodeBtn);
        codeDock.Children.Add(_connectCodeLabel);
        remStack.Children.Add(codeDock);

        var remoteBox = MakeStyledTextBox("100.64.0.2:27185");
        remoteBox.Margin = new Thickness(0, 0, 0, 6);
        remStack.Children.Add(remoteBox);
        Button p2pBtn = null!;
        p2pBtn = MakePrimaryButton("建立局域网 / Tailscale 点对点直连", async () =>
        {
            string ep = remoteBox.Text.Trim();
            if (string.IsNullOrEmpty(ep)) return;
            p2pBtn.IsEnabled = false;
            p2pBtn.Content = "正在建立直连...";
            try
            {
                var res = await MeldClientController.Instance.ConnectWirelessOrP2pAsync(ep, ep);
                if (res?["ok"]?.GetValue<bool>() == true)
                {
                    await RefreshDevicesAsync(false);
                    RequestInstalledApps();
                }
            }
            finally
            {
                p2pBtn.IsEnabled = true;
                p2pBtn.Content = "建立局域网 / Tailscale 点对点直连";
            }
        });
        remStack.Children.Add(p2pBtn);

        remoteCard.Child = remStack;
        stack.Children.Add(remoteCard);

        return new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = stack
        };
    }

    private async Task RefreshWirelessQrAndConnectCodeAsync()
    {
        var (qrPayload, ssid, pwd, connectCode) = await Task.Run(() =>
        {
            var qrRes = MeldClientController.Instance.GenerateWirelessAdbQr();
            string qp = qrRes?["data"]?["qr_payload"]?.GetValue<string>()
                        ?? "WIFI:T:ADB;S:studio-openmeld;P:openmeld2026;;";
            string s = qrRes?["data"]?["ssid"]?.GetValue<string>() ?? "studio-openmeld";
            string p = qrRes?["data"]?["password"]?.GetValue<string>() ?? "openmeld2026";

            var codeRes = MeldClientController.Instance.GenerateConnectCode(1);
            string cc = codeRes?["data"]?["formatted"]?.GetValue<string>()
                        ?? codeRes?["data"]?["normalized"]?.GetValue<string>()
                        ?? codeRes?["data"]?["connect_code"]?.GetValue<string>()
                        ?? codeRes?["data"]?["code"]?.GetValue<string>()
                        ?? "OM26-ABCD-9X7K";
            return (qp, s, p, cc.Trim('"'));
        });

        _wifiQrImage.Source = QrCodeBitmapGenerator.Render(qrPayload, scale: 4, quietZone: 2);
        _wifiQrPayloadLabel.Text = $"SSID: {ssid}\n密钥: {pwd}\n{qrPayload}";
        _connectCodeLabel.Text = connectCode;
    }

    public static string ResolveDeviceCardConnectButtonLabel(string? state)
    {
        return string.Equals(state, "offline", StringComparison.OrdinalIgnoreCase)
            || string.Equals(state, "unauthorized", StringComparison.OrdinalIgnoreCase)
            ? "重连设备"
            : "连接设备";
    }

    public static bool ShouldApplyDeviceScopedUiEvent(string? selectedSerial, string? eventSerial) =>
        !string.IsNullOrEmpty(selectedSerial)
        && string.Equals(selectedSerial, eventSerial, StringComparison.Ordinal);

    public static bool ShouldAutoConnectSelectedDevice(
        string? serial,
        bool isSessionActive,
        bool isConnecting,
        string? adbState,
        bool hasActiveFailureStatus)
    {
        if (string.IsNullOrWhiteSpace(serial) || isSessionActive || isConnecting) return false;
        if (string.Equals(adbState, "offline", StringComparison.OrdinalIgnoreCase)
            || string.Equals(adbState, "unauthorized", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (string.Equals(adbState, "device", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return MeldClientController.IsWirelessAdbSerial(serial) && !hasActiveFailureStatus;
    }

    public static HeaderStatusDotSpec ResolveHeaderStatusDotState(
        string? selectedSerial,
        string? resolvedNickname,
        bool isSessionActive,
        bool isDirectTcpP2p,
        string? adbState,
        bool isScanning,
        bool isConnecting,
        bool isAutoReconnecting,
        string? failureMessage,
        int totalKnownDeviceCount,
        bool hasCompletedScanWithZeroDevices)
    {
        if (isScanning)
        {
            return new HeaderStatusDotSpec("● 正在扫描...", HeaderStatusTone.Progress, "正在扫描已连接的 USB 与无线 ADB 设备...");
        }

        if (string.IsNullOrEmpty(selectedSerial))
        {
            return totalKnownDeviceCount == 0 && hasCompletedScanWithZeroDevices
                ? new HeaderStatusDotSpec("● 未检测到设备", HeaderStatusTone.Muted, "未检测到已开启 USB 调试或无线 ADB 的设备")
                : new HeaderStatusDotSpec("● 未连接", HeaderStatusTone.Muted, "尚未选择或连接设备");
        }

        if (isConnecting)
        {
            string tip = string.IsNullOrEmpty(failureMessage) ? $"正在连接 {selectedSerial}..." : failureMessage;
            return new HeaderStatusDotSpec("● 连接中...", HeaderStatusTone.Progress, tip);
        }

        bool isOffline = !isDirectTcpP2p && string.Equals(adbState, "offline", StringComparison.OrdinalIgnoreCase);
        bool isUnauthorized = !isDirectTcpP2p && string.Equals(adbState, "unauthorized", StringComparison.OrdinalIgnoreCase);

        if (isSessionActive && !isOffline && !isUnauthorized)
        {
            string nick = string.IsNullOrWhiteSpace(resolvedNickname) ? selectedSerial : resolvedNickname.Trim();
            return new HeaderStatusDotSpec($"● {nick}", HeaderStatusTone.Connected, $"{nick} ({selectedSerial}) — 已连接");
        }

        if (isAutoReconnecting)
        {
            return new HeaderStatusDotSpec("● 连接闪断，重连中...", HeaderStatusTone.Progress, $"{selectedSerial} 会话重连中...");
        }

        if (isUnauthorized
            || (!string.IsNullOrEmpty(failureMessage)
                && (failureMessage.Contains("授权", StringComparison.Ordinal)
                    || failureMessage.Contains("unauthorized", StringComparison.OrdinalIgnoreCase))))
        {
            string tip = string.IsNullOrEmpty(failureMessage)
                ? $"请在设备 {selectedSerial} 屏幕上勾选「一律允许」并点击「允许调试」"
                : failureMessage;
            return new HeaderStatusDotSpec("● 等待手机授权", HeaderStatusTone.Warning, tip);
        }

        if (isOffline
            || (!string.IsNullOrEmpty(failureMessage)
                && (failureMessage.Contains("offline", StringComparison.OrdinalIgnoreCase)
                    || failureMessage.Contains("离线", StringComparison.Ordinal))))
        {
            string tip = string.IsNullOrEmpty(failureMessage)
                ? $"设备 {selectedSerial} 当前处于离线状态 (offline)"
                : failureMessage;
            return new HeaderStatusDotSpec("● 设备离线", HeaderStatusTone.Warning, tip);
        }

        if (!string.IsNullOrEmpty(failureMessage))
        {
            return new HeaderStatusDotSpec("● 连接失败", HeaderStatusTone.Warning, failureMessage);
        }

        string pendingNick = string.IsNullOrWhiteSpace(resolvedNickname) ? selectedSerial : resolvedNickname.Trim();
        return new HeaderStatusDotSpec("● 待连接", HeaderStatusTone.Muted, $"{pendingNick} ({selectedSerial}) — 待连接");
    }

    private void SyncHeaderStatusDotForSelectedDevice()
    {
        string sel = SelectedSerial;
        var devInfo = !string.IsNullOrEmpty(sel) ? MeldClientController.Instance.GetDeviceInfo(sel) : null;
        string adbState = !string.IsNullOrEmpty(sel) ? MeldClientController.Instance.GetCachedAdbDeviceState(sel) : "";
        string rawModel = devInfo?.Model ?? MeldClientController.Instance.GetCachedAdbDeviceModel(sel).Replace('_', '-');
        if (string.IsNullOrWhiteSpace(rawModel)) rawModel = sel;
        string nick = !string.IsNullOrEmpty(sel)
            ? MeldPreferences.Instance.GetDeviceDisplayName(sel, rawModel)
            : "";

        string? cardMsg = null;
        bool cardInProgress = false;
        if (!string.IsNullOrEmpty(sel) && _deviceCardStatusBySerial.TryGetValue(sel, out var st))
        {
            cardInProgress = st.IsProgress;
            cardMsg = st.Message;
        }

        bool isConnecting = !string.IsNullOrEmpty(sel)
            && (_connectingSerials.Contains(sel) || cardInProgress);
        bool isAutoReconnecting = !string.IsNullOrEmpty(sel) && _autoReconnectingSerials.Contains(sel);

        var spec = ResolveHeaderStatusDotState(
            selectedSerial: sel,
            resolvedNickname: nick,
            isSessionActive: devInfo is { IsSessionActive: true },
            isDirectTcpP2p: devInfo?.IsDirectTcpP2p == true,
            adbState: adbState,
            isScanning: _isAdbListScanPhase,
            isConnecting: isConnecting,
            isAutoReconnecting: isAutoReconnecting,
            failureMessage: cardInProgress ? cardMsg : cardMsg,
            totalKnownDeviceCount: _deviceCombo.Items.Count,
            hasCompletedScanWithZeroDevices: _hasCompletedScanWithZeroDevices);

        _statusDotText.Text = spec.Text;
        _statusDotText.ToolTip = spec.ToolTip;
        _statusDotText.Foreground = spec.Tone switch
        {
            HeaderStatusTone.Connected => SuccessGreen,
            HeaderStatusTone.Progress => AccentBlue,
            HeaderStatusTone.Warning => Brushes.Salmon,
            _ => TextSecondary
        };
        SyncDeviceTelemetryBarForSelectedDevice();
    }

    public static DeviceTelemetryBarSpec ResolveDeviceTelemetryBarSpec(
        string? selectedSerial,
        bool isSessionActive,
        DeviceTelemetryState telemetry)
    {
        bool visible = !string.IsNullOrEmpty(selectedSerial) && isSessionActive;

        var screenPill = telemetry.ScreenOn
            ? new TelemetryPillSpec(
                FluentIconKind.Sun,
                "屏幕开启",
                TelemetryPillTone.ScreenAwakeAmber,
                "手机物理屏幕当前已亮起 · 点击关闭物理屏幕（保护 OLED / 省电防窥）")
            : new TelemetryPillSpec(
                FluentIconKind.Moon,
                "屏幕已关",
                TelemetryPillTone.ScreenOffAccent,
                "手机物理屏幕当前已关闭（OLED 护屏省电中）· 点击点亮手机屏幕");

        var lockPill = !telemetry.KeyguardLocked
            ? new TelemetryPillSpec(
                FluentIconKind.Unlock,
                "已解锁",
                TelemetryPillTone.UnlockedEmerald,
                "设备主屏幕当前已解锁 · 点击立即锁定物理主屏幕（融合应用可继续独立使用）")
            : new TelemetryPillSpec(
                FluentIconKind.Lock,
                "已锁屏",
                TelemetryPillTone.LockedAmber,
                "设备主屏幕当前已锁屏 · 点击唤醒解锁（若设有锁屏密码将自动打开主屏供键盘输入密码）");

        TelemetryPillSpec batteryPill;
        if (!telemetry.HasData || telemetry.BatteryLevel < 0)
        {
            batteryPill = new TelemetryPillSpec(
                FluentIconKind.Battery,
                "电量 --%",
                TelemetryPillTone.Neutral,
                "正在同步设备电池电量...");
        }
        else
        {
            int pct = Math.Clamp(telemetry.BatteryLevel, 0, 100);
            if (telemetry.BatteryCharging)
            {
                batteryPill = new TelemetryPillSpec(
                    FluentIconKind.Bolt,
                    $"{pct}% 充电",
                    TelemetryPillTone.ChargingEmerald,
                    $"电池电量 {pct}%（正在充电）");
            }
            else
            {
                batteryPill = new TelemetryPillSpec(
                    FluentIconKind.Battery,
                    $"{pct}% 电量",
                    pct <= 20 ? TelemetryPillTone.BatteryLowRed : TelemetryPillTone.Neutral,
                    $"电池电量 {pct}%（未充电）");
            }
        }

        return new DeviceTelemetryBarSpec(visible, screenPill, lockPill, batteryPill);
    }

    public static bool ResolveNextScreenAwakeTarget(DeviceTelemetryState currentTelemetry) =>
        !currentTelemetry.ScreenOn;

    public static LockPillClickAction ResolveLockPillClickAction(bool isSessionActive, DeviceTelemetryState currentTelemetry)
    {
        if (!isSessionActive) return LockPillClickAction.None;
        return currentTelemetry.KeyguardLocked
            ? LockPillClickAction.UnlockMainDisplayWithBouncerFallback
            : LockPillClickAction.LockMainDisplay;
    }

    public static bool ShouldOpenMainScreenAfterUnlockAttempt(
        string? currentSelectedSerial,
        string? attemptedSerial,
        bool isSessionActive,
        DeviceTelemetryState postAttemptTelemetry) =>
        isSessionActive
        && ShouldApplyDeviceScopedUiEvent(currentSelectedSerial, attemptedSerial)
        && postAttemptTelemetry.KeyguardLocked;

    private static (Brush IconBrush, Brush TextBrush, Brush BgBrush, Brush BorderBrush) ResolveTelemetryPillPalette(
        TelemetryPillTone tone,
        bool mutedNeutralText = false) =>
        tone switch
        {
            TelemetryPillTone.ScreenAwakeAmber => (PillAmberIcon, TextPrimary, BgSurface, PillAmberSubtleBorder),
            TelemetryPillTone.ScreenOffAccent => (PillSkyIcon, PillSkyText, PillSkyBg, PillSkyBorder),
            TelemetryPillTone.UnlockedEmerald => (PillEmeraldIcon, TextPrimary, BgSurface, PillEmeraldSubtleBorder),
            TelemetryPillTone.LockedAmber => (PillAmberIcon, PillAmberText, PillAmberBg, PillAmberBorder),
            TelemetryPillTone.ChargingEmerald => (PillEmeraldIcon, PillEmeraldText, PillEmeraldBg, PillEmeraldBorder),
            TelemetryPillTone.BatteryLowRed => (PillCoralIcon, PillCoralText, PillCoralBg, PillCoralBorder),
            _ => (TextSecondary, mutedNeutralText ? TextSecondary : TextPrimary, BgSurface, BorderSubtle)
        };

    private static StackPanel BuildTelemetryPillInnerContent(FluentIconKind icon, Brush iconBrush, string text, Brush textBrush)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var ic = FluentTheme.Icon(icon, 12.5, iconBrush);
        ic.Margin = new Thickness(0, 0, 4.5, 0);
        row.Children.Add(ic);
        row.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = textBrush,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        return row;
    }

    private void SyncDeviceTelemetryBarForSelectedDevice()
    {
        string sel = SelectedSerial;
        bool isSessionActive = !string.IsNullOrEmpty(sel)
            && MeldClientController.Instance.GetDeviceInfo(sel) is { IsSessionActive: true };
        var telemetry = !string.IsNullOrEmpty(sel)
            ? MeldClientController.Instance.GetDeviceTelemetry(sel)
            : new DeviceTelemetryState();

        var spec = ResolveDeviceTelemetryBarSpec(sel, isSessionActive, telemetry);
        if (_hasRenderedTelemetrySpec && spec == _lastRenderedTelemetrySpec)
        {
            return;
        }

        _deviceTelemetryBar.Visibility = spec.IsVisible ? Visibility.Visible : Visibility.Collapsed;

        if (!_hasRenderedTelemetrySpec || spec.ScreenPill != _lastRenderedTelemetrySpec.ScreenPill)
        {
            var (icBrush, txtBrush, bg, bd) = ResolveTelemetryPillPalette(spec.ScreenPill.Tone);
            _screenStatePillBtn.Background = bg;
            _screenStatePillBtn.BorderBrush = bd;
            _screenStatePillBtn.ToolTip = spec.ScreenPill.ToolTip;
            _screenStatePillBtn.Content = BuildTelemetryPillInnerContent(spec.ScreenPill.Icon, icBrush, spec.ScreenPill.Text, txtBrush);
        }

        if (!_hasRenderedTelemetrySpec || spec.LockPill != _lastRenderedTelemetrySpec.LockPill)
        {
            var (icBrush, txtBrush, bg, bd) = ResolveTelemetryPillPalette(spec.LockPill.Tone);
            _lockStatePillBtn.Background = bg;
            _lockStatePillBtn.BorderBrush = bd;
            _lockStatePillBtn.ToolTip = spec.LockPill.ToolTip;
            _lockStatePillBtn.Content = BuildTelemetryPillInnerContent(spec.LockPill.Icon, icBrush, spec.LockPill.Text, txtBrush);
        }

        if (!_hasRenderedTelemetrySpec || spec.BatteryPill != _lastRenderedTelemetrySpec.BatteryPill)
        {
            bool isPlaceholder = string.Equals(spec.BatteryPill.Text, "电量 --%", StringComparison.Ordinal);
            var (icBrush, txtBrush, bg, bd) = ResolveTelemetryPillPalette(spec.BatteryPill.Tone, mutedNeutralText: isPlaceholder);
            _batteryStatePillBorder.Background = bg;
            _batteryStatePillBorder.BorderBrush = bd;
            _batteryStatePillBorder.ToolTip = spec.BatteryPill.ToolTip;
            _batteryStatePillBorder.Child = BuildTelemetryPillInnerContent(spec.BatteryPill.Icon, icBrush, spec.BatteryPill.Text, txtBrush);
        }

        _lastRenderedTelemetrySpec = spec;
        _hasRenderedTelemetrySpec = true;
    }

    private void OnScreenStatePillClicked()
    {
        string sel = SelectedSerial;
        if (string.IsNullOrEmpty(sel)) return;
        if (MeldClientController.Instance.GetDeviceInfo(sel) is not { IsSessionActive: true }) return;

        var cur = MeldClientController.Instance.GetDeviceTelemetry(sel);
        bool targetAwake = ResolveNextScreenAwakeTarget(cur);
        MeldClientController.Instance.SetPhysicalScreenAwake(sel, targetAwake);
    }

    private async Task OnLockStatePillClickedAsync()
    {
        string sel = SelectedSerial;
        if (string.IsNullOrEmpty(sel)) return;
        bool isActive = MeldClientController.Instance.GetDeviceInfo(sel) is { IsSessionActive: true };
        var cur = MeldClientController.Instance.GetDeviceTelemetry(sel);

        var action = ResolveLockPillClickAction(isActive, cur);
        if (action == LockPillClickAction.LockMainDisplay)
        {
            LockMainScreenForSelectedDevice();
            return;
        }

        if (action == LockPillClickAction.UnlockMainDisplayWithBouncerFallback)
        {
            MeldClientController.Instance.RequestUnlockMainDisplay(sel);
            await Task.Delay(260);
            bool stillActive = MeldClientController.Instance.GetDeviceInfo(sel) is { IsSessionActive: true };
            var postTelemetry = MeldClientController.Instance.GetDeviceTelemetry(sel);
            if (ShouldOpenMainScreenAfterUnlockAttempt(SelectedSerial, sel, stillActive, postTelemetry))
            {
                OpenMainScreenForSelectedDevice();
            }
        }
    }

    private async Task ConnectWirelessDeviceFromUiAsync(string rawHostPort, bool fetchApps)
    {
        if (_wadbConnectInFlight) return;
        string normalized = MeldClientController.NormalizeWirelessAdbEndpoint(rawHostPort);
        if (string.IsNullOrEmpty(normalized)) return;

        _wadbConnectInFlight = true;
        _connectingSerials.Add(normalized);
        if (_wadbEndpointInputBox != null && string.IsNullOrWhiteSpace(_wadbEndpointInputBox.Text))
        {
            _wadbEndpointInputBox.Text = normalized;
            _wadbEndpointInputBox.CaretIndex = normalized.Length;
        }
        if (_wadbConnectBtn != null)
        {
            _wadbConnectBtn.IsEnabled = false;
            _wadbConnectBtn.Content = "正在连接无线 ADB...";
        }
        if (_wadbStatusText != null)
        {
            _wadbStatusText.Foreground = AccentBlue;
            _wadbStatusText.Text = WadbConnectingHandshakeStatusText;
            _wadbStatusText.Visibility = Visibility.Visible;
        }
        _deviceCardStatusBySerial[normalized] = (true, WadbConnectingHandshakeStatusText);
        SyncHeaderStatusDotForSelectedDevice();
        RenderDeviceCardsFromCache();
        if (string.Equals(SelectedSerial, normalized, StringComparison.Ordinal))
        {
            RenderAppsGrid();
        }

        try
        {
            var (ok, endpoint, message) = await MeldClientController.Instance.ConnectWirelessAdbAndBootstrapAsync(normalized);
            string targetSerial = !string.IsNullOrEmpty(endpoint) ? endpoint : normalized;
            _connectingSerials.Remove(normalized);
            _connectingSerials.Remove(targetSerial);

            if (ok)
            {
                _hasCompletedScanWithZeroDevices = false;
                _autoReconnectingSerials.Remove(targetSerial);
                _deviceCardStatusBySerial.Remove(normalized);
                _deviceCardStatusBySerial.Remove(targetSerial);
            }
            else
            {
                _deviceCardStatusBySerial[targetSerial] = (false, message);
            }

            await RefreshDevicesAsync(false);
            if (!string.IsNullOrEmpty(targetSerial))
            {
                SelectDeviceInCombo(targetSerial);
                RenderDeviceCardsFromCache();
            }

            SyncHeaderStatusDotForSelectedDevice();
            if (ok)
            {
                if (_wadbStatusText != null)
                {
                    _wadbStatusText.Foreground = SuccessGreen;
                    _wadbStatusText.Text = message;
                    _wadbStatusText.Visibility = Visibility.Visible;
                }
                if (fetchApps)
                {
                    RequestInstalledAppsFor(targetSerial);
                }
                else if (string.Equals(SelectedSerial, targetSerial, StringComparison.Ordinal))
                {
                    RenderAppsGrid();
                }
            }
            else
            {
                if (_wadbStatusText != null)
                {
                    _wadbStatusText.Foreground = Brushes.Salmon;
                    _wadbStatusText.Text = message;
                    _wadbStatusText.Visibility = Visibility.Visible;
                }
                if (string.Equals(SelectedSerial, targetSerial, StringComparison.Ordinal))
                {
                    RenderAppsGrid();
                }
            }
        }
        finally
        {
            _connectingSerials.Remove(normalized);
            _wadbConnectInFlight = false;
            if (_wadbConnectBtn != null)
            {
                _wadbConnectBtn.IsEnabled = true;
                _wadbConnectBtn.Content = "连接无线 ADB";
            }
        }
    }

    private void RenderDeviceCardsFromCache()
    {
        _deviceCardsPanel.Children.Clear();
        var adbArr = MeldClientController.Instance.GetCachedAdbDevices();
        var adbStateBySerial = new Dictionary<string, string>(StringComparer.Ordinal);
        if (adbArr != null)
        {
            foreach (var d in adbArr)
            {
                string ser = d?["serial"]?.GetValue<string>() ?? "";
                string st = d?["state"]?.GetValue<string>() ?? "";
                if (!string.IsNullOrEmpty(ser))
                {
                    adbStateBySerial[ser] = st;
                }
            }
        }
        var seenSerials = new HashSet<string>(StringComparer.Ordinal);

        void AppendCard(string serial, string rawModel, string state, string transport, ConnectedDeviceInfo? liveInfo)
        {
            if (string.IsNullOrEmpty(serial) || !seenSerials.Add(serial)) return;
            string effectiveState = state;
            if (liveInfo is not { IsDirectTcpP2p: true }
                && adbStateBySerial.TryGetValue(serial, out string? latestAdbState)
                && !string.IsNullOrEmpty(latestAdbState))
            {
                effectiveState = latestAdbState;
            }

            bool isOffline = string.Equals(effectiveState, "offline", StringComparison.OrdinalIgnoreCase);
            bool isUnauthorized = string.Equals(effectiveState, "unauthorized", StringComparison.OrdinalIgnoreCase);
            bool isConnected = liveInfo is { IsSessionActive: true }
                && (liveInfo.IsDirectTcpP2p || (!isOffline && !isUnauthorized));
            bool isWirelessAdb = MeldClientController.IsWirelessAdbSerial(serial) && liveInfo?.IsDirectTcpP2p != true;

            string displayName = MeldPreferences.Instance.GetDeviceDisplayName(serial, liveInfo?.Model ?? rawModel);

            var cardStack = new StackPanel();
            var topDock = new DockPanel();

            Brush badgeBg = isConnected
                ? new SolidColorBrush(Color.FromArgb(55, 34, 197, 94))
                : isUnauthorized
                    ? new SolidColorBrush(Color.FromArgb(55, 245, 158, 11))
                    : isOffline
                        ? new SolidColorBrush(Color.FromArgb(48, 248, 113, 113))
                        : BgElevated;
            Brush badgeFg = isConnected
                ? SuccessGreen
                : (isUnauthorized || isOffline)
                    ? Brushes.Salmon
                    : TextSecondary;
            string badgeStateLabel = isConnected
                ? "已就绪"
                : isUnauthorized
                    ? "等待授权 (unauthorized)"
                    : isOffline
                        ? "离线 (offline)"
                        : (string.IsNullOrEmpty(effectiveState) ? "待连接" : effectiveState);

            var routeBadge = new Border
            {
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 2, 6, 2),
                Background = badgeBg,
                Child = new TextBlock
                {
                    Text = $"{transport.ToUpperInvariant()} · {badgeStateLabel}",
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = badgeFg
                }
            };
            DockPanel.SetDock(routeBadge, Dock.Right);
            topDock.Children.Add(routeBadge);

            var nameRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var nameLabel = new TextBlock
            {
                Text = displayName,
                FontSize = 13.5,
                FontWeight = FontWeights.Bold,
                Foreground = TextPrimary,
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 175
            };
            var renameBox = MakeStyledTextBox(displayName);
            renameBox.Width = 145;
            renameBox.Visibility = Visibility.Collapsed;

            var editBtn = MakeVectorPillButton(FluentIconKind.Edit, "自定义设备备注名称", () =>
            {
                if (renameBox.Visibility != Visibility.Visible)
                {
                    renameBox.Text = displayName;
                    nameLabel.Visibility = Visibility.Collapsed;
                    renameBox.Visibility = Visibility.Visible;
                    renameBox.Focus();
                    renameBox.SelectAll();
                }
                else
                {
                    MeldPreferences.Instance.SetDeviceNickname(serial, renameBox.Text);
                    RefreshDevices(false);
                }
            });
            editBtn.Width = 26;
            editBtn.Height = 24;
            editBtn.Margin = new Thickness(5, 0, 0, 0);

            renameBox.KeyDown += (_, ke) =>
            {
                if (ke.Key == Key.Enter)
                {
                    MeldPreferences.Instance.SetDeviceNickname(serial, renameBox.Text);
                    RefreshDevices(false);
                    ke.Handled = true;
                }
            };

            nameRow.Children.Add(nameLabel);
            nameRow.Children.Add(renameBox);
            nameRow.Children.Add(editBtn);
            topDock.Children.Add(nameRow);
            cardStack.Children.Add(topDock);

            string specs = isConnected && liveInfo != null
                ? $"{MiddleEllipsize(serial, 18)} · Android {liveInfo.AndroidRelease} ({liveInfo.RomFlavor}) · {liveInfo.PhysicalWidth}×{liveInfo.PhysicalHeight} ({liveInfo.PhoneDensityDpi} dpi)"
                : isUnauthorized
                    ? $"{MiddleEllipsize(serial, 22)} · 未授权：请在手机屏幕弹窗勾选「一律允许」并点击「允许调试」，再点击重连"
                    : isOffline
                        ? $"{MiddleEllipsize(serial, 22)} · 状态: offline（点击「重连设备」将自动重置僵尸连接并重新握手）"
                        : $"{MiddleEllipsize(serial, 22)} · 状态: {(string.IsNullOrEmpty(effectiveState) ? "待连接" : effectiveState)}";
            cardStack.Children.Add(new TextBlock
            {
                Text = specs,
                FontSize = 11,
                Foreground = (!isConnected && (isUnauthorized || isOffline)) ? Brushes.Salmon : TextSecondary,
                Margin = new Thickness(0, 4, 0, 8),
                TextWrapping = TextWrapping.Wrap
            });

            var btnRow = new WrapPanel();
            btnRow.Children.Add(MakePrimaryButton("手机投屏", () =>
            {
                SelectDeviceInCombo(serial);
                OpenMainScreenForSelectedDevice();
            }));
            btnRow.Children.Add(MakeSubtleButton("桌面小组件", () =>
            {
                SelectDeviceInCombo(serial);
                SwitchTab(4);
                MeldClientController.Instance.SendControl(serial, new { type = "list_widgets_request" });
            }));
            if (!isConnected)
            {
                string connectBtnText = ResolveDeviceCardConnectButtonLabel(effectiveState);
                var connectCardBtn = MakeSubtleButton(connectBtnText, () =>
                {
                    _deviceCardStatusBySerial.Remove(serial);
                    SelectDeviceInCombo(serial);
                    if (isWirelessAdb)
                    {
                        _ = ConnectWirelessDeviceFromUiAsync(serial, fetchApps: true);
                    }
                    else
                    {
                        ConnectSelectedDevice(true);
                    }
                });
                if (_wadbConnectInFlight && isWirelessAdb && _deviceCardStatusBySerial.TryGetValue(serial, out var inFlight) && inFlight.IsProgress)
                {
                    connectCardBtn.IsEnabled = false;
                    connectCardBtn.Content = "正在握手...";
                }
                btnRow.Children.Add(connectCardBtn);
            }
            cardStack.Children.Add(btnRow);

            if (_deviceCardStatusBySerial.TryGetValue(serial, out var cardStatus)
                && !string.IsNullOrEmpty(cardStatus.Message)
                && (!isConnected || cardStatus.IsProgress))
            {
                cardStack.Children.Add(new TextBlock
                {
                    Text = cardStatus.Message,
                    FontSize = 11,
                    Foreground = cardStatus.IsProgress ? AccentBlue : Brushes.Salmon,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 6, 0, 0)
                });
            }

            var card = CreateCard(new Thickness(12, 10, 12, 10));
            card.Margin = new Thickness(0, 0, 0, 8);
            if (serial == SelectedSerial)
            {
                card.BorderBrush = AccentBlue;
            }
            card.Child = cardStack;
            _deviceCardsPanel.Children.Add(card);
        }

        foreach (var live in MeldClientController.Instance.GetConnectedDevices())
        {
            AppendCard(live.Serial, live.Model, "device", live.TransportType, live);
        }

        if (adbArr != null)
        {
            foreach (var d in adbArr)
            {
                string ser = d?["serial"]?.GetValue<string>() ?? "";
                string st = d?["state"]?.GetValue<string>() ?? "";
                string mdl = d?["model"]?.GetValue<string>() ?? ser;
                string tr = d?["transport_type"]?.GetValue<string>() ?? (MeldClientController.IsWirelessAdbSerial(ser) ? "wifi" : "usb");
                AppendCard(ser, mdl, st, tr, MeldClientController.Instance.GetDeviceInfo(ser));
            }
        }

        if (_deviceCardsPanel.Children.Count == 0)
        {
            var emptyCard = CreateCard(new Thickness(14));
            emptyCard.Margin = new Thickness(0, 0, 0, 10);
            emptyCard.Child = new StackPanel
            {
                Children =
                {
                    IconSectionTitle(FluentIconKind.Phone, "尚未检测到已连接手机"),
                    new TextBlock
                    {
                        Text = "1. 在手机「设置 -> 关于手机」连续点击版本号 7 次开启开发者选项\n2. 开启「USB 调试」（小米机型请同时开启「USB 调试(安全设置)」）\n3. 插入数据线并在手机弹窗点击允许调试",
                        FontSize = 11.5,
                        Foreground = TextSecondary,
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(0, 2, 0, 0)
                    }
                }
            };
            _deviceCardsPanel.Children.Add(emptyCard);
        }
    }

    // ==================== Tab 4: 设置 (SettingsView Parity) ====================
    private FrameworkElement BuildSettingsTabPage()
    {
        var stack = new StackPanel();
        var prefs = MeldPreferences.Instance;

        // 0. OpenMeld Brand Header Card (Green Penguin + 4-Pane Frosted Glass)
        var brandCard = CreateCard(new Thickness(12, 10, 12, 10));
        brandCard.Margin = new Thickness(0, 0, 0, 9);
        var brandDock = new DockPanel();
        var brandLogo = FluentTheme.CreateBrandLogoElement(38.0);
        brandLogo.Margin = new Thickness(0, 0, 11, 0);
        DockPanel.SetDock(brandLogo, Dock.Left);
        brandDock.Children.Add(brandLogo);
        brandDock.Children.Add(new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock
                {
                    Text = "OpenMeld v0.7.4",
                    FontSize = 14,
                    FontWeight = FontWeights.Bold,
                    Foreground = TextPrimary
                },
                new TextBlock
                {
                    Text = "Android × Windows 原生桌面协同 · 工作资料多开 · 零落盘低功耗",
                    FontSize = 11,
                    Foreground = TextSecondary,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 2, 0, 0)
                }
            }
        });
        brandCard.Child = brandDock;
        stack.Children.Add(brandCard);

        // 1. Display & Window Settings
        var winCard = CreateCard(new Thickness(12));
        winCard.Margin = new Thickness(0, 0, 0, 9);
        var winStack = new StackPanel();
        winStack.Children.Add(IconSectionTitle(FluentIconKind.WindowFusion, "融合多窗与触控输入"));

        winStack.Children.Add(MakeSettingCheckBox("融合多窗模式 (点击应用独立成窗运行)", prefs.FusionModeEnabled, v => prefs.FusionModeEnabled = v));

        winStack.Children.Add(new TextBlock { Text = "兼容分辨率默认策略 (固定 392dp 手机原生密度)：", FontSize = 11.5, Foreground = TextSecondary, Margin = new Thickness(0, 6, 0, 3) });
        var compatCombo = new ComboBox { Margin = new Thickness(0, 0, 0, 6) };
        compatCombo.Items.Add(new ComboBoxItem { Tag = CompatibilityScope.Off, Content = "关闭 (自适应桌面/平板动态 DPI)" });
        compatCombo.Items.Add(new ComboBoxItem { Tag = CompatibilityScope.CurrentApp, Content = "按单应用开启 (当前应用优先)" });
        compatCombo.Items.Add(new ComboBoxItem { Tag = CompatibilityScope.AllApps, Content = "全部应用启用兼容分辨率" });
        compatCombo.SelectedIndex = (int)prefs.CompatibilityScope;
        compatCombo.SelectionChanged += (_, _) =>
        {
            if (compatCombo.SelectedItem is ComboBoxItem ci && ci.Tag is CompatibilityScope sc)
            {
                prefs.CompatibilityScope = sc;
            }
        };
        winStack.Children.Add(compatCombo);

        winStack.Children.Add(new TextBlock { Text = "镜像画面鼠标右键行为：", FontSize = 11.5, Foreground = TextSecondary, Margin = new Thickness(0, 2, 0, 3) });
        var rcCombo = new ComboBox { Margin = new Thickness(0, 0, 0, 6) };
        rcCombo.Items.Add(new ComboBoxItem { Tag = 0, Content = "600ms 原生长按菜单 (默认)" });
        rcCombo.Items.Add(new ComboBoxItem { Tag = 1, Content = "Android 返回键 (KEYCODE_BACK)" });
        rcCombo.SelectedIndex = prefs.RightClickMode == 1 ? 1 : 0;
        rcCombo.SelectionChanged += (_, _) =>
        {
            if (rcCombo.SelectedItem is ComboBoxItem ci && ci.Tag is int mode)
            {
                prefs.RightClickMode = mode;
            }
        };
        winStack.Children.Add(rcCombo);

        winStack.Children.Add(MakeSubtleButton("自定义系统导航快捷键...", () =>
        {
            var dlg = new NavigationShortcutsWindow { Owner = this };
            dlg.ShowDialog();
        }));
        winCard.Child = winStack;
        stack.Children.Add(winCard);

        // 2. Calls, Audio & Continuity Settings
        var callCard = CreateCard(new Thickness(12));
        callCard.Margin = new Thickness(0, 0, 0, 9);
        var callStack = new StackPanel();
        callStack.Children.Add(IconSectionTitle(FluentIconKind.Call, "16kHz 零蓝牙通话 · 音频与连续互通"));

        callStack.Children.Add(MakeSettingCheckBox("在电脑接打电话 (灵动岛弹窗 + 16kHz 双向语音)", prefs.PhoneCallsEnabled, v => prefs.PhoneCallsEnabled = v));
        callStack.Children.Add(MakeSettingCheckBox("自动同步双端剪贴板 (文字 + 图片像素哈希防回环)", prefs.ClipboardAutoSync, v => prefs.ClipboardAutoSync = v));
        callStack.Children.Add(MakeSettingCheckBox("手机插入耳机时自动礼让系统音频", prefs.AudioHeadphoneYield, v =>
        {
            prefs.AudioHeadphoneYield = v;
            if (!string.IsNullOrEmpty(SelectedSerial))
            {
                MeldClientController.Instance.SendControl(SelectedSerial, new { type = "set_audio_headphone_exception", enabled = v });
            }
        }));
        callStack.Children.Add(MakeSettingCheckBox("融合窗口点击链接在电脑默认浏览器打开", prefs.FusionOpenLinksOnPc, v => prefs.FusionOpenLinksOnPc = v));
        callStack.Children.Add(MakeSettingCheckBox("忽略 Windows 系统隐藏文件 (desktop.ini / Thumbs.db)", prefs.IgnoreSystemFiles, v => prefs.IgnoreSystemFiles = v));

        var callQuickRow = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        callQuickRow.Children.Add(MakeSubtleButton("通话录音目录", () =>
        {
            string dir = MeldClientController.Instance.DirectCalls.RecordingsDirectory;
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
        }));
        callQuickRow.Children.Add(MakeSubtleButton("可选蓝牙 HFP", async () =>
        {
            var (_, msg) = await MeldClientController.Instance.CallAudio.ConnectBluetoothHandsFreeAsync();
            MeldClientController.Instance.Log(msg);
        }));
        callStack.Children.Add(callQuickRow);
        callCard.Child = callStack;
        stack.Children.Add(callCard);

        // 3. Camera, Win+D-Immune Widgets, APK Inspector & Web Gateway
        var toolsCard = CreateCard(new Thickness(12));
        toolsCard.Margin = new Thickness(0, 0, 0, 9);
        var tStack = new StackPanel();
        tStack.Children.Add(IconSectionTitle(FluentIconKind.Camera, "摄像头 · Win+D 桌面小组件 · APK 批量安装"));

        var toolBtns = new WrapPanel();
        toolBtns.Children.Add(MakePrimaryButton("后置高清镜头", () => OpenLiveCameraMonitor(false)));
        toolBtns.Children.Add(MakeSubtleButton("前置镜头", () => OpenLiveCameraMonitor(true)));
        toolBtns.Children.Add(MakeSubtleButton("安装 APK/XAPK (支持多选)...", () =>
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Multiselect = true,
                Filter = "Android Packages (*.apk;*.apks;*.apkm;*.xapk)|*.apk;*.apks;*.apkm;*.xapk|All Files (*.*)|*.*"
            };
            if (dlg.ShowDialog() == true && dlg.FileNames.Length > 0)
            {
                if (dlg.FileNames.Length > 1) PackageBatchWindow.Open(dlg.FileNames, SelectedSerial);
                else PackageWindow.Open(dlg.FileNames[0], SelectedSerial);
            }
        }));
        toolBtns.Children.Add(MakeSubtleButton("拉取桌面小组件", () =>
        {
            if (!string.IsNullOrEmpty(SelectedSerial))
            {
                MeldClientController.Instance.SendControl(SelectedSerial, new { type = "list_widgets_request" });
            }
        }));
        tStack.Children.Add(toolBtns);
        tStack.Children.Add(_widgetsWrapPanel);

        var webRow = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        webRow.Children.Add(MakeSubtleButton("启动 Web 桌面网关", async () =>
        {
            var res = await Task.Run(() => MeldClientController.Instance.StartWebDesktop(27184));
            if (res?["ok"]?.GetValue<bool>() == true)
            {
                string code = res["data"]?["pairing_code"]?.GetValue<string>() ?? "";
                _webHostStatusText.Text = $"http://127.0.0.1:27184  |  授权码: {code}";
            }
        }));
        webRow.Children.Add(MakeSubtleButton("停止网关", async () =>
        {
            await Task.Run(() => MeldClientController.Instance.StopWebDesktop());
            _webHostStatusText.Text = "Web 桌面网关已停止";
        }));
        tStack.Children.Add(webRow);
        tStack.Children.Add(_webHostStatusText);
        toolsCard.Child = tStack;
        stack.Children.Add(toolsCard);

        // 4. Android Use MCP Config & Diagnostics Log
        var mcpCard = CreateCard(new Thickness(12));
        var mcpStack = new StackPanel();
        mcpStack.Children.Add(IconSectionTitle(FluentIconKind.BotMcp, "Android Use — AI 控机 MCP Server"));
        _mcpConfigBox.Background = BgCanvas;
        _mcpConfigBox.Foreground = TextSecondary;
        _mcpConfigBox.BorderBrush = BorderSubtle;
        mcpStack.Children.Add(_mcpConfigBox);
        var copyMcpBtn = MakePrimaryButton("一键复制 MCP 配置 JSON", () =>
        {
            try
            {
                Clipboard.SetText(_mcpConfigBox.Text);
                MeldClientController.Instance.ClipboardLedger.RecordWrite(NativeMethods.GetClipboardSequenceNumber());
            }
            catch { }
        });
        copyMcpBtn.Margin = new Thickness(0, 6, 0, 6);
        mcpStack.Children.Add(copyMcpBtn);

        _logBox.Background = BgCanvas;
        _logBox.Foreground = TextSecondary;
        _logBox.BorderBrush = BorderSubtle;
        mcpStack.Children.Add(new Expander
        {
            Header = new TextBlock { Text = "运行日志 (2% 安全音量保护已开启)", FontSize = 11, Foreground = TextSecondary },
            IsExpanded = false,
            Content = _logBox
        });
        mcpCard.Child = mcpStack;
        stack.Children.Add(mcpCard);

        var quitBtn = new Button
        {
            Content = FluentTheme.IconLabel(FluentIconKind.Close, "完全退出 OpenMeld", 11.5, new SolidColorBrush(Color.FromRgb(252, 165, 165)), 6.0, 12.0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 10, 0, 2),
            Padding = new Thickness(12, 7, 12, 7),
            Background = new SolidColorBrush(Color.FromArgb(35, 239, 68, 68)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(80, 239, 68, 68))
        };
        quitBtn.Click += (_, _) => (Application.Current as App)?.ExitCleanly();
        stack.Children.Add(quitBtn);

        return new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = stack
        };
    }

    // ==================== Device Connection, Window Launching & Control Events ====================
    public void RefreshDevices(bool autoConnectFirstOnline) =>
        _ = RefreshDevicesAsync(autoConnectFirstOnline);

    public async Task ScanAndConnectDevicesFromUiAsync()
    {
        if (_scanDevicesInFlight) return;
        _scanDevicesInFlight = true;
        _isAdbListScanPhase = true;
        if (_scanDevicesTopBtn != null) _scanDevicesTopBtn.IsEnabled = false;
        _statusDotText.Foreground = AccentBlue;
        _statusDotText.Text = "● 正在扫描...";
        _statusDotText.ToolTip = "正在扫描已连接的 USB 与无线 ADB 设备...";
        RenderAppsGrid();

        try
        {
            foreach (string key in _deviceCardStatusBySerial.Where(kv => !kv.Value.IsProgress).Select(kv => kv.Key).ToArray())
            {
                _deviceCardStatusBySerial.Remove(key);
            }

            await RefreshDevicesAsync(autoConnectFirstOnline: true);
            _isAdbListScanPhase = false;

            string sel = SelectedSerial;
            int totalDevices = _deviceCombo.Items.Count;
            if (totalDevices == 0 || string.IsNullOrEmpty(sel))
            {
                _hasCompletedScanWithZeroDevices = totalDevices == 0;
                SyncHeaderStatusDotForSelectedDevice();
                RenderAppsGrid();
                return;
            }

            _hasCompletedScanWithZeroDevices = false;
            var info = MeldClientController.Instance.GetDeviceInfo(sel);
            if (info is not { IsSessionActive: true })
            {
                string adbState = MeldClientController.Instance.GetCachedAdbDeviceState(sel);
                if (string.Equals(adbState, "device", StringComparison.OrdinalIgnoreCase)
                    || MeldClientController.IsWirelessAdbSerial(sel))
                {
                    await ConnectSelectedDeviceAsync(fetchApps: true);
                }
                else
                {
                    SyncHeaderStatusDotForSelectedDevice();
                    RenderAppsGrid();
                }
            }
            else
            {
                SyncHeaderStatusDotForSelectedDevice();
                if (_cachedApps.Count == 0)
                {
                    RequestInstalledAppsFor(sel);
                }
                else
                {
                    RenderAppsGrid();
                }
            }
        }
        finally
        {
            _isAdbListScanPhase = false;
            _scanDevicesInFlight = false;
            if (_scanDevicesTopBtn != null) _scanDevicesTopBtn.IsEnabled = true;
            SyncHeaderStatusDotForSelectedDevice();
            RenderAppsGrid();
        }
    }

    public async Task RefreshDevicesAsync(bool autoConnectFirstOnline)
    {
        PopulateDeviceComboFromSnapshot(MeldClientController.Instance.GetCachedAdbDevices());
        RenderDeviceCardsFromCache();

        var res = await MeldClientController.Instance.ListAdbDevicesAsync();
        var arr = res?["data"]?.AsArray() ?? MeldClientController.Instance.GetCachedAdbDevices();
        if (arr.Count > 0)
        {
            _hasCompletedScanWithZeroDevices = false;
        }
        PopulateDeviceComboFromSnapshot(arr);
        RenderDeviceCardsFromCache();

        if (autoConnectFirstOnline && !_autoConnectedOnce && !string.IsNullOrEmpty(SelectedSerial))
        {
            _autoConnectedOnce = true;
            if (MeldClientController.Instance.GetDeviceInfo(SelectedSerial) is not { IsSessionActive: true }
                && !_connectingSerials.Contains(SelectedSerial))
            {
                ConnectSelectedDevice(fetchApps: true);
            }
        }
    }

    private void PopulateDeviceComboFromSnapshot(JsonArray? adbArr)
    {
        string prevSerial = SelectedSerial;
        _suppressDeviceComboSelectionChanged = true;
        try
        {
            _deviceCombo.Items.Clear();

            ComboBoxItem? matchPrev = null;
            ComboBoxItem? firstConnected = null;
            ComboBoxItem? firstOnlineAdb = null;
            ComboBoxItem? firstAny = null;

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var live in MeldClientController.Instance.GetConnectedDevices())
            {
                seen.Add(live.Serial);
                string nick = MeldPreferences.Instance.GetDeviceDisplayName(live.Serial, live.Model);
                string caption = $"{nick} ({live.TransportType.ToUpperInvariant()})";
                var item = new ComboBoxItem
                {
                    Tag = live.Serial,
                    Content = caption,
                    ToolTip = $"{nick} · {live.Serial} ({live.TransportType.ToUpperInvariant()} · 已连接)"
                };
                _deviceCombo.Items.Add(item);
                firstConnected ??= item;
                firstAny ??= item;
                if (string.Equals(live.Serial, prevSerial, StringComparison.Ordinal))
                {
                    matchPrev = item;
                }
            }

            if (adbArr != null)
            {
                foreach (var d in adbArr)
                {
                    string serial = d?["serial"]?.GetValue<string>() ?? "";
                    if (string.IsNullOrEmpty(serial) || !seen.Add(serial)) continue;
                    string state = d?["state"]?.GetValue<string>() ?? "";
                    string rawModel = (d?["model"]?.GetValue<string>() ?? serial).Replace('_', '-');
                    string transport = d?["transport_type"]?.GetValue<string>() ?? (MeldClientController.IsWirelessAdbSerial(serial) ? "wifi" : "usb");
                    string nick = MeldPreferences.Instance.GetDeviceDisplayName(serial, rawModel);
                    string caption = $"{nick} ({transport.ToUpperInvariant()} · {state})";
                    var item = new ComboBoxItem
                    {
                        Tag = serial,
                        Content = caption,
                        ToolTip = $"{nick} · {serial} ({transport.ToUpperInvariant()} · {state})"
                    };
                    _deviceCombo.Items.Add(item);
                    if (string.Equals(state, "device", StringComparison.OrdinalIgnoreCase))
                    {
                        firstOnlineAdb ??= item;
                    }
                    firstAny ??= item;
                    if (string.Equals(serial, prevSerial, StringComparison.Ordinal))
                    {
                        matchPrev = item;
                    }
                }
            }

            var targetSelection = matchPrev ?? firstConnected ?? firstOnlineAdb ?? firstAny;
            if (targetSelection != null)
            {
                _deviceCombo.SelectedItem = targetSelection;
            }
            _deviceCombo.ToolTip = (_deviceCombo.SelectedItem as ComboBoxItem)?.ToolTip;
        }
        finally
        {
            _suppressDeviceComboSelectionChanged = false;
        }

        string nowSerial = SelectedSerial;
        if (!string.Equals(_activeRenderedSerial, nowSerial, StringComparison.Ordinal))
        {
            HandleSelectedDeviceSwitched();
        }
        else
        {
            SyncHeaderStatusDotForSelectedDevice();
        }
    }

    private void HandleSelectedDeviceSwitched()
    {
        string newSerial = SelectedSerial;
        _activeRenderedSerial = newSerial;
        _deviceCombo.ToolTip = (_deviceCombo.SelectedItem as ComboBoxItem)?.ToolTip;

        // 1. Update top header status dot & homepage telemetry bar strictly for SelectedSerial
        SyncHeaderStatusDotForSelectedDevice();
        SyncDeviceTelemetryBarForSelectedDevice();

        // 2. Immediately swap _cachedApps to newSerial's cache (never keep stale apps from previous device!)
        _cachedApps = string.IsNullOrEmpty(newSerial)
            ? new JsonArray()
            : MeldClientController.Instance.GetCachedApps(newSerial);

        // 3. Restore foreground handoff card & storage analysis strictly for newSerial (zero cross-device bleed)
        ApplyForegroundHandoffForSelectedDevice();
        _transferStatusBar.Visibility = Visibility.Collapsed;
        _cacheReleaseStatusText.Visibility = Visibility.Collapsed;
        if (!string.IsNullOrEmpty(newSerial) && _storageAnalysisBySerial.TryGetValue(newSerial, out var savedStorageNode))
        {
            RenderStorageAnalysis(savedStorageNode);
        }
        else
        {
            _lastStorageAnalyzeNode = null;
            _storageDynamicHost.Content = null;
        }

        RenderDeviceCardsFromCache();

        // 4. Refresh app list if active, or auto-connect if newSerial is online/wireless
        if (string.IsNullOrEmpty(newSerial))
        {
            RenderAppsGrid();
            return;
        }

        var devInfo = MeldClientController.Instance.GetDeviceInfo(newSerial);
        if (devInfo is { IsSessionActive: true })
        {
            _appsLoadingSerials.Add(newSerial);
            RenderAppsGrid();
            RequestInstalledAppsFor(newSerial);
        }
        else
        {
            RenderAppsGrid();
            string adbState = MeldClientController.Instance.GetCachedAdbDeviceState(newSerial);
            bool hasFailure = _deviceCardStatusBySerial.TryGetValue(newSerial, out var cardSt)
                && !cardSt.IsProgress
                && !string.IsNullOrEmpty(cardSt.Message);
            bool isConnecting = _connectingSerials.Contains(newSerial) || _wadbConnectInFlight;

            if (ShouldAutoConnectSelectedDevice(newSerial, isSessionActive: false, isConnecting, adbState, hasFailure))
            {
                ConnectSelectedDevice(fetchApps: true);
            }
        }
    }

    private void ApplyForegroundHandoffForSelectedDevice()
    {
        string sel = SelectedSerial;
        if (!string.IsNullOrEmpty(sel) && _foregroundHandoffBySerial.TryGetValue(sel, out var fg))
        {
            _currentHandoffPackage = fg.Pkg;
            _currentHandoffUserId = fg.UserId;
            var (resolvedLbl, profName) = ResolveFriendlyAppLabelAndProfile(fg.Pkg, fg.Label, fg.UserId, sel);
            _currentHandoffLabel = resolvedLbl;
            string suffix = fg.UserId > 0 ? $" ({(string.IsNullOrEmpty(profName) ? "工作资料" : profName)})" : "";
            _handoffText.Text = $"手机正在使用：{_currentHandoffLabel}{suffix}";
            _handoffCard.Visibility = Visibility.Visible;
        }
        else
        {
            _currentHandoffPackage = "";
            _currentHandoffLabel = "";
            _currentHandoffUserId = 0;
            _handoffCard.Visibility = Visibility.Collapsed;
        }
    }

    private void SelectDeviceInCombo(string serial)
    {
        foreach (var obj in _deviceCombo.Items)
        {
            if (obj is ComboBoxItem ci)
            {
                string tag = ci.Tag?.ToString() ?? "";
                bool matches = (tag.Contains(':') || serial.Contains(':'))
                    ? string.Equals(tag, serial, StringComparison.OrdinalIgnoreCase)
                    : string.Equals(tag, serial, StringComparison.Ordinal);
                if (matches)
                {
                    _deviceCombo.SelectedItem = ci;
                    return;
                }
            }
        }
    }

    private void EnsureAndSelectDeviceInCombo(string serial, string displayName, bool isWireless)
    {
        if (string.IsNullOrWhiteSpace(serial)) return;
        foreach (var obj in _deviceCombo.Items)
        {
            if (obj is ComboBoxItem ci)
            {
                string tag = ci.Tag?.ToString() ?? "";
                bool matches = (tag.Contains(':') || serial.Contains(':'))
                    ? string.Equals(tag, serial, StringComparison.OrdinalIgnoreCase)
                    : string.Equals(tag, serial, StringComparison.Ordinal);
                if (matches)
                {
                    if (!ReferenceEquals(_deviceCombo.SelectedItem, ci))
                    {
                        _deviceCombo.SelectedItem = ci;
                    }
                    else
                    {
                        HandleSelectedDeviceSwitched();
                    }
                    return;
                }
            }
        }

        string transportTag = isWireless ? "WIFI" : "USB";
        var added = new ComboBoxItem
        {
            Tag = serial,
            Content = $"{displayName} ({transportTag})",
            ToolTip = $"{displayName} · {serial} ({transportTag})"
        };
        _deviceCombo.Items.Add(added);
        _deviceCombo.SelectedItem = added;
    }

    public static (string Header, string GestureText) FormatDeviceHistoryMenuLabels(
        DeviceHistoryEntry entry,
        string? displayName,
        bool isOnline)
    {
        string fallback = string.IsNullOrWhiteSpace(entry.Model) ? entry.Serial : entry.Model;
        string effectiveName = string.IsNullOrWhiteSpace(displayName) ? fallback : displayName.Trim();
        string header = !string.Equals(effectiveName, entry.Serial, StringComparison.OrdinalIgnoreCase)
            ? $"{effectiveName} ({entry.Serial})"
            : entry.Serial;
        bool isWireless = entry.Serial.Contains(':');
        string gesture = isOnline
            ? "● 在线 · 切换"
            : (isWireless ? "↻ 无线重连" : "USB 离线");
        return (header, gesture);
    }

    private static bool IsDeviceSerialCurrentlyOnline(string serial)
    {
        if (string.IsNullOrWhiteSpace(serial)) return false;
        if (MeldClientController.Instance.GetDeviceInfo(serial) is { IsSessionActive: true })
        {
            return true;
        }
        return string.Equals(
            MeldClientController.Instance.GetCachedAdbDeviceState(serial),
            "device",
            StringComparison.OrdinalIgnoreCase);
    }

    private void OpenDeviceHistoryFlyout(FrameworkElement anchor)
    {
        var entries = new List<DeviceHistoryEntry>(MeldPreferences.Instance.GetDeviceHistory());
        bool HasSerial(string s) =>
            entries.Any(e => (e.Serial.Contains(':') || s.Contains(':'))
                ? string.Equals(e.Serial, s, StringComparison.OrdinalIgnoreCase)
                : string.Equals(e.Serial, s, StringComparison.Ordinal));

        long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var live in MeldClientController.Instance.GetConnectedDevices())
        {
            if (!string.IsNullOrWhiteSpace(live.Serial) && !HasSerial(live.Serial))
            {
                string tr = live.IsDirectTcpP2p ? "tcp" : live.TransportType;
                MeldPreferences.Instance.UpsertDeviceHistory(live.Serial, live.Model, tr, nowMs);
                entries.Add(new DeviceHistoryEntry(live.Serial, live.Model, tr, nowMs));
            }
        }

        foreach (var obj in _deviceCombo.Items)
        {
            if (obj is ComboBoxItem ci && ci.Tag?.ToString() is { Length: > 0 } ser && !HasSerial(ser))
            {
                if (IsDeviceSerialCurrentlyOnline(ser))
                {
                    string mdl = MeldClientController.Instance.GetDeviceInfo(ser)?.Model
                        ?? MeldClientController.Instance.GetCachedAdbDeviceModel(ser).Replace('_', '-');
                    if (string.IsNullOrWhiteSpace(mdl)) mdl = ser;
                    string tr = ser.Contains(':') ? "wifi" : "usb";
                    MeldPreferences.Instance.UpsertDeviceHistory(ser, mdl, tr, nowMs);
                    entries.Add(new DeviceHistoryEntry(ser, mdl, tr, nowMs));
                }
            }
        }

        var menu = new ContextMenu
        {
            PlacementTarget = anchor,
            Placement = PlacementMode.Bottom,
            VerticalOffset = 3
        };
        menu.Opened += (_, _) => _isHistoryMenuOpen = true;
        menu.Closed += (_, _) => _isHistoryMenuOpen = false;

        var onlineSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (entries.Count == 0)
        {
            menu.Items.Add(new MenuItem
            {
                Header = "暂无历史连接记录",
                IsEnabled = false
            });
        }
        else
        {
            foreach (var entry in entries)
            {
                string fallbackModel = string.IsNullOrWhiteSpace(entry.Model) ? entry.Serial : entry.Model;
                string displayName = MeldPreferences.Instance.GetDeviceDisplayName(entry.Serial, fallbackModel);
                bool isOnline = IsDeviceSerialCurrentlyOnline(entry.Serial);
                bool isWireless = entry.Serial.Contains(':');
                if (isOnline)
                {
                    onlineSet.Add(entry.Serial);
                }

                var (headerText, gestureText) = FormatDeviceHistoryMenuLabels(entry, displayName, isOnline);
                bool isSelectedActive = isOnline && !string.IsNullOrEmpty(SelectedSerial)
                    && ((SelectedSerial.Contains(':') || entry.Serial.Contains(':'))
                        ? string.Equals(SelectedSerial, entry.Serial, StringComparison.OrdinalIgnoreCase)
                        : string.Equals(SelectedSerial, entry.Serial, StringComparison.Ordinal));

                var item = new MenuItem
                {
                    Header = headerText,
                    InputGestureText = gestureText,
                    IsChecked = isSelectedActive,
                    Icon = isSelectedActive
                        ? null
                        : FluentTheme.Icon(
                            isWireless ? FluentIconKind.Globe : FluentIconKind.Phone,
                            13.0,
                            isOnline ? SuccessGreen : (isWireless ? AccentBlue : TextSecondary))
                };
                var capturedEntry = entry;
                item.Click += (_, _) => _ = ReconnectOrSelectHistoryDeviceAsync(capturedEntry);
                menu.Items.Add(item);
            }
        }

        menu.Items.Add(new Separator());

        var persistedHistory = MeldPreferences.Instance.GetDeviceHistory();
        var removeSubMenu = new MenuItem
        {
            Header = "移除单条历史记录",
            Icon = FluentTheme.Icon(FluentIconKind.Trash, 12.5, TextSecondary),
            IsEnabled = persistedHistory.Count > 0
        };
        foreach (var histItem in persistedHistory)
        {
            string fb = string.IsNullOrWhiteSpace(histItem.Model) ? histItem.Serial : histItem.Model;
            string disp = MeldPreferences.Instance.GetDeviceDisplayName(histItem.Serial, fb);
            string subHdr = !string.Equals(disp, histItem.Serial, StringComparison.OrdinalIgnoreCase)
                ? $"{disp} ({histItem.Serial})"
                : histItem.Serial;
            var subItem = new MenuItem { Header = subHdr };
            string targetSer = histItem.Serial;
            subItem.Click += (_, _) =>
            {
                if (MeldPreferences.Instance.RemoveDeviceHistory(targetSer))
                {
                    MeldClientController.Instance.Log($"已移除历史设备记录: {subHdr}");
                }
            };
            removeSubMenu.Items.Add(subItem);
        }
        menu.Items.Add(removeSubMenu);

        bool hasOfflinePersisted = persistedHistory.Any(h => !onlineSet.Contains(h.Serial));
        var clearOfflineItem = new MenuItem
        {
            Header = "清空离线设备记录",
            Icon = FluentTheme.Icon(FluentIconKind.Refresh, 12.5, TextSecondary),
            IsEnabled = hasOfflinePersisted
        };
        clearOfflineItem.Click += (_, _) =>
        {
            var liveOnlineSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in MeldPreferences.Instance.GetDeviceHistory())
            {
                if (IsDeviceSerialCurrentlyOnline(h.Serial))
                {
                    liveOnlineSet.Add(h.Serial);
                }
            }
            int cleared = MeldPreferences.Instance.ClearOfflineDeviceHistory(liveOnlineSet);
            MeldClientController.Instance.Log($"已清空 {cleared} 条离线设备历史记录");
        };
        menu.Items.Add(clearOfflineItem);

        var manualWadbItem = new MenuItem
        {
            Header = "手动输入新无线 IP:端口...",
            Icon = FluentTheme.Icon(FluentIconKind.Bolt, 12.5, AccentBlue)
        };
        manualWadbItem.Click += (_, _) =>
        {
            SwitchTab(3);
            Dispatcher.BeginInvoke(() => _wadbEndpointInputBox?.Focus(), DispatcherPriority.Input);
        };
        menu.Items.Add(manualWadbItem);

        anchor.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private async Task ReconnectOrSelectHistoryDeviceAsync(DeviceHistoryEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.Serial)) return;
        string fallbackModel = string.IsNullOrWhiteSpace(entry.Model) ? entry.Serial : entry.Model;
        string displayName = MeldPreferences.Instance.GetDeviceDisplayName(entry.Serial, fallbackModel);
        bool isOnline = IsDeviceSerialCurrentlyOnline(entry.Serial);
        bool isWireless = entry.Serial.Contains(':');

        if (isOnline)
        {
            _deviceCardStatusBySerial.Remove(entry.Serial);
            EnsureAndSelectDeviceInCombo(entry.Serial, displayName, isWireless);
            if (MeldClientController.Instance.GetDeviceInfo(entry.Serial) is not { IsSessionActive: true })
            {
                ConnectSelectedDevice(fetchApps: true);
            }
            else if (_cachedApps.Count == 0)
            {
                RequestInstalledAppsFor(entry.Serial, bypassDedupe: true);
            }
            return;
        }

        if (isWireless)
        {
            if (_wadbConnectInFlight) return;
            string endpoint = MeldClientController.NormalizeWirelessAdbEndpoint(entry.Serial);
            if (string.IsNullOrEmpty(endpoint)) return;

            string progressMsg = $"正在重连历史无线设备 {displayName} ({endpoint})...";
            MeldClientController.Instance.Log(progressMsg);
            if (_wadbEndpointInputBox != null)
            {
                _wadbEndpointInputBox.Text = endpoint;
                _wadbEndpointInputBox.CaretIndex = endpoint.Length;
            }
            if (_wadbStatusText != null)
            {
                _wadbStatusText.Foreground = AccentBlue;
                _wadbStatusText.Text = progressMsg;
                _wadbStatusText.Visibility = Visibility.Visible;
            }
            if (_wadbConnectBtn != null)
            {
                _wadbConnectBtn.IsEnabled = false;
                _wadbConnectBtn.Content = "正在连接无线 ADB...";
            }

            _wadbConnectInFlight = true;
            _connectingSerials.Add(endpoint);
            _deviceCardStatusBySerial[endpoint] = (true, progressMsg);
            _statusDotText.Foreground = AccentBlue;
            _statusDotText.Text = $"● 正在重连 {displayName}...";
            _statusDotText.ToolTip = progressMsg;
            RenderDeviceCardsFromCache();
            RenderAppsGrid();

            try
            {
                bool ok;
                string resolvedSerial;
                string message;

                if (string.Equals(entry.TransportType, "tcp", StringComparison.OrdinalIgnoreCase))
                {
                    var tcpRes = await MeldClientController.Instance.ConnectWirelessOrP2pAsync(endpoint, endpoint);
                    if (tcpRes?["ok"]?.GetValue<bool>() == true)
                    {
                        ok = true;
                        resolvedSerial = endpoint;
                        message = $"已直连无线设备 {displayName} ({endpoint})";
                    }
                    else
                    {
                        (ok, resolvedSerial, message) = await MeldClientController.Instance.ConnectWirelessAdbAndBootstrapAsync(endpoint);
                    }
                }
                else
                {
                    (ok, resolvedSerial, message) = await MeldClientController.Instance.ConnectWirelessAdbAndBootstrapAsync(endpoint);
                }

                string targetSerial = !string.IsNullOrEmpty(resolvedSerial) ? resolvedSerial : endpoint;
                _connectingSerials.Remove(endpoint);
                _connectingSerials.Remove(targetSerial);

                if (ok)
                {
                    _hasCompletedScanWithZeroDevices = false;
                    _autoReconnectingSerials.Remove(targetSerial);
                    _deviceCardStatusBySerial.Remove(endpoint);
                    _deviceCardStatusBySerial.Remove(targetSerial);

                    await RefreshDevicesAsync(autoConnectFirstOnline: false);
                    string latestModel = MeldClientController.Instance.GetDeviceInfo(targetSerial)?.Model ?? fallbackModel;
                    string latestName = MeldPreferences.Instance.GetDeviceDisplayName(targetSerial, latestModel);
                    EnsureAndSelectDeviceInCombo(targetSerial, latestName, isWireless: true);

                    if (_wadbStatusText != null)
                    {
                        _wadbStatusText.Foreground = SuccessGreen;
                        _wadbStatusText.Text = message;
                        _wadbStatusText.Visibility = Visibility.Visible;
                    }

                    RequestInstalledAppsFor(targetSerial, bypassDedupe: true);
                    SyncHeaderStatusDotForSelectedDevice();
                    SyncDeviceTelemetryBarForSelectedDevice();
                    RenderDeviceCardsFromCache();
                }
                else
                {
                    _deviceCardStatusBySerial[targetSerial] = (false, message);
                    if (_wadbStatusText != null)
                    {
                        _wadbStatusText.Foreground = Brushes.Salmon;
                        _wadbStatusText.Text = message;
                        _wadbStatusText.Visibility = Visibility.Visible;
                    }
                    await RefreshDevicesAsync(autoConnectFirstOnline: false);
                    RenderDeviceCardsFromCache();
                    _statusDotText.Foreground = Brushes.Salmon;
                    _statusDotText.Text = "● 无线重连失败";
                    _statusDotText.ToolTip = message;
                    RenderAppsGrid();
                }
            }
            finally
            {
                _connectingSerials.Remove(endpoint);
                _wadbConnectInFlight = false;
                if (_wadbConnectBtn != null)
                {
                    _wadbConnectBtn.IsEnabled = true;
                    _wadbConnectBtn.Content = "连接无线 ADB";
                }
            }
            return;
        }

        await ScanAndConnectDevicesFromUiAsync();
        if (IsDeviceSerialCurrentlyOnline(entry.Serial))
        {
            EnsureAndSelectDeviceInCombo(entry.Serial, displayName, isWireless: false);
            if (MeldClientController.Instance.GetDeviceInfo(entry.Serial) is not { IsSessionActive: true })
            {
                ConnectSelectedDevice(fetchApps: true);
            }
        }
        else
        {
            string usbHint = $"未检测到 USB 设备 {displayName}，请检查数据线或使用无线 IP 连接";
            MeldClientController.Instance.Log(usbHint);
            _statusDotText.Foreground = Brushes.Salmon;
            _statusDotText.Text = $"● 未检测到 {displayName}";
            _statusDotText.ToolTip = usbHint;
        }
    }

    public void ConnectSelectedDevice(bool fetchApps) =>
        _ = ConnectSelectedDeviceAsync(fetchApps);

    public async Task ConnectSelectedDeviceAsync(bool fetchApps)
    {
        string serial = SelectedSerial;
        if (string.IsNullOrEmpty(serial))
        {
            await RefreshDevicesAsync(false);
            serial = SelectedSerial;
        }
        if (string.IsNullOrEmpty(serial))
        {
            SyncHeaderStatusDotForSelectedDevice();
            RenderAppsGrid();
            return;
        }

        if (_connectingSerials.Contains(serial))
        {
            return;
        }

        var existingInfo = MeldClientController.Instance.GetDeviceInfo(serial);
        if (MeldClientController.IsWirelessAdbSerial(serial) && existingInfo?.IsDirectTcpP2p != true)
        {
            await ConnectWirelessDeviceFromUiAsync(serial, fetchApps);
            return;
        }

        _connectingSerials.Add(serial);
        _deviceCardStatusBySerial.Remove(serial);
        SyncHeaderStatusDotForSelectedDevice();
        RenderDeviceCardsFromCache();
        if (string.Equals(SelectedSerial, serial, StringComparison.Ordinal))
        {
            RenderAppsGrid();
        }

        try
        {
            var res = await MeldClientController.Instance.ConnectUsbAsync(serial);
            _connectingSerials.Remove(serial);
            if (res?["ok"]?.GetValue<bool>() == true)
            {
                _hasCompletedScanWithZeroDevices = false;
                _autoReconnectingSerials.Remove(serial);
                _deviceCardStatusBySerial.Remove(serial);
                PopulateDeviceComboFromSnapshot(MeldClientController.Instance.GetCachedAdbDevices());
                RenderDeviceCardsFromCache();
                SyncHeaderStatusDotForSelectedDevice();
                if (fetchApps)
                {
                    RequestInstalledAppsFor(serial);
                }
                else if (string.Equals(SelectedSerial, serial, StringComparison.Ordinal))
                {
                    RenderAppsGrid();
                }
            }
            else
            {
                _ = await MeldClientController.Instance.ListAdbDevicesAsync();
                string adbState = MeldClientController.Instance.GetCachedAdbDeviceState(serial);
                string rawErr = res?["error"]?.GetValue<string>() ?? "";
                string formattedErr = MeldClientController.FormatAdbConnectionError(serial, rawErr, adbState);
                _deviceCardStatusBySerial[serial] = (false, formattedErr);
                PopulateDeviceComboFromSnapshot(MeldClientController.Instance.GetCachedAdbDevices());
                RenderDeviceCardsFromCache();
                SyncHeaderStatusDotForSelectedDevice();
                if (string.Equals(SelectedSerial, serial, StringComparison.Ordinal))
                {
                    RenderAppsGrid();
                }
            }
        }
        finally
        {
            _connectingSerials.Remove(serial);
        }
    }

    public async Task AutoConnectAndOpenMeldAppAsync(string packageName, string? targetSerial = null, int userId = 0)
    {
        if (!string.IsNullOrWhiteSpace(targetSerial))
        {
            await RefreshDevicesAsync(false);
            SelectDeviceInCombo(targetSerial.Trim());
        }
        else if (string.IsNullOrEmpty(SelectedSerial))
        {
            await RefreshDevicesAsync(false);
        }

        string serial = !string.IsNullOrWhiteSpace(targetSerial) ? targetSerial.Trim() : SelectedSerial;
        if (string.IsNullOrEmpty(serial)) return;
        var devInfo = MeldClientController.Instance.GetDeviceInfo(serial);
        if (devInfo is not { IsSessionActive: true })
        {
            _autoConnectedOnce = true;
            if (MeldClientController.IsWirelessAdbSerial(serial) && devInfo?.IsDirectTcpP2p != true)
            {
                _ = await MeldClientController.Instance.ConnectWirelessAdbAndBootstrapAsync(serial);
            }
            else
            {
                _ = await MeldClientController.Instance.ConnectUsbAsync(serial);
            }
        }
        OpenAppInMeldWindowForDevice(serial, packageName, packageName, userId: userId);
    }

    public void LockMainScreenForSelectedDevice()
    {
        string serial = SelectedSerial;
        if (string.IsNullOrEmpty(serial)) return;
        if (MeldClientController.Instance.GetDeviceInfo(serial) is not { IsSessionActive: true })
        {
            return;
        }
        MeldClientController.Instance.SendControl(serial, new { type = "lock_main_display" });
        MeldClientController.Instance.Log($"已向设备 {serial} 发送锁定物理主屏指令");
    }

    public void OpenMainScreenForSelectedDevice()
    {
        string serial = SelectedSerial;
        if (string.IsNullOrEmpty(serial)) return;
        if (_isFlyoutMode) HideFlyout();

        if (MeldClientController.Instance.FindOpenPhoneScreenWindow(serial) is AndroidStreamWindow existingPhone)
        {
            existingPhone.PresentAndFocus();
            return;
        }

        string fallbackModel = MeldClientController.Instance.GetDeviceInfo(serial)?.Model ?? serial;
        string displayName = MeldPreferences.Instance.GetDeviceDisplayName(serial, fallbackModel);
        var win = new AndroidStreamWindow(
            serial,
            0,
            isMeldVirtualApp: false,
            title: $"{displayName} — 手机主屏",
            autoRequestOpenOnLoaded: true);
        win.Show();
    }

    public void OpenAppInMeldWindow(
        string packageName,
        string label,
        ImageSource? appIcon = null,
        bool forceNewSlot = false,
        int userId = 0)
    {
        string serial = SelectedSerial;
        if (string.IsNullOrEmpty(serial)) return;
        OpenAppInMeldWindowForDevice(serial, packageName, label, appIcon, forceNewSlot, userId: userId);
    }

    public void OpenAppInMeldWindowForDevice(
        string serial,
        string packageName,
        string label,
        ImageSource? appIcon = null,
        bool forceNewSlot = false,
        Window? placeBesideWindow = null,
        int userId = 0)
    {
        if (string.IsNullOrEmpty(serial) || string.IsNullOrEmpty(packageName)) return;
        if (_isFlyoutMode) HideFlyout();

        int uid = Math.Max(0, userId);
        if (!forceNewSlot && MeldClientController.Instance.FindOpenFusionWindow(serial, packageName, uid) is AndroidStreamWindow existingFusion)
        {
            existingFusion.PresentAndFocus();
            return;
        }

        var (resolvedLabel, resolvedProfName) = ResolveFriendlyAppLabelAndProfile(packageName, label, uid, serial);
        ImageSource? resolvedIcon = appIcon ?? ResolveCachedAppIcon(serial, packageName, uid);
        string fallbackModel = MeldClientController.Instance.GetDeviceInfo(serial)?.Model ?? serial;
        string devName = MeldPreferences.Instance.GetDeviceDisplayName(serial, fallbackModel);
        string winTitle = (uid > 0 && !string.IsNullOrEmpty(resolvedProfName) && !resolvedLabel.Contains(resolvedProfName, StringComparison.Ordinal))
            ? $"{resolvedLabel} ({resolvedProfName}) — {devName}"
            : $"{resolvedLabel} — {devName}";

        var win = new AndroidStreamWindow(
            serial,
            -1,
            isMeldVirtualApp: true,
            title: winTitle,
            packageName: packageName,
            appIcon: resolvedIcon,
            autoRequestOpenOnLoaded: true,
            placeBesideWindow: placeBesideWindow,
            userId: uid);
        win.Show();
    }

    private string ResolveFriendlyAppLabel(string packageName, string? fallback, int userId = 0) =>
        ResolveFriendlyAppLabelAndProfile(packageName, fallback, userId).Label;

    private (string Label, string ProfileName) ResolveFriendlyAppLabelAndProfile(
        string packageName,
        string? fallback,
        int userId = 0,
        string? targetSerial = null)
    {
        int targetUid = Math.Max(0, userId);
        string resolvedProfile = "";
        string? matchedLabel = null;
        string lookupSerial = string.IsNullOrEmpty(targetSerial) ? SelectedSerial : targetSerial;
        var sourceApps = string.Equals(lookupSerial, SelectedSerial, StringComparison.Ordinal) && _cachedApps.Count > 0
            ? _cachedApps
            : MeldClientController.Instance.GetCachedApps(lookupSerial);

        foreach (var app in sourceApps)
        {
            string? p = app?["package_name"]?.GetValue<string>();
            var (uid, isWork, profName) = WorkProfileAppIdentity.ReadFromJson(app);
            if (string.Equals(p, packageName, StringComparison.Ordinal) && uid == targetUid)
            {
                if (isWork) resolvedProfile = profName;
                string? l = app?["label"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(l)) matchedLabel = l;
                break;
            }
        }

        if (!string.IsNullOrWhiteSpace(fallback) && !string.Equals(fallback, packageName, StringComparison.OrdinalIgnoreCase))
        {
            return (fallback, resolvedProfile);
        }
        if (!string.IsNullOrWhiteSpace(matchedLabel))
        {
            return (matchedLabel!, resolvedProfile);
        }
        return (string.IsNullOrWhiteSpace(fallback) ? packageName : fallback, resolvedProfile);
    }

    private ImageSource? ResolveCachedAppIcon(string serial, string packageName, int userId = 0)
    {
        int targetUid = Math.Max(0, userId);
        var sourceApps = string.Equals(serial, SelectedSerial, StringComparison.Ordinal) && _cachedApps.Count > 0
            ? _cachedApps
            : MeldClientController.Instance.GetCachedApps(serial);
        foreach (var app in sourceApps)
        {
            string? p = app?["package_name"]?.GetValue<string>();
            var (uid, _, _) = WorkProfileAppIdentity.ReadFromJson(app);
            if (string.Equals(p, packageName, StringComparison.Ordinal) && uid == targetUid)
            {
                string? b64 = app?["icon_png_b64"]?.GetValue<string>();
                return MeldClientController.Instance.GetOrDecodeAppIcon(serial, packageName, b64, targetUid);
            }
        }
        return MeldClientController.Instance.GetOrDecodeAppIcon(serial, packageName, null, targetUid);
    }

    private void OpenLiveCameraMonitor(bool frontFacing)
    {
        if (string.IsNullOrEmpty(SelectedSerial)) return;
        MeldClientController.Instance.ToggleVirtualCamera(SelectedSerial, true, frontFacing);
        if (_cameraWindow == null || !_cameraWindow.IsLoaded)
        {
            _cameraWindow = new CameraPreviewWindow(SelectedSerial, frontFacing);
            _cameraWindow.Closed += (_, _) => _cameraWindow = null;
            _cameraWindow.Show();
        }
        else
        {
            _cameraWindow.Activate();
        }
    }

    private void RequestInstalledApps() => RequestInstalledApps(bypassDedupe: false);

    private void RequestInstalledApps(bool bypassDedupe)
    {
        if (string.IsNullOrEmpty(SelectedSerial)) return;
        RequestInstalledAppsFor(SelectedSerial, bypassDedupe);
    }

    private void RequestInstalledAppsFor(string serial, bool bypassDedupe = false)
    {
        if (string.IsNullOrEmpty(serial)) return;
        long nowTick = Environment.TickCount64;
        if (!bypassDedupe
            && _appsLoadingSerials.Contains(serial)
            && _lastAppsRequestTickBySerial.TryGetValue(serial, out long lastTick)
            && nowTick - lastTick >= 0
            && nowTick - lastTick < 4000)
        {
            return;
        }

        _appsLoadingSerials.Add(serial);
        _lastAppsRequestTickBySerial[serial] = nowTick;
        if (ShouldApplyDeviceScopedUiEvent(SelectedSerial, serial) && _allAppsGrid.Children.Count == 0)
        {
            RenderAppsGrid();
        }
        MeldClientController.Instance.SendControl(serial, new
        {
            type = "list_apps_request",
            include_icons = true
        });
    }

    private void OpenMountedExplorerFolder() => OpenMountedSubfolder("");

    private CallOverlayWindow EnsureCallOverlay()
    {
        _callOverlay ??= new CallOverlayWindow();
        return _callOverlay;
    }

    private void OnDeviceControlMessage(string serial, JsonNode node)
    {
        string type = node["type"]?.GetValue<string>() ?? "";
        Dispatcher.BeginInvoke(() =>
        {
            switch (type)
            {
                case "device_hello":
                {
                    _hasCompletedScanWithZeroDevices = false;
                    _connectingSerials.Remove(serial);
                    _autoReconnectingSerials.Remove(serial);
                    _deviceCardStatusBySerial.Remove(serial);
                    string model = node["model"]?.GetValue<string>() ?? serial;
                    string nick = MeldPreferences.Instance.GetDeviceDisplayName(serial, model);
                    PopulateDeviceComboFromSnapshot(MeldClientController.Instance.GetCachedAdbDevices());
                    RenderDeviceCardsFromCache();
                    SyncHeaderStatusDotForSelectedDevice();
                    if (ShouldApplyDeviceScopedUiEvent(SelectedSerial, serial) && _cachedApps.Count == 0)
                    {
                        RequestInstalledAppsFor(serial);
                    }
                    _ = MeldClientController.Instance.MountDeviceInExplorerAsync(serial, nick);
                    break;
                }
                case "session_disconnected":
                {
                    _appsLoadingSerials.Remove(serial);
                    _connectingSerials.Remove(serial);
                    bool autoReconnecting = MeldClientController.Instance.HasOpenStreamWindow(serial);
                    if (autoReconnecting)
                    {
                        _autoReconnectingSerials.Add(serial);
                    }
                    else
                    {
                        _autoReconnectingSerials.Remove(serial);
                        string reason = node["reason"]?.GetValue<string>() ?? "连接已断开";
                        _deviceCardStatusBySerial[serial] = (false, reason);
                    }
                    PopulateDeviceComboFromSnapshot(MeldClientController.Instance.GetCachedAdbDevices());
                    RenderDeviceCardsFromCache();
                    SyncHeaderStatusDotForSelectedDevice();
                    if (ShouldApplyDeviceScopedUiEvent(SelectedSerial, serial) && _cachedApps.Count == 0)
                    {
                        RenderAppsGrid();
                    }
                    break;
                }
                case "list_apps_response":
                {
                    _appsLoadingSerials.Remove(serial);
                    if (!ShouldApplyDeviceScopedUiEvent(SelectedSerial, serial))
                    {
                        break;
                    }
                    _cachedApps = MeldClientController.Instance.GetCachedApps(serial);
                    if (_cachedApps.Count == 0 && node["apps"] is JsonArray arr)
                    {
                        _cachedApps = JsonNode.Parse(arr.ToJsonString())!.AsArray();
                    }
                    RenderAppsGrid();
                    break;
                }
                case "foreground_app_changed":
                {
                    string pkg = node["package_name"]?.GetValue<string>() ?? "";
                    string lbl = node["label"]?.GetValue<string>() ?? pkg;
                    int fgUid = Math.Max(0, node["user_id"]?.GetValue<int>() ?? 0);
                    if (!string.IsNullOrEmpty(pkg)
                        && !pkg.Contains("launcher", StringComparison.OrdinalIgnoreCase)
                        && !pkg.Contains("systemui", StringComparison.OrdinalIgnoreCase)
                        && !pkg.Contains("openmeld.helper", StringComparison.OrdinalIgnoreCase))
                    {
                        _foregroundHandoffBySerial[serial] = (pkg, lbl, fgUid);
                        if (ShouldApplyDeviceScopedUiEvent(SelectedSerial, serial))
                        {
                            ApplyForegroundHandoffForSelectedDevice();
                        }
                    }
                    break;
                }
                case "notification_posted":
                {
                    AddOrUpdateNotificationCard(serial, node);
                    break;
                }
                case "notification_removed":
                {
                    string key = node["key"]?.GetValue<string>() ?? "";
                    if (!string.IsNullOrEmpty(key) && _notificationCardsByKey.TryGetValue(key, out var card))
                    {
                        _activeNotificationsPanel.Children.Remove(card);
                        _silentNotificationsPanel.Children.Remove(card);
                        _snoozedNotificationsPanel.Children.Remove(card);
                        _notificationCardsByKey.Remove(key);
                        if (_notificationPayloadsByKey.TryGetValue(key, out var saved))
                        {
                            AppendHistoryNotificationEntry(
                                saved["app_name"]?.GetValue<string>() ?? "Android",
                                saved["title"]?.GetValue<string>() ?? "",
                                saved["body"]?.GetValue<string>() ?? "");
                        }
                        UpdateNotificationSectionHeaders();
                    }
                    break;
                }
                case "call_state_changed":
                {
                    string state = node["state"]?.GetValue<string>() ?? "idle";
                    string num = node["phone_number"]?.GetValue<string>() ?? "";
                    string? cname = node["contact_name"]?.GetValue<string>();
                    bool muted = node["is_muted"]?.GetValue<bool>() ?? false;
                    string route = node["audio_route"]?.GetValue<string>() ?? "phone";
                    bool? onHost = node["is_audio_on_host"]?.GetValue<bool>();
                    bool? supported = node["is_audio_supported"]?.GetValue<bool>();
                    bool holding = node["holding"]?.GetValue<bool>() ?? false;
                    if (holding && state == "active") state = "holding";
                    EnsureCallOverlay().UpdateCallState(serial, state, num, cname, muted, route, onHost, supported, _latestCallNotificationAvatar);
                    break;
                }
                case "storage_analyze_response":
                {
                    var clonedStorage = JsonNode.Parse(node.ToJsonString())!;
                    _storageAnalysisBySerial[serial] = clonedStorage;
                    if (ShouldApplyDeviceScopedUiEvent(SelectedSerial, serial))
                    {
                        RenderStorageAnalysis(clonedStorage);
                    }
                    break;
                }
                case "list_widgets_response":
                {
                    if (!ShouldApplyDeviceScopedUiEvent(SelectedSerial, serial))
                    {
                        break;
                    }
                    _widgetsWrapPanel.Children.Clear();
                    if (node["providers"] is JsonArray provs)
                    {
                        foreach (var p in provs)
                        {
                            string prov = p?["provider"]?.GetValue<string>() ?? "";
                            string label = p?["label"]?.GetValue<string>() ?? prov;
                            int mw = p?["min_width_dp"]?.GetValue<int>() ?? 240;
                            int mh = p?["min_height_dp"]?.GetValue<int>() ?? 140;
                            _widgetsWrapPanel.Children.Add(MakeSubtleButton($"+ {label}", () =>
                            {
                                MeldClientController.Instance.SendControl(serial, new
                                {
                                    type = "bind_widget",
                                    provider = prov,
                                    width_dp = Math.Max(200, mw),
                                    height_dp = Math.Max(120, mh)
                                });
                            }));
                        }
                    }
                    break;
                }
            }
        });
    }

    // ==================== Multi-APK Drag-Drop & Clipboard Hook ====================
    private void OnWindowPreviewDragOver(object sender, DragEventArgs e)
    {
        bool hasPkg = false;
        if (e.Data.GetDataPresent(DataFormats.FileDrop)
            && e.Data.GetData(DataFormats.FileDrop) is string[] files)
        {
            hasPkg = files.Any(f => Path.GetExtension(f).ToLowerInvariant() is ".apk" or ".apks" or ".apkm" or ".xapk");
        }
        _packageDropOverlay.Visibility = hasPkg ? Visibility.Visible : Visibility.Collapsed;
        if (hasPkg)
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
    }

    private void OnMainWindowPackageDrop(object sender, DragEventArgs e)
    {
        _packageDropOverlay.Visibility = Visibility.Collapsed;
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            var pkgFiles = files
                .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".apk" or ".apks" or ".apkm" or ".xapk")
                .ToArray();
            if (pkgFiles.Length > 1)
            {
                PackageBatchWindow.Open(pkgFiles, SelectedSerial);
            }
            else if (pkgFiles.Length == 1)
            {
                PackageWindow.Open(pkgFiles[0], SelectedSerial);
            }
        }
    }

    private void PopulateMcpConfigSnippet()
    {
        string mcpExe = Path.Combine(AppContext.BaseDirectory, "openmeld-mcp-server.exe").Replace("\\", "\\\\");
        _mcpConfigBox.Text = "{\n  \"mcpServers\": {\n    \"openmeld-android-use\": {\n      \"command\": \"" + mcpExe + "\",\n      \"args\": []\n    }\n  }\n}";
    }

    private void OnWindowSourceInitialized(object? sender, EventArgs e)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        NativeMethods.om_window_apply_fluent_chrome(hwnd, 1);

        long style = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_STYLE).ToInt64();
        style &= ~NativeMethods.WS_MAXIMIZEBOX;
        NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_STYLE, new IntPtr(style));

        NativeMethods.AddClipboardFormatListener(hwnd);
        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WndProcHook);
    }

    private IntPtr WndProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_CLIPBOARDUPDATE && !string.IsNullOrEmpty(SelectedSerial))
        {
            MeldClientController.Instance.PushDesktopClipboardToDeviceAsync(SelectedSerial);
        }
        return IntPtr.Zero;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        e.Cancel = true;
        if (_isFlyoutMode)
        {
            HideFlyout();
        }
        else if (Application.Current is App app)
        {
            app.MinimizeToTray();
        }
    }

    // ==================== Compact Pure-Vector UI Component Factories ====================
    private static string MiddleEllipsize(string s, int maxChars)
    {
        if (string.IsNullOrEmpty(s) || s.Length <= maxChars) return s;
        int half = Math.Max(3, (maxChars - 1) / 2);
        return $"{s[..half]}…{s[^half..]}";
    }

    private static Border CreateCard(Thickness padding) => new()
    {
        Background = BgCard,
        BorderBrush = BorderSubtle,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(11),
        Padding = padding
    };

    private static StackPanel IconSectionTitle(FluentIconKind icon, string text)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 0, 6)
        };
        var ic = FluentTheme.Icon(icon, 13.5, AccentBlue);
        ic.Margin = new Thickness(0, 0, 6, 0);
        row.Children.Add(ic);
        row.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 13,
            FontWeight = FontWeights.Bold,
            Foreground = TextPrimary,
            VerticalAlignment = VerticalAlignment.Center
        });
        return row;
    }

    private static TextBox MakeStyledTextBox(string initialText) => new()
    {
        Text = initialText,
        Background = BgSurface,
        Foreground = TextPrimary,
        CaretBrush = Brushes.White,
        BorderBrush = BorderSubtle,
        FontSize = 12,
        Padding = new Thickness(7, 4, 7, 4)
    };

    private static CheckBox MakeSettingCheckBox(string label, bool initial, Action<bool> onChanged)
    {
        var cb = new CheckBox
        {
            Content = new TextBlock { Text = label, FontSize = 12, Foreground = TextPrimary, TextWrapping = TextWrapping.Wrap },
            IsChecked = initial,
            Margin = new Thickness(0, 3, 0, 5),
            Cursor = Cursors.Hand
        };
        cb.Checked += (_, _) => onChanged(true);
        cb.Unchecked += (_, _) => onChanged(false);
        return cb;
    }

    private static Button MakeVectorHeaderButton(FluentIconKind icon, string tooltip, Action onClick)
    {
        var b = new Button
        {
            Style = FluentTheme.TryGetStyle("FluentCapsuleButton"),
            Width = 28,
            Height = 26,
            Padding = new Thickness(0),
            Content = FluentTheme.Icon(icon, 13.0, TextPrimary),
            ToolTip = tooltip,
            Margin = new Thickness(1.5, 0, 1.5, 0)
        };
        WindowChrome.SetIsHitTestVisibleInChrome(b, true);
        b.Click += (_, _) => onClick();
        return b;
    }

    private static Button MakeVectorPillButton(FluentIconKind icon, string tooltip, Action onClick)
    {
        var b = new Button
        {
            Width = 32,
            Height = 30,
            Padding = new Thickness(0),
            Content = FluentTheme.Icon(icon, 13.5, TextPrimary),
            ToolTip = tooltip
        };
        b.Click += (_, _) => onClick();
        return b;
    }

    private static Button MakeMiniTagButton(string text, string tooltip, Action onClick)
    {
        var b = new Button
        {
            Style = FluentTheme.TryGetStyle("FluentCapsuleButton"),
            Content = text,
            ToolTip = tooltip,
            Height = 28,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Padding = new Thickness(9, 3, 9, 3)
        };
        b.Click += (_, _) => onClick();
        return b;
    }

    private static Button MakePrimaryButton(string text, Action onClick)
    {
        var b = new Button
        {
            Style = FluentTheme.TryGetStyle("FluentPrimaryButton"),
            Content = text,
            FontSize = 12,
            Padding = new Thickness(12, 6, 12, 6),
            Margin = new Thickness(0, 0, 6, 4)
        };
        b.Click += (_, _) => onClick();
        return b;
    }

    private static Button MakeSubtleButton(string text, Action onClick)
    {
        var b = new Button
        {
            Content = text,
            FontSize = 12,
            Padding = new Thickness(10, 5, 10, 5),
            Margin = new Thickness(0, 0, 6, 4)
        };
        b.Click += (_, _) => onClick();
        return b;
    }
}
