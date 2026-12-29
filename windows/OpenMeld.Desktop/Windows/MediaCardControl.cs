using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace OpenMeld.Desktop.Windows;

/// <summary>
/// Rich Android 13+ MediaSession Notification Card featuring:
/// - 48x48 rounded album art (with pure-vector fallback icon),
/// - Dynamic dominant color palette accent extracted directly from album art pixels,
/// - Pure-vector Previous / Play-Pause / Next transport controls,
/// - Animated sinusoidal Bezier wave progress bar while playing.
/// </summary>
public sealed class MediaCardControl : Border
{
    private const double WaveHalfPeriod = 10.0;
    private const double WaveAmplitude = 2.2;

    private readonly Action<string> _onMediaCommand;
    private readonly Border _artHost;
    private readonly TextBlock _titleBlock;
    private readonly TextBlock _artistBlock;
    private readonly Button _prevBtn;
    private readonly Button _playPauseBtn;
    private readonly Button _nextBtn;
    private readonly Canvas _waveCanvas;
    private readonly Path _playedWavePath;
    private readonly Path _restLinePath;
    private readonly Rectangle _thumbBar;
    private readonly DispatcherTimer _waveTimer;

    private bool _isPlaying;
    private double _phaseOffset;
    private double _progressRatio = 0.58;
    private Color _accentColor = Color.FromRgb(96, 165, 250);

    public MediaCardControl(Action<string> onMediaCommand)
    {
        _onMediaCommand = onMediaCommand;
        CornerRadius = new CornerRadius(12);
        BorderThickness = new Thickness(1);
        Padding = new Thickness(11, 10, 11, 9);
        Margin = new Thickness(0, 0, 0, 8);
        Visibility = Visibility.Collapsed;

        var stack = new StackPanel();
        var topGrid = new Grid();
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _artHost = new Border
        {
            Width = 46,
            Height = 46,
            CornerRadius = new CornerRadius(9),
            ClipToBounds = true,
            Margin = new Thickness(0, 0, 10, 0),
            Child = FluentTheme.Icon(FluentIconKind.MusicNote, 18.0, FluentTheme.AccentBrush)
        };
        Grid.SetColumn(_artHost, 0);
        topGrid.Children.Add(_artHost);

        var infoStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        _titleBlock = new TextBlock
        {
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = FluentTheme.TextPrimaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        _artistBlock = new TextBlock
        {
            FontSize = 11,
            Foreground = FluentTheme.TextSecondaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 2, 0, 0)
        };
        infoStack.Children.Add(_titleBlock);
        infoStack.Children.Add(_artistBlock);
        Grid.SetColumn(infoStack, 1);
        topGrid.Children.Add(infoStack);

        var btns = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0)
        };
        _prevBtn = CreateTransportButton(FluentIconKind.SkipPrev, prominent: false, "上一曲", () => _onMediaCommand("previous"));
        _playPauseBtn = CreateTransportButton(FluentIconKind.Pause, prominent: true, "播放 / 暂停", () =>
        {
            string cmd = _isPlaying ? "pause" : "play";
            SetPlayingState(!_isPlaying);
            _onMediaCommand(cmd);
        });
        _playPauseBtn.Margin = new Thickness(4, 0, 4, 0);
        _nextBtn = CreateTransportButton(FluentIconKind.SkipNext, prominent: false, "下一曲", () => _onMediaCommand("next"));

        btns.Children.Add(_prevBtn);
        btns.Children.Add(_playPauseBtn);
        btns.Children.Add(_nextBtn);
        Grid.SetColumn(btns, 2);
        topGrid.Children.Add(btns);
        stack.Children.Add(topGrid);

        // Sinusoidal Bezier Wave Bar
        _playedWavePath = new Path
        {
            StrokeThickness = 2.0,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round
        };
        _restLinePath = new Path
        {
            StrokeThickness = 2.0,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Opacity = 0.32
        };
        _thumbBar = new Rectangle
        {
            Width = 3.5,
            Height = 13.0,
            RadiusX = 1.75,
            RadiusY = 1.75
        };
        _waveCanvas = new Canvas
        {
            Height = 16.0,
            Margin = new Thickness(0, 8, 0, 0),
            ClipToBounds = true
        };
        _waveCanvas.Children.Add(_restLinePath);
        _waveCanvas.Children.Add(_playedWavePath);
        _waveCanvas.Children.Add(_thumbBar);
        _waveCanvas.SizeChanged += (_, _) => RedrawBezierWave();
        stack.Children.Add(_waveCanvas);

        Child = stack;

        _waveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(45) };
        _waveTimer.Tick += (_, _) =>
        {
            if (!IsVisible || !_isPlaying)
            {
                _waveTimer.Stop();
                return;
            }
            _phaseOffset = (_phaseOffset + 0.9) % (WaveHalfPeriod * 2.0);
            RedrawBezierWave();
        };

        ApplyPalette(Color.FromRgb(59, 130, 246));
        IsVisibleChanged += (_, _) => SyncWaveTimerState();
        Loaded += (_, _) => SyncWaveTimerState();
        Unloaded += (_, _) => _waveTimer.Stop();
    }

    public void UpdateMedia(
        string title,
        string artistAndApp,
        bool isPlaying,
        BitmapSource? albumArt,
        double? progressRatio = null)
    {
        _titleBlock.Text = title;
        _artistBlock.Text = artistAndApp;
        if (progressRatio.HasValue)
        {
            _progressRatio = Math.Clamp(progressRatio.Value, 0.08, 0.96);
        }

        if (albumArt != null)
        {
            _artHost.Background = Brushes.Transparent;
            _artHost.Child = new Image
            {
                Source = albumArt,
                Width = 46,
                Height = 46,
                Stretch = Stretch.UniformToFill
            };
            ApplyPalette(ExtractVibrantAccentColor(albumArt));
        }
        else
        {
            ApplyPalette(Color.FromRgb(59, 130, 246));
            _artHost.Child = FluentTheme.Icon(FluentIconKind.MusicNote, 18.0, new SolidColorBrush(_accentColor));
        }

        Visibility = Visibility.Visible;
        SetPlayingState(isPlaying);
    }

    private void SetPlayingState(bool playing)
    {
        _isPlaying = playing;
        _playPauseBtn.Content = FluentTheme.Icon(
            _isPlaying ? FluentIconKind.Pause : FluentIconKind.Play,
            12.5,
            new SolidColorBrush(Color.FromRgb(12, 16, 24)));

        SyncWaveTimerState();
        RedrawBezierWave();
    }

    private void SyncWaveTimerState()
    {
        if (_isPlaying && IsVisible)
        {
            if (!_waveTimer.IsEnabled) _waveTimer.Start();
        }
        else if (_waveTimer.IsEnabled)
        {
            _waveTimer.Stop();
        }
    }

    private void ApplyPalette(Color vibrant)
    {
        _accentColor = vibrant;
        var accentBrush = new SolidColorBrush(vibrant);
        Background = new LinearGradientBrush(
            Color.FromArgb(245, (byte)(18 + vibrant.R / 7), (byte)(24 + vibrant.G / 7), (byte)(38 + vibrant.B / 7)),
            Color.FromRgb(22, 30, 46),
            20.0);
        BorderBrush = new SolidColorBrush(Color.FromArgb(130, vibrant.R, vibrant.G, vibrant.B));
        _artHost.Background = new SolidColorBrush(Color.FromArgb(52, vibrant.R, vibrant.G, vibrant.B));

        _playedWavePath.Stroke = accentBrush;
        _restLinePath.Stroke = accentBrush;
        _thumbBar.Fill = accentBrush;
        _playPauseBtn.Background = accentBrush;
        _prevBtn.Content = FluentTheme.Icon(FluentIconKind.SkipPrev, 12.0, accentBrush);
        _nextBtn.Content = FluentTheme.Icon(FluentIconKind.SkipNext, 12.0, accentBrush);
    }

    private void RedrawBezierWave()
    {
        double trackW = Math.Max(24.0, _waveCanvas.ActualWidth - 6.0);
        double playedW = Math.Clamp(trackW * _progressRatio, 10.0, trackW - 4.0);
        const double centerY = 8.0;
        double amp = _isPlaying ? WaveAmplitude : 0.0;

        double startX = -_phaseOffset - WaveHalfPeriod;
        var fig = new PathFigure
        {
            StartPoint = new Point(startX + 2.0, centerY + amp),
            IsClosed = false
        };

        double x = startX;
        double sign = 1.0;
        double prevY = amp;
        while (x < playedW + WaveHalfPeriod)
        {
            sign = -sign;
            double nextX = x + WaveHalfPeriod;
            double ctrlX = x + WaveHalfPeriod * 0.5;
            double nextY = sign * amp;

            fig.Segments.Add(new BezierSegment(
                new Point(ctrlX + 2.0, centerY + prevY),
                new Point(ctrlX + 2.0, centerY + nextY),
                new Point(nextX + 2.0, centerY + nextY),
                isStroked: true));
            x = nextX;
            prevY = nextY;
        }

        var waveGeo = new PathGeometry();
        waveGeo.Figures.Add(fig);
        _playedWavePath.Data = waveGeo;
        _playedWavePath.Clip = new RectangleGeometry(new Rect(2.0, 0.0, playedW, 16.0));

        _restLinePath.Data = new LineGeometry(
            new Point(playedW + 5.0, centerY),
            new Point(trackW + 2.0, centerY));

        Canvas.SetLeft(_thumbBar, playedW + 1.0);
        Canvas.SetTop(_thumbBar, 1.5);
    }

    private static Button CreateTransportButton(FluentIconKind icon, bool prominent, string tooltip, Action onClick)
    {
        var btn = new Button
        {
            Width = 30,
            Height = 30,
            Padding = new Thickness(0),
            Background = prominent ? FluentTheme.AccentBrush : Brushes.Transparent,
            BorderThickness = new Thickness(0),
            ToolTip = tooltip,
            Content = FluentTheme.Icon(icon, 12.5, prominent ? Brushes.Black : FluentTheme.AccentBrush)
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    public static Color ExtractVibrantAccentColor(BitmapSource source)
    {
        try
        {
            var converted = source.Format == PixelFormats.Pbgra32 || source.Format == PixelFormats.Bgra32
                ? source
                : new FormatConvertedBitmap(source, PixelFormats.Bgra32, null, 0.0);

            int w = converted.PixelWidth;
            int h = converted.PixelHeight;
            if (w <= 0 || h <= 0) return Color.FromRgb(96, 165, 250);

            int stride = w * 4;
            byte[] pixels = new byte[stride * h];
            converted.CopyPixels(pixels, stride, 0);

            long sumR = 0, sumG = 0, sumB = 0, weightTotal = 0;
            int stepX = Math.Max(1, w / 16);
            int stepY = Math.Max(1, h / 16);

            for (int y = 0; y < h; y += stepY)
            {
                int row = y * stride;
                for (int x = 0; x < w; x += stepX)
                {
                    int off = row + x * 4;
                    byte b = pixels[off];
                    byte g = pixels[off + 1];
                    byte r = pixels[off + 2];
                    byte a = pixels[off + 3];
                    if (a < 100) continue;

                    int maxC = Math.Max(r, Math.Max(g, b));
                    int minC = Math.Min(r, Math.Min(g, b));
                    int satWeight = 1 + (maxC - minC) / 16;
                    sumR += r * satWeight;
                    sumG += g * satWeight;
                    sumB += b * satWeight;
                    weightTotal += satWeight;
                }
            }

            if (weightTotal == 0) return Color.FromRgb(96, 165, 250);
            int ar = (int)(sumR / weightTotal);
            int ag = (int)(sumG / weightTotal);
            int ab = (int)(sumB / weightTotal);

            // Boost lightness slightly so accent always reads crisply on dark cards
            double lum = 0.2126 * ar + 0.7152 * ag + 0.0722 * ab;
            if (lum < 125)
            {
                double lift = (135 - lum) / 255.0;
                ar = Math.Clamp((int)(ar + (255 - ar) * lift), 72, 245);
                ag = Math.Clamp((int)(ag + (255 - ag) * lift), 96, 245);
                ab = Math.Clamp((int)(ab + (255 - ab) * lift), 110, 250);
            }
            return Color.FromRgb((byte)ar, (byte)ag, (byte)ab);
        }
        catch
        {
            return Color.FromRgb(96, 165, 250);
        }
    }
}
