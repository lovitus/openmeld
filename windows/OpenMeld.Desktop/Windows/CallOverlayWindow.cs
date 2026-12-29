using System.Diagnostics;
using System.IO;
using System.Media;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using OpenMeld.Desktop.Interop;
using OpenMeld.Desktop.Services;

namespace OpenMeld.Desktop.Windows;

/// <summary>
/// Top-center primary-monitor borderless non-activating (WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE)
/// Dynamic Island dark capsule (#171717) matching decompiled CallOverlayWindow.cs 1:1:
/// - Compact Ringing mode (40px avatar/silhouette, caller name/number/device, #34C759 green Answer circle,
///   #FF3B30 red Decline circle, C:\Windows\Media\Ring01.wav alert loop, dismiss x),
/// - Active-on-Phone mode ("切换到电脑接听" accent capsule),
/// - Expanded Host-Audio 460px mode (live MM:SS timer, red Hangup circle, 3-pill bottom row:
///   录音 Record, 静音 Mute, 切回手机 Phone, first-use recording consent notice, and
///   6s "录音已保存 — 在文件夹中显示" toast!).
/// </summary>
public sealed class CallOverlayWindow : Window
{
    private const double ExpandedIslandWidth = 460.0;
    private const string SystemRingtonePath = @"C:\Windows\Media\Ring01.wav";

    private static readonly SolidColorBrush IslandBg = new(Color.FromRgb(23, 23, 23)); // #171717
    private static readonly SolidColorBrush IslandBorder = new(Color.FromArgb(26, 255, 255, 255));
    private static readonly SolidColorBrush AnswerGreen = new(Color.FromRgb(52, 199, 89)); // #34C759
    private static readonly SolidColorBrush DeclineRed = new(Color.FromRgb(255, 59, 48));   // #FF3B30
    private static readonly SolidColorBrush AccentBlue = new(Color.FromRgb(59, 130, 246));
    private static readonly SolidColorBrush PillOffBg = new(Color.FromArgb(36, 255, 255, 255));
    private static readonly SolidColorBrush MutedText = new(Color.FromArgb(165, 255, 255, 255));
    private static readonly SolidColorBrush SubtleText = new(Color.FromArgb(115, 255, 255, 255));

    private readonly Border _island;
    private readonly ScaleTransform _islandScale = new(1.0, 1.0);
    private readonly DispatcherTimer _clockTimer;
    private readonly DispatcherTimer _savedDismissTimer;
    private SoundPlayer? _ringtonePlayer;
    private bool _ringtonePlaying;

    private string _serial = "";
    private string _state = "idle";
    private string _phoneNumber = "";
    private string? _contactName;
    private byte[]? _avatarPngBytes;
    private bool _isAudioOnHost;
    private bool _isAudioSupported = true;
    private bool _askingRecordConsent;
    private bool _dismissedForCurrentRing;
    private string? _savedToastPath;
    private DateTimeOffset? _connectedAt;

    public CallOverlayWindow()
    {
        Title = "OpenMeld 通话灵动岛";
        Icon = FluentTheme.BrandAppIconImageSource;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;

        _island = new Border
        {
            Background = IslandBg,
            BorderBrush = IslandBorder,
            BorderThickness = new Thickness(1.0),
            CornerRadius = new CornerRadius(30.0),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            RenderTransformOrigin = new Point(0.5, 0.0),
            RenderTransform = _islandScale,
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 28.0,
                ShadowDepth = 6.0,
                Direction = 270,
                Opacity = 0.28
            }
        };

        Content = new Grid
        {
            Margin = new Thickness(20.0, 8.0, 20.0, 20.0),
            Children = { _island }
        };

        _clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clockTimer.Tick += (_, _) =>
        {
            if (_state is "active" or "holding" && _savedToastPath == null && !_askingRecordConsent)
            {
                RebuildIslandContent();
            }
        };

        _savedDismissTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
        _savedDismissTimer.Tick += (_, _) =>
        {
            _savedDismissTimer.Stop();
            _savedToastPath = null;
            if (_state is "idle" or "ended")
            {
                Hide();
            }
            else
            {
                RebuildIslandContent();
            }
        };

        SizeChanged += (_, _) => RepositionTopCenter();

        MeldClientController.Instance.DirectCalls.RecordingSaved += savedPath =>
        {
            Dispatcher.BeginInvoke(() => ShowSavedRecordingToast(savedPath));
        };

        SourceInitialized += (_, _) =>
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            long ex = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
            ex |= NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE;
            NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(ex));
            RepositionTopCenter();
        };
    }

    public void UpdateCallState(
        string serial,
        string state,
        string number,
        string? contactName,
        bool muted,
        string route,
        bool? isAudioOnHostOpt = null,
        bool? isAudioSupportedOpt = null,
        byte[]? avatarPngBytes = null)
    {
        if (!MeldPreferences.Instance.PhoneCallsEnabled) return;

        _serial = serial;
        string normState = (state ?? "idle").Trim().ToLowerInvariant();
        _phoneNumber = number ?? "";
        _contactName = contactName;
        if (avatarPngBytes is { Length: > 0 })
        {
            _avatarPngBytes = avatarPngBytes;
        }
        _isAudioSupported = isAudioSupportedOpt ?? true;

        bool directActive = MeldClientController.Instance.DirectCalls.IsAudioOnHost;
        _isAudioOnHost = isAudioOnHostOpt ?? (directActive || route is "host" or "pc" or "bluetooth");

        // Automatic host-audio switch when dialing while user is actively working in a PC mirror/Fusion window!
        if (normState == "dialing"
            && !_isAudioOnHost
            && _isAudioSupported
            && MeldClientController.Instance.HasActiveOrVisibleMirrorWindow(serial))
        {
            _isAudioOnHost = true;
            MeldClientController.Instance.DirectCalls.SetHostAudioActive(serial, true, notifyAndroid: true);
        }

        if (normState != "ringing")
        {
            _dismissedForCurrentRing = false;
        }
        if (normState == "active" && _state != "active")
        {
            _connectedAt = DateTimeOffset.UtcNow;
        }
        _state = normState;
        SyncRingtoneLoop();

        if (_state is "idle" or "ended")
        {
            _clockTimer.Stop();
            _connectedAt = null;
            _askingRecordConsent = false;
            _avatarPngBytes = null;
            MeldClientController.Instance.DirectCalls.SetHostAudioActive(_serial, false, notifyAndroid: false);

            if (MeldClientController.Instance.DirectCalls.IsRecording)
            {
                _ = MeldClientController.Instance.DirectCalls.StopRecordingAsync();
                return; // RecordingSaved event will present the 6s saved toast pill
            }

            if (_savedToastPath == null)
            {
                Hide();
            }
            return;
        }

        _savedToastPath = null;
        _savedDismissTimer.Stop();
        if (_state == "active") _clockTimer.Start();
        else _clockTimer.Stop();

        RebuildIslandContent();
        PresentWithoutActivation();
    }

    public void ShowSavedRecordingToast(string savedFilePath)
    {
        StopRingtoneLoop();
        _savedToastPath = savedFilePath;
        _askingRecordConsent = false;
        RebuildIslandContent();
        PresentWithoutActivation();
        _savedDismissTimer.Stop();
        _savedDismissTimer.Start();
    }

    private void SyncRingtoneLoop()
    {
        bool shouldRing = _state == "ringing" && !_dismissedForCurrentRing;
        if (shouldRing)
        {
            if (_ringtonePlaying) return;
            try
            {
                if (File.Exists(SystemRingtonePath))
                {
                    _ringtonePlayer ??= new SoundPlayer(SystemRingtonePath);
                    _ringtonePlayer.PlayLooping();
                    _ringtonePlaying = true;
                }
            }
            catch
            {
                _ringtonePlaying = false;
            }
        }
        else
        {
            StopRingtoneLoop();
        }
    }

    private void StopRingtoneLoop()
    {
        if (!_ringtonePlaying && _ringtonePlayer == null) return;
        try
        {
            _ringtonePlayer?.Stop();
        }
        catch { }
        _ringtonePlaying = false;
    }

    private void PresentWithoutActivation()
    {
        bool wasHidden = !IsVisible;
        if (wasHidden)
        {
            Show();
            var anim = new DoubleAnimation(0.74, 1.0, TimeSpan.FromMilliseconds(240))
            {
                EasingFunction = new BackEase { Amplitude = 0.22, EasingMode = EasingMode.EaseOut }
            };
            _islandScale.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
            _islandScale.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
        }
        RepositionTopCenter();
    }

    private void RepositionTopCenter()
    {
        var work = SystemParameters.WorkArea;
        double w = ActualWidth > 40 ? ActualWidth : ExpandedIslandWidth;
        Left = Math.Round(work.Left + (work.Width - w) / 2.0);
        Top = Math.Round(work.Top + 2.0);
    }

    private void RebuildIslandContent()
    {
        if (!string.IsNullOrEmpty(_savedToastPath))
        {
            _island.CornerRadius = new CornerRadius(28.0);
            _island.Width = ExpandedIslandWidth;
            _island.Child = BuildSavedToastView(_savedToastPath);
            return;
        }

        if (_askingRecordConsent)
        {
            _island.CornerRadius = new CornerRadius(24.0);
            _island.Width = ExpandedIslandWidth;
            _island.Child = BuildRecordingConsentNotice();
            return;
        }

        bool expanded = _isAudioOnHost && _state != "ringing";
        if (expanded)
        {
            _island.CornerRadius = new CornerRadius(24.0);
            _island.Width = ExpandedIslandWidth;
            _island.Child = BuildExpandedActiveCard();
        }
        else
        {
            _island.CornerRadius = new CornerRadius(30.0);
            _island.Width = double.NaN;
            _island.Child = BuildCompactPill();
        }
    }

    private FrameworkElement BuildCompactPill()
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(12, 10, 12, 10),
            VerticalAlignment = VerticalAlignment.Center
        };

        row.Children.Add(BuildAvatar(40.0));
        var identity = BuildIdentityStack(maxWidth: 190.0);
        identity.Margin = new Thickness(12, 0, 12, 0);
        row.Children.Add(identity);

        if (_state == "ringing")
        {
            var declineBtn = BuildVectorCircleButton(FluentIconKind.CallHangup, DeclineRed, 38.0, "挂断 / 拒绝来电", OnHangUpClicked);
            declineBtn.Margin = new Thickness(0, 0, 8, 0);
            row.Children.Add(declineBtn);

            var answerBtn = BuildVectorCircleButton(FluentIconKind.Call, AnswerGreen, 38.0, "在电脑接听 (16kHz 原生双向语音)", OnAnswerOnPcClicked);
            answerBtn.Margin = new Thickness(0, 0, 8, 0);
            row.Children.Add(answerBtn);
        }
        else
        {
            var switchBtn = BuildVectorCapsuleButton(
                FluentIconKind.WindowFusion,
                "切换到电脑接听",
                _isAudioSupported ? AccentBlue : PillOffBg,
                () => SwitchAudioRoute(toHost: true));
            switchBtn.IsEnabled = _isAudioSupported;
            if (!_isAudioSupported)
            {
                switchBtn.ToolTip = "当前设备系统版本不支持通话语音转发 (需 Android 13+)";
            }
            switchBtn.Margin = new Thickness(0, 0, 8, 0);
            row.Children.Add(switchBtn);
        }

        row.Children.Add(BuildDismissXButton());
        return row;
    }

    private FrameworkElement BuildExpandedActiveCard()
    {
        var outer = new StackPanel { Margin = new Thickness(16) };

        var topGrid = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        topGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var avatar = BuildAvatar(44.0);
        Grid.SetColumn(avatar, 0);
        topGrid.Children.Add(avatar);

        var identity = BuildIdentityStack(maxWidth: 300.0);
        identity.Margin = new Thickness(12, 0, 12, 0);
        Grid.SetColumn(identity, 1);
        topGrid.Children.Add(identity);

        var hangupBtn = BuildVectorCircleButton(FluentIconKind.CallHangup, DeclineRed, 44.0, "挂断电话", OnHangUpClicked);
        Grid.SetColumn(hangupBtn, 2);
        topGrid.Children.Add(hangupBtn);
        outer.Children.Add(topGrid);

        var actionsGrid = new Grid();
        actionsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actionsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        actionsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actionsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        actionsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        bool recording = MeldClientController.Instance.DirectCalls.IsRecording;
        bool muted = MeldClientController.Instance.DirectCalls.IsMuted;

        var recPill = BuildBottomActionPill(
            recording ? FluentIconKind.Stop : FluentIconKind.Record,
            recording ? "录音中" : "录音",
            isOn: recording,
            iconTint: recording ? Colors.White : Color.FromRgb(255, 59, 48),
            activeFill: DeclineRed,
            onClick: OnToggleRecordClicked);
        Grid.SetColumn(recPill, 0);
        actionsGrid.Children.Add(recPill);

        var mutePill = BuildBottomActionPill(
            muted ? FluentIconKind.MicOff : FluentIconKind.Mic,
            muted ? "取消静音" : "静音",
            isOn: muted,
            iconTint: null,
            activeFill: Brushes.White,
            onClick: OnToggleMuteClicked);
        Grid.SetColumn(mutePill, 2);
        actionsGrid.Children.Add(mutePill);

        var phonePill = BuildBottomActionPill(
            FluentIconKind.Phone,
            "切回手机",
            isOn: false,
            iconTint: null,
            activeFill: Brushes.White,
            onClick: () => SwitchAudioRoute(toHost: false));
        Grid.SetColumn(phonePill, 4);
        actionsGrid.Children.Add(phonePill);

        outer.Children.Add(actionsGrid);
        return outer;
    }

    private FrameworkElement BuildRecordingConsentNotice()
    {
        var stack = new StackPanel { Margin = new Thickness(18, 16, 18, 16) };
        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        var dot = FluentTheme.Icon(FluentIconKind.Record, 15.0, DeclineRed);
        dot.Margin = new Thickness(0, 0, 8, 0);
        titleRow.Children.Add(dot);
        titleRow.Children.Add(new TextBlock
        {
            Text = "开启双向通话本地录音",
            FontSize = 14.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            VerticalAlignment = VerticalAlignment.Center
        });
        stack.Children.Add(titleRow);

        stack.Children.Add(new TextBlock
        {
            Text = "录音将经过 48kHz 采样增强并内嵌通话声波封面保存于本地「文档\\OpenMeld\\CallRecordings」目录，不会上传云端。请遵守当地通话录音知情法规。",
            FontSize = 12,
            Foreground = MutedText,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        });

        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = BuildTextCapsuleButton("取消", PillOffBg, () =>
        {
            _askingRecordConsent = false;
            RebuildIslandContent();
        });
        cancel.Margin = new Thickness(0, 0, 8, 0);
        btns.Children.Add(cancel);

        btns.Children.Add(BuildTextCapsuleButton("知悉并开始录音", AccentBlue, () =>
        {
            MeldPreferences.Instance.CallRecordingConsentAccepted = true;
            _askingRecordConsent = false;
            StartCallRecordingWithMetadata();
            RebuildIslandContent();
        }));
        stack.Children.Add(btns);
        return stack;
    }

    private FrameworkElement BuildSavedToastView(string savedPath)
    {
        var grid = new Grid { Margin = new Thickness(16, 12, 14, 12) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var checkIcon = FluentTheme.Icon(FluentIconKind.CheckCircle, 22.0, AnswerGreen);
        checkIcon.Margin = new Thickness(0, 0, 10, 0);
        Grid.SetColumn(checkIcon, 0);
        grid.Children.Add(checkIcon);

        var infoStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        infoStack.Children.Add(new TextBlock
        {
            Text = "录音已保存",
            Foreground = Brushes.White,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        infoStack.Children.Add(new TextBlock
        {
            Text = System.IO.Path.GetFileName(savedPath),
            Foreground = MutedText,
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        Grid.SetColumn(infoStack, 1);
        grid.Children.Add(infoStack);

        var revealBtn = BuildTextCapsuleButton("在文件夹中显示", AccentBlue, () =>
        {
            try
            {
                if (File.Exists(savedPath))
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{savedPath}\"") { UseShellExecute = true });
                }
                else
                {
                    string dir = MeldClientController.Instance.DirectCalls.RecordingsDirectory;
                    Directory.CreateDirectory(dir);
                    Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
                }
            }
            catch { }
        });
        revealBtn.Margin = new Thickness(0, 0, 8, 0);
        Grid.SetColumn(revealBtn, 2);
        grid.Children.Add(revealBtn);

        var closeBtn = BuildDismissXButton();
        Grid.SetColumn(closeBtn, 3);
        grid.Children.Add(closeBtn);
        return grid;
    }

    private Grid BuildAvatar(double size)
    {
        var host = new Grid
        {
            Width = size,
            Height = size,
            VerticalAlignment = VerticalAlignment.Center
        };
        host.Children.Add(new Ellipse
        {
            Fill = new SolidColorBrush(Color.FromArgb(34, 255, 255, 255))
        });

        if (_avatarPngBytes is { Length: > 0 })
        {
            try
            {
                using var ms = new MemoryStream(_avatarPngBytes);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();

                host.Children.Add(new Ellipse
                {
                    Fill = new ImageBrush(bmp) { Stretch = Stretch.UniformToFill }
                });
                return host;
            }
            catch { }
        }

        host.Children.Add(FluentTheme.Icon(FluentIconKind.Person, size * 0.48, new SolidColorBrush(Color.FromArgb(195, 255, 255, 255))));
        return host;
    }

    private StackPanel BuildIdentityStack(double maxWidth)
    {
        string primary = !string.IsNullOrWhiteSpace(_contactName)
            ? _contactName!
            : (!string.IsNullOrWhiteSpace(_phoneNumber) ? _phoneNumber : "未知来电");

        string statusPart = _state switch
        {
            "ringing" => "来电响铃",
            "dialing" => "正在拨号...",
            "holding" => "通话保持",
            "active" => _isAudioOnHost && _connectedAt.HasValue
                ? FormatElapsed(DateTimeOffset.UtcNow - _connectedAt.Value)
                : "手机端通话中",
            _ => _state
        };

        string devName = MeldPreferences.Instance.GetDeviceDisplayName(_serial, _serial);
        var subtitleBlock = new TextBlock
        {
            FontSize = 11.5,
            FontWeight = FontWeights.Medium,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 2, 0, 0)
        };

        var parts = new List<(string Text, Brush Color)>();
        if (!string.IsNullOrWhiteSpace(_contactName) && !string.IsNullOrWhiteSpace(_phoneNumber) && _phoneNumber != _contactName)
        {
            parts.Add((_phoneNumber, MutedText));
        }
        parts.Add((statusPart, MutedText));
        if (!string.IsNullOrWhiteSpace(devName))
        {
            parts.Add((devName, SubtleText));
        }

        for (int i = 0; i < parts.Count; i++)
        {
            if (i > 0)
            {
                subtitleBlock.Inlines.Add(new Run(" · ") { Foreground = MutedText });
            }
            subtitleBlock.Inlines.Add(new Run(parts[i].Text) { Foreground = parts[i].Color });
        }

        return new StackPanel
        {
            MaxWidth = maxWidth,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock
                {
                    Text = primary,
                    FontSize = 14.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = Brushes.White,
                    TextTrimming = TextTrimming.CharacterEllipsis
                },
                subtitleBlock
            }
        };
    }

    private static string FormatElapsed(TimeSpan span)
    {
        long totalSec = (long)Math.Max(0.0, span.TotalSeconds);
        if (totalSec >= 3600)
        {
            return $"{totalSec / 3600}:{totalSec / 60 % 60:00}:{totalSec % 60:00}";
        }
        return $"{totalSec / 60:00}:{totalSec % 60:00}";
    }

    private void StartCallRecordingWithMetadata()
    {
        string devName = MeldPreferences.Instance.GetDeviceDisplayName(_serial, _serial);
        MeldClientController.Instance.DirectCalls.StartRecording(
            _phoneNumber,
            customOutputDirectory: null,
            callerName: _contactName,
            deviceName: devName,
            avatarPng: _avatarPngBytes);
    }

    private void OnAnswerOnPcClicked()
    {
        if (string.IsNullOrEmpty(_serial)) return;
        StopRingtoneLoop();
        _isAudioOnHost = true;
        MeldClientController.Instance.DirectCalls.SetHostAudioActive(_serial, true, notifyAndroid: true);
        MeldClientController.Instance.SendControl(_serial, new { type = "call_command", action = "answer" });
        _state = "active";
        _connectedAt ??= DateTimeOffset.UtcNow;
        _clockTimer.Start();
        RebuildIslandContent();
    }

    private void OnHangUpClicked()
    {
        StopRingtoneLoop();
        if (!string.IsNullOrEmpty(_serial))
        {
            string action = _state == "ringing" ? "decline" : "hangup";
            MeldClientController.Instance.SendControl(_serial, new { type = "call_command", action });
        }
        UpdateCallState(_serial, "ended", _phoneNumber, _contactName, false, "phone", false);
    }

    private void SwitchAudioRoute(bool toHost)
    {
        _isAudioOnHost = toHost;
        MeldClientController.Instance.DirectCalls.SetHostAudioActive(_serial, toHost, notifyAndroid: true);
        RebuildIslandContent();
    }

    private async void OnToggleRecordClicked()
    {
        var direct = MeldClientController.Instance.DirectCalls;
        if (!direct.IsRecording)
        {
            if (!MeldPreferences.Instance.CallRecordingConsentAccepted)
            {
                _askingRecordConsent = true;
                RebuildIslandContent();
                return;
            }
            StartCallRecordingWithMetadata();
            RebuildIslandContent();
        }
        else
        {
            string? saved = await direct.StopRecordingAsync();
            if (!string.IsNullOrEmpty(saved))
            {
                MeldClientController.Instance.Log($"通话录音已保存: {saved}");
            }
            RebuildIslandContent();
        }
    }

    private void OnToggleMuteClicked()
    {
        var direct = MeldClientController.Instance.DirectCalls;
        direct.SetMute(_serial, !direct.IsMuted);
        RebuildIslandContent();
    }

    private static Button BuildVectorCircleButton(FluentIconKind icon, Brush bg, double diameter, string tooltip, Action onClick)
    {
        var btn = new Button
        {
            Focusable = false,
            ToolTip = tooltip,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            Cursor = Cursors.Hand,
            Content = new Border
            {
                Width = diameter,
                Height = diameter,
                CornerRadius = new CornerRadius(diameter / 2.0),
                Background = bg,
                Child = FluentTheme.Icon(icon, Math.Round(diameter * 0.42), Brushes.White)
            }
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static Button BuildVectorCapsuleButton(FluentIconKind icon, string text, Brush bg, Action onClick)
    {
        var btn = new Button
        {
            Focusable = false,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            Cursor = Cursors.Hand,
            Content = new Border
            {
                Height = 34.0,
                CornerRadius = new CornerRadius(17.0),
                Padding = new Thickness(14, 0, 14, 0),
                Background = bg,
                Child = FluentTheme.IconLabel(icon, text, 13.5, Brushes.White, 6.0, 12.0)
            }
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static Button BuildTextCapsuleButton(string text, Brush bg, Action onClick)
    {
        var btn = new Button
        {
            Focusable = false,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            Cursor = Cursors.Hand,
            Content = new Border
            {
                Height = 30.0,
                CornerRadius = new CornerRadius(15.0),
                Padding = new Thickness(14, 0, 14, 0),
                Background = bg,
                Child = new TextBlock
                {
                    Text = text,
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = Brushes.White,
                    VerticalAlignment = VerticalAlignment.Center
                }
            }
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static Button BuildBottomActionPill(
        FluentIconKind icon,
        string text,
        bool isOn,
        Color? iconTint,
        Brush activeFill,
        Action onClick)
    {
        bool whiteActive = isOn && ReferenceEquals(activeFill, Brushes.White);
        Brush fg = whiteActive ? Brushes.Black : Brushes.White;
        Brush icBrush = iconTint.HasValue ? new SolidColorBrush(iconTint.Value) : fg;

        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var ic = FluentTheme.Icon(icon, 13.5, icBrush);
        ic.Margin = new Thickness(0, 0, 6, 0);
        row.Children.Add(ic);
        row.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = fg,
            VerticalAlignment = VerticalAlignment.Center
        });

        var btn = new Button
        {
            Focusable = false,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            Cursor = Cursors.Hand,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = new Border
            {
                Height = 34.0,
                CornerRadius = new CornerRadius(17.0),
                Background = isOn ? activeFill : PillOffBg,
                Child = row
            }
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private Button BuildDismissXButton()
    {
        var btn = new Button
        {
            Focusable = false,
            ToolTip = "收起通话灵动岛",
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            Cursor = Cursors.Hand,
            Content = new Border
            {
                Width = 26.0,
                Height = 26.0,
                CornerRadius = new CornerRadius(13.0),
                Background = PillOffBg,
                Child = FluentTheme.Icon(FluentIconKind.Close, 10.0, MutedText)
            }
        };
        btn.Click += (_, _) =>
        {
            _dismissedForCurrentRing = true;
            StopRingtoneLoop();
            _savedToastPath = null;
            _savedDismissTimer.Stop();
            Hide();
        };
        return btn;
    }

    protected override void OnClosed(EventArgs e)
    {
        StopRingtoneLoop();
        _ringtonePlayer?.Dispose();
        _ringtonePlayer = null;
        base.OnClosed(e);
    }
}

/// <summary>
/// Centered frameless OTP VerificationCodeFeedback HUD pill (1.9s auto-dismiss, pure-vector icon).
/// </summary>
public sealed class VerificationCodeFeedbackWindow : Window
{
    private static VerificationCodeFeedbackWindow? _instance;
    private readonly TextBlock _label;
    private readonly DispatcherTimer _timer;

    private VerificationCodeFeedbackWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        IsHitTestVisible = false;

        _label = new TextBlock
        {
            Foreground = Brushes.White,
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };

        var row = new StackPanel { Orientation = Orientation.Horizontal };
        var check = FluentTheme.Icon(FluentIconKind.CheckCircle, 16.0, FluentTheme.SuccessBrush);
        check.Margin = new Thickness(0, 0, 8, 0);
        row.Children.Add(check);
        row.Children.Add(_label);

        Content = new Grid
        {
            Margin = new Thickness(16),
            Children =
            {
                new Border
                {
                    CornerRadius = new CornerRadius(18),
                    Padding = new Thickness(18, 10, 18, 10),
                    Background = new SolidColorBrush(Color.FromArgb(238, 20, 26, 38)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(65, 255, 255, 255)),
                    BorderThickness = new Thickness(1),
                    Effect = new DropShadowEffect { BlurRadius = 20, ShadowDepth = 4, Opacity = 0.30 },
                    Child = row
                }
            }
        };

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.9) };
        _timer.Tick += (_, _) =>
        {
            _timer.Stop();
            Hide();
        };

        SizeChanged += (_, _) => CenterOnPrimaryScreen();
        SourceInitialized += (_, _) =>
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            long ex = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
            ex |= NativeMethods.WS_EX_TRANSPARENT | NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE;
            NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(ex));
            CenterOnPrimaryScreen();
        };
    }

    public static void ShowCopied(string otpCode)
    {
        if (string.IsNullOrWhiteSpace(otpCode)) return;
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            try
            {
                Clipboard.SetText(otpCode);
                MeldClientController.Instance.ClipboardLedger.RecordWrite(NativeMethods.GetClipboardSequenceNumber());
            }
            catch { }

            _instance ??= new VerificationCodeFeedbackWindow();
            _instance._label.Text = $"验证码 {otpCode} 已复制";
            if (!_instance.IsVisible) _instance.Show();
            _instance.CenterOnPrimaryScreen();
            _instance._timer.Stop();
            _instance._timer.Start();
        });
    }

    private void CenterOnPrimaryScreen()
    {
        var work = SystemParameters.WorkArea;
        double w = ActualWidth > 40 ? ActualWidth : 230;
        double h = ActualHeight > 20 ? ActualHeight : 60;
        Left = Math.Round(work.Left + (work.Width - w) / 2.0);
        Top = Math.Round(work.Top + work.Height * 0.78 - h / 2.0);
    }
}
