using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using OpenMeld.Desktop.Interop;
using OpenMeld.Desktop.Services;

namespace OpenMeld.Desktop.Windows;

/// <summary>
/// Owned layered overlay window positioned directly over StreamHostControl (HwndHost) to defeat Win32 Airspace.
/// Click-through (WS_EX_TRANSPARENT | WS_EX_NOACTIVATE) during normal streaming, and interactively hit-testable
/// ONLY when RelaunchVeil or GameControlsEditor is actively presented.
/// Renders:
/// 1) Local zero-latency floating glass CJK ImeCompositionOverlay,
/// 2) 520 ms PhoneScreen RotationFrost veil,
/// 3) FusionWindow live-resize frosted badge,
/// 4) FLAG_SECURE privacy shield indicator &amp; transient HUD feedback,
/// 5) Supervised MCP [ref] bounding-box &amp; tap/swipe replay highlight,
/// 6) FusionWindow Relaunch Veil ([App Icon + "重新启动 &lt;AppName&gt;"]),
/// 7) Game Controls Keymapper HUD &amp; visual drag-and-bind editor (WASD D-Pad + custom tap markers).
/// </summary>
internal sealed class StreamStageOverlayWindow : Window
{
    private readonly Grid _rootGrid = new();
    private readonly Canvas _imeCanvas = new() { IsHitTestVisible = false };
    private readonly Border _imeGlassPill;
    private readonly TextBlock _imeTextBlock;
    private readonly Border _imeCaretBar;

    public const string DefaultSecureWindowCaption = "隐私保护界面 (FLAG_SECURE)";

    private readonly Border _rotationFrost;
    private readonly Border _resizeBadge;
    private readonly TextBlock _resizeBadgeText;
    private readonly Border _secureShieldBadge;
    private readonly TextBlock _secureShieldText;
    private readonly Border _hudFeedbackPill;
    private readonly TextBlock _hudFeedbackText;

    // MCP [ref] step highlight layer
    private readonly Canvas _mcpHighlightCanvas = new() { IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private readonly DispatcherTimer _mcpHighlightTimer;

    // Instant Non-Blocking Launching Veil & Drag-Drop Outline
    private readonly Border _launchingVeilHost;
    private readonly Border _launchingIconHost;
    private readonly TextBlock _launchingTitleText;
    private readonly Border _dropHintBorder;
    private readonly TextBlock _dropHintText;

    // Fusion Relaunch Veil
    private readonly Border _relaunchVeilHost;
    private readonly Border _relaunchIconHost;
    private readonly TextBlock _relaunchTitleText;
    private readonly Button _relaunchActionBtn;
    private Action? _onRelaunchCallback;

    // Game Controls Keymapper HUD & Interactive Editor
    private readonly Grid _gameOverlayRoot = new() { Visibility = Visibility.Collapsed };
    private readonly Canvas _gameMarkersCanvas = new() { Background = Brushes.Transparent };
    private readonly Border _gameEditBanner;
    private GameControlsProfile? _gameProfile;
    private bool _gameEditMode;
    private Rect _lastVideoRectDip = new(0, 0, 360, 640);
    private GameTapKeyBinding? _selectedBindingForKeyCapture;
    private GameTapKeyBinding? _draggingTapBinding;
    private bool _draggingWasdStick;
    private Action<GameControlsProfile>? _onGameProfileSaved;

    private readonly DispatcherTimer _rotationFrostTimer;
    private readonly DispatcherTimer _hudTimer;

    private bool _hasLaunching;
    private bool _hasDropHint;
    private bool _hasIme;
    private bool _hasFrost;
    private bool _hasResize;
    private bool _hasSecure;
    private bool _hasHud;
    private bool _hasMcpHighlight;
    private bool _hasRelaunchVeil;
    private bool _hasGameOverlay;

    public bool HasActiveLayers =>
        _hasLaunching || _hasDropHint || _hasIme || _hasFrost || _hasResize || _hasSecure || _hasHud || _hasMcpHighlight || _hasRelaunchVeil || _hasGameOverlay;

    public bool IsRelaunchVeilActive => _hasRelaunchVeil;

    public bool IsGameEditMode => _hasGameOverlay && _gameEditMode;

    public StreamStageOverlayWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        IsHitTestVisible = false;
        Focusable = false;

        // 1. Game Controls Keymapper Layer
        _gameOverlayRoot.Children.Add(_gameMarkersCanvas);
        _gameEditBanner = BuildGameEditorBanner();
        _gameOverlayRoot.Children.Add(_gameEditBanner);
        _gameMarkersCanvas.MouseLeftButtonDown += OnGameCanvasMouseLeftDown;
        _gameMarkersCanvas.MouseMove += OnGameCanvasMouseMove;
        _gameMarkersCanvas.MouseLeftButtonUp += OnGameCanvasMouseLeftUp;
        _rootGrid.Children.Add(_gameOverlayRoot);

        // 2. MCP [ref] Step Highlight Layer
        _rootGrid.Children.Add(_mcpHighlightCanvas);

        // 2.5. Instant Click-Through Launching Veil (dismissed automatically on first decoded H.264 frame)
        _launchingIconHost = new Border
        {
            Width = 54,
            Height = 54,
            CornerRadius = new CornerRadius(14),
            ClipToBounds = true,
            Background = FluentTheme.SurfaceBrush,
            BorderBrush = FluentTheme.BorderBrushSubtle,
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 10)
        };
        _launchingTitleText = new TextBlock
        {
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = FluentTheme.TextPrimaryBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center
        };
        _launchingVeilHost = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(245, 12, 16, 24)),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            Child = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                IsHitTestVisible = false,
                Children =
                {
                    _launchingIconHost,
                    _launchingTitleText,
                    new TextBlock
                    {
                        Text = "正在建立超低延迟画面...",
                        FontSize = 11.5,
                        Foreground = FluentTheme.TextSecondaryBrush,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Margin = new Thickness(0, 4, 0, 0)
                    }
                }
            }
        };
        _rootGrid.Children.Add(_launchingVeilHost);

        // 2.6. Drag-and-Drop Visual Outline Layer
        _dropHintText = new TextBlock
        {
            Text = "松开鼠标将文件发送至手机 Download/OpenMeld",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        _dropHintBorder = new Border
        {
            Margin = new Thickness(8),
            CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush(Color.FromArgb(196, 13, 18, 30)),
            BorderBrush = FluentTheme.AccentBrush,
            BorderThickness = new Thickness(2.2),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            Child = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    FluentTheme.Icon(FluentIconKind.Send, 28.0, FluentTheme.AccentBrush),
                    new Border { Height = 8 },
                    _dropHintText
                }
            }
        };
        _rootGrid.Children.Add(_dropHintBorder);

        // 3. 520ms RotationFrost veil (pure vector icon)
        var frostRow = FluentTheme.IconLabel(FluentIconKind.Rotate, "正在旋转画面...", 13.5, Brushes.White, 6.0, 12.5);
        _rotationFrost = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(224, 11, 15, 25)),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            Child = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                CornerRadius = new CornerRadius(14),
                Padding = new Thickness(16, 8, 16, 8),
                Background = new SolidColorBrush(Color.FromArgb(215, 30, 41, 59)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(65, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                Child = frostRow
            }
        };
        _rootGrid.Children.Add(_rotationFrost);

        // 4. FusionWindow Frosted Resize Badge
        _resizeBadgeText = new TextBlock
        {
            Text = "正在适配窗口分辨率...",
            Foreground = Brushes.White,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        var resizeRow = new StackPanel { Orientation = Orientation.Horizontal };
        var resIcon = FluentTheme.Icon(FluentIconKind.WindowFusion, 13.0, FluentTheme.AccentBrush);
        resIcon.Margin = new Thickness(0, 0, 6, 0);
        resizeRow.Children.Add(resIcon);
        resizeRow.Children.Add(_resizeBadgeText);

        _resizeBadge = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(14, 7, 14, 7),
            Background = new SolidColorBrush(Color.FromArgb(226, 20, 27, 42)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(65, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            Effect = new DropShadowEffect { BlurRadius = 12, ShadowDepth = 3, Opacity = 0.25 },
            Child = resizeRow
        };
        _rootGrid.Children.Add(_resizeBadge);

        // 5. FLAG_SECURE Indicator (pure vector icon + customizable lockscreen bouncer caption)
        _secureShieldText = new TextBlock
        {
            Text = DefaultSecureWindowCaption,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        var secureShieldRow = new DockPanel { LastChildFill = true };
        var secureShieldIcon = FluentTheme.Icon(FluentIconKind.Shield, 12.5, Brushes.White);
        secureShieldIcon.Margin = new Thickness(0, 0, 5.5, 0);
        secureShieldIcon.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(secureShieldIcon, Dock.Left);
        secureShieldRow.Children.Add(secureShieldIcon);
        secureShieldRow.Children.Add(_secureShieldText);

        _secureShieldBadge = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(10),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10, 4, 10, 4),
            Background = new SolidColorBrush(Color.FromArgb(228, 127, 29, 29)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(105, 252, 165, 165)),
            BorderThickness = new Thickness(1),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            Child = secureShieldRow
        };
        _rootGrid.Children.Add(_secureShieldBadge);

        // 6. Fusion Relaunch Veil ([App Icon + "重新启动 <AppName>"])
        _relaunchIconHost = new Border
        {
            Width = 64,
            Height = 64,
            CornerRadius = new CornerRadius(16),
            ClipToBounds = true,
            Background = FluentTheme.SurfaceBrush,
            BorderBrush = FluentTheme.BorderBrushSubtle,
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 12)
        };
        _relaunchTitleText = new TextBlock
        {
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = FluentTheme.TextPrimaryBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 280,
            Margin = new Thickness(0, 0, 0, 14)
        };
        _relaunchActionBtn = new Button
        {
            Style = FluentTheme.TryGetStyle("FluentPrimaryButton"),
            Padding = new Thickness(18, 8, 18, 8),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        _relaunchActionBtn.Click += (_, _) => _onRelaunchCallback?.Invoke();

        _relaunchVeilHost = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(236, 12, 16, 24)),
            Visibility = Visibility.Collapsed,
            Child = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                CornerRadius = new CornerRadius(16),
                Background = FluentTheme.CardBrush,
                BorderBrush = FluentTheme.BorderBrushStrong,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(26, 22, 26, 22),
                Effect = new DropShadowEffect { BlurRadius = 22, ShadowDepth = 6, Opacity = 0.38 },
                Child = new StackPanel
                {
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Children =
                    {
                        _relaunchIconHost,
                        _relaunchTitleText,
                        _relaunchActionBtn
                    }
                }
            }
        };
        _rootGrid.Children.Add(_relaunchVeilHost);

        // 7. Transient HUD Feedback Pill
        _hudFeedbackText = new TextBlock
        {
            Foreground = Brushes.White,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold
        };
        _hudFeedbackPill = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(12, 0, 12, 18),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(14, 7, 14, 7),
            Background = new SolidColorBrush(Color.FromArgb(228, 23, 23, 28)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(55, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            Child = _hudFeedbackText
        };
        _rootGrid.Children.Add(_hudFeedbackPill);

        // 8. Floating Glass ImeCompositionOverlay
        _imeTextBlock = new TextBlock
        {
            TextWrapping = TextWrapping.NoWrap,
            TextDecorations = TextDecorations.Underline,
            VerticalAlignment = VerticalAlignment.Center
        };
        _imeCaretBar = new Border
        {
            Width = 2.0,
            Height = 16.0,
            CornerRadius = new CornerRadius(1.0),
            Margin = new Thickness(3, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        var imeInnerRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 12, 0)
        };
        imeInnerRow.Children.Add(_imeTextBlock);
        imeInnerRow.Children.Add(_imeCaretBar);

        _imeGlassPill = new Border
        {
            CornerRadius = new CornerRadius(11.0),
            BorderThickness = new Thickness(1.0),
            MinWidth = 64.0,
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 10.0,
                ShadowDepth = 4.0,
                Direction = 270,
                Opacity = 0.18
            },
            Child = imeInnerRow
        };
        _imeCanvas.Children.Add(_imeGlassPill);
        _rootGrid.Children.Add(_imeCanvas);

        Content = _rootGrid;

        _rotationFrostTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(520) };
        _rotationFrostTimer.Tick += (_, _) =>
        {
            _rotationFrostTimer.Stop();
            _hasFrost = false;
            _rotationFrost.Visibility = Visibility.Collapsed;
            RefreshVisibility();
        };

        _hudTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.6) };
        _hudTimer.Tick += (_, _) =>
        {
            _hudTimer.Stop();
            _hasHud = false;
            _hudFeedbackPill.Visibility = Visibility.Collapsed;
            RefreshVisibility();
        };

        _mcpHighlightTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4.5) };
        _mcpHighlightTimer.Tick += (_, _) =>
        {
            _mcpHighlightTimer.Stop();
            _hasMcpHighlight = false;
            _mcpHighlightCanvas.Children.Clear();
            _mcpHighlightCanvas.Visibility = Visibility.Collapsed;
            RefreshVisibility();
        };

        PreviewKeyDown += OnOverlayPreviewKeyDown;
        SizeChanged += (_, _) =>
        {
            if (_hasGameOverlay) RedrawGameControlsCanvas();
        };

        SourceInitialized += (_, _) => ApplyWin32InteractivityFlags();
    }

    private bool RequiresMouseInteractivity => _hasRelaunchVeil || (_hasGameOverlay && _gameEditMode);

    private void ApplyWin32InteractivityFlags()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        bool interactive = RequiresMouseInteractivity;
        IsHitTestVisible = interactive;
        Focusable = interactive;
        _rootGrid.IsHitTestVisible = interactive;

        long ex = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        long desired = ex | NativeMethods.WS_EX_TOOLWINDOW;
        if (interactive)
        {
            desired &= ~(NativeMethods.WS_EX_TRANSPARENT | NativeMethods.WS_EX_NOACTIVATE);
        }
        else
        {
            desired |= NativeMethods.WS_EX_TRANSPARENT | NativeMethods.WS_EX_NOACTIVATE;
        }
        if (desired != ex)
        {
            NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(desired));
            NativeMethods.SetWindowPos(
                hwnd,
                IntPtr.Zero,
                0, 0, 0, 0,
                NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_FRAMECHANGED);
        }
    }

    public void SyncBoundsToHost(Window ownerWindow, FrameworkElement streamHost, Rect? videoRectDip = null)
    {
        if (videoRectDip.HasValue && videoRectDip.Value.Width > 8 && videoRectDip.Value.Height > 8)
        {
            _lastVideoRectDip = videoRectDip.Value;
        }

        if (!HasActiveLayers)
        {
            if (IsVisible) Hide();
            return;
        }

        if (!ownerWindow.IsVisible || ownerWindow.WindowState == WindowState.Minimized || !streamHost.IsVisible || streamHost.ActualWidth < 16 || streamHost.ActualHeight < 16)
        {
            if (IsVisible) Hide();
            return;
        }

        try
        {
            Point screenTopLeft = streamHost.PointToScreen(new Point(0, 0));
            var dpi = VisualTreeHelper.GetDpi(ownerWindow);
            double sx = dpi.DpiScaleX > 0.1 ? dpi.DpiScaleX : 1.0;
            double sy = dpi.DpiScaleY > 0.1 ? dpi.DpiScaleY : 1.0;

            Left = screenTopLeft.X / sx;
            Top = screenTopLeft.Y / sy;
            Width = streamHost.ActualWidth;
            Height = streamHost.ActualHeight;
            if (_hasGameOverlay) RedrawGameControlsCanvas();
            RefreshVisibility(ownerWindow);
        }
        catch { }
    }

    public void ShowLaunchingVeil(string appLabel, ImageSource? appIcon)
    {
        _hasLaunching = true;
        _launchingIconHost.Child = appIcon != null
            ? new Image { Source = appIcon, Width = 54, Height = 54, Stretch = Stretch.UniformToFill }
            : FluentTheme.Icon(FluentIconKind.WindowFusion, 24.0, FluentTheme.AccentBrush);
        _launchingTitleText.Text = appLabel;
        _launchingVeilHost.Visibility = Visibility.Visible;
        ApplyWin32InteractivityFlags();
        RefreshVisibility();
    }

    public void HideLaunchingVeil()
    {
        if (!_hasLaunching) return;
        _hasLaunching = false;
        _launchingVeilHost.Visibility = Visibility.Collapsed;
        RefreshVisibility();
    }

    public void SetDropTargetHighlight(bool active, string? caption = null)
    {
        if (_hasDropHint == active && (caption == null || _dropHintText.Text == caption)) return;
        _hasDropHint = active;
        if (!string.IsNullOrEmpty(caption)) _dropHintText.Text = caption;
        _dropHintBorder.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        ApplyWin32InteractivityFlags();
        RefreshVisibility();
    }

    public void TriggerRotationFrost520Ms()
    {
        _hasFrost = true;
        _rotationFrost.Visibility = Visibility.Visible;
        _rotationFrostTimer.Stop();
        _rotationFrostTimer.Start();
        RefreshVisibility();
    }

    public void ShowResizeBadge(string? label = null)
    {
        _hasResize = true;
        _resizeBadgeText.Text = string.IsNullOrEmpty(label) ? "正在适配窗口分辨率..." : label;
        _resizeBadge.Visibility = Visibility.Visible;
        RefreshVisibility();
    }

    public void HideResizeBadge()
    {
        if (!_hasResize) return;
        _hasResize = false;
        _resizeBadge.Visibility = Visibility.Collapsed;
        RefreshVisibility();
    }

    public void SetSecureWindow(bool isSecure, string? customCaption = null)
    {
        _hasSecure = isSecure;
        if (isSecure)
        {
            bool hasCustomCaption = !string.IsNullOrWhiteSpace(customCaption);
            _secureShieldText.Text = hasCustomCaption ? customCaption! : DefaultSecureWindowCaption;
            _secureShieldBadge.HorizontalAlignment = hasCustomCaption ? HorizontalAlignment.Center : HorizontalAlignment.Right;
            _secureShieldBadge.Padding = hasCustomCaption ? new Thickness(12, 6, 12, 6) : new Thickness(10, 4, 10, 4);
        }
        else
        {
            _secureShieldText.Text = DefaultSecureWindowCaption;
            _secureShieldBadge.HorizontalAlignment = HorizontalAlignment.Right;
            _secureShieldBadge.Padding = new Thickness(10, 4, 10, 4);
        }
        _secureShieldBadge.Visibility = isSecure ? Visibility.Visible : Visibility.Collapsed;
        RefreshVisibility();
    }

    public void ShowHudFeedback(string message)
    {
        _hasHud = true;
        _hudFeedbackText.Text = message;
        _hudFeedbackPill.Visibility = Visibility.Visible;
        _hudTimer.Stop();
        _hudTimer.Start();
        RefreshVisibility();
    }

    // ==================== Fusion Relaunch Veil ====================
    public void ShowRelaunchVeil(
        string appLabel,
        ImageSource? appIcon,
        Action onRelaunch,
        string? customTitle = null,
        string? customButtonLabel = null)
    {
        _onRelaunchCallback = onRelaunch;
        _hasRelaunchVeil = true;

        _relaunchIconHost.Child = appIcon != null
            ? new Image { Source = appIcon, Width = 64, Height = 64, Stretch = Stretch.UniformToFill }
            : FluentTheme.Icon(FluentIconKind.WindowFusion, 28.0, FluentTheme.AccentBrush);

        _relaunchTitleText.Text = !string.IsNullOrWhiteSpace(customTitle) ? customTitle : $"{appLabel} 已退出";
        string btnCaption = !string.IsNullOrWhiteSpace(customButtonLabel) ? customButtonLabel : $"重新启动 {appLabel}";
        _relaunchActionBtn.Content = FluentTheme.IconLabel(FluentIconKind.Refresh, btnCaption, 13.0, Brushes.White, 6.0, 12.5);
        _relaunchVeilHost.Visibility = Visibility.Visible;
        ApplyWin32InteractivityFlags();
        RefreshVisibility();
    }

    public void HideRelaunchVeil()
    {
        if (!_hasRelaunchVeil) return;
        _hasRelaunchVeil = false;
        _onRelaunchCallback = null;
        _relaunchVeilHost.Visibility = Visibility.Collapsed;
        ApplyWin32InteractivityFlags();
        RefreshVisibility();
    }

    // ==================== Supervised MCP [ref] Bounding-Box Overlay ====================
    public void ShowMcpStepHighlight(
        Rect videoRectDip,
        int remoteWidth,
        int remoteHeight,
        McpStepRecord step)
    {
        _mcpHighlightCanvas.Children.Clear();
        double vw = Math.Max(1.0, remoteWidth);
        double vh = Math.Max(1.0, remoteHeight);
        double sx = videoRectDip.Width / vw;
        double sy = videoRectDip.Height / vh;

        Rect? boxDip = null;
        if (step.ElementBoundsPx.HasValue)
        {
            Rect r = step.ElementBoundsPx.Value;
            boxDip = new Rect(
                videoRectDip.X + r.X * sx,
                videoRectDip.Y + r.Y * sy,
                Math.Max(12.0, r.Width * sx),
                Math.Max(12.0, r.Height * sy));
        }
        else if (step.TapPx.HasValue)
        {
            double cx = videoRectDip.X + step.TapPx.Value.X * sx;
            double cy = videoRectDip.Y + step.TapPx.Value.Y * sy;
            boxDip = new Rect(cx - 24, cy - 24, 48, 48);
        }
        else
        {
            boxDip = new Rect(
                videoRectDip.X + videoRectDip.Width * 0.15,
                videoRectDip.Y + videoRectDip.Height * 0.18,
                videoRectDip.Width * 0.70,
                Math.Max(44.0, videoRectDip.Height * 0.12));
        }

        var highlightBorder = new Border
        {
            Width = boxDip.Value.Width,
            Height = boxDip.Value.Height,
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(Color.FromArgb(46, 59, 130, 246)),
            BorderBrush = FluentTheme.AccentBrush,
            BorderThickness = new Thickness(2.2)
        };
        Canvas.SetLeft(highlightBorder, boxDip.Value.X);
        Canvas.SetTop(highlightBorder, boxDip.Value.Y);
        _mcpHighlightCanvas.Children.Add(highlightBorder);

        if (step.TapPx.HasValue && step.SwipeEndPx.HasValue)
        {
            var line = new Line
            {
                X1 = videoRectDip.X + step.TapPx.Value.X * sx,
                Y1 = videoRectDip.Y + step.TapPx.Value.Y * sy,
                X2 = videoRectDip.X + step.SwipeEndPx.Value.X * sx,
                Y2 = videoRectDip.Y + step.SwipeEndPx.Value.Y * sy,
                Stroke = new SolidColorBrush(Color.FromRgb(52, 211, 153)),
                StrokeThickness = 3.0,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Triangle
            };
            _mcpHighlightCanvas.Children.Add(line);
        }

        string tagCaption = step.RefId.HasValue
            ? $"[ref={step.RefId.Value}] {step.Command}"
            : $"MCP · {step.Command}";
        var tagBadge = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(7, 2, 7, 2),
            Background = FluentTheme.AccentBrush,
            Child = new TextBlock
            {
                Text = tagCaption,
                FontSize = 10.5,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.White
            }
        };
        Canvas.SetLeft(tagBadge, Math.Max(4, boxDip.Value.X));
        Canvas.SetTop(tagBadge, Math.Max(4, boxDip.Value.Y - 22));
        _mcpHighlightCanvas.Children.Add(tagBadge);

        _hasMcpHighlight = true;
        _mcpHighlightCanvas.Visibility = Visibility.Visible;
        _mcpHighlightTimer.Stop();
        _mcpHighlightTimer.Start();
        RefreshVisibility();
    }

    // ==================== Game Controls Keymapper Overlay & Visual Editor ====================
    private Border BuildGameEditorBanner()
    {
        var dock = new DockPanel();

        var saveBtn = new Button
        {
            Style = FluentTheme.TryGetStyle("FluentPrimaryButton"),
            Content = "保存键位",
            FontSize = 11.5,
            Padding = new Thickness(12, 4, 12, 4)
        };
        saveBtn.Click += (_, _) => CommitGameEditor();
        DockPanel.SetDock(saveBtn, Dock.Right);
        dock.Children.Add(saveBtn);

        var wasdBtn = new Button
        {
            Style = FluentTheme.TryGetStyle("FluentCapsuleButton"),
            Content = "切换 WASD 摇杆",
            FontSize = 11,
            Padding = new Thickness(9, 3, 9, 3),
            Margin = new Thickness(0, 0, 6, 0)
        };
        wasdBtn.Click += (_, _) =>
        {
            if (_gameProfile != null)
            {
                _gameProfile.WasdStickEnabled = !_gameProfile.WasdStickEnabled;
                RedrawGameControlsCanvas();
            }
        };
        DockPanel.SetDock(wasdBtn, Dock.Right);
        dock.Children.Add(wasdBtn);

        dock.Children.Add(new TextBlock
        {
            Text = "键位编辑：点击空白处新建按键并敲击键盘绑定，拖动调整位置，右键删除",
            FontSize = 11,
            Foreground = Brushes.White,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 8, 0)
        });

        return new Border
        {
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(8),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10, 6, 10, 6),
            Background = new SolidColorBrush(Color.FromArgb(236, 17, 24, 39)),
            BorderBrush = FluentTheme.AccentBrush,
            BorderThickness = new Thickness(1),
            Visibility = Visibility.Collapsed,
            Child = dock
        };
    }

    public void SetGameControlsState(
        GameControlsProfile? profile,
        bool editMode,
        Rect videoRectDip,
        Action<GameControlsProfile>? onSaveProfile = null)
    {
        _gameProfile = profile;
        _gameEditMode = editMode;
        _onGameProfileSaved = onSaveProfile;
        if (videoRectDip.Width > 8 && videoRectDip.Height > 8)
        {
            _lastVideoRectDip = videoRectDip;
        }

        _hasGameOverlay = profile != null && (profile.Enabled || editMode);
        _gameOverlayRoot.Visibility = _hasGameOverlay ? Visibility.Visible : Visibility.Collapsed;
        _gameEditBanner.Visibility = editMode ? Visibility.Visible : Visibility.Collapsed;
        _selectedBindingForKeyCapture = null;

        ApplyWin32InteractivityFlags();
        if (_hasGameOverlay)
        {
            RedrawGameControlsCanvas();
            if (editMode)
            {
                RefreshVisibility();
                Activate();
                Focus();
                return;
            }
        }
        RefreshVisibility();
    }

    private void CommitGameEditor()
    {
        if (_gameProfile != null)
        {
            _gameProfile.Enabled = true;
            _onGameProfileSaved?.Invoke(_gameProfile);
        }
        _gameEditMode = false;
        _selectedBindingForKeyCapture = null;
        _gameEditBanner.Visibility = Visibility.Collapsed;
        ApplyWin32InteractivityFlags();
        RedrawGameControlsCanvas();
        RefreshVisibility();
    }

    private void RedrawGameControlsCanvas()
    {
        _gameMarkersCanvas.Children.Clear();
        if (_gameProfile == null) return;

        Rect vr = _lastVideoRectDip.Width > 20 && _lastVideoRectDip.Height > 20
            ? _lastVideoRectDip
            : new Rect(0, 0, Math.Max(64, ActualWidth), Math.Max(64, ActualHeight));

        if (_gameEditMode)
        {
            var tint = new Rectangle
            {
                Width = Math.Max(1, ActualWidth),
                Height = Math.Max(1, ActualHeight),
                Fill = new SolidColorBrush(Color.FromArgb(65, 8, 12, 20))
            };
            _gameMarkersCanvas.Children.Add(tint);
        }

        // 1. WASD Virtual D-Pad / Joystick Ring
        if (_gameProfile.WasdStickEnabled)
        {
            double radiusDip = Math.Clamp(_gameProfile.StickRadiusNorm * Math.Min(vr.Width, vr.Height), 34.0, 84.0);
            double cx = vr.X + _gameProfile.StickCenterX * vr.Width;
            double cy = vr.Y + _gameProfile.StickCenterY * vr.Height;

            var stickGrid = new Grid
            {
                Width = radiusDip * 2,
                Height = radiusDip * 2,
                Cursor = _gameEditMode ? Cursors.SizeAll : Cursors.Arrow
            };
            stickGrid.Children.Add(new Ellipse
            {
                Fill = new SolidColorBrush(Color.FromArgb(_gameEditMode ? (byte)95 : (byte)38, 59, 130, 246)),
                Stroke = new SolidColorBrush(Color.FromArgb(_gameEditMode ? (byte)220 : (byte)125, 96, 165, 250)),
                StrokeThickness = 1.6
            });
            stickGrid.Children.Add(BuildMiniKeyLabel("W", HorizontalAlignment.Center, VerticalAlignment.Top, new Thickness(0, 4, 0, 0)));
            stickGrid.Children.Add(BuildMiniKeyLabel("S", HorizontalAlignment.Center, VerticalAlignment.Bottom, new Thickness(0, 0, 0, 4)));
            stickGrid.Children.Add(BuildMiniKeyLabel("A", HorizontalAlignment.Left, VerticalAlignment.Center, new Thickness(6, 0, 0, 0)));
            stickGrid.Children.Add(BuildMiniKeyLabel("D", HorizontalAlignment.Right, VerticalAlignment.Center, new Thickness(0, 0, 6, 0)));

            if (_gameEditMode)
            {
                stickGrid.MouseLeftButtonDown += (_, e) =>
                {
                    _draggingWasdStick = true;
                    _selectedBindingForKeyCapture = null;
                    e.Handled = true;
                };
            }

            Canvas.SetLeft(stickGrid, cx - radiusDip);
            Canvas.SetTop(stickGrid, cy - radiusDip);
            _gameMarkersCanvas.Children.Add(stickGrid);
        }

        // 2. Custom Tap-Key Markers
        foreach (var tap in _gameProfile.TapKeys)
        {
            bool capturing = ReferenceEquals(tap, _selectedBindingForKeyCapture);
            double tx = vr.X + tap.NormX * vr.Width;
            double ty = vr.Y + tap.NormY * vr.Height;

            var marker = new Border
            {
                MinWidth = 32,
                Height = 32,
                CornerRadius = new CornerRadius(16),
                Padding = new Thickness(8, 0, 8, 0),
                Background = capturing
                    ? FluentTheme.AccentBrush
                    : new SolidColorBrush(Color.FromArgb(_gameEditMode ? (byte)215 : (byte)130, 17, 24, 39)),
                BorderBrush = capturing
                    ? Brushes.White
                    : new SolidColorBrush(Color.FromArgb(_gameEditMode ? (byte)220 : (byte)135, 96, 165, 250)),
                BorderThickness = new Thickness(1.6),
                Cursor = _gameEditMode ? Cursors.Hand : Cursors.Arrow,
                Child = new TextBlock
                {
                    Text = capturing ? "按键..." : tap.Label,
                    FontSize = 11,
                    FontWeight = FontWeights.Bold,
                    Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };

            if (_gameEditMode)
            {
                var capturedTap = tap;
                marker.MouseLeftButtonDown += (_, e) =>
                {
                    _selectedBindingForKeyCapture = capturedTap;
                    _draggingTapBinding = capturedTap;
                    Focus();
                    RedrawGameControlsCanvas();
                    e.Handled = true;
                };
                marker.MouseRightButtonUp += (_, e) =>
                {
                    _gameProfile.TapKeys.Remove(capturedTap);
                    if (ReferenceEquals(_selectedBindingForKeyCapture, capturedTap)) _selectedBindingForKeyCapture = null;
                    RedrawGameControlsCanvas();
                    e.Handled = true;
                };
            }

            marker.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double mw = Math.Max(32, marker.DesiredSize.Width);
            Canvas.SetLeft(marker, tx - mw / 2.0);
            Canvas.SetTop(marker, ty - 16.0);
            _gameMarkersCanvas.Children.Add(marker);
        }
    }

    private static TextBlock BuildMiniKeyLabel(string key, HorizontalAlignment ha, VerticalAlignment va, Thickness margin) =>
        new()
        {
            Text = key,
            FontSize = 10,
            FontWeight = FontWeights.Bold,
            Foreground = Brushes.White,
            HorizontalAlignment = ha,
            VerticalAlignment = va,
            Margin = margin
        };

    private void OnGameCanvasMouseLeftDown(object sender, MouseButtonEventArgs e)
    {
        if (!_gameEditMode || _gameProfile == null) return;
        Point pt = e.GetPosition(_gameMarkersCanvas);
        if (pt.Y < 48) return; // Don't place markers behind top banner

        Rect vr = _lastVideoRectDip.Width > 20 ? _lastVideoRectDip : new Rect(0, 0, Math.Max(64, ActualWidth), Math.Max(64, ActualHeight));
        double nx = Math.Clamp((pt.X - vr.X) / vr.Width, 0.04, 0.96);
        double ny = Math.Clamp((pt.Y - vr.Y) / vr.Height, 0.06, 0.96);

        var newTap = new GameTapKeyBinding
        {
            Key = Key.E,
            Label = "E",
            NormX = nx,
            NormY = ny
        };
        _gameProfile.TapKeys.Add(newTap);
        _selectedBindingForKeyCapture = newTap;
        Focus();
        RedrawGameControlsCanvas();
    }

    private void OnGameCanvasMouseMove(object sender, MouseEventArgs e)
    {
        if (!_gameEditMode || _gameProfile == null || e.LeftButton != MouseButtonState.Pressed) return;
        Rect vr = _lastVideoRectDip.Width > 20 ? _lastVideoRectDip : new Rect(0, 0, Math.Max(64, ActualWidth), Math.Max(64, ActualHeight));
        Point pt = e.GetPosition(_gameMarkersCanvas);
        double nx = Math.Clamp((pt.X - vr.X) / vr.Width, 0.05, 0.95);
        double ny = Math.Clamp((pt.Y - vr.Y) / vr.Height, 0.08, 0.95);

        if (_draggingWasdStick)
        {
            _gameProfile.StickCenterX = nx;
            _gameProfile.StickCenterY = ny;
            RedrawGameControlsCanvas();
        }
        else if (_draggingTapBinding != null)
        {
            _draggingTapBinding.NormX = nx;
            _draggingTapBinding.NormY = ny;
            RedrawGameControlsCanvas();
        }
    }

    private void OnGameCanvasMouseLeftUp(object sender, MouseButtonEventArgs e)
    {
        _draggingWasdStick = false;
        _draggingTapBinding = null;
    }

    private void OnOverlayPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!_gameEditMode || _gameProfile == null) return;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape)
        {
            CommitGameEditor();
            e.Handled = true;
            return;
        }
        if (_selectedBindingForKeyCapture != null && key != Key.None)
        {
            _selectedBindingForKeyCapture.Key = key;
            _selectedBindingForKeyCapture.Label = key >= Key.D0 && key <= Key.D9
                ? ((char)('0' + (key - Key.D0))).ToString()
                : key.ToString();
            _selectedBindingForKeyCapture = null;
            RedrawGameControlsCanvas();
            e.Handled = true;
        }
    }

    // ==================== Floating Glass CJK IME Composition Pill ====================
    public void UpdateImeComposition(
        string composingText,
        Rect videoRectDip,
        float androidCaretX,
        float androidCaretY,
        float androidCaretHeight,
        bool darkAppearance,
        int remoteVideoWidth,
        int remoteVideoHeight)
    {
        if (string.IsNullOrEmpty(composingText))
        {
            _hasIme = false;
            _imeGlassPill.Visibility = Visibility.Collapsed;
            RefreshVisibility();
            return;
        }

        _hasIme = true;
        double vw = Math.Max(1, remoteVideoWidth);
        double vh = Math.Max(1, remoteVideoHeight);
        double scaleX = videoRectDip.Width / vw;
        double scaleY = videoRectDip.Height / vh;

        double cx = (androidCaretX > 0 ? androidCaretX : vw * 0.25) * scaleX;
        double cy = (androidCaretY > 0 ? androidCaretY : vh * 0.5) * scaleY;
        double ch = Math.Max((androidCaretHeight > 0 ? androidCaretHeight : 24f) * scaleY, 14.0);

        double pillH = Math.Round(Math.Max(ch + 8.0, 28.0));
        double fontSize = Math.Clamp(ch * 0.56, 11.0, 16.0);

        Color fg = darkAppearance ? Colors.White : Color.FromRgb(17, 24, 39);
        _imeGlassPill.Background = new SolidColorBrush(
            darkAppearance ? Color.FromArgb(228, 30, 30, 34) : Color.FromArgb(234, 247, 247, 249));
        _imeGlassPill.BorderBrush = new SolidColorBrush(
            darkAppearance ? Color.FromArgb(52, 255, 255, 255) : Color.FromArgb(30, 0, 0, 0));
        _imeGlassPill.Height = pillH;

        _imeTextBlock.Text = composingText;
        _imeTextBlock.FontSize = fontSize;
        _imeTextBlock.Foreground = new SolidColorBrush(fg);
        _imeCaretBar.Height = Math.Clamp(ch, fontSize, Math.Max(pillH - 6.0, fontSize));
        _imeCaretBar.Background = new SolidColorBrush(Color.FromArgb(230, fg.R, fg.G, fg.B));

        _imeGlassPill.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double desiredW = Math.Max(64.0, Math.Ceiling(_imeGlassPill.DesiredSize.Width));
        double maxW = Math.Max(96.0, videoRectDip.Width - 12.0);
        double pillW = Math.Min(desiredW, maxW);
        _imeGlassPill.MaxWidth = maxW;

        double localX = Math.Clamp(cx, 4.0, Math.Max(4.0, videoRectDip.Width - pillW - 4.0));

        double belowY = cy + ch + 2.0;
        double aboveY = cy - 2.0 - pillH;
        double localY;
        if (belowY + pillH <= videoRectDip.Height)
        {
            localY = belowY;
        }
        else if (aboveY >= 0.0)
        {
            localY = aboveY;
        }
        else
        {
            localY = Math.Clamp(cy - Math.Max((pillH - ch) / 2.0, 0.0), 0.0, Math.Max(0.0, videoRectDip.Height - pillH));
        }

        Canvas.SetLeft(_imeGlassPill, videoRectDip.X + localX);
        Canvas.SetTop(_imeGlassPill, videoRectDip.Y + localY);
        _imeGlassPill.Visibility = Visibility.Visible;
        RefreshVisibility();
    }

    private void RefreshVisibility(Window? explicitOwner = null)
    {
        bool any = HasActiveLayers;
        Window? owner = explicitOwner ?? Owner;
        if (any && owner != null && owner.IsVisible && owner.WindowState != WindowState.Minimized)
        {
            if (!IsVisible)
            {
                Show();
                ApplyWin32InteractivityFlags();
            }
        }
        else if (IsVisible)
        {
            Hide();
        }
    }
}
