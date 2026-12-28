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
using System.Windows.Threading;
using OpenMeld.Desktop.Interop;
using OpenMeld.Desktop.Services;

namespace OpenMeld.Desktop.Windows;

/// <summary>
/// 1:1 AndroMeld 2.1.1-3 parity Android window supporting BOTH:
/// - PhoneScreenWindow mode (!_isMeldVirtualApp): 600/400 DIP default portrait/landscape height,
///   580/305 DIP MinimumVideoHeight, per-orientation persistence, center-preserving rotation + 520ms RotationFrost,
///   exact PhoneScreenSizing.Constrain WM_SIZING aspect lock, and physical OLED Screen-Off ("🌙 熄屏") with auto-restore.
/// - FusionWindow mode (_isMeldVirtualApp): 323x700 DIP default, 288*zoom min, (Slot-1)*28 DIP cascade,
///   140ms live-resize throttle with MirrorViewport.ForWindow / MirrorViewport.Compatible + pins_density,
///   FusionResizeBadge, FusionLaunchRecovery (4s auto-relaunch), 50%..150% Zoom stepper, 3-scope Compatibility menu,
///   and F11 Fullscreen toggle.
/// - Zero-latency local floating glass ImeCompositionOverlay (zero ime_set_composing network pre-edit packets),
///   coalesced frame_ack flow control, request_sync_frame IDR recovery, timed fast input, ClipboardLedger text+PNG Ctrl+V,
///   compatibility_issue MIUI/ColorOS banner, and zero-OOM streaming drag-and-drop.
/// </summary>
public sealed class AndroidStreamWindow : Window
{
    private static int _fusionSlotCounter;

    private readonly string _serial;
    private int _displayId;
    private readonly bool _isMeldVirtualApp;
    private readonly string? _packageName;
    private readonly string _baseTitle;
    private readonly int _fusionSlot;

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

    // PhoneScreenWindow physical OLED power state
    private bool _phoneDisplayPowerOff;
    private Button? _screenPowerBtn;

    // IME caret & bridge state
    private float _caretX;
    private float _caretY;
    private float _caretHeight = 24f;
    private bool _caretDarkAppearance = true;
    private bool _imeBridgeEnabled = true;
    private Button? _imeToggleBtn;

    // Coalesced frame_ack flow control
    private ulong _cumulativeVideoBytes;
    private ulong _lastAckedVideoBytes;
    private readonly DispatcherTimer _frameAckTimer;

    // Fullscreen state (F11)
    private bool _isFullScreen;
    private WindowState _preFullScreenState;
    private WindowStyle _preFullScreenStyle;
    private ResizeMode _preFullScreenResize;
    private Rect _preFullScreenBounds;

    // Adaptive luma state
    private bool _darkToolbarInk;

    private readonly Border _topToolbarBorder;
    private readonly Border _bottomNavBorder;
    private readonly Border _compatIssueBanner;
    private readonly TextBlock _compatIssueText;
    private readonly Border _dragOutBanner;
    private readonly TextBlock _dragOutText;
    private readonly TextBlock _resBadge;
    private readonly TextBlock? _zoomLabel;
    private readonly Button? _compatScopeBtn;
    private readonly StreamHostControl _streamHost;
    private StreamStageOverlayWindow? _stageOverlay;
    private List<string> _stagedDragOutLocalFiles = new();

    private byte[]? _cachedSpsPps;
    private FileStream? _recordingStream;
    private readonly object _recLock = new();
    private Button? _recordBtn;
    private Button? _pinBtn;

    public string AppKey => $"{_serial}/{_packageName ?? "main"}";

    public AndroidStreamWindow(
        string serial,
        int initialDisplayId,
        bool isMeldVirtualApp,
        string title,
        string? packageName = null,
        ImageSource? appIcon = null,
        int? explicitSlot = null)
    {
        _serial = serial;
        _displayId = initialDisplayId;
        _isMeldVirtualApp = isMeldVirtualApp;
        _packageName = packageName;
        _baseTitle = title;
        int nextSlot = isMeldVirtualApp
            ? (explicitSlot ?? (((Interlocked.Increment(ref _fusionSlotCounter) - 1) % 8) + 1))
            : 1;
        _fusionSlot = Math.Max(1, nextSlot);

        Title = title;
        if (appIcon != null) Icon = appIcon;

        if (_isMeldVirtualApp)
        {
            _zoom = MeldPreferences.Instance.GetFusionZoom(AppKey);
            var savedSize = MeldPreferences.Instance.GetFusionSize(AppKey) ?? (323.0769230769231, 700.0);
            double minDip = 288.0 * _zoom;
            Width = Math.Max(savedSize.Width, minDip);
            Height = Math.Max(savedSize.Height, minDip) + 72.0; // client toolbar + nav bar
            MinWidth = minDip;
            MinHeight = minDip + 68.0;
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
            Width = Math.Round(initVideoH * _aspect + 16.0);
            Height = Math.Round(initVideoH + 84.0);
            MinWidth = 240;
            MinHeight = 320;
            WindowStartupLocation = WindowStartupLocation.Manual;
        }

        AllowDrop = true;
        Background = new SolidColorBrush(Color.FromRgb(11, 15, 25));
        Foreground = new SolidColorBrush(Color.FromRgb(241, 245, 249));

        var rootGrid = new Grid();
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 0: Toolbar
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 1: Compatibility issue banner
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 2: Drag-out banner
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 3: Surface
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // 4: Bottom Nav

        // Row 0: Sleek AndroMeld Window Toolbar
        _topToolbarBorder = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(17, 24, 39)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(50, 148, 163, 184)),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(8, 4, 8, 4)
        };
        var topDock = new DockPanel();

        var rightControls = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _resBadge = new TextBlock
        {
            Text = "连接中...",
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.FromRgb(148, 163, 184)),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        };
        rightControls.Children.Add(_resBadge);

        var audioCheck = new CheckBox
        {
            Content = "🔊 2%",
            Focusable = false,
            Foreground = Brushes.White,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0),
            ToolTip = "默认锁定 2% 最低安全音量，拖动滑块调节"
        };
        var volSlider = new Slider
        {
            Focusable = false,
            Minimum = 0.01,
            Maximum = 1.0,
            Value = 0.02,
            Width = 64,
            VerticalAlignment = VerticalAlignment.Center
        };
        audioCheck.Checked += (_, _) => { MeldClientController.Instance.SetAudioForwarding(_serial, true, (float)volSlider.Value); _streamHost?.FocusNativeSurface(); };
        audioCheck.Unchecked += (_, _) => { MeldClientController.Instance.SetAudioForwarding(_serial, false); _streamHost?.FocusNativeSurface(); };
        volSlider.ValueChanged += (_, args) =>
        {
            audioCheck.Content = $"🔊 {(int)(args.NewValue * 100)}%";
            MeldClientController.Instance.UpdateAudioVolume((float)args.NewValue);
            _streamHost?.FocusNativeSurface();
        };
        rightControls.Children.Add(audioCheck);
        rightControls.Children.Add(volSlider);
        DockPanel.SetDock(rightControls, Dock.Right);
        topDock.Children.Add(rightControls);

        var leftTools = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        _pinBtn = AddToolbarBtn(leftTools, "📌", "窗口置顶", () =>
        {
            Topmost = !Topmost;
            if (_pinBtn != null) _pinBtn.Opacity = Topmost ? 1.0 : 0.65;
        });
        _pinBtn.Opacity = 0.65;

        AddToolbarBtn(leftTools, "🔄 旋转", "一键横竖屏旋转", ToggleOrientation);

        if (!_isMeldVirtualApp)
        {
            _screenPowerBtn = AddToolbarBtn(leftTools, "🌙 熄屏", "镜像投屏时关闭手机物理 OLED 屏幕省电防窥（关窗自动恢复亮屏）", TogglePhonePhysicalDisplayPower);
        }
        else
        {
            // Zoom stepper (50%..150%)
            AddToolbarBtn(leftTools, "－", "缩小界面缩放 (-10%)", () => SetFusionZoom(_zoom - MirrorViewport.ZoomStep));
            _zoomLabel = new TextBlock
            {
                Text = $"{(int)Math.Round(_zoom * 100)}%",
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = Brushes.White,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(2, 0, 4, 0),
                ToolTip = "当前应用缩放比例 (50% ~ 150%，点击重置 100%)",
                Cursor = Cursors.Hand
            };
            _zoomLabel.MouseLeftButtonDown += (_, _) => SetFusionZoom(1.0);
            leftTools.Children.Add(_zoomLabel);
            AddToolbarBtn(leftTools, "＋", "放大界面缩放 (+10%)", () => SetFusionZoom(_zoom + MirrorViewport.ZoomStep));

            // Compatibility Resolution 3-Scope Menu ("关闭 / 当前应用 / 全部应用")
            _compatScopeBtn = AddToolbarBtn(leftTools, GetCompatButtonLabel(), "兼容分辨率 (固定手机原生 DPI 解决部分竖屏 App 拉伸变形)", OpenCompatibilityMenu);
        }

        _imeToggleBtn = AddToolbarBtn(leftTools, "⌨ 电脑输入", "切换电脑输入法桥接 / 手机屏幕软键盘", ToggleImeBridge);
        AddToolbarBtn(leftTools, "📷 截图", "无损截图复制到剪贴板并保存至图片目录", TakeScreenshot);
        _recordBtn = AddToolbarBtn(leftTools, "⏺ 录屏", "录制原始硬件 H.264 视频流", ToggleStreamRecording);
        AddToolbarBtn(leftTools, "⛶", "全屏模式 (F11)", ToggleFullScreen);

        topDock.Children.Add(leftTools);
        _topToolbarBorder.Child = topDock;
        Grid.SetRow(_topToolbarBorder, 0);
        rootGrid.Children.Add(_topToolbarBorder);

        // Row 1: Actionable Compatibility Issue Banner (MIUI USB Security / ColorOS Permission Monitor)
        _compatIssueText = new TextBlock
        {
            Foreground = Brushes.White,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        var compatDock = new DockPanel();
        var dismissCompatBtn = new Button
        {
            Content = "✕",
            Focusable = false,
            Foreground = Brushes.White,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(6, 2, 6, 2),
            Cursor = Cursors.Hand
        };
        DockPanel.SetDock(dismissCompatBtn, Dock.Right);
        compatDock.Children.Add(dismissCompatBtn);
        compatDock.Children.Add(_compatIssueText);
        _compatIssueBanner = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(180, 83, 9)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(251, 191, 36)),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(10, 6, 10, 6),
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

        // Row 2: Bidirectional Drag-Out Chip
        _dragOutText = new TextBlock
        {
            Text = "按住此处将手机文件直接拖出到桌面或文件夹",
            Foreground = Brushes.White,
            VerticalAlignment = VerticalAlignment.Center,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(10, 5, 10, 5)
        };
        _dragOutBanner = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(37, 99, 235)),
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(8, 4, 8, 4),
            Child = _dragOutText,
            Visibility = Visibility.Collapsed,
            Cursor = Cursors.Hand
        };
        _dragOutBanner.MouseLeftButtonDown += OnDragOutBannerMouseDown;
        Grid.SetRow(_dragOutBanner, 2);
        rootGrid.Children.Add(_dragOutBanner);

        // Row 3: Direct Win32 + D3D11VA Surface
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
            // Zero Network Pre-Edit Lag: render floating glass ImeCompositionOverlay locally without sending ime_set_composing!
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
        Grid.SetRow(_streamHost, 3);
        rootGrid.Children.Add(_streamHost);

        // Row 4: Sleek Bottom Android Navigation Bar
        _bottomNavBorder = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(17, 24, 39)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(50, 148, 163, 184)),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(10, 4, 10, 4)
        };
        var navBar = new UniformGrid { Columns = 3 };
        AddNavBtn(navBar, "◀ 返回", () => SendAndroidKey(4));
        AddNavBtn(navBar, "● 主页", () => SendAndroidKey(3));
        AddNavBtn(navBar, "■ 多任务", () => SendAndroidKey(187));
        _bottomNavBorder.Child = navBar;
        Grid.SetRow(_bottomNavBorder, 4);
        rootGrid.Children.Add(_bottomNavBorder);

        Content = rootGrid;

        // 140 ms live-resize throttle timer for FusionWindow (exact AndroMeld 140ms interval)
        _resizeThrottleTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(140) };
        _resizeThrottleTimer.Tick += (_, _) =>
        {
            _resizeThrottleTimer.Stop();
            RequestMeldDisplayResizeToMatchSurface();
        };

        // 300 ms zoom commit debounce (exact AndroMeld ZoomCommitDelay = 300ms)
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

        // Coalesced frame_ack flow-control timer (45ms interval when new video bytes arrived)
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
        StateChanged += (_, _) => SyncOverlayPosition();

        Loaded += (_, _) =>
        {
            PlaceWindowInitially();
            EnsureStageOverlay();
            SyncOverlayPosition();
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

    public MirrorViewport ComputeCurrentFusionViewport(out bool pinsDensity)
    {
        var dpiInfo = VisualTreeHelper.GetDpi(this);
        double scaleX = dpiInfo.DpiScaleX > 0.1 ? dpiInfo.DpiScaleX : 1.0;
        double scaleY = dpiInfo.DpiScaleY > 0.1 ? dpiInfo.DpiScaleY : 1.0;
        double surfDipW = _streamHost.ActualWidth > 64 ? _streamHost.ActualWidth : Math.Max(288.0 * _zoom, Width - 16.0);
        double surfDipH = _streamHost.ActualHeight > 64 ? _streamHost.ActualHeight : Math.Max(288.0 * _zoom, Height - 72.0);
        double physW = surfDipW * scaleX;
        double physH = surfDipH * scaleY;

        pinsDensity = MeldPreferences.Instance.IsCompatibilityEnabledForApp(AppKey);
        if (pinsDensity)
        {
            int phoneDpi = MeldClientController.Instance.GetDevicePhoneDensityDpi(_serial);
            return MirrorViewport.Compatible(physW, physH, phoneDpi, _zoom);
        }
        return MirrorViewport.ForWindow(physW, physH, scaleX, _zoom, 1600);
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
                var saved = MeldPreferences.Instance.GetFusionSize(AppKey) ?? (323.0769230769231, 700.0);
                var (chromeW, chromeH) = GetChromeDip();
                double minDip = 288.0 * _zoom;
                double clientW = Math.Max(saved.Width, minDip);
                double clientH = Math.Max(saved.Height, minDip);
                double totalW = Math.Min(clientW + chromeW, Math.Max(300.0, workDip.Width - 96.0));
                double totalH = Math.Min(clientH + chromeH, Math.Max(360.0, workDip.Height - 96.0));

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
        double cw = ActualWidth > _streamHost.ActualWidth && _streamHost.ActualWidth > 32
            ? Math.Max(0.0, ActualWidth - _streamHost.ActualWidth)
            : 16.0;
        double ch = ActualHeight > _streamHost.ActualHeight && _streamHost.ActualHeight > 32
            ? Math.Max(0.0, ActualHeight - _streamHost.ActualHeight)
            : 76.0;
        if (cw > 80) cw = 16.0;
        if (ch < 40 || ch > 200) ch = 76.0;
        return (cw, ch);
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
        _streamHost.SubmitH264Nal(pkt.NalBytes, pkt.PtsUs);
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
        _resBadge.Text = $"{vw}×{vh}";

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
        _stageOverlay?.ShowResizeBadge($"◫ 正在适配 {vp.Width}×{vp.Height}...");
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

    /// <summary>
    /// Win32 hook handling WM_SIZING (exact PhoneScreenSizing.Constrain aspect lock),
    /// WM_GETMINMAXINFO (MinimumVideoHeight / 288*zoom), and WM_ENTERSIZEMOVE / WM_EXITSIZEMOVE persistence.
    /// </summary>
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
                mmi.ptMinTrackSize.X = Math.Min((int)Math.Ceiling(minW * scale), Math.Max(240, workPx.Width - 64));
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
        UpdateScreenPowerButtonLabel();
    }

    private void UpdateScreenPowerButtonLabel()
    {
        if (_screenPowerBtn == null) return;
        _screenPowerBtn.Content = _phoneDisplayPowerOff ? "☀ 亮屏" : "🌙 熄屏";
        _screenPowerBtn.Background = _phoneDisplayPowerOff
            ? new SolidColorBrush(Color.FromArgb(140, 37, 99, 235))
            : new SolidColorBrush(Color.FromArgb(45, 255, 255, 255));
    }

    private void SetFusionZoom(double newZoom)
    {
        if (!_isMeldVirtualApp) return;
        double clamped = Math.Round(Math.Clamp(newZoom, MirrorViewport.MinimumZoom, MirrorViewport.MaximumZoom), 1);
        if (Math.Abs(clamped - _zoom) < 0.001) return;

        _zoom = clamped;
        MeldPreferences.Instance.SetFusionZoom(AppKey, _zoom);
        if (_zoomLabel != null)
        {
            _zoomLabel.Text = $"{(int)Math.Round(_zoom * 100)}%";
        }
        double minDip = 288.0 * _zoom;
        MinWidth = minDip;
        MinHeight = minDip + 68.0;

        EnsureStageOverlay();
        _stageOverlay?.ShowResizeBadge($"🔍 缩放 {(int)Math.Round(_zoom * 100)}%...");
        _zoomCommitTimer.Stop();
        _zoomCommitTimer.Start();
    }

    private string GetCompatButtonLabel()
    {
        var choice = MeldPreferences.Instance.GetAppCompatibilityChoice(AppKey);
        return choice switch
        {
            CompatibilityScope.CurrentApp => "📐 兼容:当前",
            CompatibilityScope.AllApps => "📐 兼容:全部",
            _ => "📐 兼容分辨率"
        };
    }

    private void OpenCompatibilityMenu()
    {
        if (_compatScopeBtn == null) return;
        var current = MeldPreferences.Instance.GetAppCompatibilityChoice(AppKey);
        var menu = new ContextMenu();

        void AddScopeOption(string header, CompatibilityScope scope)
        {
            var item = new MenuItem
            {
                Header = header,
                IsCheckable = true,
                IsChecked = current == scope
            };
            item.Click += (_, _) =>
            {
                MeldPreferences.Instance.SetAppCompatibilityChoice(AppKey, scope);
                _streamHost.FocusNativeSurface();
            };
            menu.Items.Add(item);
        }

        AddScopeOption("关闭 (自适应平板/桌面动态 DPI)", CompatibilityScope.Off);
        AddScopeOption("当前应用 (锁定手机原生 DPI 392dp)", CompatibilityScope.CurrentApp);
        AddScopeOption("全部应用 (全局启用兼容分辨率)", CompatibilityScope.AllApps);

        menu.Closed += (_, _) => _streamHost.FocusNativeSurface();
        menu.PlacementTarget = _compatScopeBtn;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void OnGlobalCompatibilityPreferenceChanged()
    {
        if (!_isMeldVirtualApp) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (_compatScopeBtn != null) _compatScopeBtn.Content = GetCompatButtonLabel();
            RequestMeldDisplayResizeToMatchSurface(force: true);
        });
    }

    private void ToggleImeBridge()
    {
        _imeBridgeEnabled = !_imeBridgeEnabled;
        MeldClientController.Instance.SendControl(_serial, new
        {
            type = "set_ime_bridge_enabled",
            enabled = _imeBridgeEnabled
        });
        if (_imeToggleBtn != null)
        {
            _imeToggleBtn.Content = _imeBridgeEnabled ? "⌨ 电脑输入" : "📱 手机键盘";
        }
    }

    public void ToggleFullScreen()
    {
        _programmaticSizing = true;
        try
        {
            if (!_isFullScreen)
            {
                _preFullScreenState = WindowState;
                _preFullScreenStyle = WindowStyle;
                _preFullScreenResize = ResizeMode;
                _preFullScreenBounds = new Rect(Left, Top, Width, Height);

                _isFullScreen = true;
                _topToolbarBorder.Visibility = Visibility.Collapsed;
                _bottomNavBorder.Visibility = Visibility.Collapsed;
                WindowStyle = WindowStyle.None;
                ResizeMode = ResizeMode.NoResize;
                WindowState = WindowState.Normal;
                WindowState = WindowState.Maximized;
            }
            else
            {
                _isFullScreen = false;
                _topToolbarBorder.Visibility = Visibility.Visible;
                _bottomNavBorder.Visibility = Visibility.Visible;
                WindowState = WindowState.Normal;
                WindowStyle = _preFullScreenStyle;
                ResizeMode = _preFullScreenResize;
                Left = _preFullScreenBounds.Left;
                Top = _preFullScreenBounds.Top;
                Width = _preFullScreenBounds.Width;
                Height = _preFullScreenBounds.Height;
                WindowState = _preFullScreenState;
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
        // AndroMeld FusionChrome hysteresis: > 0.55 -> light background/dark ink; < 0.45 -> dark background/light ink
        if (!_darkToolbarInk && luma > 0.55f)
        {
            _darkToolbarInk = true;
            _topToolbarBorder.Background = new SolidColorBrush(Color.FromRgb(30, 41, 59));
        }
        else if (_darkToolbarInk && luma < 0.45f)
        {
            _darkToolbarInk = false;
            _topToolbarBorder.Background = new SolidColorBrush(Color.FromRgb(17, 24, 39));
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
        // F11 toggles Fullscreen on both PhoneScreenWindow and FusionWindow (with no modifiers)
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
            _stageOverlay?.ShowHudFeedback("📷 无损截图已复制到剪贴板并保存");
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
                if (_recordBtn != null) _recordBtn.Content = "⏹ 停止";
                MeldClientController.Instance.Log($"已开始零损耗硬件流录屏: {path}");
            }
            else
            {
                string saved = _recordingStream.Name;
                _recordingStream.Flush();
                _recordingStream.Dispose();
                _recordingStream = null;
                if (_recordBtn != null) _recordBtn.Content = "⏺ 录屏";
                EnsureStageOverlay();
                _stageOverlay?.ShowHudFeedback("🎬 录屏已保存至视频目录");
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
                    var vp = ComputeCurrentFusionViewport(out bool pinsDensity);
                    MeldClientController.Instance.Log($"🔄 FusionLaunchRecovery: 检测到 {_packageName} 启动首屏回退，自动恢复重拉起一次");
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
                    UpdateScreenPowerButtonLabel();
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
                    1 => "⚠️ 检测到小米 / MIUI /澎湃 OS 拦截触控注入：请在手机「设置 -> 开发者选项」中开启「USB 调试（安全设置）」后重试。",
                    2 => "⚠️ 检测到 OPPO / ColorOS / 一加 权限监控拦截：请在手机「开发者选项」底部开启「禁止权限监控」后重试。",
                    _ => $"⚠️ 设备兼容性提示：{msg}"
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
                            _dragOutText.Text = $"📤 手机已准备 {downloaded.Count} 个文件 ({Path.GetFileName(downloaded[0])}) — 按住直接拖到桌面/文件夹";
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

        // Single or multiple APK/XAPK bundle drop -> open standalone PackageWindow!
        var pkgFiles = files.Where(f => Path.GetExtension(f).ToLowerInvariant() is ".apk" or ".apks" or ".apkm" or ".xapk").ToArray();
        if (pkgFiles.Length > 0)
        {
            PackageWindow.Open(pkgFiles[0], _serial);
            return;
        }

        if (files.Any(Directory.Exists))
        {
            EnsureStageOverlay();
            _stageOverlay?.ShowHudFeedback("📂 文件夹请直接拖入资源管理器 OpenMeld 挂载盘");
            return;
        }

        if (files.Length > 10)
        {
            EnsureStageOverlay();
            _stageOverlay?.ShowHudFeedback("⚠️ 单次最多拖入 10 个文件，批量传输请使用资源管理器挂载盘");
            return;
        }

        var pt = e.GetPosition(_streamHost);
        int targetDisp = Math.Max(0, _displayId);
        EnsureStageOverlay();
        _stageOverlay?.ShowHudFeedback($"📤 正在流式发送 {files.Length} 个文件至手机 Download/OpenMeld...");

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
                Dispatcher.BeginInvoke(() => _stageOverlay?.ShowHudFeedback($"✅ 已保存 {okCount} 个文件至手机 Download/OpenMeld"));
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

    private Button AddToolbarBtn(Panel parent, string text, string tooltip, Action onClick)
    {
        var btn = new Button
        {
            Content = text,
            ToolTip = tooltip,
            Focusable = false,
            FontSize = 11.5,
            Foreground = Brushes.White,
            Background = new SolidColorBrush(Color.FromArgb(45, 255, 255, 255)),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(7, 3.5, 7, 3.5),
            Margin = new Thickness(0, 0, 4, 0),
            Cursor = Cursors.Hand
        };
        btn.Click += (_, _) =>
        {
            onClick();
            _streamHost?.FocusNativeSurface();
        };
        parent.Children.Add(btn);
        return btn;
    }

    private void AddNavBtn(Panel parent, string text, Action onClick)
    {
        var btn = new Button
        {
            Content = text,
            Focusable = false,
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
            Background = new SolidColorBrush(Color.FromArgb(30, 255, 255, 255)),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(4, 0, 4, 0),
            Cursor = Cursors.Hand
        };
        btn.Click += (_, _) =>
        {
            onClick();
            _streamHost?.FocusNativeSurface();
        };
        parent.Children.Add(btn);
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

        // Automatically restore phone physical OLED screen power if turned off during mirroring!
        if (!_isMeldVirtualApp && _phoneDisplayPowerOff)
        {
            MeldClientController.Instance.SendControl(_serial, new
            {
                type = "set_display_power",
                display_id = 0,
                power_on = true
            });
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
