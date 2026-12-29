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
/// 1:1 AndroMeld 2.1.1-3 parity Fluent Android window supporting BOTH:
/// - FusionWindow mode (_isMeldVirtualApp):
///   Unified 36px custom WindowChrome header (`[← 返回]` capsule + `[App Icon + App Title]` + `[⋯]` flyout menu + `[— □ ✕]`),
///   100% edge-to-edge crisp Android app canvas below the header (zero cluttered multi-row toolbar, zero bottom bar),
///   1.5x dp-invariant HiDPI supersampling on 1080p/96-DPI desktop monitors, 12 Mbps low-latency H.264,
///   post-layout stream launch, 140ms live-resize throttle, 50%..150% Zoom, 3-scope Compatibility Resolution, and F11 Fullscreen.
/// - PhoneScreenWindow mode (!_isMeldVirtualApp):
///   Unified 34px minimal custom WindowChrome header + sleek 44px vertical vector-icon side rail (`Pin, Screen Off, Rotate, Screenshot, Audio, More` + `Recents, Home, Back`),
///   exact PhoneScreenSizing.Constrain WM_SIZING aspect lock, 520ms RotationFrost, and physical OLED Screen-Off with auto-restore.
/// - Zero-latency local floating glass ImeCompositionOverlay, cursor-anchored IMM32/TSF IME, 4px click micro-jitter deadzone,
///   per-display Android PowerManager WakeLock + wake-on-input, and zero-OOM streaming drag-and-drop.
/// </summary>
public sealed class AndroidStreamWindow : Window
{
    private const double FusionHeaderHeightDip = 36.0;
    private const double PhoneHeaderHeightDip = 34.0;
    private const double PhoneRailTotalWidthDip = 52.0;

    private static int _fusionSlotCounter;

    private readonly string _serial;
    private int _displayId;
    private readonly bool _isMeldVirtualApp;
    private readonly string? _packageName;
    private readonly int _fusionSlot;
    private readonly bool _autoRequestOpenOnLoaded;
    private bool _streamOpenSent;

    private int _remoteWidth = 960;
    private int _remoteHeight = 2080;
    private double _aspect = PhoneScreenSizing.FallbackPortraitAspect;
    private bool _landscape;
    private bool _hasReceivedFirstFrame;
    private bool _programmaticSizing;
    private bool _userInteractiveResizing;

    // FusionWindow state
    private double _zoom = 1.0;
    private readonly FusionLaunchRecovery _launchRecovery = new();
    private MirrorViewport? _pendingResizeTarget;
    private DateTimeOffset _lastLiveResizeSentAt = DateTimeOffset.MinValue;
    private readonly DispatcherTimer _resizeThrottleTimer;
    private readonly DispatcherTimer _zoomCommitTimer;
    private readonly DispatcherTimer _resizeBadgeSettleTimer;

    // PhoneScreenWindow physical OLED power state & audio state
    private bool _phoneDisplayPowerOff;
    private bool _audioForwardingActive;
    private float _audioVolume = 0.02f; // Mandatory 2% initial safe volume clamp

    // IME caret & bridge state
    private float _caretX;
    private float _caretY;
    private float _caretHeight = 24f;
    private bool _caretDarkAppearance = true;
    private bool _imeBridgeEnabled = true;

    // Coalesced frame_ack flow control
    private ulong _cumulativeVideoBytes;
    private ulong _lastAckedVideoBytes;
    private readonly DispatcherTimer _frameAckTimer;

    // Fullscreen state (F11)
    private bool _isFullScreen;
    private WindowState _preFullScreenState;
    private Rect _preFullScreenBounds;

    // Adaptive luma state
    private bool _lightAppHeaderDetected;

    private readonly Border _outerChromeBorder;
    private readonly Border _headerBar;
    private readonly TextBlock _titleTextBlock;
    private readonly Border _compatIssueBanner;
    private readonly TextBlock _compatIssueText;
    private readonly Border _dragOutBanner;
    private readonly TextBlock _dragOutText;
    private readonly TextBlock _resBadgeText;
    private readonly Border? _phoneRailHost;
    private readonly StreamHostControl _streamHost;
    private StreamStageOverlayWindow? _stageOverlay;
    private List<string> _stagedDragOutLocalFiles = new();

    private byte[]? _cachedSpsPps;
    private FileStream? _recordingStream;
    private readonly object _recLock = new();

    private readonly Button _maxRestoreCaptionBtn;
    private Button? _imeCapsuleBtn;
    private Button? _moreMenuBtn;
    private Button? _railPinBtn;
    private Button? _railPowerBtn;
    private Button? _railAudioBtn;
    private Button? _railMoreBtn;

    public string AppKey => $"{_serial}/{_packageName ?? "main"}";

    public AndroidStreamWindow(
        string serial,
        int initialDisplayId,
        bool isMeldVirtualApp,
        string title,
        string? packageName = null,
        ImageSource? appIcon = null,
        int? explicitSlot = null,
        bool autoRequestOpenOnLoaded = false)
    {
        _serial = serial;
        _displayId = initialDisplayId;
        _isMeldVirtualApp = isMeldVirtualApp;
        _packageName = packageName;
        _autoRequestOpenOnLoaded = autoRequestOpenOnLoaded;

        int nextSlot = isMeldVirtualApp
            ? (explicitSlot ?? (((Interlocked.Increment(ref _fusionSlotCounter) - 1) % 8) + 1))
            : 1;
        _fusionSlot = Math.Max(1, nextSlot);

        Title = title;
        if (appIcon != null) Icon = appIcon;

        // Custom borderless Fluent WindowChrome (eliminates redundant OS titlebar on both Win10 & Win11)
        WindowStyle = WindowStyle.SingleBorderWindow;
        ResizeMode = ResizeMode.CanResize;
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = isMeldVirtualApp ? FusionHeaderHeightDip : PhoneHeaderHeightDip,
            CornerRadius = new CornerRadius(10),
            GlassFrameThickness = new Thickness(1),
            ResizeBorderThickness = new Thickness(6),
            UseAeroCaptionButtons = false
        });

        if (_isMeldVirtualApp)
        {
            _zoom = MeldPreferences.Instance.GetFusionZoom(AppKey);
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
            var (initW, initH) = PhoneScreenSizing.ContentSize(initVideoH, _aspect, 62.0, PhoneHeaderHeightDip + 10.0);
            Width = Math.Round(initW);
            Height = Math.Round(initH);
            MinWidth = 280;
            MinHeight = 340;
            WindowStartupLocation = WindowStartupLocation.Manual;
        }

        AllowDrop = true;
        Background = FluentTheme.CanvasBrush;
        Foreground = FluentTheme.TextPrimaryBrush;

        var rootGrid = new Grid();
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 0: Sleek Unified 34/36px Header
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 1: Compatibility issue banner
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 2: Drag-out banner
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 3: Edge-to-edge Stage (+ Side Rail on PhoneScreen)

        // ==================== Row 0: Unified Fluent Titlebar ====================
        _headerBar = new Border
        {
            Height = _isMeldVirtualApp ? FusionHeaderHeightDip : PhoneHeaderHeightDip,
            Background = FluentTheme.HeaderBrush,
            BorderBrush = FluentTheme.BorderBrushSubtle,
            BorderThickness = new Thickness(0, 0, 0, 1)
        };

        var headerGrid = new Grid();
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // 0: Back capsule (Fusion) + Icon
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }); // 1: Title
        headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // 2: Capsules + Caption buttons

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
                ToolTip = "返回上一级 (快捷键: Esc，右键打开导航菜单)",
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

        if (appIcon != null)
        {
            leftHeaderStack.Children.Add(new Border
            {
                Width = 18,
                Height = 18,
                CornerRadius = new CornerRadius(4.5),
                ClipToBounds = true,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 7, 0),
                Child = new Image { Source = appIcon, Width = 18, Height = 18, Stretch = Stretch.UniformToFill }
            });
        }
        else
        {
            var fallbackGlyph = FluentTheme.Icon(
                _isMeldVirtualApp ? FluentIconKind.WindowFusion : FluentIconKind.Phone,
                14.0,
                FluentTheme.AccentBrush);
            fallbackGlyph.Margin = new Thickness(2, 0, 7, 0);
            leftHeaderStack.Children.Add(fallbackGlyph);
        }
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
        var resPillBtn = new Button
        {
            Style = FluentTheme.TryGetStyle("FluentCapsuleButton"),
            Height = 22,
            Padding = new Thickness(7, 1, 7, 1),
            Background = new SolidColorBrush(Color.FromArgb(20, 255, 255, 255)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(28, 255, 255, 255)),
            Content = _resBadgeText,
            ToolTip = "当前高清视频流分辨率（点击立即刷新关键帧）",
            Focusable = false,
            Margin = new Thickness(0, 0, 5, 0)
        };
        WindowChrome.SetIsHitTestVisibleInChrome(resPillBtn, true);
        resPillBtn.Click += (_, _) =>
        {
            if (_displayId >= 0)
            {
                MeldClientController.Instance.SendControl(_serial, new { type = "request_sync_frame", display_id = _displayId });
            }
            _streamHost?.FocusNativeSurface();
        };
        rightHeaderStack.Children.Add(resPillBtn);

        if (_isMeldVirtualApp)
        {
            _imeCapsuleBtn = new Button
            {
                Style = FluentTheme.TryGetStyle("FluentCapsuleButton"),
                Width = 30,
                Padding = new Thickness(0),
                Content = FluentTheme.Icon(FluentIconKind.Keyboard, 13.5, FluentTheme.AccentBrush),
                ToolTip = "电脑输入法直通已开启（点击可切换为手机屏幕软键盘）",
                Focusable = false,
                Margin = new Thickness(0, 0, 5, 0)
            };
            WindowChrome.SetIsHitTestVisibleInChrome(_imeCapsuleBtn, true);
            _imeCapsuleBtn.Click += (_, _) => ToggleImeBridge();
            rightHeaderStack.Children.Add(_imeCapsuleBtn);

            _moreMenuBtn = new Button
            {
                Style = FluentTheme.TryGetStyle("FluentCapsuleButton"),
                Width = 32,
                Padding = new Thickness(0),
                Content = FluentTheme.Icon(FluentIconKind.MoreHorizontal, 14.5, FluentTheme.TextPrimaryBrush),
                ToolTip = "更多窗口控制（缩放、兼容分辨率、旋转、截图、录屏、音频、置顶、全屏）",
                Focusable = false,
                Margin = new Thickness(0, 0, 6, 0)
            };
            WindowChrome.SetIsHitTestVisibleInChrome(_moreMenuBtn, true);
            _moreMenuBtn.Click += (_, _) => OpenMoreOptionsFlyout(_moreMenuBtn);
            rightHeaderStack.Children.Add(_moreMenuBtn);
        }

        // Native Fluent Caption Buttons (Minimize / Maximize-Restore / Close)
        var minBtn = new Button
        {
            Style = FluentTheme.TryGetStyle("FluentCaptionButton"),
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
            Height = _headerBar.Height,
            Content = FluentTheme.Icon(FluentIconKind.Close, 11.5, FluentTheme.TextSecondaryBrush),
            ToolTip = "关闭",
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

        // ==================== Row 3: Direct Win32 + D3D11VA Surface (& Side Rail on PhoneScreen) ====================
        _streamHost = new StreamHostControl();
        _streamHost.FastInputGenerated += (kind, action, pointers, x1, y1, x2, y2, sx, sy, kc, meta, timingUs) =>
        {
            if (_displayId >= 0)
            {
                MeldClientController.Instance.SendFastInputTimed(_serial, kind, _displayId, action, pointers, x1, y1, x2, y2, sx, sy, kc, meta, timingUs);
            }
        };
        _streamHost.ImeComposingChanged += comp =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (_stageOverlay != null)
                {
                    _stageOverlay.SyncBoundsToHost(this, _streamHost);
                    _stageOverlay.UpdateImeComposition(
                        comp,
                        _streamHost.GetVideoRectDip(),
                        _caretX,
                        _caretY,
                        _caretHeight,
                        _caretDarkAppearance,
                        _remoteWidth,
                        _remoteHeight);
                }
            });
        };
        _streamHost.ImeTextCommitted += txt =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                _stageOverlay?.UpdateImeComposition("", default, 0, 0, 0, true, _remoteWidth, _remoteHeight);
            });
            if (_displayId >= 0)
            {
                MeldClientController.Instance.SendControl(_serial, new { type = "ime_commit_text", display_id = _displayId, text = txt });
            }
        };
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

        if (_isMeldVirtualApp)
        {
            // 100% Edge-to-Edge app canvas (1:1 AndroMeld FusionWindow)
            Grid.SetRow(_streamHost, 3);
            rootGrid.Children.Add(_streamHost);
        }
        else
        {
            // PhoneScreenWindow: Sleek Bezel + 44px Vertical Vector Side Rail
            var phoneBodyGrid = new Grid();
            phoneBodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            phoneBodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(PhoneRailTotalWidthDip) });

            var bezelFrame = new Border
            {
                Margin = new Thickness(6, 4, 2, 6),
                Background = Brushes.Black,
                BorderBrush = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                Child = _streamHost
            };
            Grid.SetColumn(bezelFrame, 0);
            phoneBodyGrid.Children.Add(bezelFrame);

            _phoneRailHost = BuildPhoneScreenSideRail();
            Grid.SetColumn(_phoneRailHost, 1);
            phoneBodyGrid.Children.Add(_phoneRailHost);

            Grid.SetRow(phoneBodyGrid, 3);
            rootGrid.Children.Add(phoneBodyGrid);
        }

        _outerChromeBorder = new Border
        {
            Background = FluentTheme.CanvasBrush,
            BorderBrush = FluentTheme.BorderBrushSubtle,
            BorderThickness = new Thickness(1),
            Child = rootGrid
        };
        Content = _outerChromeBorder;

        // 140 ms live-resize throttle timer for FusionWindow
        _resizeThrottleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(140) };
        _resizeThrottleTimer.Tick += (_, _) =>
        {
            _resizeThrottleTimer.Stop();
            RequestMeldDisplayResizeToMatchSurface();
        };

        // 300 ms zoom commit debounce
        _zoomCommitTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _zoomCommitTimer.Tick += (_, _) =>
        {
            _zoomCommitTimer.Stop();
            RequestMeldDisplayResizeToMatchSurface(force: true);
        };

        // Resize badge settle fallback timer
        _resizeBadgeSettleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
        _resizeBadgeSettleTimer.Tick += (_, _) =>
        {
            _resizeBadgeSettleTimer.Stop();
            _pendingResizeTarget = null;
            _stageOverlay?.HideResizeBadge();
        };

        // Coalesced frame_ack flow-control timer (45ms interval)
        _frameAckTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(45) };
        _frameAckTimer.Tick += (_, _) => FlushCoalescedFrameAck();
        _frameAckTimer.Start();

        SizeChanged += (_, _) =>
        {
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
            SyncOverlayPosition();
        };

        Loaded += (_, _) =>
        {
            PlaceWindowInitially();
            UpdateLayout();
            EnsureStageOverlay();
            SyncOverlayPosition();
            SendInitialOpenRequestIfNeeded();
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () => _streamHost.FocusNativeSurface());
        };
        Activated += (_, _) =>
        {
            SyncOverlayPosition();
            Dispatcher.BeginInvoke(DispatcherPriority.Input, () => _streamHost.FocusNativeSurface());
        };
        PreviewTextInput += OnWindowFallbackTextInput;
        PreviewKeyDown += OnWindowPreviewKeyDown;
        Drop += OnFileDroppedIntoWindow;

        SourceInitialized += (_, _) =>
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            NativeMethods.om_window_apply_fluent_chrome(hwnd, 1);
            HwndSource.FromHwnd(hwnd)?.AddHook(TopWindowWndProc);
        };

        MeldPreferences.Instance.CompatibilityChanged += OnGlobalCompatibilityPreferenceChanged;
        MeldClientController.Instance.ControlMessageReceived += OnControlEvent;
        if (_displayId >= 0)
        {
            BindDisplayId(_displayId);
        }
    }

    private Border BuildPhoneScreenSideRail()
    {
        var railDock = new Grid { Margin = new Thickness(4, 4, 6, 6) };
        railDock.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        railDock.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        railDock.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Top Tool Capsule Group
        var topStack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        _railPinBtn = CreateRailIconBtn(FluentIconKind.Pin, "窗口置顶", () =>
        {
            Topmost = !Topmost;
            RefreshRailActiveStates();
        });
        topStack.Children.Add(_railPinBtn);

        _railPowerBtn = CreateRailIconBtn(FluentIconKind.Moon, "镜像时关闭手机物理 OLED 屏幕省电防窥（关窗自动亮屏）", TogglePhonePhysicalDisplayPower);
        topStack.Children.Add(_railPowerBtn);

        topStack.Children.Add(CreateRailIconBtn(FluentIconKind.Rotate, "一键横竖屏旋转", ToggleOrientation));
        topStack.Children.Add(CreateRailIconBtn(FluentIconKind.Screenshot, "无损截图复制到剪贴板并保存", TakeScreenshot));

        _railAudioBtn = CreateRailIconBtn(FluentIconKind.VolumeOff, "电脑音频转发（默认 2% 最低安全音量）", () =>
        {
            SetWindowAudioForwarding(!_audioForwardingActive, _audioVolume);
        });
        topStack.Children.Add(_railAudioBtn);

        _railMoreBtn = CreateRailIconBtn(FluentIconKind.MoreHorizontal, "更多选项（录屏、电脑输入法、音量调节、全屏 F11）", () =>
        {
            if (_railMoreBtn != null) OpenMoreOptionsFlyout(_railMoreBtn);
        });
        topStack.Children.Add(_railMoreBtn);

        var topPill = new Border
        {
            CornerRadius = new CornerRadius(12),
            Background = FluentTheme.SurfaceBrush,
            BorderBrush = FluentTheme.BorderBrushSubtle,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(3, 4, 3, 4),
            Child = topStack
        };
        Grid.SetRow(topPill, 0);
        railDock.Children.Add(topPill);

        // Bottom Android Navigation Capsule Group (Recents / Home / Back, 1:1 PhoneScreenWindow)
        var navStack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        navStack.Children.Add(CreateRailIconBtn(FluentIconKind.Recents, "多任务视图 (Ctrl+Shift+R)", () => SendAndroidKey(187)));
        navStack.Children.Add(CreateRailIconBtn(FluentIconKind.Home, "返回手机主桌面 (Ctrl+Shift+H)", () => SendAndroidKey(3)));
        navStack.Children.Add(CreateRailIconBtn(FluentIconKind.Back, "返回上一级 (Esc)", () => SendAndroidKey(4)));

        var navPill = new Border
        {
            CornerRadius = new CornerRadius(12),
            Background = FluentTheme.SurfaceBrush,
            BorderBrush = FluentTheme.BorderBrushSubtle,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(3, 4, 3, 4),
            VerticalAlignment = VerticalAlignment.Bottom,
            Child = navStack
        };
        Grid.SetRow(navPill, 2);
        railDock.Children.Add(navPill);

        return new Border { Child = railDock };
    }

    private Button CreateRailIconBtn(FluentIconKind icon, string tooltip, Action onClick)
    {
        var btn = new Button
        {
            Style = FluentTheme.TryGetStyle("FluentRailButton"),
            Content = FluentTheme.Icon(icon, 14.5, FluentTheme.TextPrimaryBrush),
            ToolTip = tooltip,
            Focusable = false,
            Margin = new Thickness(0, 1, 0, 1)
        };
        btn.Click += (_, _) =>
        {
            onClick();
            _streamHost?.FocusNativeSurface();
        };
        return btn;
    }

    private void RefreshRailActiveStates()
    {
        if (_railPinBtn != null)
        {
            _railPinBtn.Content = FluentTheme.Icon(
                FluentIconKind.Pin, 14.5, Topmost ? FluentTheme.AccentBrush : FluentTheme.TextPrimaryBrush);
            _railPinBtn.Background = Topmost ? FluentTheme.AccentSoftBrush : Brushes.Transparent;
        }
        if (_railPowerBtn != null)
        {
            _railPowerBtn.Content = FluentTheme.Icon(
                _phoneDisplayPowerOff ? FluentIconKind.Sun : FluentIconKind.Moon,
                14.5,
                _phoneDisplayPowerOff ? FluentTheme.AccentBrush : FluentTheme.TextPrimaryBrush);
            _railPowerBtn.Background = _phoneDisplayPowerOff ? FluentTheme.AccentSoftBrush : Brushes.Transparent;
        }
        if (_railAudioBtn != null)
        {
            _railAudioBtn.Content = FluentTheme.Icon(
                _audioForwardingActive ? FluentIconKind.Volume : FluentIconKind.VolumeOff,
                14.5,
                _audioForwardingActive ? FluentTheme.SuccessBrush : FluentTheme.TextPrimaryBrush);
            _railAudioBtn.Background = _audioForwardingActive
                ? new SolidColorBrush(Color.FromArgb(46, 34, 197, 94))
                : Brushes.Transparent;
            _railAudioBtn.ToolTip = _audioForwardingActive
                ? $"音频转发已开启 ({(int)Math.Round(_audioVolume * 100)}%)"
                : "电脑音频转发（默认 2% 最低安全音量）";
        }
    }

    private void OpenQuickNavContextMenu(FrameworkElement anchor)
    {
        var menu = new ContextMenu();
        var mBack = new MenuItem { Header = "返回上一级", InputGestureText = "Esc" };
        mBack.Click += (_, _) => SendAndroidKey(4);
        var mHome = new MenuItem { Header = "回到桌面主页", InputGestureText = "Ctrl+Shift+H" };
        mHome.Click += (_, _) => SendAndroidKey(3);
        var mRecents = new MenuItem { Header = "多任务切换", InputGestureText = "Ctrl+Shift+R" };
        mRecents.Click += (_, _) => SendAndroidKey(187);

        menu.Items.Add(mBack);
        menu.Items.Add(mHome);
        menu.Items.Add(mRecents);
        menu.Closed += (_, _) => _streamHost.FocusNativeSurface();
        menu.PlacementTarget = anchor;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void OpenMoreOptionsFlyout(FrameworkElement anchor)
    {
        var menu = new ContextMenu();

        if (_isMeldVirtualApp)
        {
            int zoomPct = (int)Math.Round(_zoom * 100);
            var zoomHeader = new MenuItem
            {
                Header = $"界面缩放比例：{zoomPct}%",
                IsEnabled = false
            };
            menu.Items.Add(zoomHeader);

            var mZoomOut = new MenuItem { Header = "缩小界面 (-10%)", IsEnabled = _zoom > MirrorViewport.MinimumZoom + 0.01 };
            mZoomOut.Click += (_, _) => SetFusionZoom(_zoom - MirrorViewport.ZoomStep);
            menu.Items.Add(mZoomOut);

            var mZoomReset = new MenuItem { Header = "重置默认缩放 (100%)", IsChecked = Math.Abs(_zoom - 1.0) < 0.01 };
            mZoomReset.Click += (_, _) => SetFusionZoom(1.0);
            menu.Items.Add(mZoomReset);

            var mZoomIn = new MenuItem { Header = "放大界面 (+10%)", IsEnabled = _zoom < MirrorViewport.MaximumZoom - 0.01 };
            mZoomIn.Click += (_, _) => SetFusionZoom(_zoom + MirrorViewport.ZoomStep);
            menu.Items.Add(mZoomIn);

            menu.Items.Add(new Separator());

            // 3-Scope Compatibility Resolution Submenu (1:1 FusionWindow MoreMenu)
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
            menu.Items.Add(new Separator());
        }

        // PC Keyboard / IME Bridge Toggle
        var mIme = new MenuItem
        {
            Header = "使用电脑键盘与中文输入法直通",
            IsCheckable = true,
            IsChecked = _imeBridgeEnabled
        };
        mIme.Click += (_, _) => ToggleImeBridge();
        menu.Items.Add(mIme);

        // Audio Forwarding & Safe Volume Submenu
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

        // Rotate, Screenshot, Record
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

        if (_isMeldVirtualApp)
        {
            var navSub = new MenuItem { Header = "Android 系统导航键" };
            var nBack = new MenuItem { Header = "返回", InputGestureText = "Esc" };
            nBack.Click += (_, _) => SendAndroidKey(4);
            var nHome = new MenuItem { Header = "主页", InputGestureText = "Ctrl+Shift+H" };
            nHome.Click += (_, _) => SendAndroidKey(3);
            var nRec = new MenuItem { Header = "多任务", InputGestureText = "Ctrl+Shift+R" };
            nRec.Click += (_, _) => SendAndroidKey(187);
            navSub.Items.Add(nBack);
            navSub.Items.Add(nHome);
            navSub.Items.Add(nRec);
            menu.Items.Add(navSub);
        }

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

        menu.Closed += (_, _) => _streamHost.FocusNativeSurface();
        menu.PlacementTarget = anchor;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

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

    private void SendInitialOpenRequestIfNeeded()
    {
        if (!_autoRequestOpenOnLoaded || _streamOpenSent) return;
        _streamOpenSent = true;

        if (_isMeldVirtualApp && !string.IsNullOrEmpty(_packageName))
        {
            var vp = ComputeCurrentFusionViewport(out bool pinsDensity);
            MeldClientController.Instance.SendControl(_serial, new
            {
                type = "open_meld_app_display",
                package_name = _packageName,
                width = vp.Width,
                height = vp.Height,
                dpi = vp.DensityDpi,
                bitrate_bps = 12_000_000,
                pins_density = pinsDensity
            });
        }
        else if (!_isMeldVirtualApp)
        {
            MeldClientController.Instance.SendControl(_serial, new
            {
                type = "open_main_display",
                max_size = 1920,
                bitrate_bps = 12_000_000,
                max_fps = 60
            });
        }
    }

    /// <summary>
    /// Computes exact Fusion VirtualDisplay dimensions &amp; densityDpi.
    /// On 100%/125% desktop monitors (scaleX &lt; 1.5), applies dp-invariant 1.5x HiDPI supersampling
    /// (scaling both physical pixels and rasterizationScale equally so Android dp layout geometry is 100% invariant
    /// while vector text/icons render at crisp 192+ dpi HD resolution and downsample cleanly via GPU VideoProcessorBlt).
    /// </summary>
    public MirrorViewport ComputeCurrentFusionViewport(out bool pinsDensity)
    {
        var dpiInfo = VisualTreeHelper.GetDpi(this);
        double scaleX = dpiInfo.DpiScaleX > 0.1 ? dpiInfo.DpiScaleX : 1.0;
        double scaleY = dpiInfo.DpiScaleY > 0.1 ? dpiInfo.DpiScaleY : 1.0;

        var (clientPxW, clientPxH) = _streamHost.GetPhysicalClientSize();
        double physW;
        double physH;
        if (clientPxW >= 96 && clientPxH >= 96)
        {
            physW = clientPxW;
            physH = clientPxH;
        }
        else
        {
            double surfDipW = _streamHost.ActualWidth > 64 ? _streamHost.ActualWidth : Math.Max(288.0 * _zoom, Width - 2.0);
            double surfDipH = _streamHost.ActualHeight > 64 ? _streamHost.ActualHeight : Math.Max(288.0 * _zoom, Height - FusionHeaderHeightDip - 2.0);
            physW = surfDipW * scaleX;
            physH = surfDipH * scaleY;
        }

        pinsDensity = MeldPreferences.Instance.IsCompatibilityEnabledForApp(AppKey);
        if (pinsDensity)
        {
            int phoneDpi = MeldClientController.Instance.GetDevicePhoneDensityDpi(_serial);
            return MirrorViewport.Compatible(physW, physH, phoneDpi, _zoom);
        }

        double superSample = scaleX < 1.5 ? Math.Clamp(1.5 / scaleX, 1.0, 1.5) : 1.0;
        return MirrorViewport.ForWindow(
            physW * superSample,
            physH * superSample,
            scaleX * superSample,
            _zoom,
            1600);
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

                double cascade = (_fusionSlot - 1) * 28.0;
                Width = Math.Round(totalW);
                Height = Math.Round(totalH);
                Left = Math.Clamp(workDip.Left + (workDip.Width - Width) / 2.0 + cascade, workDip.Left + 8, Math.Max(workDip.Left + 8, workDip.Right - Width - 8));
                Top = Math.Clamp(workDip.Top + (workDip.Height - Height) / 2.0 + cascade, workDip.Top + 8, Math.Max(workDip.Top + 8, workDip.Bottom - Height - 8));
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
            double fallbackW = PhoneRailTotalWidthDip + 12.0; // 64.0 DIP
            double fallbackH = PhoneHeaderHeightDip + 14.0;   // 48.0 DIP
            double cw = ActualWidth > _streamHost.ActualWidth && _streamHost.ActualWidth > 48
                ? Math.Clamp(ActualWidth - _streamHost.ActualWidth, 44.0, 120.0)
                : fallbackW;
            double ch = ActualHeight > _streamHost.ActualHeight && _streamHost.ActualHeight > 48
                ? Math.Clamp(ActualHeight - _streamHost.ActualHeight, PhoneHeaderHeightDip, 120.0)
                : fallbackH;
            return (cw, ch);
        }
    }

    private void EnsureStageOverlay()
    {
        if (_stageOverlay != null) return;
        _stageOverlay = new StreamStageOverlayWindow { Owner = this };
    }

    private void SyncOverlayPosition()
    {
        _stageOverlay?.SyncBoundsToHost(this, _streamHost);
    }

    public void BindDisplayId(int displayId)
    {
        if (_displayId >= 0)
        {
            MeldClientController.Instance.UnregisterVideoSink(_serial, _displayId);
        }
        _displayId = displayId;
        _cumulativeVideoBytes = 0;
        _lastAckedVideoBytes = 0;
        MeldClientController.Instance.RegisterVideoSink(_serial, _displayId, OnVideoPacket);
    }

    private void OnVideoPacket(VideoPacket pkt)
    {
        if (pkt.IsConfig)
        {
            _cachedSpsPps = pkt.NalBytes;
        }
        Interlocked.Add(ref _cumulativeVideoBytes, (ulong)pkt.NalBytes.Length);
        lock (_recLock)
        {
            _recordingStream?.Write(pkt.NalBytes, 0, pkt.NalBytes.Length);
        }
        _streamHost.SubmitH264Nal(pkt.NalBytes, pkt.PtsUs, pkt.Width, pkt.Height);
    }

    private void FlushCoalescedFrameAck()
    {
        if (_displayId < 0) return;
        ulong current = Interlocked.Read(ref _cumulativeVideoBytes);
        if (current > _lastAckedVideoBytes)
        {
            _lastAckedVideoBytes = current;
            MeldClientController.Instance.SendControl(_serial, new
            {
                type = "frame_ack",
                display_id = _displayId,
                cumulative_bytes = current
            });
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
        _resBadgeText.Text = $"{vw}×{vh}";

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
                EnsureStageOverlay();
                _stageOverlay?.TriggerRotationFrost520Ms();
            }
            ResizePhoneScreenForVideo(keepCenter: true);
        }
    }

    private void ResizePhoneScreenForVideo(bool keepCenter)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        var workPx = NativeMethods.GetMonitorWorkAreaForWindow(hwnd);
        var dpi = VisualTreeHelper.GetDpi(this);
        double scale = dpi.DpiScaleX > 0.1 ? dpi.DpiScaleX : 1.0;
        Rect workDip = new(workPx.Left / scale, workPx.Top / scale, workPx.Width / scale, workPx.Height / scale);

        var (chromeW, chromeH) = GetChromeDip();
        double? savedVideoH = MeldPreferences.Instance.GetPhoneVideoHeight(_serial, _landscape);
        double targetVideoH = PhoneScreenSizing.PreferredVideoHeight(savedVideoH, _landscape, _aspect, chromeW, chromeH, scale, workPx);
        var (newW, newH) = PhoneScreenSizing.ContentSize(targetVideoH, _aspect, chromeW, chromeH);

        double centerX = Left + ActualWidth / 2.0;
        double centerY = Top + ActualHeight / 2.0;

        _programmaticSizing = true;
        try
        {
            Width = Math.Round(newW);
            Height = Math.Round(newH);
            if (keepCenter)
            {
                Left = Math.Clamp(Math.Round(centerX - Width / 2.0), workDip.Left, Math.Max(workDip.Left, workDip.Right - Width));
                Top = Math.Clamp(Math.Round(centerY - Height / 2.0), workDip.Top, Math.Max(workDip.Top, workDip.Bottom - Height));
            }
        }
        finally
        {
            _programmaticSizing = false;
        }
        SyncOverlayPosition();
    }

    private void ScheduleThrottledFusionResize()
    {
        if (!_isMeldVirtualApp || _displayId <= 0) return;
        EnsureStageOverlay();
        _stageOverlay?.ShowResizeBadge();
        _resizeBadgeSettleTimer.Stop();
        _resizeBadgeSettleTimer.Start();

        var elapsed = DateTimeOffset.UtcNow - _lastLiveResizeSentAt;
        if (elapsed >= TimeSpan.FromMilliseconds(140))
        {
            _resizeThrottleTimer.Stop();
            RequestMeldDisplayResizeToMatchSurface();
        }
        else if (!_resizeThrottleTimer.IsEnabled)
        {
            _resizeThrottleTimer.Interval = TimeSpan.FromMilliseconds(Math.Max(16, 140 - elapsed.TotalMilliseconds));
            _resizeThrottleTimer.Start();
        }
    }

    private void RequestMeldDisplayResizeToMatchSurface(bool force = false)
    {
        if (!_isMeldVirtualApp || _displayId <= 0 || _streamHost.ActualWidth < 64 || _streamHost.ActualHeight < 64) return;
        var vp = ComputeCurrentFusionViewport(out bool pinsDensity);
        if (!force && Math.Abs(vp.Width - _remoteWidth) < 4 && Math.Abs(vp.Height - _remoteHeight) < 4)
        {
            _stageOverlay?.HideResizeBadge();
            return;
        }

        _lastLiveResizeSentAt = DateTimeOffset.UtcNow;
        _pendingResizeTarget = vp;
        EnsureStageOverlay();
        _stageOverlay?.ShowResizeBadge($"正在适配高清分辨率 {vp.Width}×{vp.Height}...");
        _resizeBadgeSettleTimer.Stop();
        _resizeBadgeSettleTimer.Start();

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
        if (msg == NativeMethods.WM_ENTERSIZEMOVE)
        {
            _userInteractiveResizing = true;
        }
        else if (msg == NativeMethods.WM_EXITSIZEMOVE)
        {
            bool wasResizing = _userInteractiveResizing;
            _userInteractiveResizing = false;
            if (wasResizing && !_isFullScreen && WindowState == WindowState.Normal)
            {
                if (_isMeldVirtualApp)
                {
                    if (_streamHost.ActualWidth >= 200 && _streamHost.ActualHeight >= 200)
                    {
                        MeldPreferences.Instance.SetFusionSize(AppKey, _streamHost.ActualWidth, _streamHost.ActualHeight);
                    }
                    _resizeThrottleTimer.Stop();
                    RequestMeldDisplayResizeToMatchSurface(force: true);
                }
                else if (_streamHost.ActualHeight >= 200)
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
                mmi.ptMinTrackSize.Y = Math.Min((int)Math.Ceiling(minH * scale), Math.Max(320, workPx.Height - 64));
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
        EnsureStageOverlay();
        _stageOverlay?.ShowHudFeedback(_phoneDisplayPowerOff
            ? "已关闭手机物理 OLED 屏幕（镜像与触控继续工作）"
            : "已点亮手机物理屏幕");
    }

    private void SetFusionZoom(double newZoom)
    {
        if (!_isMeldVirtualApp) return;
        double clamped = Math.Round(Math.Clamp(newZoom, MirrorViewport.MinimumZoom, MirrorViewport.MaximumZoom), 1);
        if (Math.Abs(clamped - _zoom) < 0.001) return;

        _zoom = clamped;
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
        Dispatcher.BeginInvoke(() => RequestMeldDisplayResizeToMatchSurface(force: true));
    }

    private void ToggleImeBridge()
    {
        _imeBridgeEnabled = !_imeBridgeEnabled;
        MeldClientController.Instance.SendControl(_serial, new
        {
            type = "set_ime_bridge_enabled",
            enabled = _imeBridgeEnabled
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
        EnsureStageOverlay();
        _stageOverlay?.ShowHudFeedback(_imeBridgeEnabled ? "已启用电脑输入法光标跟随输入" : "已切换为手机屏幕软键盘");
        _streamHost.FocusNativeSurface();
    }

    public void ToggleFullScreen()
    {
        _programmaticSizing = true;
        try
        {
            if (!_isFullScreen)
            {
                _preFullScreenState = WindowState;
                _preFullScreenBounds = new Rect(Left, Top, Width, Height);

                _isFullScreen = true;
                _headerBar.Visibility = Visibility.Collapsed;
                if (_phoneRailHost != null) _phoneRailHost.Visibility = Visibility.Collapsed;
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
                    ResizeBorderThickness = new Thickness(6),
                    UseAeroCaptionButtons = false
                });
                _headerBar.Visibility = Visibility.Visible;
                if (_phoneRailHost != null) _phoneRailHost.Visibility = Visibility.Visible;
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
        SyncOverlayPosition();
        _streamHost.FocusNativeSurface();
    }

    private void ApplyAdaptiveLumaTint(float luma)
    {
        // Smooth hysteresis matching FusionChrome.ResolveInk (> 0.55 vs < 0.45)
        if (!_lightAppHeaderDetected && luma > 0.55f)
        {
            _lightAppHeaderDetected = true;
            _headerBar.Background = new SolidColorBrush(Color.FromRgb(22, 30, 46));
        }
        else if (_lightAppHeaderDetected && luma < 0.45f)
        {
            _lightAppHeaderDetected = false;
            _headerBar.Background = FluentTheme.HeaderBrush;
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

    private void OnWindowFallbackTextInput(object sender, TextCompositionEventArgs e)
    {
        if (_streamHost.IsNativeSurfaceFocused) return;
        if (_displayId >= 0 && !string.IsNullOrEmpty(e.Text))
        {
            MeldClientController.Instance.SendControl(_serial, new { type = "ime_commit_text", display_id = _displayId, text = e.Text });
            e.Handled = true;
        }
        _streamHost.FocusNativeSurface();
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F11 && Keyboard.Modifiers == ModifierKeys.None)
        {
            ToggleFullScreen();
            e.Handled = true;
            return;
        }

        if (_streamHost.IsNativeSurfaceFocused || _displayId < 0) return;
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0 && e.Key == Key.V)
        {
            MeldClientController.Instance.PushDesktopClipboardToDevice(_serial, pasteNow: true, targetDisplayId: _displayId);
            e.Handled = true;
            return;
        }
        if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Shift)) == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            if (e.Key == Key.H) { SendAndroidKey(3); e.Handled = true; return; }
            if (e.Key == Key.R) { SendAndroidKey(187); e.Handled = true; return; }
        }
        int ak = e.Key switch
        {
            Key.Back => 67,
            Key.Delete => 112,
            Key.Return => 66,
            Key.Escape => 4,
            Key.Tab => 61,
            Key.Up => 19,
            Key.Down => 20,
            Key.Left => 21,
            Key.Right => 22,
            _ => 0
        };
        if (ak > 0)
        {
            SendAndroidKey(ak);
            e.Handled = true;
        }
        else
        {
            _streamHost.FocusNativeSurface();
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
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "OpenMeld", "Screenshots");
            Directory.CreateDirectory(dir);
            string safe = string.Concat((_packageName ?? "PhoneScreen").Where(char.IsLetterOrDigit));
            string file = Path.Combine(dir, $"{safe}_{DateTime.Now:yyyyMMdd_HHmmss}.png");
            using var fs = new FileStream(file, FileMode.Create);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            enc.Save(fs);
            EnsureStageOverlay();
            _stageOverlay?.ShowHudFeedback("无损截图已复制到剪贴板并保存");
            MeldClientController.Instance.Log($"已保存无损截图并复制到剪贴板: {file}");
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
                EnsureStageOverlay();
                _stageOverlay?.ShowHudFeedback("已开始硬件 H.264 视频流录制");
                MeldClientController.Instance.Log($"已开始零损耗硬件流录屏: {path}");
            }
            else
            {
                string saved = _recordingStream.Name;
                _recordingStream.Flush();
                _recordingStream.Dispose();
                _recordingStream = null;
                EnsureStageOverlay();
                _stageOverlay?.ShowHudFeedback("录屏已保存至系统视频目录");
                MeldClientController.Instance.Log($"录屏已保存: {saved}");
            }
        }
    }

    private void OnControlEvent(string serial, JsonNode node)
    {
        if (serial != _serial) return;
        string type = node["type"]?.GetValue<string>() ?? "";

        if (type == "display_opened")
        {
            string? openedPkg = node["package_name"]?.GetValue<string>();
            int id = node["display_id"]?.GetValue<int>() ?? 0;
            int w = node["width"]?.GetValue<int>() ?? 0;
            int h = node["height"]?.GetValue<int>() ?? 0;

            if (_isMeldVirtualApp && _displayId < 0 && openedPkg == _packageName)
            {
                BindDisplayId(id);
                if (!string.IsNullOrEmpty(_packageName))
                {
                    _launchRecovery.BeginLaunch(id, _packageName);
                }
                Dispatcher.BeginInvoke(() =>
                {
                    if (w > 0 && h > 0) OnDecodedResolutionUpdated(w, h);
                    MeldClientController.Instance.SendControl(_serial, new { type = "set_forwarded_insets", display_id = id, top_px = 0 });
                    RequestMeldDisplayResizeToMatchSurface();
                    _streamHost.FocusNativeSurface();
                });
            }
            else if (id == _displayId && w > 0 && h > 0)
            {
                Dispatcher.BeginInvoke(() => OnDecodedResolutionUpdated(w, h));
            }
        }
        else if (type == "display_task_changed" && _isMeldVirtualApp && !string.IsNullOrEmpty(_packageName))
        {
            int id = node["display_id"]?.GetValue<int>() ?? -1;
            string rawState = node["state"]?.GetValue<string>() ?? "";
            string? taskPkg = node["package_name"]?.GetValue<string>();
            var ev = _launchRecovery.OnDisplayTaskState(id, FusionLaunchRecovery.ParseTaskState(rawState), taskPkg, DateTimeOffset.UtcNow);
            if (ev == FusionLaunchEvent.AutoRelaunch)
            {
                Dispatcher.BeginInvoke(() =>
                {
                    var vp = ComputeCurrentFusionViewport(out _);
                    MeldClientController.Instance.Log($"FusionLaunchRecovery: 检测到 {_packageName} 启动首屏回退，自动重拉起一次");
                    MeldClientController.Instance.SendControl(_serial, new
                    {
                        type = "launch_app",
                        package_name = _packageName,
                        in_meld_window = true,
                        width = vp.Width,
                        height = vp.Height,
                        dpi = vp.DensityDpi
                    });
                });
            }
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
                    EnsureStageOverlay();
                    _stageOverlay?.SetSecureWindow(isSecure);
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

    private void SendAndroidKey(int keycode)
    {
        if (_displayId < 0) return;
        MeldClientController.Instance.SendFastInputTimed(_serial, 2, _displayId, 0, 0, 0, 0, 0, 0, 0, 0, keycode, 0, 0u);
        MeldClientController.Instance.SendFastInputTimed(_serial, 2, _displayId, 1, 0, 0, 0, 0, 0, 0, 0, keycode, 0, 15_000u);
        _streamHost.FocusNativeSurface();
    }

    private void OnFileDroppedIntoWindow(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0) return;

        var pkgFiles = files.Where(f => Path.GetExtension(f).ToLowerInvariant() is ".apk" or ".apks" or ".apkm" or ".xapk").ToArray();
        if (pkgFiles.Length > 0)
        {
            PackageWindow.Open(pkgFiles[0], _serial);
            return;
        }

        if (files.Any(Directory.Exists))
        {
            EnsureStageOverlay();
            _stageOverlay?.ShowHudFeedback("文件夹请直接拖入资源管理器 OpenMeld 挂载盘");
            return;
        }

        if (files.Length > 10)
        {
            EnsureStageOverlay();
            _stageOverlay?.ShowHudFeedback("单次最多拖入 10 个文件，批量传输请使用资源管理器挂载盘");
            return;
        }

        var pt = e.GetPosition(_streamHost);
        int targetDisp = Math.Max(0, _displayId);
        EnsureStageOverlay();
        _stageOverlay?.ShowHudFeedback($"正在发送 {files.Length} 个文件至手机 Download/OpenMeld...");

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
                Dispatcher.BeginInvoke(() => _stageOverlay?.ShowHudFeedback($"已保存 {okCount} 个文件至手机 Download/OpenMeld"));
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
        _resizeThrottleTimer.Stop();
        _zoomCommitTimer.Stop();
        _resizeBadgeSettleTimer.Stop();
        _frameAckTimer.Stop();

        MeldPreferences.Instance.CompatibilityChanged -= OnGlobalCompatibilityPreferenceChanged;
        MeldClientController.Instance.ControlMessageReceived -= OnControlEvent;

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
            MeldClientController.Instance.UnregisterVideoSink(_serial, _displayId);
            MeldClientController.Instance.SendControl(_serial, new { type = "close_display", display_id = _displayId });
        }
        base.OnClosed(e);
    }
}
