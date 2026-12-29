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
/// 1:1 AndroMeld 2.1.1-3 Compact 352 x 664 DIP Utility Panel &amp; Tray-Anchored Flyout.
/// Features 5 top tabs (应用, 通知, 存储, 设备, 设置), DeviceSwitcher header, smart OpenContent search bar,
/// 4x74-DIP AppTile grid, MediaCard + OTP VerificationCodeFeedback notifications, StorageRing donut +
/// SquarifiedTreemap analyzer, scannable Wireless ADB QR + ConnectCode device cards, and zero commercial quotas.
/// </summary>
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

    private static readonly Color[] StoragePalette =
    {
        Color.FromRgb(59, 130, 246),  // Blue
        Color.FromRgb(168, 85, 247),  // Purple
        Color.FromRgb(245, 158, 11),  // Amber
        Color.FromRgb(16, 185, 129),  // Emerald
        Color.FromRgb(236, 72, 153),  // Pink
        Color.FromRgb(100, 116, 139)  // Slate
    };

    // Dual-mode window state (Standalone vs Tray-Anchored Flyout)
    private bool _isFlyoutMode;
    private long _flyoutHiddenTick;
    private int _activeTabIndex;
    private bool _autoConnectedOnce;

    // Header & Navigation
    private readonly Border _outerFrame;
    private readonly Button _flyoutModeBtn;
    private readonly ComboBox _deviceCombo = new() { Height = 32, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly TextBlock _statusDotText = new() { Text = "● 未连接", FontSize = 11, Foreground = TextSecondary, VerticalAlignment = VerticalAlignment.Center };
    private readonly ContentControl _deviceRightAccessory = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly List<Button> _tabButtons = new();
    private readonly ContentControl _pageHost = new();
    private readonly FrameworkElement[] _pages;
    private readonly Border _packageDropOverlay;

    // Tab 0: Apps (应用)
    private readonly TextBox _appSearchBox = new() { Padding = new Thickness(9, 6, 9, 6), FontSize = 12.5 };
    private readonly StackPanel _smartOpenContentPanel = new();
    private readonly Border _handoffCard;
    private readonly TextBlock _handoffText = new() { FontSize = 12, Foreground = TextPrimary, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
    private string _currentHandoffPackage = "";
    private string _currentHandoffLabel = "";
    private readonly Border _pinnedSectionCard;
    private readonly UniformGrid _pinnedAppsGrid = new() { Columns = 4 };
    private readonly UniformGrid _allAppsGrid = new() { Columns = 4 };
    private readonly CheckBox _showSystemAppsCheck = new() { Content = "系统应用", FontSize = 11, Foreground = TextSecondary, VerticalAlignment = VerticalAlignment.Center };
    private JsonArray _cachedApps = new();

    // Tab 1: Notifications (通知)
    private readonly Border _mediaCard;
    private readonly TextBlock _mediaTitleText = new() { FontSize = 13, FontWeight = FontWeights.Bold, Foreground = TextPrimary, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _mediaArtistText = new() { FontSize = 11.5, Foreground = TextSecondary, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Button _mediaPlayPauseBtn;
    private bool _mediaIsPlaying;
    private readonly StackPanel _activeNotificationsPanel = new();
    private readonly StackPanel _silentNotificationsPanel = new();
    private readonly TextBlock _emptyNotificationsHint = new()
    {
        Text = "暂无新通知 — 手机收到验证码、消息与媒体播放时将实时同步至此",
        Foreground = TextSecondary,
        FontSize = 12,
        TextWrapping = TextWrapping.Wrap,
        TextAlignment = TextAlignment.Center,
        Margin = new Thickness(18, 42, 18, 20)
    };
    private readonly Dictionary<string, Border> _notificationCardsByKey = new(StringComparer.Ordinal);
    private DateTimeOffset _clearAllConfirmArmedUntil = DateTimeOffset.MinValue;
    private Button? _clearAllNotifsBtn;

    // Tab 2: Storage (存储)
    private readonly StackPanel _storageVisualHost = new();

    // Tab 3: Devices (设备)
    private readonly StackPanel _deviceCardsPanel = new();
    private readonly Image _wifiQrImage = new() { Width = 148, Height = 148, Stretch = Stretch.Uniform };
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

    public string SelectedSerial => (_deviceCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";

    public MainWindow()
    {
        Title = "OpenMeld";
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

        // Pre-initialize MediaCard & HandoffCard references before building tab pages
        _mediaPlayPauseBtn = MakeIconPillButton("⏯", "播放 / 暂停", () =>
        {
            if (string.IsNullOrEmpty(SelectedSerial)) return;
            string action = _mediaIsPlaying ? "pause" : "play";
            _mediaIsPlaying = !_mediaIsPlaying;
            _mediaPlayPauseBtn.Content = _mediaIsPlaying ? "⏸" : "▶";
            MeldClientController.Instance.SendControl(SelectedSerial, new { type = "media_control_command", action });
        });
        _mediaCard = BuildMediaCardControl();
        _handoffCard = BuildHandoffCardControl();
        _pinnedSectionCard = BuildPinnedAppsSectionControl();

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
        mainLayout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 3: PageHost

        // Row 0: Unified 40px Custom WindowChrome Header (zero redundant double OS titlebar!)
        var headerBar = new Border
        {
            Height = 40,
            Background = FluentTheme.HeaderBrush,
            BorderBrush = BorderSubtle,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(12, 0, 0, 0),
            Margin = new Thickness(0, 0, 0, 6)
        };
        var headerDock = new DockPanel();
        var quickIcons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        var phoneQuickBtn = MakeVectorHeaderButton(FluentIconKind.Phone, "打开手机主屏镜像 (Phone Screen)", OpenMainScreenForSelectedDevice);
        var camQuickBtn = MakeVectorHeaderButton(FluentIconKind.Camera, "打开手机高清摄像头监视器", () => OpenLiveCameraMonitor(frontFacing: false));
        _flyoutModeBtn = MakeVectorHeaderButton(FluentIconKind.FlyoutDock, "切换托盘悬浮窗 / 独立桌面窗口", () =>
        {
            if (_isFlyoutMode) PresentStandaloneWindow();
            else ToggleTrayFlyout(forceShowFlyout: true);
        });
        quickIcons.Children.Add(phoneQuickBtn);
        quickIcons.Children.Add(camQuickBtn);
        quickIcons.Children.Add(_flyoutModeBtn);

        var minCapBtn = new Button
        {
            Style = FluentTheme.TryGetStyle("FluentCaptionButton"),
            Width = 36,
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
            Width = 40,
            Height = 40,
            Content = FluentTheme.Icon(FluentIconKind.Close, 11.0, TextSecondary),
            ToolTip = "收起到系统托盘"
        };
        WindowChrome.SetIsHitTestVisibleInChrome(closeCapBtn, true);
        closeCapBtn.Click += (_, _) => Close();
        quickIcons.Children.Add(closeCapBtn);

        DockPanel.SetDock(quickIcons, Dock.Right);
        headerDock.Children.Add(quickIcons);

        var brandRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        var logoIcon = FluentTheme.Icon(FluentIconKind.AppLogo, 15.5, AccentBlue);
        logoIcon.Margin = new Thickness(0, 0, 7, 0);
        brandRow.Children.Add(logoIcon);
        brandRow.Children.Add(new TextBlock
        {
            Text = "OpenMeld",
            FontSize = 14.5,
            FontWeight = FontWeights.Bold,
            Foreground = TextPrimary,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        });
        brandRow.Children.Add(_statusDotText);
        headerDock.Children.Add(brandRow);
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

        // Row 2: DeviceSwitcher + Context-Sensitive Right Accessory
        var switcherBorder = new Border
        {
            Background = BgSurface,
            BorderBrush = BorderSubtle,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(8, 5, 8, 5),
            Margin = new Thickness(12, 0, 12, 6)
        };
        var switcherGrid = new Grid();
        switcherGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        switcherGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        switcherGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _deviceCombo.SelectionChanged += (_, _) =>
        {
            RenderDeviceCards();
            if (!string.IsNullOrEmpty(SelectedSerial) && _cachedApps.Count == 0)
            {
                RequestInstalledApps();
            }
        };
        Grid.SetColumn(_deviceCombo, 0);
        switcherGrid.Children.Add(_deviceCombo);

        var reconnectBtn = MakeVectorPillButton(FluentIconKind.Bolt, "连接或刷新当前设备", () => ConnectSelectedDevice(fetchApps: true));
        reconnectBtn.Margin = new Thickness(6, 0, 0, 0);
        Grid.SetColumn(reconnectBtn, 1);
        switcherGrid.Children.Add(reconnectBtn);

        _deviceRightAccessory.Margin = new Thickness(5, 0, 0, 0);
        Grid.SetColumn(_deviceRightAccessory, 2);
        switcherGrid.Children.Add(_deviceRightAccessory);

        switcherBorder.Child = switcherGrid;
        Grid.SetRow(switcherBorder, 2);
        mainLayout.Children.Add(switcherBorder);

        // Row 3: Active Tab Content Host
        _pageHost.Margin = new Thickness(12, 0, 12, 10);
        Grid.SetRow(_pageHost, 3);
        mainLayout.Children.Add(_pageHost);

        // Full-Window APK/XAPK Package Drop Overlay
        _packageDropOverlay = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(228, 13, 17, 26)),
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
                    new TextBlock { Text = "📦", FontSize = 42, HorizontalAlignment = HorizontalAlignment.Center },
                    new TextBlock
                    {
                        Text = "松开以打开安装包检查器",
                        FontSize = 15,
                        FontWeight = FontWeights.Bold,
                        Foreground = Brushes.White,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Margin = new Thickness(0, 8, 0, 4)
                    },
                    new TextBlock
                    {
                        Text = "支持 .apk / .apks / .apkm / .xapk 分包与 16 KB 页对齐检测",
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

        MeldClientController.Instance.LogAppended += line =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                _logBox.AppendText(line + Environment.NewLine);
                _logBox.ScrollToEnd();
            });
        };
        MeldClientController.Instance.ControlMessageReceived += OnDeviceControlMessage;
        MeldClientController.Instance.ConnectedDevicesChanged += () => Dispatcher.BeginInvoke(RenderDeviceCards);
        MeldClientController.Instance.UnboundWidgetFrameReceived += (ser, wid, w, h, png) =>
        {
            Dispatcher.BeginInvoke(() => new DesktopWidgetWindow(ser, wid, $"Widget #{wid}", png, w, h).Show());
        };
        MeldPreferences.Instance.Changed += () => Dispatcher.BeginInvoke(() =>
        {
            RenderAppsGrid();
            UpdateSwitcherAccessory();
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
            RefreshWirelessQrAndConnectCode();
            RefreshDevices(autoConnectFirstOnline: true);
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

        // Anchor right above bottom taskbar (or below top taskbar if taskbar is docked at top)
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
        if (_isFlyoutMode && IsVisible)
        {
            HideFlyout();
        }
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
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
            RenderDeviceCards();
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
                Padding = new Thickness(9, 3, 9, 3),
                Content = FluentTheme.IconLabel(
                    fusion ? FluentIconKind.WindowFusion : FluentIconKind.Phone,
                    fusion ? "融合窗" : "主屏开",
                    12.5,
                    Brushes.White,
                    4.5,
                    11.5),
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

        // Top Search & Filter Bar
        var searchStack = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        var searchGrid = new Grid();
        searchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        searchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _appSearchBox.Foreground = TextPrimary;
        _appSearchBox.CaretBrush = Brushes.White;
        _appSearchBox.ToolTip = "搜索应用，或直接输入网址、手机号、文字一键发送到手机";
        _appSearchBox.TextChanged += (_, _) => RenderAppsGrid();
        var searchContainer = FluentTheme.CreateSearchInputBox(_appSearchBox, "搜索应用、网址或手机号...");
        Grid.SetColumn(searchContainer, 0);
        searchGrid.Children.Add(searchContainer);

        var rightTools = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(7, 0, 0, 0) };
        _showSystemAppsCheck.Checked += (_, _) => RenderAppsGrid();
        _showSystemAppsCheck.Unchecked += (_, _) => RenderAppsGrid();
        rightTools.Children.Add(_showSystemAppsCheck);
        var refreshBtn = MakeVectorPillButton(FluentIconKind.Refresh, "刷新应用列表与高清图标", RequestInstalledApps);
        refreshBtn.Margin = new Thickness(5, 0, 0, 0);
        rightTools.Children.Add(refreshBtn);
        Grid.SetColumn(rightTools, 1);
        searchGrid.Children.Add(rightTools);

        searchStack.Children.Add(searchGrid);
        searchStack.Children.Add(_smartOpenContentPanel);
        searchStack.Children.Add(_handoffCard);
        DockPanel.SetDock(searchStack, Dock.Top);
        dock.Children.Add(searchStack);

        var bodyStack = new StackPanel();
        bodyStack.Children.Add(_pinnedSectionCard);
        bodyStack.Children.Add(_allAppsGrid);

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
            Content = "✕",
            Foreground = TextSecondary,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(5, 2, 5, 2),
            Cursor = Cursors.Hand
        };
        DockPanel.SetDock(closeBtn, Dock.Right);
        dock.Children.Add(closeBtn);

        var openBtn = MakeMiniTagButton("接力打开 ↗", "在电脑独立融合窗口继续使用", () =>
        {
            if (!string.IsNullOrEmpty(_currentHandoffPackage))
            {
                OpenAppInMeldWindow(_currentHandoffPackage, _currentHandoffLabel);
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
        stack.Children.Add(new TextBlock
        {
            Text = "📌 常用固定应用",
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = TextSecondary,
            Margin = new Thickness(4, 0, 0, 4)
        });
        stack.Children.Add(_pinnedAppsGrid);
        stack.Children.Add(new Separator { Background = BorderSubtle, Margin = new Thickness(2, 6, 2, 6) });
        return new Border
        {
            Visibility = Visibility.Collapsed,
            Child = stack
        };
    }

    private void RenderAppsGrid()
    {
        _smartOpenContentPanel.Children.Clear();
        _pinnedAppsGrid.Children.Clear();
        _allAppsGrid.Children.Clear();

        string query = _appSearchBox.Text.Trim();
        bool showSys = _showSystemAppsCheck.IsChecked == true;
        var pinnedSet = MeldPreferences.Instance.PinnedApps.ToHashSet(StringComparer.Ordinal);

        var sorted = _cachedApps
            .Where(a => a != null)
            .OrderBy(a => a?["is_system"]?.GetValue<bool>() ?? false)
            .ThenBy(a => a?["label"]?.GetValue<string>() ?? "")
            .ToList();

        int matchedCount = 0;
        foreach (var app in sorted)
        {
            bool isSys = app?["is_system"]?.GetValue<bool>() ?? false;
            string pkg = app?["package_name"]?.GetValue<string>() ?? "";
            string label = app?["label"]?.GetValue<string>() ?? pkg;
            if (string.IsNullOrEmpty(pkg)) continue;

            if (!showSys && isSys
                && !pkg.Contains("settings", StringComparison.OrdinalIgnoreCase)
                && !pkg.Contains("gallery", StringComparison.OrdinalIgnoreCase)
                && !pkg.Contains("vending", StringComparison.OrdinalIgnoreCase)
                && !pkg.Contains("files", StringComparison.OrdinalIgnoreCase)
                && !pkg.Contains("camera", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (string.IsNullOrEmpty(query) && pinnedSet.Contains(pkg))
            {
                _pinnedAppsGrid.Children.Add(CreateAppTile74Dip(app!, pkg, label, isPinned: true));
            }

            if (!string.IsNullOrEmpty(query)
                && !label.Contains(query, StringComparison.OrdinalIgnoreCase)
                && !pkg.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            matchedCount++;
            _allAppsGrid.Children.Add(CreateAppTile74Dip(app!, pkg, label, pinnedSet.Contains(pkg)));
        }

        _pinnedSectionCard.Visibility = _pinnedAppsGrid.Children.Count > 0 && string.IsNullOrEmpty(query)
            ? Visibility.Visible
            : Visibility.Collapsed;

        // Smart OpenContent action suggestions (URL / Phone Number / SMS / Text-to-Clipboard)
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
                            $"🌐 在手机打开网址：{planned.Uri}",
                            () => OpenSmartUriOnPhone(planned)));
                        break;
                    case OpenContentKind.PhoneNumber:
                        string dialDigits = planned.Uri.StartsWith("tel:", StringComparison.OrdinalIgnoreCase)
                            ? planned.Uri["tel:".Length..]
                            : query;
                        _smartOpenContentPanel.Children.Add(BuildSmartActionRow(
                            $"📞 在手机拨号：{dialDigits}",
                            () => DialNumberFromDesktop(dialDigits)));
                        break;
                    case OpenContentKind.TextMessage:
                        _smartOpenContentPanel.Children.Add(BuildSmartActionRow(
                            $"💬 在手机发送短信：{planned.Uri}",
                            () => OpenSmartUriOnPhone(planned)));
                        break;
                }
            }

            if (matchedCount == 0 || planned != null)
            {
                _smartOpenContentPanel.Children.Add(BuildSmartActionRow(
                    $"📋 发送文字到手机剪贴板：「{(query.Length > 22 ? query[..22] + "…" : query)}」",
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

    private FrameworkElement BuildSmartActionRow(string caption, Action onInvoke)
    {
        var btn = new Button
        {
            Content = caption,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Foreground = Brushes.White,
            Background = new SolidColorBrush(Color.FromArgb(65, 59, 130, 246)),
            BorderBrush = AccentBlue,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 6, 10, 6),
            Margin = new Thickness(0, 5, 0, 0),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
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

    private Button CreateAppTile74Dip(JsonNode app, string pkg, string label, bool isPinned)
    {
        string? iconB64 = app["icon_png_b64"]?.GetValue<string>();
        var bmpIcon = MeldClientController.Instance.GetOrDecodeAppIcon(pkg, iconB64);

        FrameworkElement iconElem;
        if (bmpIcon != null)
        {
            iconElem = new Border
            {
                Width = 40,
                Height = 40,
                CornerRadius = new CornerRadius(10),
                ClipToBounds = true,
                HorizontalAlignment = HorizontalAlignment.Center,
                Child = new Image { Source = bmpIcon, Width = 40, Height = 40, Stretch = Stretch.UniformToFill }
            };
        }
        else
        {
            iconElem = new Border
            {
                Width = 40,
                Height = 40,
                CornerRadius = new CornerRadius(10),
                Background = AccentBlue,
                HorizontalAlignment = HorizontalAlignment.Center,
                Child = new TextBlock
                {
                    Text = label.Length > 0 ? label[..1].ToUpperInvariant() : "A",
                    Foreground = Brushes.White,
                    FontWeight = FontWeights.Bold,
                    FontSize = 15,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
        }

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
            Foreground = TextPrimary,
            TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 72,
            Margin = new Thickness(0, 4, 0, 0)
        });

        var tileBtn = new Button
        {
            Style = FluentTheme.TryGetStyle("FluentTileButton"),
            Height = 76,
            Margin = new Thickness(2.5),
            ToolTip = $"{label}\n{pkg}",
            Content = tileStack
        };

        tileBtn.Click += (_, _) =>
        {
            if (MeldPreferences.Instance.FusionModeEnabled)
            {
                OpenAppInMeldWindow(pkg, label, bmpIcon);
            }
            else if (!string.IsNullOrEmpty(SelectedSerial))
            {
                MeldClientController.Instance.SendControl(SelectedSerial, new
                {
                    type = "launch_app",
                    package_name = pkg,
                    in_meld_window = false,
                    width = 0,
                    height = 0,
                    dpi = 0
                });
                OpenMainScreenForSelectedDevice();
            }
        };

        var ctx = new ContextMenu();
        var mFusion = new MenuItem { Header = "在独立融合窗口打开 (Fusion)" };
        mFusion.Click += (_, _) => OpenAppInMeldWindow(pkg, label, bmpIcon);

        var mNewSlot = new MenuItem { Header = "新建多开融合窗口槽位" };
        mNewSlot.Click += (_, _) => OpenAppInMeldWindow(pkg, label, bmpIcon, forceNewSlot: true);

        var mMain = new MenuItem { Header = "在手机物理主屏启动" };
        mMain.Click += (_, _) =>
        {
            if (!string.IsNullOrEmpty(SelectedSerial))
            {
                MeldClientController.Instance.SendControl(SelectedSerial, new { type = "launch_app", package_name = pkg, in_meld_window = false, width = 0, height = 0, dpi = 0 });
                OpenMainScreenForSelectedDevice();
            }
        };

        var mPin = new MenuItem { Header = isPinned ? "取消顶部固定" : "固定到顶部常用栏" };
        mPin.Click += (_, _) => MeldPreferences.Instance.TogglePinned(pkg);

        var mStartMenu = new MenuItem { Header = "同步应用快捷方式至 Windows 开始菜单" };
        mStartMenu.Click += (_, _) =>
        {
            if (!string.IsNullOrEmpty(SelectedSerial) && _cachedApps.Count > 0)
            {
                int n = MeldClientController.Instance.SyncStartMenuShortcuts(SelectedSerial, _cachedApps);
                MeldClientController.Instance.Log($"已同步 {n} 个开始菜单快捷方式");
            }
        };

        ctx.Items.Add(mFusion);
        ctx.Items.Add(mNewSlot);
        ctx.Items.Add(mMain);
        ctx.Items.Add(new Separator());
        ctx.Items.Add(mPin);
        ctx.Items.Add(mStartMenu);
        tileBtn.ContextMenu = ctx;

        return tileBtn;
    }

    // ==================== Tab 1: 通知 (MediaCard + Grouped Notifications + OTP Pill) ====================
    private FrameworkElement BuildNotificationsTabPage()
    {
        var stack = new StackPanel();
        stack.Children.Add(_mediaCard);
        stack.Children.Add(_emptyNotificationsHint);
        stack.Children.Add(_activeNotificationsPanel);
        stack.Children.Add(_silentNotificationsPanel);

        return new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = stack
        };
    }

    private Border BuildMediaCardControl()
    {
        var outer = new StackPanel();

        var topDock = new DockPanel();
        var controlsRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        controlsRow.Children.Add(MakeIconPillButton("⏮", "上一曲", () => SendMediaCommand("previous")));
        _mediaPlayPauseBtn.Margin = new Thickness(4, 0, 4, 0);
        controlsRow.Children.Add(_mediaPlayPauseBtn);
        controlsRow.Children.Add(MakeIconPillButton("⏭", "下一曲", () => SendMediaCommand("next")));
        DockPanel.SetDock(controlsRow, Dock.Right);
        topDock.Children.Add(controlsRow);

        var badge = new Border
        {
            Width = 36,
            Height = 36,
            CornerRadius = new CornerRadius(9),
            Background = new SolidColorBrush(Color.FromArgb(65, 59, 130, 246)),
            Margin = new Thickness(0, 0, 10, 0),
            Child = new TextBlock { Text = "🎵", FontSize = 17, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
        };
        DockPanel.SetDock(badge, Dock.Left);
        topDock.Children.Add(badge);

        var infoStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        infoStack.Children.Add(_mediaTitleText);
        infoStack.Children.Add(_mediaArtistText);
        topDock.Children.Add(infoStack);
        outer.Children.Add(topDock);

        // Android 13+ style accent wave indicator bar
        outer.Children.Add(new Border
        {
            Height = 3,
            CornerRadius = new CornerRadius(1.5),
            Margin = new Thickness(0, 8, 0, 0),
            Background = new LinearGradientBrush(Color.FromRgb(59, 130, 246), Color.FromRgb(168, 85, 247), 0.0)
        });

        return new Border
        {
            Background = BgCard,
            BorderBrush = AccentBlue,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(11, 9, 11, 9),
            Margin = new Thickness(0, 0, 0, 8),
            Visibility = Visibility.Collapsed,
            Child = outer
        };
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
            _activeNotificationsPanel.Children.Clear();
            _silentNotificationsPanel.Children.Clear();
            _notificationCardsByKey.Clear();
            _mediaCard.Visibility = Visibility.Collapsed;
            _emptyNotificationsHint.Visibility = Visibility.Visible;
            _clearAllConfirmArmedUntil = DateTimeOffset.MinValue;
            if (_clearAllNotifsBtn != null) _clearAllNotifsBtn.Content = "清空通知";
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

        // Media notification updates top MediaCard!
        bool isMedia = category == "media" || node["media_artist"] != null || (node["media_playing"]?.GetValue<bool>() ?? false);
        if (isMedia)
        {
            _mediaTitleText.Text = string.IsNullOrWhiteSpace(title) ? appName : title;
            string artist = node["media_artist"]?.GetValue<string>() ?? body;
            _mediaArtistText.Text = string.IsNullOrWhiteSpace(artist) ? appName : $"{artist} · {appName}";
            _mediaIsPlaying = node["media_playing"]?.GetValue<bool>() ?? true;
            _mediaPlayPauseBtn.Content = _mediaIsPlaying ? "⏸" : "▶";
            _mediaCard.Visibility = Visibility.Visible;
            _emptyNotificationsHint.Visibility = Visibility.Collapsed;
            return;
        }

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
        }

        var cardStack = new StackPanel();
        var headerDock = new DockPanel();
        var dismissBtn = new Button
        {
            Content = "✕",
            FontSize = 10.5,
            Foreground = TextSecondary,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(4, 0, 4, 0),
            Cursor = Cursors.Hand
        };
        DockPanel.SetDock(dismissBtn, Dock.Right);
        headerDock.Children.Add(dismissBtn);

        var bmpIcon = !string.IsNullOrEmpty(pkg) ? MeldClientController.Instance.GetOrDecodeAppIcon(pkg, iconB64) : null;
        if (bmpIcon != null)
        {
            var img = new Image { Source = bmpIcon, Width = 16, Height = 16, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(img, Dock.Left);
            headerDock.Children.Add(img);
        }

        headerDock.Children.Add(new TextBlock
        {
            Text = $"{appName} · {DateTime.Now:HH:mm}",
            FontSize = 11,
            Foreground = TextSecondary,
            TextTrimming = TextTrimming.CharacterEllipsis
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
        if (!string.IsNullOrEmpty(otp))
        {
            string capturedOtp = otp;
            var otpBtn = MakePrimaryButton($"📋 复制验证码 {capturedOtp}", () => VerificationCodeFeedbackWindow.ShowCopied(capturedOtp));
            otpBtn.FontSize = 11.5;
            otpBtn.Padding = new Thickness(10, 4, 10, 4);
            actionsWrap.Children.Add(otpBtn);
        }

        if (!string.IsNullOrEmpty(pkg))
        {
            var openBtn = MakeSubtleButton("融合窗打开", () => OpenAppInMeldWindow(pkg, appName, bmpIcon));
            openBtn.FontSize = 11.5;
            openBtn.Padding = new Thickness(9, 4, 9, 4);
            actionsWrap.Children.Add(openBtn);
        }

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
            Background = category == "silent" ? BgSurface : BgCard,
            BorderBrush = BorderSubtle,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(11, 9, 11, 9),
            Margin = new Thickness(0, 0, 0, 7),
            Child = cardStack
        };

        var targetPanel = category == "silent" ? _silentNotificationsPanel : _activeNotificationsPanel;
        dismissBtn.Click += (_, _) =>
        {
            targetPanel.Children.Remove(border);
            _notificationCardsByKey.Remove(key);
        };

        _notificationCardsByKey[key] = border;
        targetPanel.Children.Insert(0, border);
        _emptyNotificationsHint.Visibility = Visibility.Collapsed;

        while (targetPanel.Children.Count > 45)
        {
            targetPanel.Children.RemoveAt(targetPanel.Children.Count - 1);
        }
    }

    // ==================== Tab 2: 存储 (Explorer Locations + StorageRing Donut + SquarifiedTreemap) ====================
    private FrameworkElement BuildStorageTabPage()
    {
        var stack = new StackPanel();

        // Multi-entry Explorer Mount Cards (Camera DCIM, Internal SD Card, Downloads)
        var mountsCard = CreateCard(new Thickness(12, 10, 12, 10));
        mountsCard.Margin = new Thickness(0, 0, 0, 10);
        var mStack = new StackPanel();
        mStack.Children.Add(SectionTitle("📁 资源管理器原生云挂载"));

        mStack.Children.Add(BuildMountLocationTile("📷 相册与相机 (DCIM)", "浏览手机原图照片与视频缩略图", "DCIM"));
        mStack.Children.Add(BuildMountLocationTile("💾 内部存储 (SD Card)", "双向读写任意深度目录与文档", ""));
        mStack.Children.Add(BuildMountLocationTile("📥 下载目录 (Download)", "电脑拖入与手机下载文件汇总", "Download"));

        var refreshRow = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        refreshRow.Children.Add(MakePrimaryButton("📊 扫描存储环形图与大文件分布", () =>
        {
            if (string.IsNullOrEmpty(SelectedSerial)) return;
            _storageVisualHost.Children.Clear();
            _storageVisualHost.Children.Add(new TextBlock
            {
                Text = "⏳ 正在高速扫描手机存储分类与大文件树...",
                Foreground = TextSecondary,
                FontSize = 12,
                Margin = new Thickness(4, 12, 4, 12)
            });
            MeldClientController.Instance.SendControl(SelectedSerial, new
            {
                type = "storage_analyze_request",
                req_id = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                root_path = "/storage/emulated/0"
            });
        }));
        mStack.Children.Add(refreshRow);
        mountsCard.Child = mStack;
        stack.Children.Add(mountsCard);

        stack.Children.Add(_storageVisualHost);

        return new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = stack
        };
    }

    private Border BuildMountLocationTile(string title, string subtitle, string subFolder)
    {
        var dock = new DockPanel();
        var openBtn = MakeMiniTagButton("打开 ↗", "在 Windows 资源管理器打开并刷新目录缓存", () => OpenMountedSubfolder(subFolder));
        openBtn.Background = BgElevated;
        DockPanel.SetDock(openBtn, Dock.Right);
        dock.Children.Add(openBtn);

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
        _storageVisualHost.Children.Clear();
        ulong total = node["total_bytes"]?.GetValue<ulong>() ?? 1;
        ulong free = node["free_bytes"]?.GetValue<ulong>() ?? 0;
        ulong used = total > free ? total - free : 0;
        double usedRatio = Math.Clamp((double)used / Math.Max(1UL, total), 0.0, 1.0);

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
        if (cats.Count == 0 && used > 0)
        {
            cats.Add(("已用空间", used, StoragePalette[0]));
        }

        // 1. StorageRing Donut Chart Card
        var ringCard = CreateCard(new Thickness(12));
        ringCard.Margin = new Thickness(0, 0, 0, 10);
        var ringStack = new StackPanel();
        ringStack.Children.Add(SectionTitle("🍩 存储占用环形图 (StorageRing)"));

        var ringRow = new Grid { Margin = new Thickness(0, 4, 0, 6) };
        ringRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        ringRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var donut = BuildStorageDonutChart(cats, total, usedRatio);
        Grid.SetColumn(donut, 0);
        ringRow.Children.Add(donut);

        var legendStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
        legendStack.Children.Add(new TextBlock
        {
            Text = $"已用 {used / (1024.0 * 1024 * 1024):F1} / {total / (1024.0 * 1024 * 1024):F1} GB",
            FontSize = 12,
            FontWeight = FontWeights.Bold,
            Foreground = TextPrimary,
            Margin = new Thickness(0, 0, 0, 6)
        });
        foreach (var c in cats.Take(6))
        {
            var itemRow = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
            itemRow.Children.Add(new Border
            {
                Width = 9,
                Height = 9,
                CornerRadius = new CornerRadius(4.5),
                Background = new SolidColorBrush(c.Color),
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            itemRow.Children.Add(new TextBlock
            {
                Text = $"{c.Name} · {FormatBytes(c.Bytes)}",
                FontSize = 11,
                Foreground = TextSecondary,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            legendStack.Children.Add(itemRow);
        }
        Grid.SetColumn(legendStack, 1);
        ringRow.Children.Add(legendStack);
        ringStack.Children.Add(ringRow);
        ringCard.Child = ringStack;
        _storageVisualHost.Children.Add(ringCard);

        // 2. Squarified Treemap Visual Drill-Down Card
        var treemapInputs = new List<TreemapInput>();
        if (node["largest_files"] is JsonArray topFiles && topFiles.Count > 0)
        {
            int idx = 0;
            foreach (var f in topFiles.Take(16))
            {
                string fp = f?["path"]?.GetValue<string>() ?? "";
                ulong fb = f?["bytes"]?.GetValue<ulong>() ?? 0;
                if (fb == 0) continue;
                string name = Path.GetFileName(fp);
                if (string.IsNullOrEmpty(name)) name = fp;
                treemapInputs.Add(new TreemapInput(name, FormatBytes(fb), fb, StoragePalette[idx++ % StoragePalette.Length], fp));
            }
        }
        else
        {
            foreach (var c in cats)
            {
                treemapInputs.Add(new TreemapInput(c.Name, FormatBytes(c.Bytes), c.Bytes, c.Color));
            }
        }

        if (treemapInputs.Count > 0)
        {
            var mapCard = CreateCard(new Thickness(12));
            var mapStack = new StackPanel();
            mapStack.Children.Add(SectionTitle("空间矩形树图 (Squarified Treemap — 点击定位文件)"));

            const double mapW = 300.0;
            const double mapH = 192.0;
            var canvas = new Canvas
            {
                Width = mapW,
                Height = mapH,
                ClipToBounds = true,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 4, 0, 6)
            };

            foreach (var cell in SquarifiedTreemap.Layout(treemapInputs, mapW, mapH))
            {
                if (cell.Bounds.Width < 3 || cell.Bounds.Height < 3) continue;
                var tile = new Border
                {
                    Width = Math.Max(2, cell.Bounds.Width - 2),
                    Height = Math.Max(2, cell.Bounds.Height - 2),
                    CornerRadius = new CornerRadius(5),
                    Background = new SolidColorBrush(Color.FromArgb(205, cell.Item.Color.R, cell.Item.Color.G, cell.Item.Color.B)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(75, 255, 255, 255)),
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(4, 3, 4, 3),
                    ClipToBounds = true,
                    Cursor = !string.IsNullOrEmpty(cell.Item.TagPath) ? Cursors.Hand : Cursors.Arrow,
                    ToolTip = $"{cell.Item.Label}\n{cell.Item.Subtitle}\n{cell.Item.TagPath}"
                };

                if (cell.Bounds.Width >= 42 && cell.Bounds.Height >= 24)
                {
                    var lblStack = new StackPanel();
                    lblStack.Children.Add(new TextBlock
                    {
                        Text = cell.Item.Label,
                        FontSize = 10.5,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = Brushes.White,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    });
                    if (cell.Bounds.Height >= 38)
                    {
                        lblStack.Children.Add(new TextBlock
                        {
                            Text = cell.Item.Subtitle,
                            FontSize = 9.5,
                            Foreground = new SolidColorBrush(Color.FromArgb(210, 255, 255, 255))
                        });
                    }
                    tile.Child = lblStack;
                }

                string? remoteFilePath = cell.Item.TagPath;
                if (!string.IsNullOrEmpty(remoteFilePath))
                {
                    tile.MouseLeftButtonDown += (_, _) => RevealRemotePathInExplorer(remoteFilePath);
                }

                Canvas.SetLeft(tile, cell.Bounds.X + 1);
                Canvas.SetTop(tile, cell.Bounds.Y + 1);
                canvas.Children.Add(tile);
            }

            mapStack.Children.Add(canvas);
            mapCard.Child = mapStack;
            _storageVisualHost.Children.Add(mapCard);
        }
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

    private static Grid BuildStorageDonutChart(List<(string Name, ulong Bytes, Color Color)> categories, ulong totalBytes, double usedRatio)
    {
        const double size = 118.0;
        const double stroke = 14.0;
        const double radius = (size - stroke) / 2.0;
        Point center = new(size / 2.0, size / 2.0);

        var grid = new Grid { Width = size, Height = size };

        // Background track ring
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
            if (sweep < 1.5) continue;
            grid.Children.Add(CreateArcPath(center, radius, startDeg, sweep - 0.8, stroke, seg.Color));
            startDeg += sweep;
        }

        grid.Children.Add(new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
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

    private static string FormatBytes(ulong bytes)
    {
        if (bytes >= 1024UL * 1024 * 1024) return $"{bytes / (1024.0 * 1024 * 1024):F1} GB";
        if (bytes >= 1024UL * 1024) return $"{bytes / (1024.0 * 1024):F1} MB";
        return $"{bytes / 1024.0:F0} KB";
    }

    // ==================== Tab 3: 设备 (DeviceCard + Scannable Wireless ADB QR + ConnectCode) ====================
    private FrameworkElement BuildDevicesTabPage()
    {
        var stack = new StackPanel();

        var headerRow = new DockPanel { Margin = new Thickness(2, 0, 2, 6) };
        var refreshBtn = MakeMiniTagButton("🔄 扫描 USB / 无线设备", "扫描 ADB 已连接的设备", () => RefreshDevices(false));
        DockPanel.SetDock(refreshBtn, Dock.Right);
        headerRow.Children.Add(refreshBtn);
        headerRow.Children.Add(SectionTitle("📱 已发现与已连接设备"));
        stack.Children.Add(headerRow);

        stack.Children.Add(_deviceCardsPanel);

        // WifiConnectionCard (Scannable QR + 6-digit Wireless ADB Pairing)
        var wifiCard = CreateCard(new Thickness(12));
        wifiCard.Margin = new Thickness(0, 4, 0, 10);
        var wifiStack = new StackPanel();
        wifiStack.Children.Add(SectionTitle("📡 无线调试扫码与配对 (WifiConnectionCard)"));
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
        var regenQrBtn = MakeSubtleButton("🔄 刷新配对二维码", RefreshWirelessQrAndConnectCode);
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

        wifiStack.Children.Add(MakePrimaryButton("🔗 执行 6 位码无线配对", () =>
        {
            var res = MeldClientController.Instance.PairWirelessAdb(pairIpBox.Text.Trim(), pairCodeBox.Text.Trim());
            MeldClientController.Instance.Log($"无线配对结果: {res}");
            RefreshDevices(false);
        }));
        wifiCard.Child = wifiStack;
        stack.Children.Add(wifiCard);

        // RemoteConnectionCard (12-char ConnectCode + LAN/Tailscale TCP P2P)
        var remoteCard = CreateCard(new Thickness(12));
        var remStack = new StackPanel();
        remStack.Children.Add(SectionTitle("🌍 远程连接码与 P2P 直连 (RemoteConnectionCard)"));

        var codeDock = new DockPanel { Margin = new Thickness(0, 2, 0, 8) };
        var copyCodeBtn = MakeMiniTagButton("📋 复制连接码", "复制 12 位本机校验连接码", () =>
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
        remStack.Children.Add(MakePrimaryButton("⚡ 建立局域网 / Tailscale 点对点直连", () =>
        {
            string ep = remoteBox.Text.Trim();
            var res = MeldClientController.Instance.ConnectWirelessOrP2p(ep, ep);
            if (res?["ok"]?.GetValue<bool>() == true) RequestInstalledApps();
        }));

        remoteCard.Child = remStack;
        stack.Children.Add(remoteCard);

        return new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = stack
        };
    }

    private void RefreshWirelessQrAndConnectCode()
    {
        var qrRes = MeldClientController.Instance.GenerateWirelessAdbQr();
        string qrPayload = qrRes?["data"]?["qr_payload"]?.GetValue<string>()
                           ?? "WIFI:T:ADB;S:studio-openmeld;P:openmeld2026;;";
        string ssid = qrRes?["data"]?["ssid"]?.GetValue<string>() ?? "studio-openmeld";
        string pwd = qrRes?["data"]?["password"]?.GetValue<string>() ?? "openmeld2026";
        _wifiQrImage.Source = QrCodeBitmapGenerator.Render(qrPayload, scale: 4, quietZone: 2);
        _wifiQrPayloadLabel.Text = $"SSID: {ssid}\n密钥: {pwd}\n{qrPayload}";

        var codeRes = MeldClientController.Instance.GenerateConnectCode(1);
        string connectCode = codeRes?["data"]?["formatted"]?.GetValue<string>()
                             ?? codeRes?["data"]?["normalized"]?.GetValue<string>()
                             ?? codeRes?["data"]?["connect_code"]?.GetValue<string>()
                             ?? codeRes?["data"]?["code"]?.GetValue<string>()
                             ?? "OM26-ABCD-9X7K";
        _connectCodeLabel.Text = connectCode.Trim('"');
    }

    private void RenderDeviceCards()
    {
        _deviceCardsPanel.Children.Clear();
        var adbArr = MeldClientController.Instance.ListAdbDevices()?["data"]?.AsArray();
        var seenSerials = new HashSet<string>(StringComparer.Ordinal);

        void AppendCard(string serial, string rawModel, string state, string transport, ConnectedDeviceInfo? liveInfo)
        {
            if (string.IsNullOrEmpty(serial) || !seenSerials.Add(serial)) return;
            string displayName = MeldPreferences.Instance.GetDeviceDisplayName(serial, liveInfo?.Model ?? rawModel);
            bool isConnected = liveInfo != null;

            var cardStack = new StackPanel();
            var topDock = new DockPanel();

            var routeBadge = new Border
            {
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(6, 2, 6, 2),
                Background = isConnected ? new SolidColorBrush(Color.FromArgb(55, 34, 197, 94)) : BgElevated,
                Child = new TextBlock
                {
                    Text = $"{transport.ToUpperInvariant()} · {(isConnected ? "已就绪" : state)}",
                    FontSize = 10,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = isConnected ? SuccessGreen : TextSecondary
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

            var editBtn = MakeIconPillButton("✏", "自定义设备备注名称", () =>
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
            editBtn.Margin = new Thickness(4, 0, 0, 0);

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

            string specs = liveInfo != null
                ? $"{MiddleEllipsize(serial, 18)} · Android {liveInfo.AndroidRelease} ({liveInfo.RomFlavor}) · {liveInfo.PhysicalWidth}×{liveInfo.PhysicalHeight} ({liveInfo.PhoneDensityDpi} dpi)"
                : $"{MiddleEllipsize(serial, 22)} · 状态: {state}";
            cardStack.Children.Add(new TextBlock
            {
                Text = specs,
                FontSize = 11,
                Foreground = TextSecondary,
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
                btnRow.Children.Add(MakeSubtleButton("连接设备", () =>
                {
                    SelectDeviceInCombo(serial);
                    ConnectSelectedDevice(true);
                }));
            }
            cardStack.Children.Add(btnRow);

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
                string tr = d?["transport_type"]?.GetValue<string>() ?? "usb";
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
                    new TextBlock { Text = "🔌 尚未检测到已连接手机", FontSize = 13, FontWeight = FontWeights.Bold, Foreground = TextPrimary },
                    new TextBlock
                    {
                        Text = "1. 在手机「设置 -> 关于手机」连续点击版本号 7 次开启开发者选项\n2. 开启「USB 调试」（小米机型请同时开启「USB 调试(安全设置)」）\n3. 插入数据线并在手机弹窗点击允许调试",
                        FontSize = 11.5,
                        Foreground = TextSecondary,
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(0, 6, 0, 0)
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

        // 1. Display & Window Settings
        var winCard = CreateCard(new Thickness(12));
        winCard.Margin = new Thickness(0, 0, 0, 9);
        var winStack = new StackPanel();
        winStack.Children.Add(SectionTitle("融合多窗与触控输入"));

        var fusionCheck = MakeSettingCheckBox("融合多窗模式 (点击应用独立成窗运行)", prefs.FusionModeEnabled, v => prefs.FusionModeEnabled = v);
        winStack.Children.Add(fusionCheck);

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
        var rcCombo = new ComboBox();
        rcCombo.Items.Add(new ComboBoxItem { Tag = 0, Content = "600ms 长按唤出菜单 (AndroMeld 默认)" });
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
        winCard.Child = winStack;
        stack.Children.Add(winCard);

        // 2. Calls, Audio & Continuity Settings
        var callCard = CreateCard(new Thickness(12));
        callCard.Margin = new Thickness(0, 0, 0, 9);
        var callStack = new StackPanel();
        callStack.Children.Add(SectionTitle("📞 16kHz 零蓝牙通话 · 音频与连续互通"));

        callStack.Children.Add(MakeSettingCheckBox("在电脑接打电话 (灵动岛弹窗 + 16kHz 双向语音)", prefs.PhoneCallsEnabled, v => prefs.PhoneCallsEnabled = v));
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
        callQuickRow.Children.Add(MakeSubtleButton("📂 通话录音目录", () =>
        {
            string dir = MeldClientController.Instance.DirectCalls.RecordingsDirectory;
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
        }));
        callQuickRow.Children.Add(MakeSubtleButton("🎧 可选蓝牙 HFP", async () =>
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
        tStack.Children.Add(SectionTitle("📷 摄像头 · Win+D 桌面小组件 · APK 安装器"));

        var toolBtns = new WrapPanel();
        toolBtns.Children.Add(MakePrimaryButton("后置高清镜头", () => OpenLiveCameraMonitor(false)));
        toolBtns.Children.Add(MakeSubtleButton("前置镜头", () => OpenLiveCameraMonitor(true)));
        toolBtns.Children.Add(MakeSubtleButton("检查 APK/XAPK...", () =>
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "Android Packages (*.apk;*.apks;*.apkm;*.xapk)|*.apk;*.apks;*.apkm;*.xapk|All Files (*.*)|*.*"
            };
            if (dlg.ShowDialog() == true) PackageWindow.Open(dlg.FileName, SelectedSerial);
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
        webRow.Children.Add(MakeSubtleButton("🌐 启动 Web 桌面网关", () =>
        {
            var res = MeldClientController.Instance.StartWebDesktop(27184);
            if (res?["ok"]?.GetValue<bool>() == true)
            {
                string code = res["data"]?["pairing_code"]?.GetValue<string>() ?? "";
                _webHostStatusText.Text = $"http://127.0.0.1:27184  |  授权码: {code}";
            }
        }));
        webRow.Children.Add(MakeSubtleButton("⏹ 停止网关", () =>
        {
            MeldClientController.Instance.StopWebDesktop();
            _webHostStatusText.Text = "Web 桌面网关已停止";
        }));
        tStack.Children.Add(webRow);
        tStack.Children.Add(_webHostStatusText);
        toolsCard.Child = tStack;
        stack.Children.Add(toolsCard);

        // 4. Android Use MCP Config & Diagnostics Log
        var mcpCard = CreateCard(new Thickness(12));
        var mcpStack = new StackPanel();
        mcpStack.Children.Add(SectionTitle("Android Use — AI 控机 MCP Server"));
        _mcpConfigBox.Background = BgCanvas;
        _mcpConfigBox.Foreground = TextSecondary;
        _mcpConfigBox.BorderBrush = BorderSubtle;
        mcpStack.Children.Add(_mcpConfigBox);
        var copyMcpBtn = MakePrimaryButton("📋 一键复制 MCP 配置 JSON", () =>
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

        return new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = stack
        };
    }

    // ==================== Device Connection, Window Launching & Control Events ====================
    public void RefreshDevices(bool autoConnectFirstOnline)
    {
        string prevSerial = SelectedSerial;
        _deviceCombo.Items.Clear();

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var live in MeldClientController.Instance.GetConnectedDevices())
        {
            seen.Add(live.Serial);
            string nick = MeldPreferences.Instance.GetDeviceDisplayName(live.Serial, live.Model);
            var item = new ComboBoxItem
            {
                Tag = live.Serial,
                Content = $"{nick} ({live.TransportType.ToUpperInvariant()})"
            };
            _deviceCombo.Items.Add(item);
            if (live.Serial == prevSerial || _deviceCombo.SelectedItem == null)
            {
                _deviceCombo.SelectedItem = item;
            }
        }

        var res = MeldClientController.Instance.ListAdbDevices();
        var arr = res?["data"]?.AsArray();
        if (arr != null)
        {
            foreach (var d in arr)
            {
                string serial = d?["serial"]?.GetValue<string>() ?? "";
                if (string.IsNullOrEmpty(serial) || !seen.Add(serial)) continue;
                string state = d?["state"]?.GetValue<string>() ?? "";
                string model = d?["model"]?.GetValue<string>() ?? serial;
                string transport = d?["transport_type"]?.GetValue<string>() ?? "usb";
                string nick = MeldPreferences.Instance.GetDeviceDisplayName(serial, model);
                var item = new ComboBoxItem
                {
                    Tag = serial,
                    Content = $"{nick} ({transport.ToUpperInvariant()} · {state})"
                };
                _deviceCombo.Items.Add(item);
                if (serial == prevSerial || (state == "device" && _deviceCombo.SelectedItem == null))
                {
                    _deviceCombo.SelectedItem = item;
                }
            }
        }

        RenderDeviceCards();

        if (autoConnectFirstOnline && !_autoConnectedOnce && !string.IsNullOrEmpty(SelectedSerial))
        {
            _autoConnectedOnce = true;
            ConnectSelectedDevice(fetchApps: true);
        }
    }

    private void SelectDeviceInCombo(string serial)
    {
        foreach (var obj in _deviceCombo.Items)
        {
            if (obj is ComboBoxItem ci && ci.Tag?.ToString() == serial)
            {
                _deviceCombo.SelectedItem = ci;
                return;
            }
        }
    }

    public async void ConnectSelectedDevice(bool fetchApps)
    {
        string serial = SelectedSerial;
        if (string.IsNullOrEmpty(serial))
        {
            RefreshDevices(false);
            serial = SelectedSerial;
        }
        if (string.IsNullOrEmpty(serial)) return;

        _statusDotText.Foreground = AccentBlue;
        _statusDotText.Text = "● 连接中...";
        var res = await Task.Run(() => MeldClientController.Instance.ConnectUsb(serial));
        if (res?["ok"]?.GetValue<bool>() == true)
        {
            _statusDotText.Foreground = SuccessGreen;
            _statusDotText.Text = "● 已连接";
            RefreshDevices(false);
            if (fetchApps) RequestInstalledApps();
        }
        else
        {
            _statusDotText.Foreground = Brushes.Salmon;
            _statusDotText.Text = "● 连接失败";
        }
    }

    public async Task AutoConnectAndOpenMeldAppAsync(string packageName)
    {
        if (string.IsNullOrEmpty(SelectedSerial))
        {
            RefreshDevices(false);
        }
        string serial = SelectedSerial;
        if (string.IsNullOrEmpty(serial)) return;
        if (!_autoConnectedOnce)
        {
            _autoConnectedOnce = true;
            await Task.Run(() => MeldClientController.Instance.ConnectUsb(serial));
        }
        else
        {
            await Task.Delay(1200);
        }
        OpenAppInMeldWindow(packageName, packageName);
    }

    public void OpenMainScreenForSelectedDevice()
    {
        string serial = SelectedSerial;
        if (string.IsNullOrEmpty(serial)) return;
        string displayName = MeldPreferences.Instance.GetDeviceDisplayName(serial, serial);
        var win = new AndroidStreamWindow(
            serial,
            0,
            isMeldVirtualApp: false,
            title: $"{displayName} — 手机主屏",
            autoRequestOpenOnLoaded: true);
        win.Show();
    }

    public void OpenAppInMeldWindow(string packageName, string label, ImageSource? appIcon = null, bool forceNewSlot = false)
    {
        string serial = SelectedSerial;
        if (string.IsNullOrEmpty(serial)) return;
        OpenAppInMeldWindowForDevice(serial, packageName, label, appIcon, forceNewSlot);
    }

    public void OpenAppInMeldWindowForDevice(string serial, string packageName, string label, ImageSource? appIcon = null, bool forceNewSlot = false)
    {
        if (string.IsNullOrEmpty(serial) || string.IsNullOrEmpty(packageName)) return;
        string resolvedLabel = ResolveFriendlyAppLabel(packageName, label);
        ImageSource? resolvedIcon = appIcon ?? ResolveCachedAppIcon(packageName);
        string devName = MeldPreferences.Instance.GetDeviceDisplayName(serial, serial);
        var win = new AndroidStreamWindow(
            serial,
            -1,
            isMeldVirtualApp: true,
            title: $"{resolvedLabel} — {devName}",
            packageName: packageName,
            appIcon: resolvedIcon,
            autoRequestOpenOnLoaded: true);
        win.Show();
    }

    private string ResolveFriendlyAppLabel(string packageName, string? fallback)
    {
        if (!string.IsNullOrWhiteSpace(fallback) && !string.Equals(fallback, packageName, StringComparison.OrdinalIgnoreCase))
        {
            return fallback;
        }
        foreach (var app in _cachedApps)
        {
            string? p = app?["package_name"]?.GetValue<string>();
            if (string.Equals(p, packageName, StringComparison.Ordinal))
            {
                string? l = app?["label"]?.GetValue<string>();
                if (!string.IsNullOrWhiteSpace(l)) return l;
            }
        }
        return string.IsNullOrWhiteSpace(fallback) ? packageName : fallback;
    }

    private ImageSource? ResolveCachedAppIcon(string packageName)
    {
        foreach (var app in _cachedApps)
        {
            string? p = app?["package_name"]?.GetValue<string>();
            if (string.Equals(p, packageName, StringComparison.Ordinal))
            {
                string? b64 = app?["icon_png_b64"]?.GetValue<string>();
                return MeldClientController.Instance.GetOrDecodeAppIcon(packageName, b64);
            }
        }
        return MeldClientController.Instance.GetOrDecodeAppIcon(packageName, null);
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

    private void RequestInstalledApps()
    {
        if (string.IsNullOrEmpty(SelectedSerial)) return;
        MeldClientController.Instance.SendControl(SelectedSerial, new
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
                    string model = node["model"]?.GetValue<string>() ?? serial;
                    string nick = MeldPreferences.Instance.GetDeviceDisplayName(serial, model);
                    _statusDotText.Foreground = SuccessGreen;
                    _statusDotText.Text = $"● {nick}";
                    RefreshDevices(false);
                    _ = MeldClientController.Instance.MountDeviceInExplorerAsync(serial, nick);
                    break;
                }
                case "list_apps_response":
                {
                    if (node["apps"] is JsonArray arr)
                    {
                        _cachedApps = JsonNode.Parse(arr.ToJsonString())!.AsArray();
                        RenderAppsGrid();
                    }
                    break;
                }
                case "foreground_app_changed":
                {
                    string pkg = node["package_name"]?.GetValue<string>() ?? "";
                    string lbl = node["label"]?.GetValue<string>() ?? pkg;
                    if (!string.IsNullOrEmpty(pkg)
                        && !pkg.Contains("launcher", StringComparison.OrdinalIgnoreCase)
                        && !pkg.Contains("systemui", StringComparison.OrdinalIgnoreCase)
                        && !pkg.Contains("openmeld.helper", StringComparison.OrdinalIgnoreCase))
                    {
                        _currentHandoffPackage = pkg;
                        _currentHandoffLabel = ResolveFriendlyAppLabel(pkg, lbl);
                        _handoffText.Text = $"手机正在使用：{_currentHandoffLabel}";
                        _handoffCard.Visibility = Visibility.Visible;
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
                        _notificationCardsByKey.Remove(key);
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
                    EnsureCallOverlay().UpdateCallState(serial, state, num, cname, muted, route, onHost, supported);
                    break;
                }
                case "storage_analyze_response":
                {
                    RenderStorageAnalysis(node);
                    break;
                }
                case "list_widgets_response":
                {
                    _widgetsWrapPanel.Children.Clear();
                    if (node["providers"] is JsonArray provs)
                    {
                        foreach (var p in provs)
                        {
                            string prov = p?["provider"]?.GetValue<string>() ?? "";
                            string label = p?["label"]?.GetValue<string>() ?? prov;
                            int mw = p?["min_width_dp"]?.GetValue<int>() ?? 240;
                            int mh = p?["min_height_dp"]?.GetValue<int>() ?? 140;
                            _widgetsWrapPanel.Children.Add(MakeSubtleButton($"➕ {label}", () =>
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

    // ==================== Package Drag-Drop & Clipboard Hook ====================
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
            var pkgFile = files.FirstOrDefault(f => Path.GetExtension(f).ToLowerInvariant() is ".apk" or ".apks" or ".apkm" or ".xapk");
            if (!string.IsNullOrEmpty(pkgFile))
            {
                PackageWindow.Open(pkgFile, SelectedSerial);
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

        // Disable maximize box to preserve compact utility panel geometry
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
            MeldClientController.Instance.PushDesktopClipboardToDevice(SelectedSerial, pasteNow: false);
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

    // ==================== Compact UI Component Factories ====================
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

    private static TextBlock SectionTitle(string text) => new()
    {
        Text = text,
        FontSize = 13,
        FontWeight = FontWeights.Bold,
        Foreground = TextPrimary,
        Margin = new Thickness(0, 0, 0, 6)
    };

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
            Width = 30,
            Height = 26,
            Padding = new Thickness(0),
            Content = FluentTheme.Icon(icon, 13.0, TextPrimary),
            ToolTip = tooltip,
            Margin = new Thickness(3, 0, 3, 0)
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

    private static Button MakeIconPillButton(string icon, string tooltip, Action onClick)
    {
        var b = new Button
        {
            Content = icon,
            ToolTip = tooltip,
            Foreground = TextPrimary,
            FontSize = 12,
            Padding = new Thickness(8, 4, 8, 4),
            Margin = new Thickness(3, 0, 0, 0)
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
