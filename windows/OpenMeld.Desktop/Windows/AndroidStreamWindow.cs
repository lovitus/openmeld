using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;
using OpenMeld.Desktop.Interop;
using OpenMeld.Desktop.Services;

namespace OpenMeld.Desktop.Windows;

/// <summary>
/// Fluent Android window supporting BOTH:
/// - FusionWindow mode (_isMeldVirtualApp):
///   Unified 36px custom WindowChrome header ([← 返回] capsule + [App Icon + App Title] + [Resolution pill]
///   + [PC Keyboard toggle] + [⋯ More] + [— □ ✕]), 100% edge-to-edge crisp app canvas below,
///   adaptive top-bar Luma tint (0.45 / 0.55 hysteresis), dark-mode sync (set_display_night_mode),
///   interactive Zoom Stepper (50%..150%), 3-scope Compatibility Resolution, In-Window App Switcher (AppListWindow),
///   Customizable NavigationShortcutsWindow, Game Controls Keymapper Overlay (WASD D-pad + custom tap markers),
///   ClipboardPopoverWindow, Relaunch Veil on VirtualDisplay app exit, DPI-locked resize stability (zero CONFIG_DENSITY relaunches),
///   and 8 Mbps low-latency H.264.
/// - PhoneScreenWindow mode (!_isMeldVirtualApp):
///   Adaptive Portrait (right 52px vertical vector rail) vs Landscape (bottom 48px horizontal vector rail:
///   Back, Home, Recents + tools) automatic rail morph on rotation, calling om_surface_hold_presentation
///   during the 520ms RotationFrost + smooth center-preserving window resize, physical phone rounded-corner
///   stage mask (corner_radius_px from DeviceHello), toggleable 310 DIP left McpConsolePanel ("Android Use"),
///   two-column ClipboardPopoverWindow, Multi-Window Peel button, and OLED physical Screen-Off.
/// </summary>
public enum FusionCloseDisposition
{
    RemoveTaskDefault,
    MinimizeKeepState
}

public sealed class AndroidStreamWindow : Window
{
    private const double FusionHeaderHeightDip = 36.0;
    private const double PhoneHeaderHeightDip = 34.0;
    private const double PhonePortraitRailWidthDip = 52.0;
    private const double PhoneLandscapeRailHeightDip = 48.0;

    private static int _fusionSlotCounter;

    private readonly string _serial;
    private int _displayId;
    private readonly bool _isMeldVirtualApp;
    private string? _packageName;
    private int _userId;
    private string _friendlyAppLabel;
    private ImageSource? _appIcon;
    private readonly int _fusionSlot;
    private readonly bool _autoRequestOpenOnLoaded;
    private readonly Window? _placeBesideWindow;
    private bool _streamOpenSent;

    private int _remoteWidth = 960;
    private int _remoteHeight = 2080;
    private double _aspect = PhoneScreenSizing.FallbackPortraitAspect;
    private bool _landscape;
    private bool _hasReceivedFirstFrame;
    private int _firstVideoPacketDismissed;
    private bool _displayOpenedAcked;
    private bool _sessionDisconnectedNeedsReopen;
    private int _launchWatchdogStage;
    private readonly DispatcherTimer _launchWatchdogTimer;
    private bool _programmaticSizing;
    private bool _userInteractiveResizing;

    // FusionWindow state
    private const int LiveResizeThrottleMs = 85;
    private const int InteractiveResizeThrottleMs = 160;
    private const int FusionSessionMaxSize = 2400;
    private const int FusionBitrateBps = 8_000_000;
    private const int MainDisplayBitrateBps = 10_000_000;

    private double _zoom = 1.0;
    private int _lockedFusionSessionDpi;
    private bool _darkModeSyncEnabled = true;
    private bool _appConfirmedOnVirtualDisplay;
    private FusionCloseDisposition _fusionCloseDisposition = FusionCloseDisposition.RemoveTaskDefault;
    private readonly FusionLaunchRecovery _launchRecovery = new();
    private MirrorViewport? _pendingResizeTarget;
    private (MirrorViewport Viewport, bool PinsDensity)? _lastSentFusionViewport;
    private DateTimeOffset _lastLiveResizeSentAt = DateTimeOffset.MinValue;
    private readonly DispatcherTimer _resizeThrottleTimer;
    private readonly DispatcherTimer _zoomCommitTimer;
    private readonly DispatcherTimer _resizeBadgeSettleTimer;

    // PhoneScreenWindow rotation hold, animation & MCP drawer state
    private readonly DispatcherTimer _presentationHoldReleaseTimer;
    private readonly DispatcherTimer _smoothResizeAnimTimer;
    private Rect _animStartBounds;
    private Rect _animTargetBounds;
    private DateTimeOffset _animStartedAt;
    private bool _mcpDrawerOpen;
    private McpConsolePanel? _mcpConsolePanel;

    // PhoneScreenWindow physical OLED power state & audio state (Mandatory 2% initial safe volume)
    private bool _phoneDisplayPowerOff;
    private bool _audioForwardingActive;
    private float _audioVolume = 0.02f;

    // Game Controls Keymapper state
    private GameControlsProfile _gameProfile = new();
    private readonly HashSet<Key> _heldWasdKeys = new();
    private bool _wasdTouchDown;
    private readonly Dictionary<Key, byte> _activeTapKeySlots = new();

    // IME caret, keyguard, physical handoff & bridge state
    private const string LockscreenBouncerSecureCaption = "已唤起锁屏密码盘（系统防截屏）· 请直接键盘输入密码并按回车";
    private const string LockscreenBouncerReadyHud = "密码盘已就绪：请直接用键盘输入锁屏密码并按回车";
    private const string PhoneScreenUnlockedHud = "手机主屏已解锁";
    private const string FusionSecureWindowCaption = "隐私保护界面 (FLAG_SECURE) · 可在顶部菜单切换至物理屏幕";
    private const string PhysicalHandoffActiveCaption = "已切换至设备物理屏幕操作 · 完成后可在顶部菜单接回此窗口";

    private float _caretX;
    private float _caretY;
    private float _caretHeight = 24f;
    private bool _caretDarkAppearance = true;
    private bool _imeBridgeEnabled = true;
    private bool _deviceKeyguardLocked;
    private bool _deviceKeyguardBouncerSecure;
    private bool _lastHostReportedSecure;
    private bool _handedOffToPhysicalDisplay;
    private bool _isLocalImeComposing;
    private DateTime _lastLocalImeActivityUtc = DateTime.MinValue;

    // Coalesced frame_ack flow control (0 timer ticks/sec when screen is static!)
    private ulong _cumulativeVideoBytes;
    private ulong _lastAckedVideoBytes;
    private int _frameAckArmed;
    private readonly DispatcherTimer _frameAckTimer;

    // Fullscreen state (F11)
    private bool _isFullScreen;
    private WindowState _preFullScreenState;
    private Rect _preFullScreenBounds;

    // Adaptive luma state
    private bool _lightAppHeaderDetected;

    private readonly Border _outerChromeBorder;
    private readonly Border _headerBar;
    private readonly Border _headerIconHost;
    private readonly TextBlock _titleTextBlock;
    private readonly Border _compatIssueBanner;
    private readonly TextBlock _compatIssueText;
    private readonly Border _dragOutBanner;
    private readonly TextBlock _dragOutText;
    private readonly TextBlock _resBadgeText;
    private readonly Grid? _phoneWorkspaceGrid;
    private readonly Border? _phoneBezelFrame;
    private Border? _phoneRailHost;
    private readonly StreamHostControl _streamHost;
    private StreamStageOverlayWindow? _stageOverlay;
    private List<string> _stagedDragOutLocalFiles = new();

    private byte[]? _cachedSpsPps;
    private FileStream? _recordingStream;
    private volatile bool _isRecording;
    private readonly object _recLock = new();

    private readonly Button _maxRestoreCaptionBtn;
    private Button? _imeCapsuleBtn;
    private Button? _moreMenuBtn;
    private Button? _railPinBtn;
    private Button? _railPowerBtn;
    private Button? _railLockBtn;
    private Button? _railPeelBtn;
    private Button? _railClipboardBtn;
    private Button? _railMcpBtn;
    private Button? _railAudioBtn;
    private Button? _railMoreBtn;

    public int UserId => _userId;
    public string AppKey => WorkProfileAppIdentity.FusionAppKey(_serial, _packageName, _userId);

    public AndroidStreamWindow(
        string serial,
        int initialDisplayId,
        bool isMeldVirtualApp,
        string title,
        string? packageName = null,
        ImageSource? appIcon = null,
        int? explicitSlot = null,
        bool autoRequestOpenOnLoaded = false,
        Window? placeBesideWindow = null,
        int userId = 0)
    {
        _serial = serial;
        _displayId = initialDisplayId;
        _isMeldVirtualApp = isMeldVirtualApp;
        _packageName = packageName;
        _userId = Math.Max(0, userId);
        _friendlyAppLabel = ExtractFriendlyAppTitle(title, packageName);
        _appIcon = appIcon;
        _autoRequestOpenOnLoaded = autoRequestOpenOnLoaded;
        _placeBesideWindow = placeBesideWindow;

        int nextSlot = isMeldVirtualApp
            ? (explicitSlot ?? (((Interlocked.Increment(ref _fusionSlotCounter) - 1) % 8) + 1))
            : 1;
        _fusionSlot = Math.Max(1, nextSlot);

        Title = title;
        Icon = appIcon ?? FluentTheme.BrandAppIconImageSource;

        WindowStyle = WindowStyle.SingleBorderWindow;
        ResizeMode = ResizeMode.CanResize;
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = isMeldVirtualApp ? FusionHeaderHeightDip : PhoneHeaderHeightDip,
            CornerRadius = new CornerRadius(10),
            GlassFrameThickness = new Thickness(1),
            ResizeBorderThickness = new Thickness(8),
            UseAeroCaptionButtons = false
        });

        if (_isMeldVirtualApp)
        {
            _zoom = MeldPreferences.Instance.GetFusionZoom(AppKey);
            _gameProfile = MeldPreferences.Instance.GetGameControlsProfile(AppKey);
            var savedSize = MeldPreferences.Instance.GetFusionSize(AppKey) ?? (360.0, 740.0);
            double minDip = 288.0 * _zoom;
            Width = Math.Round(Math.Max(savedSize.Width, minDip) + 2.0);
            Height = Math.Round(Math.Max(savedSize.Height, minDip) + FusionHeaderHeightDip + 2.0);
            MinWidth = minDip + 2.0;
            MinHeight = minDip + FusionHeaderHeightDip + 2.0;
            WindowStartupLocation = WindowStartupLocation.Manual;
        }
        else
        {
            var devInfo = MeldClientController.Instance.GetDeviceInfo(_serial);
            if (devInfo != null && devInfo.PhysicalWidth > 0 && devInfo.PhysicalHeight > 0)
            {
                _remoteWidth = devInfo.PhysicalWidth;
                _remoteHeight = devInfo.PhysicalHeight;
                _landscape = _remoteWidth > _remoteHeight;
                _aspect = (double)_remoteWidth / _remoteHeight;
            }
            double initVideoH = MeldPreferences.Instance.GetPhoneVideoHeight(_serial, _landscape)
                ?? PhoneScreenSizing.DefaultVideoHeight(_landscape);
            var (cw, ch) = GetDefaultPhoneChromeDip(_landscape, mcpOpen: false);
            var (initW, initH) = PhoneScreenSizing.ContentSize(initVideoH, _aspect, cw, ch);
            Width = Math.Round(initW);
            Height = Math.Round(initH);
            MinWidth = 280;
            MinHeight = 320;
            WindowStartupLocation = WindowStartupLocation.Manual;
        }

        AllowDrop = true;
        Background = FluentTheme.CanvasBrush;
        Foreground = FluentTheme.TextPrimaryBrush;

        var rootGrid = new Grid();
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 0: Unified 34/36px Header
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 1: Compatibility issue banner
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 2: Drag-out banner
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 3: Stage (+ Rail / MCP Drawer)

        // ==================== Row 0: Unified Fluent Titlebar ====================
        _headerBar = new Border
        {
            Height = _isMeldVirtualApp ? FusionHeaderHeightDip : PhoneHeaderHeightDip,
            Background = FluentTheme.HeaderBrush,
            BorderBrush = FluentTheme.BorderBrushSubtle,
            BorderThickness = new Thickness(0, 0, 0, 1)
        };

        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var leftHeaderStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 6, 0)
        };

        if (_isMeldVirtualApp)
        {
            var backCapsule = new Button
            {
                Style = FluentTheme.TryGetStyle("FluentCapsuleButton"),
                Content = FluentTheme.IconLabel(FluentIconKind.Back, "返回", 11.5, FluentTheme.TextPrimaryBrush, 3.5, 11.5),
                ToolTip = $"返回上一级 (快捷键: {NavigationShortcuts.Get(NavigationAction.Back).Label}，右键打开导航与快捷键菜单)",
                Focusable = false,
                Margin = new Thickness(0, 0, 8, 0)
            };
            WindowChrome.SetIsHitTestVisibleInChrome(backCapsule, true);
            backCapsule.Click += (_, _) => SendAndroidKey(4);
            backCapsule.MouseRightButtonUp += (_, args) =>
            {
                OpenQuickNavContextMenu(backCapsule);
                args.Handled = true;
            };
            leftHeaderStack.Children.Add(backCapsule);
        }

        _headerIconHost = new Border
        {
            Width = 18,
            Height = 18,
            CornerRadius = new CornerRadius(4.5),
            ClipToBounds = true,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 7, 0)
        };
        RefreshHeaderIconVisual();
        leftHeaderStack.Children.Add(_headerIconHost);

        Grid.SetColumn(leftHeaderStack, 0);
        headerGrid.Children.Add(leftHeaderStack);

        _titleTextBlock = new TextBlock
        {
            Text = title,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = FluentTheme.TextPrimaryBrush,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            IsHitTestVisible = false
        };
        Grid.SetColumn(_titleTextBlock, 1);
        headerGrid.Children.Add(_titleTextBlock);

        var rightHeaderStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        _resBadgeText = new TextBlock
        {
            Text = "连接中",
            FontSize = 10.5,
            Foreground = FluentTheme.TextSecondaryBrush,
            VerticalAlignment = VerticalAlignment.Center
        };

        if (_isMeldVirtualApp)
        {
            _imeCapsuleBtn = new Button
            {
                Style = FluentTheme.TryGetStyle("FluentCapsuleButton"),
                Width = 27,
                Padding = new Thickness(0),
                Content = FluentTheme.Icon(FluentIconKind.Keyboard, 13.0, FluentTheme.AccentBrush),
                ToolTip = "电脑输入法直通已开启（点击可切换为手机屏幕软键盘）",
                Focusable = false,
                Margin = new Thickness(0, 0, 4, 0)
            };
            WindowChrome.SetIsHitTestVisibleInChrome(_imeCapsuleBtn, true);
            _imeCapsuleBtn.Click += (_, _) => ToggleImeBridge();
            rightHeaderStack.Children.Add(_imeCapsuleBtn);

            _moreMenuBtn = new Button
            {
                Style = FluentTheme.TryGetStyle("FluentCapsuleButton"),
                Width = 28,
                Padding = new Thickness(0),
                Content = FluentTheme.Icon(FluentIconKind.MoreHorizontal, 14.0, FluentTheme.TextPrimaryBrush),
                ToolTip = "更多窗口控制（缩放、兼容分辨率、切换应用、导航快捷键、游戏键位映射、剪贴板、截图、录屏、音频、置顶、全屏、关闭窗口并最小化程序）",
                Focusable = false,
                Margin = new Thickness(0, 0, 4, 0)
            };
            WindowChrome.SetIsHitTestVisibleInChrome(_moreMenuBtn, true);
            _moreMenuBtn.Click += (_, _) => OpenMoreOptionsFlyout(_moreMenuBtn);
            rightHeaderStack.Children.Add(_moreMenuBtn);
        }

        // Native Fluent Caption Buttons
        var minBtn = new Button
        {
            Style = FluentTheme.TryGetStyle("FluentCaptionButton"),
            Width = 34,
            Height = _headerBar.Height,
            Content = FluentTheme.Icon(FluentIconKind.Minimize, 11.5, FluentTheme.TextSecondaryBrush),
            ToolTip = "最小化",
            Focusable = false
        };
        WindowChrome.SetIsHitTestVisibleInChrome(minBtn, true);
        minBtn.Click += (_, _) => WindowState = WindowState.Minimized;
        rightHeaderStack.Children.Add(minBtn);

        _maxRestoreCaptionBtn = new Button
        {
            Style = FluentTheme.TryGetStyle("FluentCaptionButton"),
            Width = 34,
            Height = _headerBar.Height,
            Content = FluentTheme.Icon(FluentIconKind.Maximize, 11.0, FluentTheme.TextSecondaryBrush),
            ToolTip = "最大化",
            Focusable = false
        };
        WindowChrome.SetIsHitTestVisibleInChrome(_maxRestoreCaptionBtn, true);
        _maxRestoreCaptionBtn.Click += (_, _) =>
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        rightHeaderStack.Children.Add(_maxRestoreCaptionBtn);

        var closeBtn = new Button
        {
            Style = FluentTheme.TryGetStyle("FluentCloseButton"),
            Width = 36,
            Height = _headerBar.Height,
            Content = FluentTheme.Icon(FluentIconKind.Close, 11.5, FluentTheme.TextSecondaryBrush),
            ToolTip = _isMeldVirtualApp
                ? "关闭并退出应用（可在 ⋯ 菜单选择「关闭窗口并最小化程序」）"
                : "关闭",
            Focusable = false
        };
        WindowChrome.SetIsHitTestVisibleInChrome(closeBtn, true);
        closeBtn.Click += (_, _) => Close();
        rightHeaderStack.Children.Add(closeBtn);

        Grid.SetColumn(rightHeaderStack, 2);
        headerGrid.Children.Add(rightHeaderStack);
        _headerBar.Child = headerGrid;
        Grid.SetRow(_headerBar, 0);
        rootGrid.Children.Add(_headerBar);

        // ==================== Row 1: Compatibility Issue Banner ====================
        _compatIssueText = new TextBlock
        {
            Foreground = Brushes.White,
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        var compatDock = new DockPanel();
        var dismissCompatBtn = new Button
        {
            Content = FluentTheme.Icon(FluentIconKind.Close, 10.5, Brushes.White),
            Focusable = false,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(6, 2, 6, 2)
        };
        DockPanel.SetDock(dismissCompatBtn, Dock.Right);
        compatDock.Children.Add(dismissCompatBtn);
        compatDock.Children.Add(_compatIssueText);
        _compatIssueBanner = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(180, 83, 9)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(251, 191, 36)),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(10, 5, 10, 5),
            Visibility = Visibility.Collapsed,
            Child = compatDock
        };
        dismissCompatBtn.Click += (_, _) =>
        {
            _compatIssueBanner.Visibility = Visibility.Collapsed;
            _streamHost?.FocusNativeSurface();
        };
        Grid.SetRow(_compatIssueBanner, 1);
        rootGrid.Children.Add(_compatIssueBanner);

        // ==================== Row 2: Drag-Out Chip ====================
        _dragOutText = new TextBlock
        {
            Text = "按住此处将手机文件直接拖出到桌面或文件夹",
            Foreground = Brushes.White,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(10, 5, 10, 5)
        };
        _dragOutBanner = new Border
        {
            Background = FluentTheme.AccentBrush,
            CornerRadius = new CornerRadius(7),
            Margin = new Thickness(8, 4, 8, 4),
            Child = _dragOutText,
            Visibility = Visibility.Collapsed,
            Cursor = Cursors.Hand
        };
        _dragOutBanner.MouseLeftButtonDown += OnDragOutBannerMouseDown;
        Grid.SetRow(_dragOutBanner, 2);
        rootGrid.Children.Add(_dragOutBanner);

        // ==================== Row 3: Direct Win32 + D3D11VA Surface (& Adaptive Rail / MCP Drawer) ====================
        _streamHost = new StreamHostControl();
        _streamHost.FastInputGenerated += (kind, action, pointers, x1, y1, x2, y2, sx, sy, kc, meta, timingUs) =>
        {
            if (kind == 0 && action == 0 && !_streamHost.IsNativeSurfaceFocused)
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Input, EnsureNativeSurfaceFocusIfInteractive);
            }
            if (!_isMeldVirtualApp && kind == 0 && action == 0 && MeldClientController.Instance.IsMcpActivelyRunning(_serial))
            {
                // Supervised user takeover: clicking PhoneScreen while AI MCP is actively running pauses MCP
                MeldClientController.Instance.SetMcpPaused(_serial, true, "检测到用户点击画面，已自动暂停 AI 控机");
            }
            if (_displayId >= 0)
            {
                MeldClientController.Instance.SendFastInputTimed(_serial, kind, _displayId, action, pointers, x1, y1, x2, y2, sx, sy, kc, meta, timingUs);
            }
        };
        _streamHost.ImeComposingChanged += OnLocalImeComposingChanged;
        _streamHost.ImeTextCommitted += OnLocalImeTextCommitted;
        _streamHost.PasteRequested += () =>
        {
            if (_displayId >= 0)
            {
                MeldClientController.Instance.PushDesktopClipboardToDevice(_serial, pasteNow: true, targetDisplayId: _displayId);
            }
        };
        _streamHost.SyncFrameNeeded += () =>
        {
            if (_displayId >= 0)
            {
                MeldClientController.Instance.SendControl(_serial, new { type = "request_sync_frame", display_id = _displayId });
            }
        };
        _streamHost.LumaUpdated += luma =>
        {
            Dispatcher.BeginInvoke(() => ApplyAdaptiveLumaTint(luma));
        };
        _streamHost.VideoResolutionChanged += (vw, vh) =>
        {
            Dispatcher.BeginInvoke(() => OnDecodedResolutionUpdated(vw, vh));
        };
        _streamHost.PhysicalClientSizeChanged += (_, _) =>
        {
            if (_isMeldVirtualApp && _displayId > 0 && !_programmaticSizing && WindowState != WindowState.Minimized)
            {
                ScheduleThrottledFusionResize();
            }
        };

        if (_isMeldVirtualApp)
        {
            Grid.SetRow(_streamHost, 3);
            rootGrid.Children.Add(_streamHost);
        }
        else
        {
            var initialTelemetry = MeldClientController.Instance.GetDeviceTelemetry(_serial);
            if (initialTelemetry.HasData)
            {
                _deviceKeyguardLocked = initialTelemetry.KeyguardLocked;
            }
            _phoneWorkspaceGrid = new Grid();
            _phoneBezelFrame = new Border
            {
                Background = Brushes.Black,
                BorderBrush = new SolidColorBrush(Color.FromArgb(44, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                ClipToBounds = true,
                Child = _streamHost
            };
            _mcpConsolePanel = new McpConsolePanel(_serial);
            _mcpConsolePanel.StepReplaySelected += step =>
            {
                EnsureStageOverlay();
                var vr = _streamHost.GetVideoRectDip();
                _stageOverlay?.SyncBoundsToHost(this, _streamHost, vr);
                _stageOverlay?.ShowMcpStepHighlight(vr, _remoteWidth, _remoteHeight, step);
            };
            RebuildPhoneScreenLayout();

            Grid.SetRow(_phoneWorkspaceGrid, 3);
            rootGrid.Children.Add(_phoneWorkspaceGrid);
        }

        _outerChromeBorder = new Border
        {
            Background = FluentTheme.CanvasBrush,
            BorderBrush = FluentTheme.BorderBrushSubtle,
            BorderThickness = new Thickness(1),
            Child = rootGrid
        };
        Content = _outerChromeBorder;

        // Timers
        _resizeThrottleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(LiveResizeThrottleMs) };
        _resizeThrottleTimer.Tick += (_, _) =>
        {
            _resizeThrottleTimer.Stop();
            RequestMeldDisplayResizeToMatchSurface();
        };

        _zoomCommitTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _zoomCommitTimer.Tick += (_, _) =>
        {
            _zoomCommitTimer.Stop();
            RequestMeldDisplayResizeToMatchSurface(force: true);
        };

        _resizeBadgeSettleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        _resizeBadgeSettleTimer.Tick += (_, _) =>
        {
            _resizeBadgeSettleTimer.Stop();
            _pendingResizeTarget = null;
            _stageOverlay?.HideResizeBadge();
        };

        _presentationHoldReleaseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(520) };
        _presentationHoldReleaseTimer.Tick += (_, _) =>
        {
            _presentationHoldReleaseTimer.Stop();
            _streamHost.HoldPresentation(false);
        };

        _smoothResizeAnimTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(15) };
        _smoothResizeAnimTimer.Tick += OnSmoothResizeAnimTick;

        // Note: Do NOT start _frameAckTimer or _launchWatchdogTimer here! _frameAckTimer arms on-demand when
        // OnRawVideoFrame receives packets, and _launchWatchdogTimer arms only while awaiting the first frame
        // and stops immediately once _hasReceivedFirstFrame becomes true (0.0000% steady-state idle CPU).
        _frameAckTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(45) };
        _frameAckTimer.Tick += (_, _) => FlushCoalescedFrameAck();

        _launchWatchdogTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.5) };
        _launchWatchdogTimer.Tick += OnLaunchWatchdogTick;

        SizeChanged += (_, _) =>
        {
            UpdatePhoneRoundedStageMask();
            SyncOverlayPosition();
            if (_programmaticSizing || !IsLoaded) return;
            if (_isMeldVirtualApp && _displayId > 0)
            {
                ScheduleThrottledFusionResize();
            }
        };
        LocationChanged += (_, _) => SyncOverlayPosition();
        StateChanged += (_, _) =>
        {
            UpdateMaximizedChromePadding();
            UpdatePhoneRoundedStageMask();
            SyncOverlayPosition();
            if (_isMeldVirtualApp && _displayId > 0 && !_programmaticSizing && WindowState != WindowState.Minimized)
            {
                ScheduleThrottledFusionResize();
            }
        };

        Loaded += (_, _) =>
        {
            MeldClientController.Instance.RegisterOpenMirrorWindow(this, _serial, _isMeldVirtualApp, _packageName, _userId);
            PlaceWindowInitially();
            UpdateLayout();
            UpdatePhoneRoundedStageMask();
            if (!_hasReceivedFirstFrame)
            {
                EnsureStageOverlay();
                _stageOverlay?.ShowLaunchingVeil(_friendlyAppLabel, _appIcon);
                SyncOverlayPosition();
            }
            ApplyGameControlsLiveMode();
            _streamHost.SetPcKeyboardMode(IsEffectivePcKeyboardImeActive);
            SendInitialOpenRequestIfNeeded();
            Dispatcher.BeginInvoke(DispatcherPriority.Input, EnsureNativeSurfaceFocusIfInteractive);
        };
        Activated += (_, _) =>
        {
            SyncOverlayPosition();
            EnsureNativeSurfaceFocusIfInteractive();
            Dispatcher.BeginInvoke(DispatcherPriority.Input, EnsureNativeSurfaceFocusIfInteractive);
        };
        Deactivated += (_, _) =>
        {
            _isLocalImeComposing = false;
            ReleaseAllHeldGameInputs();
        };
        PreviewTextInput += OnWindowFallbackTextInput;
        PreviewKeyDown += OnWindowPreviewKeyDown;
        PreviewKeyUp += OnWindowPreviewKeyUp;
        PreviewMouseDown += OnWindowPreviewMouseDown;
        PreviewDragOver += OnWindowPreviewDragOver;
        DragLeave += OnWindowDragLeave;
        Drop += OnFileDroppedIntoWindow;

        SourceInitialized += (_, _) =>
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            NativeMethods.om_window_apply_fluent_chrome(hwnd, 1);
            HwndSource.FromHwnd(hwnd)?.AddHook(TopWindowWndProc);
        };

        MeldPreferences.Instance.CompatibilityChanged += OnGlobalCompatibilityPreferenceChanged;
        MeldClientController.Instance.ControlMessageReceived += OnControlEvent;
        MeldClientController.Instance.KeyguardStateChanged += OnKeyguardStateChanged;
        MeldClientController.Instance.PhysicalHandoffStateChanged += OnPhysicalHandoffStateChanged;
        MeldClientController.Instance.FileTransferProgressChanged += OnFileTransferProgress;
        if (_displayId >= 0)
        {
            BindDisplayId(_displayId);
        }
    }

    public void PresentAndFocus()
    {
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Show();
        Activate();
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            NativeMethods.SetForegroundWindow(hwnd);
        }
        if (_isMeldVirtualApp && !_appConfirmedOnVirtualDisplay && !_launchRecovery.IsLaunchInFlight && _hasReceivedFirstFrame)
        {
            RelaunchCurrentFusionApp();
        }
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () => _streamHost.FocusNativeSurface());
    }

    private static string ExtractFriendlyAppTitle(string windowTitle, string? pkg)
    {
        if (!string.IsNullOrWhiteSpace(windowTitle))
        {
            int dash = windowTitle.IndexOf(" — ", StringComparison.Ordinal);
            if (dash > 0) return windowTitle[..dash].Trim();
            return windowTitle.Trim();
        }
        return pkg ?? "应用";
    }

    private void RefreshHeaderIconVisual()
    {
        if (_appIcon != null)
        {
            _headerIconHost.Child = new Image
            {
                Source = _appIcon,
                Width = 18,
                Height = 18,
                Stretch = Stretch.UniformToFill
            };
        }
        else
        {
            _headerIconHost.Child = FluentTheme.CreateBrandLogoElement(18.0);
        }
    }

    // ==================== Adaptive Portrait (Right Vertical) vs Landscape (Bottom Horizontal) Rail ====================
    private static (double ChromeW, double ChromeH) GetDefaultPhoneChromeDip(bool landscape, bool mcpOpen)
    {
        double mcpW = mcpOpen ? McpConsolePanel.DrawerWidthDip : 0.0;
        if (!landscape)
        {
            return (mcpW + PhonePortraitRailWidthDip + 12.0, PhoneHeaderHeightDip + 14.0);
        }
        return (mcpW + 16.0, PhoneHeaderHeightDip + PhoneLandscapeRailHeightDip + 14.0);
    }

    private void RebuildPhoneScreenLayout()
    {
        if (_phoneWorkspaceGrid == null || _phoneBezelFrame == null || _mcpConsolePanel == null) return;

        _phoneWorkspaceGrid.Children.Clear();
        _phoneWorkspaceGrid.RowDefinitions.Clear();
        _phoneWorkspaceGrid.ColumnDefinitions.Clear();

        double mcpW = (!_isFullScreen && _mcpDrawerOpen) ? McpConsolePanel.DrawerWidthDip : 0.0;
        _phoneWorkspaceGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(mcpW) });
        _phoneWorkspaceGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        if (_mcpDrawerOpen && !_isFullScreen)
        {
            Grid.SetColumn(_mcpConsolePanel, 0);
            Grid.SetRow(_mcpConsolePanel, 0);
            Grid.SetRowSpan(_mcpConsolePanel, 2);
            _phoneWorkspaceGrid.Children.Add(_mcpConsolePanel);
        }

        _phoneRailHost = BuildPhoneScreenRail(!_landscape);
        _phoneRailHost.Visibility = _isFullScreen ? Visibility.Collapsed : Visibility.Visible;

        if (!_landscape)
        {
            // Portrait: Right 52px Vertical Vector Rail
            _phoneWorkspaceGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(PhonePortraitRailWidthDip) });
            _phoneBezelFrame.Margin = new Thickness(6, 4, 2, 6);
            Grid.SetColumn(_phoneBezelFrame, 1);
            Grid.SetRow(_phoneBezelFrame, 0);
            _phoneWorkspaceGrid.Children.Add(_phoneBezelFrame);

            Grid.SetColumn(_phoneRailHost, 2);
            Grid.SetRow(_phoneRailHost, 0);
            _phoneWorkspaceGrid.Children.Add(_phoneRailHost);
        }
        else
        {
            // Landscape: Bottom 48px Horizontal Vector Rail (Back, Home, Recents left-to-right + tools)
            _phoneWorkspaceGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            _phoneWorkspaceGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(PhoneLandscapeRailHeightDip) });

            _phoneBezelFrame.Margin = new Thickness(6, 4, 6, 2);
            Grid.SetColumn(_phoneBezelFrame, 1);
            Grid.SetRow(_phoneBezelFrame, 0);
            _phoneWorkspaceGrid.Children.Add(_phoneBezelFrame);

            Grid.SetColumn(_phoneRailHost, 1);
            Grid.SetRow(_phoneRailHost, 1);
            _phoneWorkspaceGrid.Children.Add(_phoneRailHost);
        }

        RefreshRailActiveStates();
    }

    private Border BuildPhoneScreenRail(bool vertical)
    {
        _railPinBtn = CreateRailIconBtn(FluentIconKind.Pin, "窗口置顶", () =>
        {
            Topmost = !Topmost;
            RefreshRailActiveStates();
        });
        var initialPowerUi = ResolvePhysicalPowerButtonState(_phoneDisplayPowerOff);
        _railPowerBtn = CreateRailIconBtn(initialPowerUi.Icon, initialPowerUi.ToolTip, TogglePhonePhysicalDisplayPower);
        var initialLockUi = ResolveMainScreenLockButtonState(_deviceKeyguardLocked);
        _railLockBtn = CreateRailIconBtn(initialLockUi.Icon, initialLockUi.ToolTip, LockPhoneMainScreen);
        _railPeelBtn = CreateRailIconBtn(FluentIconKind.PeelWindow, "将当前手机前台应用剥离为独立融合窗口 (Multi-Window Peel)", PeelForegroundAppToFusionWindow);
        _railClipboardBtn = CreateRailIconBtn(FluentIconKind.Clipboard, "打开双端剪贴板面板（图文预览、一键互传、拖出图片）", () =>
        {
            if (_railClipboardBtn != null)
            {
                ClipboardPopoverWindow.ShowNear(this, _railClipboardBtn, _serial, _displayId, ShowSurfaceHud);
            }
        });
        _railMcpBtn = CreateRailIconBtn(FluentIconKind.BotMcp, "打开 / 收起 Android Use AI 监督控制台", ToggleMcpSupervisedDrawer);
        var rotateBtn = CreateRailIconBtn(FluentIconKind.Rotate, "一键横竖屏旋转", ToggleOrientation);
        var shotBtn = CreateRailIconBtn(FluentIconKind.Screenshot, "无损截图复制到剪贴板并保存", TakeScreenshot);
        _railAudioBtn = CreateRailIconBtn(FluentIconKind.VolumeOff, "电脑音频转发（默认 2% 最低安全音量）", () =>
        {
            SetWindowAudioForwarding(!_audioForwardingActive, _audioVolume);
        });
        _railMoreBtn = CreateRailIconBtn(FluentIconKind.MoreHorizontal, "更多选项（录屏、导航快捷键、输入法、全屏 F11）", () =>
        {
            if (_railMoreBtn != null) OpenMoreOptionsFlyout(_railMoreBtn);
        });

        var toolsPanel = new StackPanel
        {
            Orientation = vertical ? Orientation.Vertical : Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        foreach (var b in new[] { _railPinBtn, _railPowerBtn, _railLockBtn, _railPeelBtn, _railClipboardBtn, _railMcpBtn, rotateBtn, shotBtn, _railAudioBtn, _railMoreBtn })
        {
            toolsPanel.Children.Add(b);
        }

        var toolsPill = new Border
        {
            CornerRadius = new CornerRadius(12),
            Background = FluentTheme.SurfaceBrush,
            BorderBrush = FluentTheme.BorderBrushSubtle,
            BorderThickness = new Thickness(1),
            Padding = vertical ? new Thickness(3, 4, 3, 4) : new Thickness(5, 2, 5, 2),
            Child = toolsPanel
        };

        var navPanel = new StackPanel
        {
            Orientation = vertical ? Orientation.Vertical : Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        Button MakeNavBtn(FluentIconKind icon, NavigationAction action)
        {
            var btn = CreateRailIconBtn(
                icon,
                $"{NavigationShortcuts.ActionDisplayName(action)} ({NavigationShortcuts.Get(action).Label}，右键自定义快捷键)",
                () => SendAndroidKey(NavigationShortcuts.KeyCode(action)));
            btn.MouseRightButtonUp += (_, e) =>
            {
                OpenNavigationShortcutsDialog();
                e.Handled = true;
            };
            return btn;
        }

        if (vertical)
        {
            // Portrait vertical order: Recents, Home, Back (top-to-bottom)
            navPanel.Children.Add(MakeNavBtn(FluentIconKind.Recents, NavigationAction.Recents));
            navPanel.Children.Add(MakeNavBtn(FluentIconKind.Home, NavigationAction.Home));
            navPanel.Children.Add(MakeNavBtn(FluentIconKind.Back, NavigationAction.Back));
        }
        else
        {
            // Landscape horizontal order: Back, Home, Recents (left-to-right)
            navPanel.Children.Add(MakeNavBtn(FluentIconKind.Back, NavigationAction.Back));
            navPanel.Children.Add(MakeNavBtn(FluentIconKind.Home, NavigationAction.Home));
            navPanel.Children.Add(MakeNavBtn(FluentIconKind.Recents, NavigationAction.Recents));
        }

        var navPill = new Border
        {
            CornerRadius = new CornerRadius(12),
            Background = FluentTheme.SurfaceBrush,
            BorderBrush = FluentTheme.BorderBrushSubtle,
            BorderThickness = new Thickness(1),
            Padding = vertical ? new Thickness(3, 4, 3, 4) : new Thickness(5, 2, 5, 2),
            Child = navPanel
        };

        var railContainer = new Grid
        {
            Margin = vertical ? new Thickness(4, 4, 6, 6) : new Thickness(6, 3, 6, 5)
        };

        if (vertical)
        {
            railContainer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            railContainer.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            railContainer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(toolsPill, 0);
            navPill.VerticalAlignment = VerticalAlignment.Bottom;
            Grid.SetRow(navPill, 2);
            railContainer.Children.Add(toolsPill);
            railContainer.Children.Add(navPill);
        }
        else
        {
            railContainer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            railContainer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            railContainer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(navPill, 0);
            Grid.SetColumn(toolsPill, 2);
            railContainer.Children.Add(navPill);
            railContainer.Children.Add(toolsPill);
        }

        return new Border { Child = railContainer };
    }

    private Button CreateRailIconBtn(FluentIconKind icon, string tooltip, Action onClick)
    {
        var btn = new Button
        {
            Style = FluentTheme.TryGetStyle("FluentRailButton"),
            Width = 34,
            Height = 32,
            Content = FluentTheme.Icon(icon, 14.0, FluentTheme.TextPrimaryBrush),
            ToolTip = tooltip,
            Focusable = false,
            Margin = new Thickness(1)
        };
        btn.Click += (_, _) =>
        {
            onClick();
            _streamHost?.FocusNativeSurface();
        };
        return btn;
    }

    public static (FluentIconKind Icon, bool IsHighlighted, string ToolTip) ResolvePhysicalPowerButtonState(bool phoneDisplayPowerOff)
    {
        return phoneDisplayPowerOff
            ? (FluentIconKind.Moon, true, "当前：物理屏幕已黑屏防窥（点击重新点亮手机屏幕，关窗自动恢复）")
            : (FluentIconKind.Sun, false, "当前：手机物理屏幕保持亮屏（点击关闭物理屏幕省电防窥）");
    }

    public static (FluentIconKind Icon, bool IsHighlighted, string ToolTip) ResolveMainScreenLockButtonState(bool deviceKeyguardLocked)
    {
        return deviceKeyguardLocked
            ? (FluentIconKind.Lock, true, "当前：手机主屏幕已锁定（上滑并键盘输入密码可解锁）")
            : (FluentIconKind.Lock, false, "立即锁定手机物理主屏幕（不影响融合应用窗口继续使用）");
    }

    public static string? ResolveCloseDisplayMode(
        bool isMeldVirtualApp,
        int displayId,
        bool handedOffToPhysicalDisplay,
        FusionCloseDisposition disposition)
    {
        if (!isMeldVirtualApp || displayId <= 0)
        {
            return null;
        }
        if (handedOffToPhysicalDisplay)
        {
            return "keep_handoff";
        }
        if (disposition == FusionCloseDisposition.MinimizeKeepState)
        {
            return "minimize";
        }
        return "remove_task";
    }

    private void CloseAndMinimizeFusionApp()
    {
        if (!_isMeldVirtualApp)
        {
            Close();
            return;
        }
        _fusionCloseDisposition = FusionCloseDisposition.MinimizeKeepState;
        Close();
    }

    private void RefreshRailActiveStates()
    {
        if (_railPinBtn != null)
        {
            _railPinBtn.Content = FluentTheme.Icon(
                FluentIconKind.Pin, 14.0, Topmost ? FluentTheme.AccentBrush : FluentTheme.TextPrimaryBrush);
            _railPinBtn.Background = Topmost ? FluentTheme.AccentSoftBrush : Brushes.Transparent;
        }
        if (_railPowerBtn != null)
        {
            var powerUi = ResolvePhysicalPowerButtonState(_phoneDisplayPowerOff);
            _railPowerBtn.Content = FluentTheme.Icon(
                powerUi.Icon,
                14.0,
                powerUi.IsHighlighted ? FluentTheme.AccentBrush : FluentTheme.TextPrimaryBrush);
            _railPowerBtn.Background = powerUi.IsHighlighted ? FluentTheme.AccentSoftBrush : Brushes.Transparent;
            _railPowerBtn.ToolTip = powerUi.ToolTip;
        }
        if (_railLockBtn != null)
        {
            var lockUi = ResolveMainScreenLockButtonState(_deviceKeyguardLocked);
            _railLockBtn.Content = FluentTheme.Icon(
                lockUi.Icon,
                14.0,
                lockUi.IsHighlighted ? FluentTheme.AccentBrush : FluentTheme.TextPrimaryBrush);
            _railLockBtn.Background = lockUi.IsHighlighted ? FluentTheme.AccentSoftBrush : Brushes.Transparent;
            _railLockBtn.ToolTip = lockUi.ToolTip;
        }
        if (_railMcpBtn != null)
        {
            _railMcpBtn.Content = FluentTheme.Icon(
                FluentIconKind.BotMcp, 14.0, _mcpDrawerOpen ? FluentTheme.AccentBrush : FluentTheme.TextPrimaryBrush);
            _railMcpBtn.Background = _mcpDrawerOpen ? FluentTheme.AccentSoftBrush : Brushes.Transparent;
        }
        if (_railAudioBtn != null)
        {
            _railAudioBtn.Content = FluentTheme.Icon(
                _audioForwardingActive ? FluentIconKind.Volume : FluentIconKind.VolumeOff,
                14.0,
                _audioForwardingActive ? FluentTheme.SuccessBrush : FluentTheme.TextPrimaryBrush);
            _railAudioBtn.Background = _audioForwardingActive
                ? new SolidColorBrush(Color.FromArgb(46, 34, 197, 94))
                : Brushes.Transparent;
            _railAudioBtn.ToolTip = _audioForwardingActive
                ? $"音频转发已开启 ({(int)Math.Round(_audioVolume * 100)}%)"
                : "电脑音频转发（默认 2% 最低安全音量）";
        }
    }

    private void RefreshDynamicWindowIdentity()
    {
        string fallbackModel = MeldClientController.Instance.GetDeviceInfo(_serial)?.Model ?? _serial;
        string devName = MeldPreferences.Instance.GetDeviceDisplayName(_serial, fallbackModel);

        if (_isMeldVirtualApp && !string.IsNullOrEmpty(_packageName))
        {
            string resolvedProfName = "";
            foreach (var app in MeldClientController.Instance.GetCachedApps(_serial))
            {
                string? p = app?["package_name"]?.GetValue<string>();
                var (uid, isWork, profName) = WorkProfileAppIdentity.ReadFromJson(app);
                if (string.Equals(p, _packageName, StringComparison.Ordinal) && uid == _userId)
                {
                    if (isWork) resolvedProfName = profName;
                    string? lbl = app?["label"]?.GetValue<string>();
                    if (!string.IsNullOrWhiteSpace(lbl))
                    {
                        _friendlyAppLabel = lbl;
                    }
                    if (_appIcon == null)
                    {
                        string? b64 = app?["icon_png_b64"]?.GetValue<string>();
                        _appIcon = MeldClientController.Instance.GetOrDecodeAppIcon(_serial, _packageName, b64, _userId);
                        if (_appIcon != null)
                        {
                            Icon = _appIcon;
                            RefreshHeaderIconVisual();
                        }
                    }
                    break;
                }
            }
            string displayTitle = (_userId > 0 && !string.IsNullOrEmpty(resolvedProfName) && !_friendlyAppLabel.Contains(resolvedProfName, StringComparison.Ordinal))
                ? $"{_friendlyAppLabel} ({resolvedProfName})"
                : _friendlyAppLabel;
            Title = $"{displayTitle} — {devName}";
            _titleTextBlock.Text = Title;
        }
        else if (!_isMeldVirtualApp)
        {
            Title = $"{devName} — 手机主屏";
            _titleTextBlock.Text = Title;
        }
    }

    private void UpdatePhoneRoundedStageMask()
    {
        if (_isMeldVirtualApp || _phoneBezelFrame == null) return;
        if (_isFullScreen || WindowState == WindowState.Maximized)
        {
            _phoneBezelFrame.CornerRadius = new CornerRadius(0);
            _streamHost.ApplyRoundedCornerRegion(0);
            return;
        }

        int cornerPx = MeldClientController.Instance.GetDeviceInfo(_serial)?.CornerRadiusPx ?? 0;
        if (cornerPx <= 0)
        {
            _phoneBezelFrame.CornerRadius = new CornerRadius(8);
            _streamHost.ApplyRoundedCornerRegion(0);
            return;
        }

        double stageW = _streamHost.ActualWidth > 40 ? _streamHost.ActualWidth : 300;
        double stageH = _streamHost.ActualHeight > 40 ? _streamHost.ActualHeight : 600;
        double scaledDip = cornerPx * (stageW / Math.Max(1.0, _remoteWidth));
        double clampedDip = Math.Clamp(scaledDip, 6.0, Math.Min(stageW, stageH) * 0.12);

        _phoneBezelFrame.CornerRadius = new CornerRadius(clampedDip + 1.0);
        _streamHost.ApplyRoundedCornerRegion(clampedDip);
    }

    private void ToggleMcpSupervisedDrawer()
    {
        if (_isMeldVirtualApp) return;
        double preservedVideoH = _streamHost.ActualHeight > 180
            ? _streamHost.ActualHeight
            : (MeldPreferences.Instance.GetPhoneVideoHeight(_serial, _landscape) ?? PhoneScreenSizing.DefaultVideoHeight(_landscape));

        _mcpDrawerOpen = !_mcpDrawerOpen;
        RebuildPhoneScreenLayout();

        var (cw, ch) = GetDefaultPhoneChromeDip(_landscape, _mcpDrawerOpen);
        var (newW, newH) = PhoneScreenSizing.ContentSize(preservedVideoH, _aspect, cw, ch);

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        var workPx = NativeMethods.GetMonitorWorkAreaForWindow(hwnd);
        var dpi = VisualTreeHelper.GetDpi(this);
        double scale = dpi.DpiScaleX > 0.1 ? dpi.DpiScaleX : 1.0;
        Rect workDip = new(workPx.Left / scale, workPx.Top / scale, workPx.Width / scale, workPx.Height / scale);

        _programmaticSizing = true;
        try
        {
            double rightEdge = Left + ActualWidth;
            Width = Math.Round(newW);
            Height = Math.Round(newH);
            Left = Math.Clamp(Math.Round(rightEdge - Width), workDip.Left + 4, Math.Max(workDip.Left + 4, workDip.Right - Width - 4));
        }
        finally
        {
            _programmaticSizing = false;
        }
        SyncOverlayPosition();
    }

    private void PeelForegroundAppToFusionWindow()
    {
        var fg = MeldClientController.Instance.GetLatestForegroundApp(_serial);
        if (fg.HasValue
            && !string.IsNullOrWhiteSpace(fg.Value.PackageName)
            && !fg.Value.PackageName.Contains("launcher", StringComparison.OrdinalIgnoreCase)
            && !fg.Value.PackageName.Contains("systemui", StringComparison.OrdinalIgnoreCase)
            && !fg.Value.PackageName.Contains("openmeld.helper", StringComparison.OrdinalIgnoreCase))
        {
            MeldClientController.Instance.RequestOpenFusionApp(
                _serial,
                fg.Value.PackageName,
                fg.Value.Label,
                icon: null,
                besideWindow: this,
                userId: fg.Value.UserId);
            ShowSurfaceHud($"已剥离「{fg.Value.Label}」至独立融合窗口");
            return;
        }

        OpenInWindowAppSwitcher(defaultOpenNewWindow: true);
    }

    private void OpenInWindowAppSwitcher(bool defaultOpenNewWindow)
    {
        var dlg = new AppListWindow(_serial, defaultOpenNewWindow, (pkg, label, icon, openNew, uid) =>
        {
            if (openNew || !_isMeldVirtualApp)
            {
                MeldClientController.Instance.RequestOpenFusionApp(_serial, pkg, label, icon, besideWindow: this, userId: uid);
            }
            else
            {
                SwitchCurrentFusionApp(pkg, label, icon, uid);
            }
        })
        {
            Owner = this
        };
        dlg.ShowDialog();
        _streamHost.FocusNativeSurface();
    }

    private void SwitchCurrentFusionApp(string newPkg, string newLabel, ImageSource? newIcon, int newUserId = 0)
    {
        _packageName = newPkg;
        _userId = Math.Max(0, newUserId);
        _friendlyAppLabel = newLabel;
        _appIcon = newIcon;
        Icon = newIcon ?? FluentTheme.BrandAppIconImageSource;
        RefreshHeaderIconVisual();
        MeldClientController.Instance.UpdateOpenMirrorWindowPackage(this, _serial, newPkg, _userId);

        string fallbackModel = MeldClientController.Instance.GetDeviceInfo(_serial)?.Model ?? _serial;
        string devName = MeldPreferences.Instance.GetDeviceDisplayName(_serial, fallbackModel);
        Title = _userId > 0 ? $"{newLabel} (工作资料) — {devName}" : $"{newLabel} — {devName}";
        _titleTextBlock.Text = Title;
        RefreshDynamicWindowIdentity();

        _zoom = MeldPreferences.Instance.GetFusionZoom(AppKey);
        RefreshLockedFusionSessionDpi();
        _gameProfile = MeldPreferences.Instance.GetGameControlsProfile(AppKey);
        ApplyGameControlsLiveMode();
        _launchRecovery.ResetSession();
        _stageOverlay?.HideRelaunchVeil();

        OpenOrRebindFusionVirtualDisplay(newPkg, showLaunchingVeil: true);
    }

    private void OpenOrRebindFusionVirtualDisplay(string targetPkg, bool showLaunchingVeil)
    {
        if (string.IsNullOrEmpty(targetPkg)) return;
        bool wasHandedOffToPhysicalDisplay = _handedOffToPhysicalDisplay;
        _appConfirmedOnVirtualDisplay = false;
        _handedOffToPhysicalDisplay = false;
        _lastHostReportedSecure = false;
        RefreshEffectiveSecureOverlay();
        _sessionDisconnectedNeedsReopen = false;
        _compatIssueBanner.Visibility = Visibility.Collapsed;
        if (_displayId > 0)
        {
            int oldId = _displayId;
            _displayId = -1;
            string oldCloseMode = wasHandedOffToPhysicalDisplay ? "keep_handoff" : "remove_task";
            MeldClientController.Instance.DisplayClaims.Release(_serial, oldId, this);
            MeldClientController.Instance.UnregisterVideoSink(_serial, oldId);
            MeldClientController.Instance.SendControl(_serial, new { type = "close_display", display_id = oldId, close_mode = oldCloseMode });
        }

        _stageOverlay?.HideRelaunchVeil();
        if (showLaunchingVeil)
        {
            EnsureStageOverlay();
            _stageOverlay?.ShowLaunchingVeil(_friendlyAppLabel, _appIcon);
            SyncOverlayPosition();
        }

        ResetFirstFrameAndArmWatchdog();
        DispatchOpenDisplayCommand(targetPkg);
    }

    private void OpenNavigationShortcutsDialog()
    {
        var dlg = new NavigationShortcutsWindow { Owner = this };
        dlg.ShowDialog();
        if (!_isMeldVirtualApp) RebuildPhoneScreenLayout();
        _streamHost.FocusNativeSurface();
    }

    private void OpenQuickNavContextMenu(FrameworkElement anchor)
    {
        var menu = new ContextMenu();
        var mBack = new MenuItem { Header = "返回上一级", InputGestureText = NavigationShortcuts.Get(NavigationAction.Back).Label };
        mBack.Click += (_, _) => SendAndroidKey(4);
        var mHome = new MenuItem { Header = "回到桌面主页", InputGestureText = NavigationShortcuts.Get(NavigationAction.Home).Label };
        mHome.Click += (_, _) => SendAndroidKey(3);
        var mRecents = new MenuItem { Header = "多任务切换", InputGestureText = NavigationShortcuts.Get(NavigationAction.Recents).Label };
        mRecents.Click += (_, _) => SendAndroidKey(187);

        menu.Items.Add(mBack);
        menu.Items.Add(mHome);
        menu.Items.Add(mRecents);
        menu.Items.Add(new Separator());

        var mCustom = new MenuItem { Header = "自定义导航快捷键..." };
        mCustom.Click += (_, _) => OpenNavigationShortcutsDialog();
        menu.Items.Add(mCustom);

        menu.Closed += (_, _) => _streamHost.FocusNativeSurface();
        menu.PlacementTarget = anchor;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void OpenMoreOptionsFlyout(FrameworkElement anchor)
    {
        var menu = new ContextMenu();

        var mResRefresh = new MenuItem
        {
            Header = $"当前分辨率：{_resBadgeText.Text}（点击刷新画面）"
        };
        mResRefresh.Click += (_, _) =>
        {
            if (_displayId >= 0)
            {
                MeldClientController.Instance.SendControl(_serial, new { type = "request_sync_frame", display_id = _displayId });
                ShowSurfaceHud("已请求刷新高清关键帧");
            }
            _streamHost?.FocusNativeSurface();
        };
        menu.Items.Add(mResRefresh);
        menu.Items.Add(new Separator());

        if (_isMeldVirtualApp)
        {
            // Interactive inline Zoom Stepper (50% .. 150%)
            var zoomLabel = new TextBlock
            {
                Text = $"{(int)Math.Round(_zoom * 100)}%",
                FontSize = 12,
                FontWeight = FontWeights.Bold,
                Foreground = FluentTheme.TextPrimaryBrush,
                Width = 46,
                TextAlignment = TextAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            var btnMinus = new Button
            {
                Style = FluentTheme.TryGetStyle("FluentCapsuleButton"),
                Width = 26,
                Height = 22,
                Padding = new Thickness(0),
                Content = FluentTheme.Icon(FluentIconKind.Minus, 10.5, FluentTheme.TextPrimaryBrush),
                ToolTip = "缩小 10%"
            };
            var btnPlus = new Button
            {
                Style = FluentTheme.TryGetStyle("FluentCapsuleButton"),
                Width = 26,
                Height = 22,
                Padding = new Thickness(0),
                Content = FluentTheme.Icon(FluentIconKind.Plus, 10.5, FluentTheme.TextPrimaryBrush),
                ToolTip = "放大 10%"
            };
            var btnReset = new Button
            {
                Style = FluentTheme.TryGetStyle("FluentCapsuleButton"),
                Height = 22,
                Padding = new Thickness(7, 1, 7, 1),
                Margin = new Thickness(6, 0, 0, 0),
                Content = "重置",
                FontSize = 10.5
            };
            void SyncStepperUi()
            {
                zoomLabel.Text = $"{(int)Math.Round(_zoom * 100)}%";
                btnMinus.IsEnabled = _zoom > MirrorViewport.MinimumZoom + 0.01;
                btnPlus.IsEnabled = _zoom < MirrorViewport.MaximumZoom - 0.01;
            }
            btnMinus.Click += (_, e) => { SetFusionZoom(_zoom - MirrorViewport.ZoomStep); SyncStepperUi(); e.Handled = true; };
            btnPlus.Click += (_, e) => { SetFusionZoom(_zoom + MirrorViewport.ZoomStep); SyncStepperUi(); e.Handled = true; };
            btnReset.Click += (_, e) => { SetFusionZoom(1.0); SyncStepperUi(); e.Handled = true; };
            SyncStepperUi();

            var stepperDock = new DockPanel();
            var stepperBtns = new StackPanel { Orientation = Orientation.Horizontal };
            stepperBtns.Children.Add(btnMinus);
            stepperBtns.Children.Add(zoomLabel);
            stepperBtns.Children.Add(btnPlus);
            stepperBtns.Children.Add(btnReset);
            DockPanel.SetDock(stepperBtns, Dock.Right);
            stepperDock.Children.Add(stepperBtns);
            stepperDock.Children.Add(new TextBlock
            {
                Text = "界面缩放",
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 12, 0)
            });
            menu.Items.Add(new MenuItem { Header = stepperDock, StaysOpenOnClick = true });

            // 3-Scope Compatibility Resolution Submenu
            var compatSub = new MenuItem { Header = "兼容分辨率 (固定手机 392dp)" };
            var curScope = MeldPreferences.Instance.GetAppCompatibilityChoice(AppKey);
            void AddCompatChoice(string label, CompatibilityScope scope)
            {
                var item = new MenuItem
                {
                    Header = label,
                    IsCheckable = true,
                    IsChecked = curScope == scope
                };
                item.Click += (_, _) => MeldPreferences.Instance.SetAppCompatibilityChoice(AppKey, scope);
                compatSub.Items.Add(item);
            }
            AddCompatChoice("关闭（高清超采样自适应桌面布局）", CompatibilityScope.Off);
            AddCompatChoice("仅当前应用锁定手机原生 DPI", CompatibilityScope.CurrentApp);
            AddCompatChoice("全部应用默认启用兼容分辨率", CompatibilityScope.AllApps);
            menu.Items.Add(compatSub);

            var mDarkSync = new MenuItem
            {
                Header = "同步深色外观 (Night Mode)",
                IsCheckable = true,
                IsChecked = _darkModeSyncEnabled
            };
            mDarkSync.Click += (_, _) =>
            {
                _darkModeSyncEnabled = !_darkModeSyncEnabled;
                if (_displayId > 0)
                {
                    MeldClientController.Instance.SendControl(_serial, new
                    {
                        type = "set_display_night_mode",
                        display_id = _displayId,
                        dark_mode = _darkModeSyncEnabled
                    });
                }
            };
            menu.Items.Add(mDarkSync);

            var mAppSwitcher = new MenuItem { Header = "切换或新开应用 (App Switcher)..." };
            mAppSwitcher.Click += (_, _) => OpenInWindowAppSwitcher(defaultOpenNewWindow: false);
            menu.Items.Add(mAppSwitcher);

            var mPhysicalHandoff = new MenuItem
            {
                Header = _handedOffToPhysicalDisplay ? "从物理屏幕接回此窗口" : "切换至物理屏幕操作",
                IsEnabled = _displayId > 0
            };
            mPhysicalHandoff.Click += (_, _) => TogglePhysicalDisplayHandoff();
            menu.Items.Add(mPhysicalHandoff);

            // Game Controls Keymapper Submenu
            var gameSub = new MenuItem
            {
                Header = _gameProfile.Enabled ? "游戏键位映射 (已开启 WASD / 触控)" : "游戏键位映射 (WASD / 触控)"
            };
            var mGameToggle = new MenuItem
            {
                Header = "启用游戏键盘触控映射",
                IsCheckable = true,
                IsChecked = _gameProfile.Enabled
            };
            mGameToggle.Click += (_, _) =>
            {
                _gameProfile.Enabled = !_gameProfile.Enabled;
                MeldPreferences.Instance.SetGameControlsProfile(AppKey, _gameProfile);
                ApplyGameControlsLiveMode();
            };
            gameSub.Items.Add(mGameToggle);

            var mGameEdit = new MenuItem { Header = "编辑 WASD 摇杆与点击键位..." };
            mGameEdit.Click += (_, _) => EnterGameControlsEditMode();
            gameSub.Items.Add(mGameEdit);
            menu.Items.Add(gameSub);

            if (!string.IsNullOrEmpty(_packageName))
            {
                string capturedPkg = _packageName!;
                string capturedLbl = _friendlyAppLabel;
                int capturedUid = _userId;
                var mDesktopLnk = new MenuItem { Header = $"添加「{capturedLbl}」快捷方式到桌面" };
                mDesktopLnk.Click += (_, _) =>
                {
                    _ = Task.Run(() =>
                    {
                        bool ok = MeldClientController.Instance.CreateDesktopAppShortcut(_serial, capturedPkg, capturedLbl, capturedUid);
                        Dispatcher.BeginInvoke(() => ShowSurfaceHud(ok ? $"已在桌面创建「{capturedLbl}」快捷方式" : "创建桌面快捷方式失败"));
                    });
                };
                menu.Items.Add(mDesktopLnk);
            }

            menu.Items.Add(new Separator());
        }

        var mClip = new MenuItem { Header = "双端剪贴板面板（图文预览与互传）..." };
        mClip.Click += (_, _) => ClipboardPopoverWindow.ShowNear(this, anchor, _serial, _displayId, ShowSurfaceHud);
        menu.Items.Add(mClip);

        var mIme = new MenuItem
        {
            Header = "使用电脑键盘与中文输入法直通",
            IsCheckable = true,
            IsChecked = _imeBridgeEnabled
        };
        mIme.Click += (_, _) => ToggleImeBridge();
        menu.Items.Add(mIme);

        // Audio Forwarding & Safe 2% Default Volume Submenu
        var audioSub = new MenuItem
        {
            Header = _audioForwardingActive
                ? $"电脑音频转发（已开启 {(int)Math.Round(_audioVolume * 100)}%）"
                : "电脑音频转发（默认 2% 安全音量）"
        };
        var mAudioToggle = new MenuItem
        {
            Header = "转发设备声音到电脑",
            IsCheckable = true,
            IsChecked = _audioForwardingActive
        };
        mAudioToggle.Click += (_, _) => SetWindowAudioForwarding(!_audioForwardingActive, _audioVolume);
        audioSub.Items.Add(mAudioToggle);
        audioSub.Items.Add(new Separator());
        foreach (float preset in new[] { 0.02f, 0.10f, 0.25f, 0.50f, 0.80f })
        {
            float captured = preset;
            int pct = (int)Math.Round(captured * 100);
            var vItem = new MenuItem
            {
                Header = pct == 2 ? "音量 2%（推荐静音防惊吓）" : $"音量 {pct}%",
                IsCheckable = true,
                IsChecked = _audioForwardingActive && Math.Abs(_audioVolume - captured) < 0.02f
            };
            vItem.Click += (_, _) => SetWindowAudioForwarding(true, captured);
            audioSub.Items.Add(vItem);
        }
        menu.Items.Add(audioSub);

        menu.Items.Add(new Separator());

        var mRotate = new MenuItem { Header = "旋转横竖屏方向" };
        mRotate.Click += (_, _) => ToggleOrientation();
        menu.Items.Add(mRotate);

        var mShot = new MenuItem { Header = "无损截图（复制并保存至图片目录）" };
        mShot.Click += (_, _) => TakeScreenshot();
        menu.Items.Add(mShot);

        bool isRec;
        lock (_recLock) { isRec = _recordingStream != null; }
        var mRec = new MenuItem
        {
            Header = isRec ? "停止硬件视频流录制" : "开始硬件 H.264 录屏",
            IsChecked = isRec
        };
        mRec.Click += (_, _) => ToggleStreamRecording();
        menu.Items.Add(mRec);

        menu.Items.Add(new Separator());

        var navSub = new MenuItem { Header = "系统导航与快捷键设置" };
        var nBack = new MenuItem { Header = "返回", InputGestureText = NavigationShortcuts.Get(NavigationAction.Back).Label };
        nBack.Click += (_, _) => SendAndroidKey(4);
        var nHome = new MenuItem { Header = "主页", InputGestureText = NavigationShortcuts.Get(NavigationAction.Home).Label };
        nHome.Click += (_, _) => SendAndroidKey(3);
        var nRec = new MenuItem { Header = "多任务", InputGestureText = NavigationShortcuts.Get(NavigationAction.Recents).Label };
        nRec.Click += (_, _) => SendAndroidKey(187);
        var nCustom = new MenuItem { Header = "自定义键盘 / 鼠标导航快捷键..." };
        nCustom.Click += (_, _) => OpenNavigationShortcutsDialog();
        navSub.Items.Add(nBack);
        navSub.Items.Add(nHome);
        navSub.Items.Add(nRec);
        navSub.Items.Add(new Separator());
        navSub.Items.Add(nCustom);
        menu.Items.Add(navSub);

        var mPin = new MenuItem
        {
            Header = "窗口始终置顶",
            IsCheckable = true,
            IsChecked = Topmost
        };
        mPin.Click += (_, _) =>
        {
            Topmost = !Topmost;
            RefreshRailActiveStates();
        };
        menu.Items.Add(mPin);

        var mFull = new MenuItem
        {
            Header = _isFullScreen ? "退出全屏模式" : "全屏模式",
            InputGestureText = "F11",
            IsChecked = _isFullScreen
        };
        mFull.Click += (_, _) => ToggleFullScreen();
        menu.Items.Add(mFull);

        if (_isMeldVirtualApp)
        {
            menu.Items.Add(new Separator());
            var mCloseMinimize = new MenuItem
            {
                Header = "关闭窗口并最小化程序（保留后台现场）",
                IsEnabled = _displayId > 0 && !_handedOffToPhysicalDisplay,
                ToolTip = "关闭电脑端融合窗口但保留应用运行现场，不显示在手机主屏；下次在手机或电脑打开时直接恢复"
            };
            mCloseMinimize.Click += (_, _) => CloseAndMinimizeFusionApp();
            menu.Items.Add(mCloseMinimize);
        }

        menu.Closed += (_, _) =>
        {
            if (IsLoaded && IsVisible)
            {
                _streamHost.FocusNativeSurface();
            }
        };
        menu.PlacementTarget = anchor;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    // ==================== Game Controls Live Execution & Editor ====================
    private void ApplyGameControlsLiveMode()
    {
        if (!_isMeldVirtualApp) return;
        ReleaseAllHeldGameInputs();
        bool active = _gameProfile.Enabled;
        _streamHost.SetPcKeyboardMode(IsEffectivePcKeyboardImeActive);
        MeldClientController.Instance.SendControl(_serial, new
        {
            type = "set_ime_bridge_enabled",
            enabled = !active && _imeBridgeEnabled
        });
        if (!active && _stageOverlay == null) return;
        EnsureStageOverlay();
        var vr = _streamHost.GetVideoRectDip();
        _stageOverlay?.SetGameControlsState(active ? _gameProfile : null, editMode: false, vr);
        SyncOverlayPosition();
    }

    private void EnterGameControlsEditMode()
    {
        if (!_isMeldVirtualApp) return;
        ReleaseAllHeldGameInputs();
        EnsureStageOverlay();
        var vr = _streamHost.GetVideoRectDip();
        _stageOverlay?.SyncBoundsToHost(this, _streamHost, vr);
        _stageOverlay?.SetGameControlsState(_gameProfile, editMode: true, vr, savedProfile =>
        {
            _gameProfile = savedProfile;
            MeldPreferences.Instance.SetGameControlsProfile(AppKey, _gameProfile);
            ApplyGameControlsLiveMode();
            ShowSurfaceHud("已保存并启用游戏键位映射");
            _streamHost.FocusNativeSurface();
        });
    }

    private bool TryHandleGameControlsKey(Key key, bool isDown)
    {
        if (!_isMeldVirtualApp || !_gameProfile.Enabled || _displayId < 0) return false;

        // 1. WASD Virtual Joystick (Touch Slot pointer_count = 3 -> Android slot 2)
        if (_gameProfile.WasdStickEnabled && key is Key.W or Key.A or Key.S or Key.D)
        {
            bool changed = isDown ? _heldWasdKeys.Add(key) : _heldWasdKeys.Remove(key);
            if (!changed) return true;
            UpdateWasdVirtualStickTouch();
            return true;
        }

        // 2. Custom Tap-Key Markers (Touch Slots pointer_count = 4..10 -> Android slots 3..9)
        var tap = _gameProfile.TapKeys.FirstOrDefault(t => t.Key == key);
        if (tap == null) return false;

        float tx = (float)Math.Clamp(tap.NormX * _remoteWidth, 1, Math.Max(1, _remoteWidth - 2));
        float ty = (float)Math.Clamp(tap.NormY * _remoteHeight, 1, Math.Max(1, _remoteHeight - 2));

        if (isDown)
        {
            if (_activeTapKeySlots.ContainsKey(key)) return true;
            byte slot = AllocateGameTouchSlot();
            _activeTapKeySlots[key] = slot;
            MeldClientController.Instance.SendFastInputTimed(_serial, 0, _displayId, 0, slot, tx, ty, 0, 0, 0, 0, 0, 0, 0u);
        }
        else if (_activeTapKeySlots.TryGetValue(key, out byte slot))
        {
            _activeTapKeySlots.Remove(key);
            MeldClientController.Instance.SendFastInputTimed(_serial, 0, _displayId, 1, slot, tx, ty, 0, 0, 0, 0, 0, 0, 35_000u);
        }
        return true;
    }

    private byte AllocateGameTouchSlot()
    {
        for (byte s = 4; s <= 10; s++)
        {
            if (!_activeTapKeySlots.Values.Contains(s)) return s;
        }
        return 4;
    }

    private void UpdateWasdVirtualStickTouch()
    {
        const byte stickSlot = 3;
        float cx = (float)(_gameProfile.StickCenterX * _remoteWidth);
        float cy = (float)(_gameProfile.StickCenterY * _remoteHeight);
        float radiusPx = (float)(_gameProfile.StickRadiusNorm * Math.Min(_remoteWidth, _remoteHeight));

        int dx = (_heldWasdKeys.Contains(Key.D) ? 1 : 0) - (_heldWasdKeys.Contains(Key.A) ? 1 : 0);
        int dy = (_heldWasdKeys.Contains(Key.S) ? 1 : 0) - (_heldWasdKeys.Contains(Key.W) ? 1 : 0);

        if (dx == 0 && dy == 0)
        {
            if (_wasdTouchDown)
            {
                _wasdTouchDown = false;
                MeldClientController.Instance.SendFastInputTimed(_serial, 0, _displayId, 1, stickSlot, cx, cy, 0, 0, 0, 0, 0, 0, 40_000u);
            }
            return;
        }

        float len = MathF.Sqrt(dx * dx + dy * dy);
        float px = Math.Clamp(cx + (dx / len) * radiusPx, 2f, Math.Max(2f, _remoteWidth - 3f));
        float py = Math.Clamp(cy + (dy / len) * radiusPx, 2f, Math.Max(2f, _remoteHeight - 3f));

        if (!_wasdTouchDown)
        {
            _wasdTouchDown = true;
            MeldClientController.Instance.SendFastInputTimed(_serial, 0, _displayId, 0, stickSlot, cx, cy, 0, 0, 0, 0, 0, 0, 0u);
        }
        MeldClientController.Instance.SendFastInputTimed(_serial, 0, _displayId, 2, stickSlot, px, py, 0, 0, 0, 0, 0, 0, 16_000u);
    }

    private void ReleaseAllHeldGameInputs()
    {
        if (_wasdTouchDown && _displayId >= 0)
        {
            float cx = (float)(_gameProfile.StickCenterX * _remoteWidth);
            float cy = (float)(_gameProfile.StickCenterY * _remoteHeight);
            MeldClientController.Instance.SendFastInputTimed(_serial, 0, _displayId, 1, 3, cx, cy, 0, 0, 0, 0, 0, 0, 20_000u);
        }
        _wasdTouchDown = false;
        _heldWasdKeys.Clear();

        foreach (var (key, slot) in _activeTapKeySlots.ToArray())
        {
            var tap = _gameProfile.TapKeys.FirstOrDefault(t => t.Key == key);
            float tx = (float)((tap?.NormX ?? 0.5) * _remoteWidth);
            float ty = (float)((tap?.NormY ?? 0.5) * _remoteHeight);
            if (_displayId >= 0)
            {
                MeldClientController.Instance.SendFastInputTimed(_serial, 0, _displayId, 1, slot, tx, ty, 0, 0, 0, 0, 0, 0, 20_000u);
            }
        }
        _activeTapKeySlots.Clear();
    }

    // ==================== Audio, Sizing, Viewport & Stream Lifecycle ====================
    private void SetWindowAudioForwarding(bool enabled, float volume)
    {
        _audioForwardingActive = enabled;
        _audioVolume = Math.Clamp(volume, 0.01f, 1.0f);
        if (enabled)
        {
            MeldClientController.Instance.SetAudioForwarding(_serial, true, _audioVolume);
            MeldClientController.Instance.UpdateAudioVolume(_audioVolume);
        }
        else
        {
            MeldClientController.Instance.SetAudioForwarding(_serial, false, _audioVolume);
        }
        RefreshRailActiveStates();
    }

    private void UpdateMaximizedChromePadding()
    {
        bool max = WindowState == WindowState.Maximized && !_isFullScreen;
        _outerChromeBorder.Margin = max ? new Thickness(7) : new Thickness(0);
        _outerChromeBorder.BorderThickness = (max || _isFullScreen) ? new Thickness(0) : new Thickness(1);
        _maxRestoreCaptionBtn.Content = FluentTheme.Icon(
            WindowState == WindowState.Maximized ? FluentIconKind.Restore : FluentIconKind.Maximize,
            11.0,
            FluentTheme.TextSecondaryBrush);
        _maxRestoreCaptionBtn.ToolTip = WindowState == WindowState.Maximized ? "向下还原" : "最大化";
    }

    private void ResetFirstFrameAndArmWatchdog()
    {
        _hasReceivedFirstFrame = false;
        Interlocked.Exchange(ref _firstVideoPacketDismissed, 0);
        _launchWatchdogStage = 0;
        _launchWatchdogTimer.Stop();
        _launchWatchdogTimer.Interval = TimeSpan.FromSeconds(3.5);
        _launchWatchdogTimer.Start();
    }

    private void StopLaunchWatchdog()
    {
        _launchWatchdogTimer.Stop();
        _launchWatchdogStage = 0;
    }

    private void DispatchOpenDisplayCommand(string? overridePkg = null)
    {
        string? targetPkg = overridePkg ?? _packageName;
        if (_isMeldVirtualApp && !string.IsNullOrEmpty(targetPkg))
        {
            RefreshLockedFusionSessionDpi();
            var vp = ComputeCurrentFusionViewport(out bool pinsDensity);
            _lastSentFusionViewport = (vp, pinsDensity);
            _resBadgeText.Text = $"{vp.Width}×{vp.Height}";
            MeldClientController.Instance.SendControl(_serial, new
            {
                type = "open_meld_app_display",
                package_name = targetPkg,
                user_id = _userId,
                width = vp.Width,
                height = vp.Height,
                dpi = vp.DensityDpi,
                bitrate_bps = FusionBitrateBps,
                pins_density = pinsDensity
            });
        }
        else if (!_isMeldVirtualApp)
        {
            MeldClientController.Instance.SendControl(_serial, new
            {
                type = "open_main_display",
                max_size = 1600,
                bitrate_bps = MainDisplayBitrateBps,
                max_fps = 60
            });
        }
    }

    private void SendInitialOpenRequestIfNeeded() => SendInitialOpenRequest(forceRetry: false);

    private void SendInitialOpenRequest(bool forceRetry)
    {
        if (!forceRetry && (!_autoRequestOpenOnLoaded || _streamOpenSent)) return;
        _streamOpenSent = true;
        _sessionDisconnectedNeedsReopen = false;
        if (!_isMeldVirtualApp)
        {
            _displayOpenedAcked = false;
        }

        if (forceRetry)
        {
            _compatIssueBanner.Visibility = Visibility.Collapsed;
            EnsureStageOverlay();
            _stageOverlay?.HideRelaunchVeil();
            _stageOverlay?.ShowLaunchingVeil(_friendlyAppLabel, _appIcon);
            SyncOverlayPosition();
        }

        ResetFirstFrameAndArmWatchdog();
        DispatchOpenDisplayCommand();
    }

    private void ReconnectAndReopenStream()
    {
        MeldClientController.Instance.ResetReconnectCooldown(_serial);
        _launchRecovery.ResetSession();
        if (_isMeldVirtualApp && !string.IsNullOrEmpty(_packageName))
        {
            OpenOrRebindFusionVirtualDisplay(_packageName, showLaunchingVeil: true);
        }
        else
        {
            SendInitialOpenRequest(forceRetry: true);
        }
        _streamHost.FocusNativeSurface();
    }

    private void OnLaunchWatchdogTick(object? sender, EventArgs e)
    {
        if (_hasReceivedFirstFrame)
        {
            StopLaunchWatchdog();
            return;
        }

        if (_launchWatchdogStage == 0)
        {
            // +3.5s one-shot recovery step; next tick is at +8.0s (+4.5s later).
            _launchWatchdogStage = 1;
            _launchWatchdogTimer.Interval = TimeSpan.FromSeconds(4.5);

            if (_isMeldVirtualApp)
            {
                if (_displayId < 0)
                {
                    MeldClientController.Instance.Log($"画面看门狗 (+3.5s): 未收到 display_opened，自动重试打开 {_packageName} (User {_userId})");
                    DispatchOpenDisplayCommand();
                }
                else
                {
                    MeldClientController.Instance.SendControl(_serial, new { type = "request_sync_frame", display_id = _displayId });
                }
            }
            else
            {
                if (_displayId < 0 || !_displayOpenedAcked)
                {
                    MeldClientController.Instance.Log("画面看门狗 (+3.5s): 主屏尚未就绪，自动重试 open_main_display");
                    DispatchOpenDisplayCommand();
                }
                else
                {
                    MeldClientController.Instance.SendControl(_serial, new { type = "request_sync_frame", display_id = _displayId });
                }
            }
            return;
        }

        // +8.0s still no video frame -> stop watchdog (0 idle CPU!) and present interactive RelaunchVeil.
        StopLaunchWatchdog();
        EnsureStageOverlay();
        _stageOverlay?.HideLaunchingVeil();
        _stageOverlay?.ShowRelaunchVeil(
            _friendlyAppLabel,
            _appIcon,
            ReconnectAndReopenStream,
            $"{_friendlyAppLabel} 画面建立超时",
            "重新连接并启动");
        SyncOverlayPosition();
    }

    public static double ComputeFusionSuperSample(double scaleX) =>
        scaleX < 1.5 ? Math.Clamp(1.5 / (scaleX > 0.1 ? scaleX : 1.0), 1.0, 1.5) : 1.0;

    private int RefreshLockedFusionSessionDpi(double? explicitScaleX = null)
    {
        double scaleX = explicitScaleX ?? VisualTreeHelper.GetDpi(this).DpiScaleX;
        if (scaleX <= 0.1) scaleX = 1.0;
        double superSample = ComputeFusionSuperSample(scaleX);
        _lockedFusionSessionDpi = MirrorViewport.ForWindow(
            (int)Math.Round(640.0 * superSample, MidpointRounding.AwayFromZero),
            (int)Math.Round(960.0 * superSample, MidpointRounding.AwayFromZero),
            scaleX * superSample,
            _zoom,
            FusionSessionMaxSize).DensityDpi;
        return _lockedFusionSessionDpi;
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        if (Math.Abs(newDpi.DpiScaleX - oldDpi.DpiScaleX) > 0.001
            || Math.Abs(newDpi.DpiScaleY - oldDpi.DpiScaleY) > 0.001)
        {
            RefreshLockedFusionSessionDpi(newDpi.DpiScaleX);
            if (_isMeldVirtualApp && _displayId > 0 && IsLoaded && WindowState != WindowState.Minimized)
            {
                ScheduleThrottledFusionResize();
            }
        }
        SyncOverlayPosition();
    }

    /// <summary>
    /// Computes exact Fusion VirtualDisplay dimensions &amp; locked session densityDpi
    /// so window width/height resizing never triggers Android CONFIG_DENSITY (0x1000) activity relaunches.
    /// </summary>
    public MirrorViewport ComputeCurrentFusionViewport(out bool pinsDensity)
    {
        var dpiInfo = VisualTreeHelper.GetDpi(this);
        double scaleX = dpiInfo.DpiScaleX > 0.1 ? dpiInfo.DpiScaleX : 1.0;
        double scaleY = dpiInfo.DpiScaleY > 0.1 ? dpiInfo.DpiScaleY : 1.0;

        double expectedPxW = _streamHost.ActualWidth >= 64 ? _streamHost.ActualWidth * scaleX : 0.0;
        double expectedPxH = _streamHost.ActualHeight >= 64 ? _streamHost.ActualHeight * scaleY : 0.0;
        var (clientPxW, clientPxH) = _streamHost.GetPhysicalClientSize();

        double physW;
        double physH;
        if (expectedPxW >= 64 && expectedPxH >= 64
            && (clientPxW < 96 || clientPxH < 96
                || Math.Abs(clientPxW - expectedPxW) > 2.0
                || Math.Abs(clientPxH - expectedPxH) > 2.0))
        {
            // During WPF SizeChanged (before HwndHost's deferred LayoutUpdated SetWindowPos resizes _hwnd),
            // GetClientRect(_hwnd) still holds the old Win32 dimensions; use the freshly arranged WPF size!
            physW = expectedPxW;
            physH = expectedPxH;
        }
        else if (clientPxW >= 96 && clientPxH >= 96)
        {
            physW = clientPxW;
            physH = clientPxH;
        }
        else
        {
            double surfDipW = _streamHost.ActualWidth >= 64 ? _streamHost.ActualWidth : Math.Max(288.0 * _zoom, Width - 2.0);
            double surfDipH = _streamHost.ActualHeight >= 64 ? _streamHost.ActualHeight : Math.Max(288.0 * _zoom, Height - FusionHeaderHeightDip - 2.0);
            physW = surfDipW * scaleX;
            physH = surfDipH * scaleY;
        }

        pinsDensity = MeldPreferences.Instance.IsCompatibilityEnabledForApp(AppKey);
        if (pinsDensity)
        {
            int phoneDpi = MeldClientController.Instance.GetDevicePhoneDensityDpi(_serial);
            return MirrorViewport.Compatible(physW, physH, phoneDpi, _zoom);
        }

        double superSample = ComputeFusionSuperSample(scaleX);
        var vp = MirrorViewport.ForWindow(
            (int)Math.Round(physW * superSample, MidpointRounding.AwayFromZero),
            (int)Math.Round(physH * superSample, MidpointRounding.AwayFromZero),
            scaleX * superSample,
            _zoom,
            FusionSessionMaxSize);
        if (_lockedFusionSessionDpi <= 0)
        {
            _lockedFusionSessionDpi = vp.DensityDpi;
        }
        return vp with { DensityDpi = _lockedFusionSessionDpi };
    }

    private void PlaceWindowInitially()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        var workPx = NativeMethods.GetMonitorWorkAreaForWindow(hwnd);
        var dpi = VisualTreeHelper.GetDpi(this);
        double scale = dpi.DpiScaleX > 0.1 ? dpi.DpiScaleX : 1.0;
        Rect workDip = new(workPx.Left / scale, workPx.Top / scale, workPx.Width / scale, workPx.Height / scale);

        _programmaticSizing = true;
        try
        {
            if (_isMeldVirtualApp)
            {
                var saved = MeldPreferences.Instance.GetFusionSize(AppKey) ?? (360.0, 740.0);
                var (chromeW, chromeH) = GetChromeDip();
                double minDip = 288.0 * _zoom;
                double clientW = Math.Max(saved.Width, minDip);
                double clientH = Math.Max(saved.Height, minDip);
                double totalW = Math.Min(clientW + chromeW, Math.Max(300.0, workDip.Width - 64.0));
                double totalH = Math.Min(clientH + chromeH, Math.Max(360.0, workDip.Height - 64.0));

                Width = Math.Round(totalW);
                Height = Math.Round(totalH);

                if (_placeBesideWindow != null && _placeBesideWindow.IsVisible)
                {
                    const double gapDip = 14.0;
                    double rightCandidate = _placeBesideWindow.Left + _placeBesideWindow.ActualWidth + gapDip;
                    double leftCandidate = _placeBesideWindow.Left - Width - gapDip;
                    double chosenLeft = (rightCandidate + Width <= workDip.Right - 8)
                        ? rightCandidate
                        : (leftCandidate >= workDip.Left + 8 ? leftCandidate : rightCandidate);
                    double chosenTop = _placeBesideWindow.Top + (_placeBesideWindow.ActualHeight - Height) / 2.0;

                    Left = Math.Clamp(Math.Round(chosenLeft), workDip.Left + 8, Math.Max(workDip.Left + 8, workDip.Right - Width - 8));
                    Top = Math.Clamp(Math.Round(chosenTop), workDip.Top + 8, Math.Max(workDip.Top + 8, workDip.Bottom - Height - 8));
                }
                else
                {
                    double cascade = (_fusionSlot - 1) * 28.0;
                    Left = Math.Clamp(workDip.Left + (workDip.Width - Width) / 2.0 + cascade, workDip.Left + 8, Math.Max(workDip.Left + 8, workDip.Right - Width - 8));
                    Top = Math.Clamp(workDip.Top + (workDip.Height - Height) / 2.0 + cascade, workDip.Top + 8, Math.Max(workDip.Top + 8, workDip.Bottom - Height - 8));
                }
            }
            else
            {
                var (chromeW, chromeH) = GetChromeDip();
                double? savedVideoH = MeldPreferences.Instance.GetPhoneVideoHeight(_serial, _landscape);
                double videoH = PhoneScreenSizing.PreferredVideoHeight(savedVideoH, _landscape, _aspect, chromeW, chromeH, scale, workPx);
                var (totalW, totalH) = PhoneScreenSizing.ContentSize(videoH, _aspect, chromeW, chromeH);

                Width = Math.Round(totalW);
                Height = Math.Round(totalH);
                Left = Math.Round(workDip.Left + (workDip.Width - Width) / 2.0);
                Top = Math.Round(workDip.Top + (workDip.Height - Height) / 2.0);
            }
        }
        finally
        {
            _programmaticSizing = false;
        }
    }

    private (double ChromeWidthDip, double ChromeHeightDip) GetChromeDip()
    {
        if (_isFullScreen) return (0.0, 0.0);
        if (_isMeldVirtualApp)
        {
            double cw = ActualWidth > _streamHost.ActualWidth && _streamHost.ActualWidth > 48
                ? Math.Clamp(ActualWidth - _streamHost.ActualWidth, 0.0, 24.0)
                : 2.0;
            double ch = ActualHeight > _streamHost.ActualHeight && _streamHost.ActualHeight > 48
                ? Math.Clamp(ActualHeight - _streamHost.ActualHeight, FusionHeaderHeightDip, 120.0)
                : FusionHeaderHeightDip + 2.0;
            return (cw, ch);
        }
        else
        {
            var (defW, defH) = GetDefaultPhoneChromeDip(_landscape, _mcpDrawerOpen);
            if (ActualWidth > _streamHost.ActualWidth && _streamHost.ActualWidth > 48
                && ActualHeight > _streamHost.ActualHeight && _streamHost.ActualHeight > 48)
            {
                double measuredW = Math.Clamp(ActualWidth - _streamHost.ActualWidth, 12.0, 480.0);
                double measuredH = Math.Clamp(ActualHeight - _streamHost.ActualHeight, PhoneHeaderHeightDip, 160.0);
                return (measuredW, measuredH);
            }
            return (defW, defH);
        }
    }

    private void EnsureStageOverlay()
    {
        if (_stageOverlay != null) return;
        _stageOverlay = new StreamStageOverlayWindow { Owner = this };
    }

    private void SyncOverlayPosition()
    {
        if (_stageOverlay == null) return;
        if (!_stageOverlay.HasActiveLayers)
        {
            if (_stageOverlay.IsVisible) _stageOverlay.Hide();
            return;
        }
        _stageOverlay.SyncBoundsToHost(this, _streamHost, _streamHost.GetVideoRectDip());
    }

    private void ShowSurfaceHud(string message)
    {
        EnsureStageOverlay();
        _stageOverlay?.ShowHudFeedback(message);
        SyncOverlayPosition();
    }

    public void BindDisplayId(int displayId)
    {
        if (_displayId >= 0)
        {
            if (_displayId != displayId)
            {
                MeldClientController.Instance.DisplayClaims.Release(_serial, _displayId, this);
            }
            MeldClientController.Instance.UnregisterVideoSink(_serial, _displayId);
        }
        MeldClientController.Instance.DisplayClaims.TryClaim(_serial, displayId, this);
        _frameAckTimer.Stop();
        Interlocked.Exchange(ref _frameAckArmed, 0);
        _displayId = displayId;
        Interlocked.Exchange(ref _cumulativeVideoBytes, 0);
        Interlocked.Exchange(ref _lastAckedVideoBytes, 0);
        MeldClientController.Instance.RegisterRawVideoSink(_serial, _displayId, OnRawVideoFrame);
    }

    private unsafe void OnRawVideoFrame(IntPtr nalPtr, int nalLen, long ptsUs, int width, int height, bool isKeyframe, bool isConfig)
    {
        if (nalPtr == IntPtr.Zero || nalLen <= 0) return;
        if (isConfig && nalLen <= 4096)
        {
            byte[] cfgCopy = new byte[nalLen];
            Marshal.Copy(nalPtr, cfgCopy, 0, nalLen);
            _cachedSpsPps = cfgCopy;
        }

        ulong newTotal = Interlocked.Add(ref _cumulativeVideoBytes, (ulong)nalLen);
        if (newTotal > Interlocked.Read(ref _lastAckedVideoBytes)
            && Interlocked.CompareExchange(ref _frameAckArmed, 1, 0) == 0)
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_displayId >= 0 && !_frameAckTimer.IsEnabled)
                {
                    _frameAckTimer.Start();
                }
            });
        }

        if (_isRecording)
        {
            lock (_recLock)
            {
                _recordingStream?.Write(new ReadOnlySpan<byte>((void*)nalPtr, nalLen));
            }
        }
        _streamHost.SubmitH264NalPtr(nalPtr, nalLen, ptsUs, width, height);

        if (!isConfig
            && Volatile.Read(ref _firstVideoPacketDismissed) == 0
            && Interlocked.CompareExchange(ref _firstVideoPacketDismissed, 1, 0) == 0)
        {
            int pktW = width;
            int pktH = height;
            Dispatcher.BeginInvoke(() =>
            {
                _hasReceivedFirstFrame = true;
                StopLaunchWatchdog();
                if (pktW > 0 && pktH > 0)
                {
                    _resBadgeText.Text = $"{pktW}×{pktH}";
                }
                _stageOverlay?.HideLaunchingVeil();
            });
        }
    }

    private void FlushCoalescedFrameAck()
    {
        if (_displayId < 0)
        {
            _frameAckTimer.Stop();
            Interlocked.Exchange(ref _frameAckArmed, 0);
            return;
        }

        ulong current = Interlocked.Read(ref _cumulativeVideoBytes);
        ulong lastAcked = Interlocked.Read(ref _lastAckedVideoBytes);
        if (current > lastAcked)
        {
            Interlocked.Exchange(ref _lastAckedVideoBytes, current);
            MeldClientController.Instance.SendControl(_serial, new
            {
                type = "frame_ack",
                display_id = _displayId,
                cumulative_bytes = current
            });
        }
        else
        {
            // Screen is static (0 new bytes in 45ms window) -> stop timer completely for 0 idle CPU wakeups/sec!
            _frameAckTimer.Stop();
            Interlocked.Exchange(ref _frameAckArmed, 0);
            if (Interlocked.Read(ref _cumulativeVideoBytes) > Interlocked.Read(ref _lastAckedVideoBytes)
                && Interlocked.CompareExchange(ref _frameAckArmed, 1, 0) == 0)
            {
                _frameAckTimer.Start();
            }
        }
    }

    private void ApplyReportedDisplayDimensions(int vw, int vh)
    {
        if (vw <= 0 || vh <= 0) return;
        bool sizeChanged = vw != _remoteWidth || vh != _remoteHeight;
        _remoteWidth = vw;
        _remoteHeight = vh;
        _landscape = vw > vh;
        _aspect = (double)vw / vh;
        _resBadgeText.Text = $"{vw}×{vh}";

        if (!_isMeldVirtualApp && sizeChanged && !_isFullScreen && WindowState != WindowState.Maximized)
        {
            RebuildPhoneScreenLayout();
            ResizePhoneScreenForVideo(keepCenter: true, animate: false);
            UpdatePhoneRoundedStageMask();
        }
    }

    private void OnDecodedResolutionUpdated(int vw, int vh)
    {
        if (vw <= 0 || vh <= 0) return;
        bool wasLandscape = _landscape;
        bool newLandscape = vw > vh;
        bool orientationFlipped = _hasReceivedFirstFrame && (wasLandscape != newLandscape);
        bool sizeChanged = !_hasReceivedFirstFrame || vw != _remoteWidth || vh != _remoteHeight;

        _remoteWidth = vw;
        _remoteHeight = vh;
        _landscape = newLandscape;
        _aspect = (double)vw / vh;
        _hasReceivedFirstFrame = true;
        Interlocked.Exchange(ref _firstVideoPacketDismissed, 1);
        StopLaunchWatchdog();
        _resBadgeText.Text = $"{vw}×{vh}";
        _stageOverlay?.HideLaunchingVeil();

        if (_isMeldVirtualApp)
        {
            if (_pendingResizeTarget.HasValue)
            {
                var target = _pendingResizeTarget.Value;
                if (Math.Abs(vw - target.Width) <= 8 && Math.Abs(vh - target.Height) <= 8)
                {
                    _pendingResizeTarget = null;
                    _resizeBadgeSettleTimer.Stop();
                    _stageOverlay?.HideResizeBadge();
                }
            }
        }
        else if (sizeChanged && !_isFullScreen && WindowState != WindowState.Maximized)
        {
            if (orientationFlipped)
            {
                // Hold D3D11 presentation for 520ms during RotationFrost + rail morph + center-preserving window resize
                _streamHost.HoldPresentation(true);
                _presentationHoldReleaseTimer.Stop();
                _presentationHoldReleaseTimer.Start();

                EnsureStageOverlay();
                _stageOverlay?.TriggerRotationFrost520Ms();
                RebuildPhoneScreenLayout();
            }
            ResizePhoneScreenForVideo(keepCenter: true, animate: orientationFlipped);
            UpdatePhoneRoundedStageMask();
        }
    }

    private void ResizePhoneScreenForVideo(bool keepCenter, bool animate)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        var workPx = NativeMethods.GetMonitorWorkAreaForWindow(hwnd);
        var dpi = VisualTreeHelper.GetDpi(this);
        double scale = dpi.DpiScaleX > 0.1 ? dpi.DpiScaleX : 1.0;
        Rect workDip = new(workPx.Left / scale, workPx.Top / scale, workPx.Width / scale, workPx.Height / scale);

        var (chromeW, chromeH) = GetDefaultPhoneChromeDip(_landscape, _mcpDrawerOpen);
        double? savedVideoH = MeldPreferences.Instance.GetPhoneVideoHeight(_serial, _landscape);
        double targetVideoH = PhoneScreenSizing.PreferredVideoHeight(savedVideoH, _landscape, _aspect, chromeW, chromeH, scale, workPx);
        var (newW, newH) = PhoneScreenSizing.ContentSize(targetVideoH, _aspect, chromeW, chromeH);

        double roundedW = Math.Round(newW);
        double roundedH = Math.Round(newH);
        double centerX = Left + ActualWidth / 2.0;
        double centerY = Top + ActualHeight / 2.0;
        double targetLeft = keepCenter
            ? Math.Clamp(Math.Round(centerX - roundedW / 2.0), workDip.Left, Math.Max(workDip.Left, workDip.Right - roundedW))
            : Left;
        double targetTop = keepCenter
            ? Math.Clamp(Math.Round(centerY - roundedH / 2.0), workDip.Top, Math.Max(workDip.Top, workDip.Bottom - roundedH))
            : Top;

        if (animate && ActualWidth > 80 && ActualHeight > 80)
        {
            _animStartBounds = new Rect(Left, Top, ActualWidth, ActualHeight);
            _animTargetBounds = new Rect(targetLeft, targetTop, roundedW, roundedH);
            _animStartedAt = DateTimeOffset.UtcNow;
            _smoothResizeAnimTimer.Start();
            return;
        }

        _smoothResizeAnimTimer.Stop();
        _programmaticSizing = true;
        try
        {
            Width = roundedW;
            Height = roundedH;
            Left = targetLeft;
            Top = targetTop;
        }
        finally
        {
            _programmaticSizing = false;
        }
        SyncOverlayPosition();
    }

    private void OnSmoothResizeAnimTick(object? sender, EventArgs e)
    {
        const double durationMs = 260.0;
        double t = Math.Clamp((DateTimeOffset.UtcNow - _animStartedAt).TotalMilliseconds / durationMs, 0.0, 1.0);
        // Cubic EaseInOut
        double eased = t < 0.5 ? 4.0 * t * t * t : 1.0 - Math.Pow(-2.0 * t + 2.0, 3.0) / 2.0;

        _programmaticSizing = true;
        try
        {
            Left = Math.Round(_animStartBounds.Left + (_animTargetBounds.Left - _animStartBounds.Left) * eased);
            Top = Math.Round(_animStartBounds.Top + (_animTargetBounds.Top - _animStartBounds.Top) * eased);
            Width = Math.Round(_animStartBounds.Width + (_animTargetBounds.Width - _animStartBounds.Width) * eased);
            Height = Math.Round(_animStartBounds.Height + (_animTargetBounds.Height - _animStartBounds.Height) * eased);
        }
        finally
        {
            _programmaticSizing = false;
        }
        SyncOverlayPosition();

        if (t >= 1.0)
        {
            _smoothResizeAnimTimer.Stop();
            UpdatePhoneRoundedStageMask();
        }
    }

    private void ScheduleThrottledFusionResize()
    {
        if (!_isMeldVirtualApp || _displayId <= 0 || WindowState == WindowState.Minimized) return;
        int throttleMs = _userInteractiveResizing ? InteractiveResizeThrottleMs : LiveResizeThrottleMs;
        var elapsed = DateTimeOffset.UtcNow - _lastLiveResizeSentAt;
        if (elapsed >= TimeSpan.FromMilliseconds(throttleMs))
        {
            _resizeThrottleTimer.Stop();
            RequestMeldDisplayResizeToMatchSurface();
            // Arm a lightweight trailing verification check so single-step MoveWindow / Aero Snap / Maximize
            // converges 100% to the settled post-LayoutUpdated Win32 HwndHost client rect with zero pillarbox bars.
            _resizeThrottleTimer.Interval = TimeSpan.FromMilliseconds(throttleMs);
            _resizeThrottleTimer.Start();
        }
        else if (!_resizeThrottleTimer.IsEnabled)
        {
            _resizeThrottleTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(16, throttleMs - elapsed.TotalMilliseconds));
            _resizeThrottleTimer.Start();
        }
    }

    private void RequestMeldDisplayResizeToMatchSurface(bool force = false, bool exactSettle = false)
    {
        if (!_isMeldVirtualApp || _displayId <= 0 || WindowState == WindowState.Minimized || _streamHost.ActualWidth < 64 || _streamHost.ActualHeight < 64) return;
        var vp = ComputeCurrentFusionViewport(out bool pinsDensity);

        var baseline = _lastSentFusionViewport?.Viewport ?? new MirrorViewport(_remoteWidth, _remoteHeight, vp.DensityDpi);
        bool samePins = !_lastSentFusionViewport.HasValue || _lastSentFusionViewport.Value.PinsDensity == pinsDensity;
        int tolPx = exactSettle ? 1 : 4;
        int tolDpi = exactSettle ? 1 : 2;
        if (!force
            && samePins
            && Math.Abs(vp.Width - baseline.Width) < tolPx
            && Math.Abs(vp.Height - baseline.Height) < tolPx
            && Math.Abs(vp.DensityDpi - baseline.DensityDpi) < tolDpi)
        {
            _stageOverlay?.HideResizeBadge();
            return;
        }

        _lastLiveResizeSentAt = DateTimeOffset.UtcNow;
        _lastSentFusionViewport = (vp, pinsDensity);
        _pendingResizeTarget = vp;
        _resBadgeText.Text = $"{vp.Width}×{vp.Height}";

        MeldClientController.Instance.SendControl(_serial, new
        {
            type = "resize_virtual_display",
            display_id = _displayId,
            width = vp.Width,
            height = vp.Height,
            dpi = vp.DensityDpi,
            pins_density = pinsDensity
        });
    }

    private IntPtr TopWindowWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_NCHITTEST && !_isFullScreen && WindowState == WindowState.Normal)
        {
            if (NativeMethods.GetWindowRect(hwnd, out var winRc) && winRc.Width > 40 && winRc.Height > 40)
            {
                long lp = lParam.ToInt64();
                int ptX = (short)(lp & 0xFFFF);
                int ptY = (short)((lp >> 16) & 0xFFFF);

                if (ptX >= winRc.Left && ptX < winRc.Right && ptY >= winRc.Top && ptY < winRc.Bottom)
                {
                    var dpi = VisualTreeHelper.GetDpi(this);
                    double scale = dpi.DpiScaleX > 0.1 ? dpi.DpiScaleX : 1.0;

                    int brCornerPx = Math.Max(16, (int)Math.Round(18.0 * scale));
                    int blCornerPx = Math.Max(12, (int)Math.Round(14.0 * scale));
                    int edgePx = Math.Max(6, (int)Math.Round(7.0 * scale));
                    int topPx = Math.Max(4, (int)Math.Round(5.0 * scale));
                    int topCornerPx = Math.Max(12, (int)Math.Round(14.0 * scale));

                    int relLeft = ptX - winRc.Left;
                    int relRight = winRc.Right - ptX;
                    int relTop = ptY - winRc.Top;
                    int relBottom = winRc.Bottom - ptY;

                    int ht = 0;
                    if (relBottom <= brCornerPx && relRight <= brCornerPx)
                    {
                        ht = NativeMethods.HTBOTTOMRIGHT;
                    }
                    else if (relBottom <= blCornerPx && relLeft <= blCornerPx)
                    {
                        ht = NativeMethods.HTBOTTOMLEFT;
                    }
                    else if (relTop <= topPx)
                    {
                        if (relLeft <= topCornerPx) ht = NativeMethods.HTTOPLEFT;
                        else if (relRight <= topCornerPx) ht = NativeMethods.HTTOPRIGHT;
                        else ht = NativeMethods.HTTOP;
                    }
                    else if (relTop <= topCornerPx && relLeft <= edgePx)
                    {
                        ht = NativeMethods.HTTOPLEFT;
                    }
                    else if (relTop <= topCornerPx && relRight <= edgePx)
                    {
                        ht = NativeMethods.HTTOPRIGHT;
                    }
                    else if (relLeft <= edgePx)
                    {
                        ht = NativeMethods.HTLEFT;
                    }
                    else if (relRight <= edgePx)
                    {
                        ht = NativeMethods.HTRIGHT;
                    }
                    else if (relBottom <= edgePx)
                    {
                        ht = NativeMethods.HTBOTTOM;
                    }

                    if (ht != 0)
                    {
                        handled = true;
                        return new IntPtr(ht);
                    }
                }
            }
        }
        else if (msg == NativeMethods.WM_ENTERSIZEMOVE)
        {
            _smoothResizeAnimTimer.Stop();
            _userInteractiveResizing = true;
        }
        else if (msg == NativeMethods.WM_EXITSIZEMOVE)
        {
            bool wasResizing = _userInteractiveResizing;
            _userInteractiveResizing = false;
            if (wasResizing)
            {
                if (_isMeldVirtualApp)
                {
                    if (!_isFullScreen && WindowState == WindowState.Normal
                        && _streamHost.ActualWidth >= 200 && _streamHost.ActualHeight >= 200)
                    {
                        MeldPreferences.Instance.SetFusionSize(AppKey, _streamHost.ActualWidth, _streamHost.ActualHeight);
                    }
                    _resizeThrottleTimer.Stop();
                    UpdateLayout();
                    RequestMeldDisplayResizeToMatchSurface(exactSettle: true);
                    Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
                    {
                        if (!_userInteractiveResizing && _isMeldVirtualApp && _displayId > 0)
                        {
                            RequestMeldDisplayResizeToMatchSurface(exactSettle: true);
                        }
                    });
                }
                else if (!_isFullScreen && WindowState == WindowState.Normal && _streamHost.ActualHeight >= 200)
                {
                    MeldPreferences.Instance.SetPhoneVideoHeight(_serial, _landscape, _streamHost.ActualHeight);
                }
            }
        }
        else if (msg == NativeMethods.WM_GETMINMAXINFO && !_isFullScreen)
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            double scale = dpi.DpiScaleX > 0.1 ? dpi.DpiScaleX : 1.0;
            var (chromeW, chromeH) = GetChromeDip();
            var mmi = Marshal.PtrToStructure<NativeMethods.Win32MinMaxInfo>(lParam);

            if (_isMeldVirtualApp)
            {
                double minSideDip = 288.0 * _zoom;
                mmi.ptMinTrackSize.X = (int)Math.Ceiling((minSideDip + chromeW) * scale);
                mmi.ptMinTrackSize.Y = (int)Math.Ceiling((minSideDip + chromeH) * scale);
            }
            else
            {
                double minVideoH = PhoneScreenSizing.MinimumVideoHeight(_landscape);
                var (minW, minH) = PhoneScreenSizing.ContentSize(minVideoH, _aspect, chromeW, chromeH);
                var workPx = NativeMethods.GetMonitorWorkAreaForWindow(hwnd);
                mmi.ptMinTrackSize.X = Math.Min((int)Math.Ceiling(minW * scale), Math.Max(260, workPx.Width - 64));
                mmi.ptMinTrackSize.Y = Math.Min((int)Math.Ceiling(minH * scale), Math.Max(300, workPx.Height - 64));
            }
            Marshal.StructureToPtr(mmi, lParam, false);
            handled = true;
            return IntPtr.Zero;
        }
        else if (msg == NativeMethods.WM_SIZING && !_isMeldVirtualApp && !_isFullScreen && _remoteWidth > 0 && _remoteHeight > 0)
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            double scale = dpi.DpiScaleX > 0.1 ? dpi.DpiScaleX : 1.0;
            var (chromeW, chromeH) = GetChromeDip();
            var workPx = NativeMethods.GetMonitorWorkAreaForWindow(hwnd);

            NativeMethods.GetWindowRect(hwnd, out var curRect);
            var proposed = Marshal.PtrToStructure<NativeMethods.Win32Rect>(lParam);
            var constrained = PhoneScreenSizing.Constrain(
                proposed,
                curRect.Width,
                curRect.Height,
                wParam.ToInt32(),
                _aspect,
                chromeW,
                chromeH,
                scale,
                workPx,
                _landscape);

            Marshal.StructureToPtr(constrained, lParam, false);
            handled = true;
            return new IntPtr(1);
        }
        return IntPtr.Zero;
    }

    private void TogglePhonePhysicalDisplayPower()
    {
        _phoneDisplayPowerOff = !_phoneDisplayPowerOff;
        MeldClientController.Instance.SendControl(_serial, new
        {
            type = "set_display_power",
            display_id = 0,
            power_on = !_phoneDisplayPowerOff
        });
        RefreshRailActiveStates();
        ShowSurfaceHud(_phoneDisplayPowerOff
            ? "已关闭手机物理 OLED 屏幕（镜像与触控继续工作）"
            : "已点亮手机物理屏幕");
    }

    private void LockPhoneMainScreen()
    {
        MeldClientController.Instance.SendControl(_serial, new
        {
            type = "lock_main_display"
        });
        ShowSurfaceHud("已发送锁定手机主屏指令");
    }

    private void SetFusionZoom(double newZoom)
    {
        if (!_isMeldVirtualApp) return;
        double clamped = Math.Round(Math.Clamp(newZoom, MirrorViewport.MinimumZoom, MirrorViewport.MaximumZoom), 1);
        if (Math.Abs(clamped - _zoom) < 0.001) return;

        _zoom = clamped;
        RefreshLockedFusionSessionDpi();
        MeldPreferences.Instance.SetFusionZoom(AppKey, _zoom);
        double minDip = 288.0 * _zoom;
        MinWidth = minDip + 2.0;
        MinHeight = minDip + FusionHeaderHeightDip + 2.0;

        EnsureStageOverlay();
        _stageOverlay?.ShowResizeBadge($"界面缩放 {(int)Math.Round(_zoom * 100)}%...");
        _zoomCommitTimer.Stop();
        _zoomCommitTimer.Start();
    }

    private void OnGlobalCompatibilityPreferenceChanged()
    {
        if (!_isMeldVirtualApp) return;
        Dispatcher.BeginInvoke(() =>
        {
            RefreshLockedFusionSessionDpi();
            RequestMeldDisplayResizeToMatchSurface(force: true);
        });
    }

    public static bool ResolveEffectivePcKeyboardMode(bool userImeBridgeEnabled, bool isVirtualApp, bool deviceKeyguardLocked) =>
        userImeBridgeEnabled && (isVirtualApp || !deviceKeyguardLocked);

    private bool IsEffectivePcKeyboardImeActive =>
        ResolveEffectivePcKeyboardMode(_imeBridgeEnabled, _isMeldVirtualApp, _deviceKeyguardLocked)
        && !_gameProfile.Enabled;

    private void ToggleImeBridge()
    {
        _imeBridgeEnabled = !_imeBridgeEnabled;
        bool usePcIme = _imeBridgeEnabled && !_gameProfile.Enabled;
        _streamHost.SetPcKeyboardMode(IsEffectivePcKeyboardImeActive);
        MeldClientController.Instance.SendControl(_serial, new
        {
            type = "set_ime_bridge_enabled",
            enabled = usePcIme
        });
        if (_imeCapsuleBtn != null)
        {
            _imeCapsuleBtn.Content = FluentTheme.Icon(
                _imeBridgeEnabled ? FluentIconKind.Keyboard : FluentIconKind.Phone,
                13.5,
                _imeBridgeEnabled ? FluentTheme.AccentBrush : FluentTheme.TextSecondaryBrush);
            _imeCapsuleBtn.ToolTip = _imeBridgeEnabled
                ? "电脑输入法直通已开启（点击切换为手机软键盘）"
                : "当前使用手机屏幕软键盘（点击恢复电脑输入法直通）";
        }
        ShowSurfaceHud(_imeBridgeEnabled ? "已启用电脑输入法光标跟随输入" : "已切换为手机屏幕软键盘");
        _streamHost.FocusNativeSurface();
    }

    public void ToggleFullScreen()
    {
        _smoothResizeAnimTimer.Stop();
        _programmaticSizing = true;
        try
        {
            if (!_isFullScreen)
            {
                _preFullScreenState = WindowState;
                _preFullScreenBounds = new Rect(Left, Top, Width, Height);

                _isFullScreen = true;
                _headerBar.Visibility = Visibility.Collapsed;
                if (!_isMeldVirtualApp) RebuildPhoneScreenLayout();
                WindowChrome.SetWindowChrome(this, null);
                WindowStyle = WindowStyle.None;
                ResizeMode = ResizeMode.NoResize;
                _outerChromeBorder.Margin = new Thickness(0);
                _outerChromeBorder.BorderThickness = new Thickness(0);
                WindowState = WindowState.Normal;
                WindowState = WindowState.Maximized;
            }
            else
            {
                _isFullScreen = false;
                WindowState = WindowState.Normal;
                WindowStyle = WindowStyle.SingleBorderWindow;
                ResizeMode = ResizeMode.CanResize;
                WindowChrome.SetWindowChrome(this, new WindowChrome
                {
                    CaptionHeight = _isMeldVirtualApp ? FusionHeaderHeightDip : PhoneHeaderHeightDip,
                    CornerRadius = new CornerRadius(10),
                    GlassFrameThickness = new Thickness(1),
                    ResizeBorderThickness = new Thickness(8),
                    UseAeroCaptionButtons = false
                });
                IntPtr topHwnd = new WindowInteropHelper(this).Handle;
                if (topHwnd != IntPtr.Zero && HwndSource.FromHwnd(topHwnd) is HwndSource hs)
                {
                    hs.RemoveHook(TopWindowWndProc);
                    hs.AddHook(TopWindowWndProc);
                }
                _headerBar.Visibility = Visibility.Visible;
                if (!_isMeldVirtualApp) RebuildPhoneScreenLayout();
                Left = _preFullScreenBounds.Left;
                Top = _preFullScreenBounds.Top;
                Width = _preFullScreenBounds.Width;
                Height = _preFullScreenBounds.Height;
                WindowState = _preFullScreenState;
                UpdateMaximizedChromePadding();
            }
        }
        finally
        {
            _programmaticSizing = false;
        }

        if (_isMeldVirtualApp && _displayId > 0)
        {
            ScheduleThrottledFusionResize();
        }
        UpdatePhoneRoundedStageMask();
        SyncOverlayPosition();
        _streamHost.FocusNativeSurface();
    }

    private void ApplyAdaptiveLumaTint(float luma)
    {
        // Hysteresis 0.45 / 0.55 matching FusionChrome.ResolveInk
        if (!_lightAppHeaderDetected && luma > 0.55f)
        {
            _lightAppHeaderDetected = true;
            _headerBar.Background = new SolidColorBrush(Color.FromRgb(24, 33, 50));
            _titleTextBlock.Foreground = Brushes.White;
        }
        else if (_lightAppHeaderDetected && luma < 0.45f)
        {
            _lightAppHeaderDetected = false;
            _headerBar.Background = FluentTheme.HeaderBrush;
            _titleTextBlock.Foreground = FluentTheme.TextPrimaryBrush;
        }
    }

    private void ToggleOrientation()
    {
        var (chromeW, chromeH) = GetChromeDip();
        double curSurfW = Math.Max(260, _streamHost.ActualWidth);
        double curSurfH = Math.Max(260, _streamHost.ActualHeight);

        if (_isMeldVirtualApp)
        {
            Width = Math.Round(curSurfH + chromeW);
            Height = Math.Round(curSurfW + chromeH);
        }
        else
        {
            MeldClientController.Instance.SendControl(_serial, new { type = "rotate_main_display" });
        }
        _streamHost.FocusNativeSurface();
    }

    public static bool ShouldSuppressEscapeAfterIme(bool isLocalImeComposing, DateTime lastLocalImeActivityUtc, DateTime nowUtc) =>
        isLocalImeComposing || (nowUtc - lastLocalImeActivityUtc).TotalMilliseconds < 500.0;

    private void EnsureNativeSurfaceFocusIfInteractive()
    {
        if (_stageOverlay is { IsRelaunchVeilActive: true } or { IsGameEditMode: true })
        {
            return;
        }
        if (_streamHost.SurfaceHwnd != IntPtr.Zero && NativeMethods.GetFocus() != _streamHost.SurfaceHwnd)
        {
            _streamHost.FocusNativeSurface();
        }
    }

    private void OnLocalImeComposingChanged(string composingText)
    {
        _isLocalImeComposing = !string.IsNullOrEmpty(composingText);
        _lastLocalImeActivityUtc = DateTime.UtcNow;
        Dispatcher.BeginInvoke(() =>
        {
            if (string.IsNullOrEmpty(composingText))
            {
                _stageOverlay?.UpdateImeComposition("", default, 0, 0, 0, true, _remoteWidth, _remoteHeight);
                return;
            }
            EnsureStageOverlay();
            var vr = _streamHost.GetVideoRectDip();
            _stageOverlay!.UpdateImeComposition(
                composingText,
                vr,
                _caretX,
                _caretY,
                _caretHeight,
                _caretDarkAppearance,
                _remoteWidth,
                _remoteHeight);
            _stageOverlay.SyncBoundsToHost(this, _streamHost, vr);
        });
    }

    private void OnLocalImeTextCommitted(string committedText)
    {
        _isLocalImeComposing = false;
        _lastLocalImeActivityUtc = DateTime.UtcNow;
        Dispatcher.BeginInvoke(() =>
        {
            _stageOverlay?.UpdateImeComposition("", default, 0, 0, 0, true, _remoteWidth, _remoteHeight);
        });
        if (_displayId >= 0)
        {
            MeldClientController.Instance.SendControl(_serial, new { type = "ime_commit_text", display_id = _displayId, text = committedText });
        }
    }

    private void OnWindowFallbackTextInput(object sender, TextCompositionEventArgs e)
    {
        if (!IsEffectivePcKeyboardImeActive)
        {
            EnsureNativeSurfaceFocusIfInteractive();
            return;
        }
        if (_streamHost.IsNativeSurfaceFocused) return;
        if (_displayId >= 0 && !string.IsNullOrEmpty(e.Text))
        {
            _isLocalImeComposing = false;
            _lastLocalImeActivityUtc = DateTime.UtcNow;
            MeldClientController.Instance.SendControl(_serial, new { type = "ime_commit_text", display_id = _displayId, text = e.Text });
            e.Handled = true;
        }
        EnsureNativeSurfaceFocusIfInteractive();
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_stageOverlay is { IsGameEditMode: true }) return;

        if (e.Key == Key.ImeProcessed)
        {
            _lastLocalImeActivityUtc = DateTime.UtcNow;
            return;
        }

        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.F11 && Keyboard.Modifiers == ModifierKeys.None)
        {
            ToggleFullScreen();
            e.Handled = true;
            return;
        }

        if (key == Key.Escape && ShouldSuppressEscapeAfterIme(_isLocalImeComposing, _lastLocalImeActivityUtc, DateTime.UtcNow))
        {
            if (!_streamHost.IsNativeSurfaceFocused)
            {
                e.Handled = true;
                EnsureNativeSurfaceFocusIfInteractive();
            }
            return;
        }

        if (_displayId >= 0)
        {
            // Custom NavigationShortcuts matched first
            var navMatch = NavigationShortcuts.Match(key, Keyboard.Modifiers);
            if (navMatch.HasValue)
            {
                SendAndroidKey(NavigationShortcuts.KeyCode(navMatch.Value));
                e.Handled = true;
                return;
            }

            // Game Controls Keymapper
            if (TryHandleGameControlsKey(key, isDown: true))
            {
                e.Handled = true;
                return;
            }
        }

        if (_streamHost.IsNativeSurfaceFocused || _displayId < 0) return;
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0 && key == Key.V)
        {
            MeldClientController.Instance.PushDesktopClipboardToDevice(_serial, pasteNow: true, targetDisplayId: _displayId);
            e.Handled = true;
            return;
        }

        int ak = key switch
        {
            Key.Back => 67,
            Key.Delete => 112,
            Key.Return => 66,
            Key.Escape => 111,
            Key.Tab => 61,
            Key.Up => 19,
            Key.Down => 20,
            Key.Left => 21,
            Key.Right => 22,
            >= Key.D0 and <= Key.D9 when !IsEffectivePcKeyboardImeActive && (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) == 0
                => 7 + (key - Key.D0),
            >= Key.NumPad0 and <= Key.NumPad9 when !IsEffectivePcKeyboardImeActive && (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) == 0
                => 7 + (key - Key.NumPad0),
            >= Key.A and <= Key.Z when !IsEffectivePcKeyboardImeActive && (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) == 0
                => 29 + (key - Key.A),
            Key.Space when !IsEffectivePcKeyboardImeActive && (Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) == 0
                => 62,
            _ => 0
        };
        if (ak > 0)
        {
            SendAndroidKey(ak);
            e.Handled = true;
        }
        else
        {
            EnsureNativeSurfaceFocusIfInteractive();
        }
    }

    private void OnWindowPreviewKeyUp(object sender, KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (TryHandleGameControlsKey(key, isDown: false))
        {
            e.Handled = true;
        }
    }

    private void OnWindowPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        Point pt = e.GetPosition(_streamHost);
        bool insideStreamHost = _streamHost.IsMouseOver
            || (_streamHost.IsVisible
                && pt.X >= 0 && pt.Y >= 0
                && pt.X < _streamHost.ActualWidth
                && pt.Y < _streamHost.ActualHeight);
        if (!insideStreamHost) return;

        EnsureNativeSurfaceFocusIfInteractive();
        Dispatcher.BeginInvoke(DispatcherPriority.Input, EnsureNativeSurfaceFocusIfInteractive);

        if (_displayId < 0) return;
        ShortcutMouseButton? mb = e.ChangedButton switch
        {
            MouseButton.Right => ShortcutMouseButton.Right,
            MouseButton.Middle => ShortcutMouseButton.Middle,
            MouseButton.XButton1 => ShortcutMouseButton.X1,
            MouseButton.XButton2 => ShortcutMouseButton.X2,
            _ => null
        };
        if (!mb.HasValue) return;

        var matched = NavigationShortcuts.Match(mb.Value, Keyboard.Modifiers);
        if (matched.HasValue)
        {
            SendAndroidKey(NavigationShortcuts.KeyCode(matched.Value));
            e.Handled = true;
        }
    }

    private void TakeScreenshot()
    {
        var bmp = _streamHost.CaptureLosslessScreenshot();
        if (bmp == null) return;
        try
        {
            Clipboard.SetImage(bmp);
            MeldClientController.Instance.ClipboardLedger.RecordWrite(NativeMethods.GetClipboardSequenceNumber());
            ShowSurfaceHud("无损截图已复制到剪贴板，正在后台保存...");

            string safe = string.Concat((_packageName ?? "PhoneScreen").Where(char.IsLetterOrDigit));
            _ = Task.Run(() =>
            {
                try
                {
                    string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "OpenMeld", "Screenshots");
                    Directory.CreateDirectory(dir);
                    string file = Path.Combine(dir, $"{safe}_{DateTime.Now:yyyyMMdd_HHmmss}.png");
                    using var fs = new FileStream(file, FileMode.Create);
                    var enc = new PngBitmapEncoder();
                    enc.Frames.Add(BitmapFrame.Create(bmp));
                    enc.Save(fs);
                    MeldClientController.Instance.Log($"已保存无损截图并复制到剪贴板: {file}");
                }
                catch { }
            });
        }
        catch { }
    }

    private void ToggleStreamRecording()
    {
        lock (_recLock)
        {
            if (_recordingStream == null)
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "OpenMeld");
                Directory.CreateDirectory(dir);
                string safe = string.Concat((_packageName ?? "PhoneScreen").Where(char.IsLetterOrDigit));
                string path = Path.Combine(dir, $"Rec_{safe}_{DateTime.Now:yyyyMMdd_HHmmss}.h264");
                _recordingStream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
                if (_cachedSpsPps != null)
                {
                    _recordingStream.Write(_cachedSpsPps, 0, _cachedSpsPps.Length);
                }
                _isRecording = true;
                ShowSurfaceHud("已开始硬件 H.264 视频流录制");
                MeldClientController.Instance.Log($"已开始零损耗硬件流录屏: {path}");
            }
            else
            {
                _isRecording = false;
                string saved = _recordingStream.Name;
                _recordingStream.Flush();
                _recordingStream.Dispose();
                _recordingStream = null;
                ShowSurfaceHud("录屏已保存至系统视频目录");
                MeldClientController.Instance.Log($"录屏已保存: {saved}");
            }
        }
    }

    private void RelaunchCurrentFusionApp()
    {
        if (!_isMeldVirtualApp || string.IsNullOrEmpty(_packageName)) return;
        _handedOffToPhysicalDisplay = false;
        _lastHostReportedSecure = false;
        RefreshEffectiveSecureOverlay();
        _launchRecovery.ResetSession();
        _stageOverlay?.HideRelaunchVeil();
        if (_displayId > 0 && !_sessionDisconnectedNeedsReopen)
        {
            _launchRecovery.BeginLaunch(_displayId, _packageName, _userId);
            MeldClientController.Instance.SendControl(_serial, new
            {
                type = "launch_app",
                package_name = _packageName,
                user_id = _userId,
                display_id = _displayId,
                in_meld_window = false
            });
            MeldClientController.Instance.SendControl(_serial, new { type = "request_sync_frame", display_id = _displayId });
        }
        else
        {
            OpenOrRebindFusionVirtualDisplay(_packageName, showLaunchingVeil: false);
        }
        _streamHost.FocusNativeSurface();
    }

    private void OnControlEvent(string serial, JsonNode node)
    {
        if (serial != _serial) return;
        string type = node["type"]?.GetValue<string>() ?? "";

        if (type == "display_opened")
        {
            var match = StreamWindowEventMatcher.EvaluateDisplayOpened(
                _serial,
                _isMeldVirtualApp,
                _displayId,
                _packageName,
                _userId,
                this,
                serial,
                node,
                MeldClientController.Instance.DisplayClaims);

            if (match.Kind == DisplayOpenedMatchKind.ClaimedNewVirtualDisplay)
            {
                int id = match.DisplayId;
                int w = match.Width;
                int h = match.Height;
                int openedDpi = match.Dpi;

                BindDisplayId(id);
                if (!string.IsNullOrEmpty(_packageName))
                {
                    _launchRecovery.BeginLaunch(id, _packageName, _userId);
                }
                Dispatcher.BeginInvoke(() =>
                {
                    _compatIssueBanner.Visibility = Visibility.Collapsed;
                    _stageOverlay?.HideRelaunchVeil();
                    if (w > 0 && h > 0)
                    {
                        int effDpi = openedDpi > 0 ? openedDpi : (_lastSentFusionViewport?.Viewport.DensityDpi ?? 192);
                        bool effPins = _lastSentFusionViewport?.PinsDensity ?? MeldPreferences.Instance.IsCompatibilityEnabledForApp(AppKey);
                        _lastSentFusionViewport = (new MirrorViewport(w, h, effDpi), effPins);
                        if (_hasReceivedFirstFrame)
                        {
                            OnDecodedResolutionUpdated(w, h);
                        }
                        else
                        {
                            ApplyReportedDisplayDimensions(w, h);
                        }
                    }
                    MeldClientController.Instance.SendControl(_serial, new { type = "set_forwarded_insets", display_id = id, top_px = 0 });
                    MeldClientController.Instance.SendControl(_serial, new { type = "set_display_night_mode", display_id = id, dark_mode = _darkModeSyncEnabled });
                    UpdateLayout();
                    RequestMeldDisplayResizeToMatchSurface();
                    _streamHost.FocusNativeSurface();
                });
            }
            else if (match.Kind == DisplayOpenedMatchKind.UpdatedBoundDisplay)
            {
                if (!_isMeldVirtualApp)
                {
                    _displayOpenedAcked = true;
                }
                if (match.Width > 0 && match.Height > 0)
                {
                    int w = match.Width;
                    int h = match.Height;
                    Dispatcher.BeginInvoke(() =>
                    {
                        if (_hasReceivedFirstFrame)
                        {
                            OnDecodedResolutionUpdated(w, h);
                        }
                        else
                        {
                            ApplyReportedDisplayDimensions(w, h);
                        }
                    });
                }
            }
        }
        else if (type == "display_open_failed")
        {
            var (matched, errText) = StreamWindowEventMatcher.EvaluateDisplayOpenFailed(
                _serial,
                _isMeldVirtualApp,
                _displayId,
                _hasReceivedFirstFrame,
                _packageName,
                _userId,
                serial,
                node);

            if (matched)
            {
                Dispatcher.BeginInvoke(() =>
                {
                    StopLaunchWatchdog();
                    _compatIssueText.Text = string.IsNullOrEmpty(errText)
                        ? "画面启动失败，请点击下方按钮重新连接并启动。"
                        : $"画面启动失败：{errText}";
                    _compatIssueBanner.Visibility = Visibility.Visible;
                    EnsureStageOverlay();
                    _stageOverlay?.HideLaunchingVeil();
                    _stageOverlay?.ShowRelaunchVeil(
                        _friendlyAppLabel,
                        _appIcon,
                        ReconnectAndReopenStream,
                        $"{_friendlyAppLabel} 启动失败",
                        "重新连接并启动");
                    SyncOverlayPosition();
                });
            }
        }
        else if (type == "session_disconnected")
        {
            _sessionDisconnectedNeedsReopen = true;
            if (_isMeldVirtualApp && _displayId > 0)
            {
                int oldId = _displayId;
                _displayId = -1;
                MeldClientController.Instance.DisplayClaims.Release(_serial, oldId, this);
                MeldClientController.Instance.UnregisterVideoSink(_serial, oldId);
            }
            else if (!_isMeldVirtualApp)
            {
                _displayOpenedAcked = false;
            }
            Dispatcher.BeginInvoke(() =>
            {
                _handedOffToPhysicalDisplay = false;
                _lastHostReportedSecure = false;
                if (!_isMeldVirtualApp)
                {
                    _deviceKeyguardLocked = false;
                    _deviceKeyguardBouncerSecure = false;
                    _streamHost.SetPcKeyboardMode(IsEffectivePcKeyboardImeActive);
                }
                RefreshEffectiveSecureOverlay();
                _resBadgeText.Text = "重连中";
                ResetFirstFrameAndArmWatchdog();
            });
        }
        else if (type == "display_task_changed" && _isMeldVirtualApp && !string.IsNullOrEmpty(_packageName))
        {
            if (_handedOffToPhysicalDisplay) return;
            int id = node["display_id"]?.GetValue<int>() ?? -1;
            if (id != _displayId) return;

            string rawState = node["state"]?.GetValue<string>() ?? "";
            string? taskPkg = node["package_name"]?.GetValue<string>();
            int taskUid = node["user_id"] != null ? Math.Max(0, node["user_id"]!.GetValue<int>()) : -1;
            var parsedState = FusionLaunchRecovery.ParseTaskState(rawState);
            var ev = _launchRecovery.OnDisplayTaskState(id, parsedState, taskPkg, DateTimeOffset.UtcNow, taskUid);

            if (ev == FusionLaunchEvent.Confirmed || parsedState == MirrorDisplayTask.App)
            {
                _appConfirmedOnVirtualDisplay = true;
                Dispatcher.BeginInvoke(() => _stageOverlay?.HideRelaunchVeil());
            }
            else if (ev == FusionLaunchEvent.AutoRelaunch)
            {
                Dispatcher.BeginInvoke(() =>
                {
                    MeldClientController.Instance.Log($"FusionLaunchRecovery: 检测到 {_packageName} 启动首屏回退，自动重拉起一次");
                    if (!string.IsNullOrEmpty(_packageName))
                    {
                        if (_displayId > 0 && !_sessionDisconnectedNeedsReopen)
                        {
                            _launchRecovery.BeginLaunch(_displayId, _packageName, _userId);
                            MeldClientController.Instance.SendControl(_serial, new
                            {
                                type = "launch_app",
                                package_name = _packageName,
                                user_id = _userId,
                                display_id = _displayId,
                                in_meld_window = false
                            });
                            MeldClientController.Instance.SendControl(_serial, new { type = "request_sync_frame", display_id = _displayId });
                        }
                        else
                        {
                            OpenOrRebindFusionVirtualDisplay(_packageName, showLaunchingVeil: false);
                        }
                    }
                });
            }
            else if (parsedState is MirrorDisplayTask.Home or MirrorDisplayTask.Empty
                     && (_appConfirmedOnVirtualDisplay || !_launchRecovery.IsLaunchInFlight))
            {
                _appConfirmedOnVirtualDisplay = false;
                Dispatcher.BeginInvoke(() =>
                {
                    EnsureStageOverlay();
                    _stageOverlay?.ShowRelaunchVeil(_friendlyAppLabel, _appIcon, RelaunchCurrentFusionApp);
                    SyncOverlayPosition();
                });
            }
        }
        else if (type == "device_hello")
        {
            Dispatcher.BeginInvoke(() =>
            {
                RefreshDynamicWindowIdentity();
                if (!_isMeldVirtualApp)
                {
                    UpdatePhoneRoundedStageMask();
                }
                if (_sessionDisconnectedNeedsReopen)
                {
                    _sessionDisconnectedNeedsReopen = false;
                    if (_isMeldVirtualApp && !string.IsNullOrEmpty(_packageName))
                    {
                        OpenOrRebindFusionVirtualDisplay(_packageName, showLaunchingVeil: !_hasReceivedFirstFrame);
                    }
                    else if (!_isMeldVirtualApp && _autoRequestOpenOnLoaded)
                    {
                        _streamOpenSent = true;
                        _displayOpenedAcked = false;
                        ResetFirstFrameAndArmWatchdog();
                        DispatchOpenDisplayCommand();
                    }
                }
            });
        }
        else if (type == "list_apps_response")
        {
            Dispatcher.BeginInvoke(RefreshDynamicWindowIdentity);
        }
        else if (type == "display_power_changed" && !_isMeldVirtualApp)
        {
            int id = node["display_id"]?.GetValue<int>() ?? 0;
            if (id == 0)
            {
                bool powerOn = node["power_on"]?.GetValue<bool>() ?? true;
                Dispatcher.BeginInvoke(() =>
                {
                    _phoneDisplayPowerOff = !powerOn;
                    RefreshRailActiveStates();
                });
            }
        }
        else if (type == "secure_window_changed")
        {
            int id = node["display_id"]?.GetValue<int>() ?? -1;
            if (id == _displayId)
            {
                bool isSecure = node["is_secure"]?.GetValue<bool>() ?? false;
                Dispatcher.BeginInvoke(() =>
                {
                    _lastHostReportedSecure = isSecure;
                    RefreshEffectiveSecureOverlay();
                });
            }
        }
        else if (type == "compatibility_issue")
        {
            byte code = node["code"]?.GetValue<byte>() ?? 0;
            string msg = node["message"]?.GetValue<string>() ?? "";
            Dispatcher.BeginInvoke(() =>
            {
                string guidance = code switch
                {
                    1 => "检测到小米 / MIUI / 澎湃 OS 拦截触控注入：请在手机「设置 -> 开发者选项」中开启「USB 调试（安全设置）」后重试。",
                    2 => "检测到 OPPO / ColorOS / 一加 权限监控拦截：请在手机「开发者选项」底部开启「禁止权限监控」后重试。",
                    _ => $"设备兼容性提示：{msg}"
                };
                _compatIssueText.Text = guidance;
                _compatIssueBanner.Visibility = Visibility.Visible;
            });
        }
        else if (type == "ime_caret_updated")
        {
            int id = node["display_id"]?.GetValue<int>() ?? 0;
            if (id == _displayId || id == 0)
            {
                bool active = node["active"]?.GetValue<bool>() ?? false;
                if (active)
                {
                    _caretX = node["caret_x"]?.GetValue<float>() ?? 0f;
                    _caretY = node["caret_y"]?.GetValue<float>() ?? 0f;
                    _caretHeight = node["caret_height"]?.GetValue<float>() ?? 24f;
                    _caretDarkAppearance = node["dark_appearance"]?.GetValue<bool>() ?? true;
                    _streamHost.SetAndroidImeCaret(_caretX, _caretY, _caretHeight);
                }
                else
                {
                    Dispatcher.BeginInvoke(() => _stageOverlay?.UpdateImeComposition("", default, 0, 0, 0, true, _remoteWidth, _remoteHeight));
                }
            }
        }
        else if (type == "drag_out_offer_from_android")
        {
            var paths = node["paths"]?.AsArray();
            if (paths != null && paths.Count > 0)
            {
                _ = Task.Run(() =>
                {
                    var downloaded = new List<string>();
                    foreach (var p in paths)
                    {
                        string? rp = p?.GetValue<string>();
                        if (!string.IsNullOrEmpty(rp))
                        {
                            string? local = MeldClientController.Instance.DownloadAndroidFileToTemp(_serial, rp);
                            if (local != null) downloaded.Add(local);
                        }
                    }
                    if (downloaded.Count > 0)
                    {
                        Dispatcher.BeginInvoke(() =>
                        {
                            _stagedDragOutLocalFiles = downloaded;
                            _dragOutText.Text = $"手机已准备 {downloaded.Count} 个文件 ({Path.GetFileName(downloaded[0])}) — 按住直接拖到桌面/文件夹";
                            _dragOutBanner.Visibility = Visibility.Visible;
                        });
                    }
                });
            }
        }
    }

    private void OnKeyguardStateChanged(string serial, int displayId, bool locked, bool bouncerSecure)
    {
        if (!string.Equals(serial, _serial, StringComparison.Ordinal)) return;
        if (_isMeldVirtualApp || _displayId != 0 || displayId != 0) return;

        Dispatcher.BeginInvoke(() =>
        {
            if (_isMeldVirtualApp || _displayId != 0) return;

            bool wasLocked = _deviceKeyguardLocked;
            bool wasBouncerSecure = _deviceKeyguardBouncerSecure;

            _deviceKeyguardLocked = locked;
            _deviceKeyguardBouncerSecure = locked && bouncerSecure;

            RefreshRailActiveStates();
            _streamHost.SetPcKeyboardMode(IsEffectivePcKeyboardImeActive);

            if (_deviceKeyguardLocked)
            {
                if (_isLocalImeComposing)
                {
                    _isLocalImeComposing = false;
                    _stageOverlay?.UpdateImeComposition("", default, 0, 0, 0, true, _remoteWidth, _remoteHeight);
                }
                RefreshEffectiveSecureOverlay();
                if (!wasBouncerSecure && _deviceKeyguardBouncerSecure)
                {
                    ShowSurfaceHud(LockscreenBouncerReadyHud);
                }
            }
            else if (wasLocked)
            {
                _lastHostReportedSecure = false;
                RefreshEffectiveSecureOverlay();
                ShowSurfaceHud(PhoneScreenUnlockedHud);
                MeldClientController.Instance.SendControl(_serial, new { type = "request_sync_frame", display_id = 0 });
            }
            else
            {
                RefreshEffectiveSecureOverlay();
            }
        });
    }

    private void TogglePhysicalDisplayHandoff()
    {
        if (!_isMeldVirtualApp || _displayId <= 0) return;
        if (!_handedOffToPhysicalDisplay)
        {
            _handedOffToPhysicalDisplay = true;
            RefreshEffectiveSecureOverlay();
            MeldClientController.Instance.SendControl(_serial, new
            {
                type = "handoff_to_physical_display",
                display_id = _displayId
            });
            ShowSurfaceHud("已切换至设备物理屏幕操作");
        }
        else
        {
            _handedOffToPhysicalDisplay = false;
            _lastHostReportedSecure = false;
            RefreshEffectiveSecureOverlay();
            MeldClientController.Instance.SendControl(_serial, new
            {
                type = "reclaim_from_physical_display",
                display_id = _displayId
            });
            MeldClientController.Instance.SendControl(_serial, new
            {
                type = "request_sync_frame",
                display_id = _displayId
            });
            ShowSurfaceHud("已从物理屏幕接回此窗口");
        }
        _streamHost.FocusNativeSurface();
    }

    private void OnPhysicalHandoffStateChanged(string serial, int displayId, bool active)
    {
        if (!string.Equals(serial, _serial, StringComparison.Ordinal)) return;
        if (!_isMeldVirtualApp || displayId <= 0 || displayId != _displayId) return;

        Dispatcher.BeginInvoke(() =>
        {
            if (!_isMeldVirtualApp || displayId != _displayId) return;
            bool wasHandedOff = _handedOffToPhysicalDisplay;
            _handedOffToPhysicalDisplay = active;
            if (!active && wasHandedOff)
            {
                _lastHostReportedSecure = false;
                MeldClientController.Instance.SendControl(_serial, new { type = "request_sync_frame", display_id = _displayId });
            }
            RefreshEffectiveSecureOverlay();
        });
    }

    private void RefreshEffectiveSecureOverlay()
    {
        if (_isMeldVirtualApp)
        {
            if (_handedOffToPhysicalDisplay)
            {
                StopLaunchWatchdog();
                EnsureStageOverlay();
                _stageOverlay?.HideLaunchingVeil();
                _stageOverlay?.HideRelaunchVeil();
                _stageOverlay?.SetSecureWindow(true, PhysicalHandoffActiveCaption);
                SyncOverlayPosition();
                return;
            }

            if (_lastHostReportedSecure)
            {
                EnsureStageOverlay();
                _stageOverlay?.SetSecureWindow(true, FusionSecureWindowCaption);
                SyncOverlayPosition();
                return;
            }

            if (_stageOverlay != null)
            {
                _stageOverlay.SetSecureWindow(false);
                SyncOverlayPosition();
            }
            return;
        }

        if (_displayId == 0 && _deviceKeyguardLocked)
        {
            if (_deviceKeyguardBouncerSecure)
            {
                StopLaunchWatchdog();
                EnsureStageOverlay();
                _stageOverlay?.HideLaunchingVeil();
                _stageOverlay?.HideRelaunchVeil();
                _stageOverlay?.SetSecureWindow(true, LockscreenBouncerSecureCaption);
                SyncOverlayPosition();
            }
            else if (_stageOverlay != null)
            {
                _stageOverlay.SetSecureWindow(false);
                SyncOverlayPosition();
            }
            return;
        }

        if (!_lastHostReportedSecure && _stageOverlay == null) return;
        EnsureStageOverlay();
        _stageOverlay?.SetSecureWindow(_lastHostReportedSecure);
        SyncOverlayPosition();
    }

    private void SendAndroidKey(int keycode)
    {
        if (_displayId < 0) return;
        MeldClientController.Instance.SendFastInputTimed(_serial, 2, _displayId, 0, 0, 0, 0, 0, 0, 0, 0, keycode, 0, 0u);
        MeldClientController.Instance.SendFastInputTimed(_serial, 2, _displayId, 1, 0, 0, 0, 0, 0, 0, 0, keycode, 0, 15_000u);
        _streamHost.FocusNativeSurface();
    }

    private void OnFileTransferProgress(string serial, string fileName, long doneBytes, long totalBytes, bool completed)
    {
        if (serial != _serial || !completed) return;
        // Surface HUD feedback is shown on drop completion; no extra per-chunk overlay wakeups so DirectFlip stays uninterrupted.
    }

    private void OnWindowPreviewDragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)
            || e.Data.GetData(DataFormats.FileDrop) is not string[] files
            || files.Length == 0)
        {
            return;
        }
        bool isPkg = files.Any(f => Path.GetExtension(f).ToLowerInvariant() is ".apk" or ".apks" or ".apkm" or ".xapk");
        string hint = isPkg
            ? (files.Length > 1 ? $"松开打开批量安装队列 ({files.Length} 个安装包)" : "松开打开 APK / XAPK 安装包检查器")
            : $"松开将 {files.Length} 个文件发送至手机 Download/OpenMeld";
        EnsureStageOverlay();
        _stageOverlay?.SetDropTargetHighlight(true, hint);
        SyncOverlayPosition();
        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
    }

    private void OnWindowDragLeave(object sender, DragEventArgs e)
    {
        _stageOverlay?.SetDropTargetHighlight(false);
    }

    private void OnFileDroppedIntoWindow(object sender, DragEventArgs e)
    {
        _stageOverlay?.SetDropTargetHighlight(false);
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0) return;

        var pkgFiles = files.Where(f => Path.GetExtension(f).ToLowerInvariant() is ".apk" or ".apks" or ".apkm" or ".xapk").ToArray();
        if (pkgFiles.Length > 1)
        {
            PackageBatchWindow.Open(pkgFiles, _serial);
            return;
        }
        if (pkgFiles.Length == 1)
        {
            PackageWindow.Open(pkgFiles[0], _serial);
            return;
        }

        if (files.Any(Directory.Exists))
        {
            ShowSurfaceHud("文件夹请直接拖入资源管理器 OpenMeld 挂载盘");
            return;
        }

        if (files.Length > 10)
        {
            ShowSurfaceHud("单次最多拖入 10 个文件，批量传输请使用资源管理器挂载盘");
            return;
        }

        var pt = e.GetPosition(_streamHost);
        int targetDisp = Math.Max(0, _displayId);
        ShowSurfaceHud($"正在发送 {files.Length} 个文件至手机 Download/OpenMeld...");

        _ = Task.Run(() =>
        {
            int okCount = 0;
            foreach (string f in files)
            {
                if (File.Exists(f) && MeldClientController.Instance.UploadDroppedFileToAndroid(_serial, targetDisp, f, (float)pt.X, (float)pt.Y))
                {
                    okCount++;
                }
            }
            if (okCount > 0)
            {
                Dispatcher.BeginInvoke(() => ShowSurfaceHud($"已保存 {okCount} 个文件至手机 Download/OpenMeld"));
            }
        });
    }

    private void OnDragOutBannerMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_stagedDragOutLocalFiles.Count == 0) return;
        var dataObj = new DataObject();
        var col = new StringCollection();
        col.AddRange(_stagedDragOutLocalFiles.ToArray());
        dataObj.SetFileDropList(col);
        DragDrop.DoDragDrop(_dragOutBanner, dataObj, DragDropEffects.Copy);
        _dragOutBanner.Visibility = Visibility.Collapsed;
    }

    protected override void OnClosed(EventArgs e)
    {
        ReleaseAllHeldGameInputs();
        StopLaunchWatchdog();
        _resizeThrottleTimer.Stop();
        _zoomCommitTimer.Stop();
        _resizeBadgeSettleTimer.Stop();
        _presentationHoldReleaseTimer.Stop();
        _smoothResizeAnimTimer.Stop();
        _frameAckTimer.Stop();

        MeldClientController.Instance.UnregisterOpenMirrorWindow(this);
        MeldPreferences.Instance.CompatibilityChanged -= OnGlobalCompatibilityPreferenceChanged;
        MeldClientController.Instance.ControlMessageReceived -= OnControlEvent;
        MeldClientController.Instance.KeyguardStateChanged -= OnKeyguardStateChanged;
        MeldClientController.Instance.PhysicalHandoffStateChanged -= OnPhysicalHandoffStateChanged;
        MeldClientController.Instance.FileTransferProgressChanged -= OnFileTransferProgress;

        _isRecording = false;
        if (_stageOverlay != null)
        {
            try { _stageOverlay.Close(); } catch { }
            _stageOverlay = null;
        }

        if (!_isMeldVirtualApp && _phoneDisplayPowerOff)
        {
            MeldClientController.Instance.SendControl(_serial, new
            {
                type = "set_display_power",
                display_id = 0,
                power_on = true
            });
        }

        if (_audioForwardingActive)
        {
            MeldClientController.Instance.SetAudioForwarding(_serial, false);
        }

        lock (_recLock)
        {
            _recordingStream?.Dispose();
            _recordingStream = null;
        }

        if (_displayId >= 0)
        {
            string? closeMode = ResolveCloseDisplayMode(
                _isMeldVirtualApp,
                _displayId,
                _handedOffToPhysicalDisplay,
                _fusionCloseDisposition);
            MeldClientController.Instance.DisplayClaims.Release(_serial, _displayId, this);
            MeldClientController.Instance.UnregisterVideoSink(_serial, _displayId);
            if (closeMode != null)
            {
                MeldClientController.Instance.SendControl(_serial, new { type = "close_display", display_id = _displayId, close_mode = closeMode });
            }
            else
            {
                MeldClientController.Instance.SendControl(_serial, new { type = "close_display", display_id = _displayId });
            }
        }
        base.OnClosed(e);
    }
}
