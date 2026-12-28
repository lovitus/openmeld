using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using OpenMeld.Desktop.Interop;

namespace OpenMeld.Desktop.Windows;

/// <summary>
/// Owned, click-through, non-activating transparent overlay layered directly over StreamHostControl (HwndHost)
/// to defeat Win32 Airspace occlusion without stealing focus or blocking pointer input.
/// Renders:
/// 1) Floating glass CJK ImeCompositionOverlay (1:1 AndroMeld parity, zero network pre-edit lag),
/// 2) 520 ms PhoneScreen RotationFrost veil on device orientation flip,
/// 3) FusionWindow live-resize frosted badge,
/// 4) FLAG_SECURE privacy shield indicator & transient HUD feedback.
/// </summary>
internal sealed class StreamStageOverlayWindow : Window
{
    private readonly Canvas _imeCanvas = new() { IsHitTestVisible = false };
    private readonly Border _imeGlassPill;
    private readonly TextBlock _imeTextBlock;
    private readonly Border _imeCaretBar;

    private readonly Border _rotationFrost;
    private readonly Border _resizeBadge;
    private readonly TextBlock _resizeBadgeText;
    private readonly Border _secureShieldBadge;
    private readonly Border _hudFeedbackPill;
    private readonly TextBlock _hudFeedbackText;

    private readonly DispatcherTimer _rotationFrostTimer;
    private readonly DispatcherTimer _hudTimer;

    private bool _hasIme;
    private bool _hasFrost;
    private bool _hasResize;
    private bool _hasSecure;
    private bool _hasHud;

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

        var root = new Grid { IsHitTestVisible = false };

        // 1. 520ms RotationFrost veil
        _rotationFrost = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(220, 11, 15, 25)),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            Child = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                CornerRadius = new CornerRadius(14),
                Padding = new Thickness(16, 8, 16, 8),
                Background = new SolidColorBrush(Color.FromArgb(210, 30, 41, 59)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(65, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                Child = new TextBlock
                {
                    Text = "🔄 正在旋转画面...",
                    Foreground = Brushes.White,
                    FontSize = 12.5,
                    FontWeight = FontWeights.SemiBold
                }
            }
        };
        root.Children.Add(_rotationFrost);

        // 2. FusionWindow Frosted Resize Badge
        _resizeBadgeText = new TextBlock
        {
            Text = "◫ 正在适配窗口分辨率...",
            Foreground = Brushes.White,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold
        };
        _resizeBadge = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(14, 7, 14, 7),
            Background = new SolidColorBrush(Color.FromArgb(224, 24, 28, 38)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(65, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            Effect = new DropShadowEffect { BlurRadius = 12, ShadowDepth = 3, Opacity = 0.25 },
            Child = _resizeBadgeText
        };
        root.Children.Add(_resizeBadge);

        // 3. FLAG_SECURE Indicator
        _secureShieldBadge = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(10),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10, 4, 10, 4),
            Background = new SolidColorBrush(Color.FromArgb(215, 127, 29, 29)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(90, 252, 165, 165)),
            BorderThickness = new Thickness(1),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
            Child = new TextBlock
            {
                Text = "🔒 隐私保护界面 (FLAG_SECURE)",
                Foreground = Brushes.White,
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold
            }
        };
        root.Children.Add(_secureShieldBadge);

        // 4. Transient HUD Feedback Pill (drag-drop saved / screenshot)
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
        root.Children.Add(_hudFeedbackPill);

        // 5. Floating Glass ImeCompositionOverlay (1:1 AndroMeld ImeCompositionOverlay.cs parity)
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
        root.Children.Add(_imeCanvas);

        Content = root;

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

        SourceInitialized += (_, _) =>
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            long ex = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
            ex |= NativeMethods.WS_EX_TRANSPARENT | NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE;
            NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(ex));
        };
    }

    public void SyncBoundsToHost(Window ownerWindow, FrameworkElement streamHost)
    {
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
            RefreshVisibility(ownerWindow);
        }
        catch { }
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
        _resizeBadgeText.Text = string.IsNullOrEmpty(label) ? "◫ 正在适配窗口分辨率..." : label;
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

    public void SetSecureWindow(bool isSecure)
    {
        _hasSecure = isSecure;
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

    /// <summary>
    /// Updates local zero-latency floating glass IME pre-edit composition pill tracking the Android caret,
    /// flipping above the caret near the bottom edge of videoRectDip.
    /// </summary>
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

        // Smart vertical flip inside videoRectDip (below caret by default; flip above near bottom edge)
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
        bool any = _hasIme || _hasFrost || _hasResize || _hasSecure || _hasHud;
        Window? owner = explicitOwner ?? Owner;
        if (any && owner != null && owner.IsVisible && owner.WindowState != WindowState.Minimized)
        {
            if (!IsVisible) Show();
        }
        else if (IsVisible)
        {
            Hide();
        }
    }
}
