using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using OpenMeld.Desktop.Interop;
using OpenMeld.Desktop.Services;

namespace OpenMeld.Desktop.Windows;

/// <summary>
/// 1:1 AndroMeld 2.1.1-3 Dynamic Island CallOverlayWindow:
/// Top-center horizontally centered, non-activating (#171717) dark capsule supporting:
/// - Compact Ringing pill (Green Answer #34C759 / Red Decline #FF3B30),
/// - Compact On-Phone Active pill ("切至电脑通话"),
/// - 480px Expanded Active Call card (MM:SS live timer, Record .m4a/.wav, Mute, Switch PC <-> Phone),
/// - First-time recording consent notice & 6s Saved Recording toast ("打开录音位置").
/// </summary>
public sealed class CallOverlayWindow : Window
{
    private static readonly SolidColorBrush IslandBg = new(Color.FromRgb(23, 23, 23)); // #171717
    private static readonly SolidColorBrush IslandBorder = new(Color.FromArgb(28, 255, 255, 255));
    private static readonly SolidColorBrush AnswerGreen = new(Color.FromRgb(52, 199, 89)); // #34C759
    private static readonly SolidColorBrush DeclineRed = new(Color.FromRgb(255, 59, 48));   // #FF3B30
    private static readonly SolidColorBrush AccentBlue = new(Color.FromRgb(59, 130, 246));
    private static readonly SolidColorBrush PillOffBg = new(Color.FromArgb(36, 255, 255, 255));
    private static readonly SolidColorBrush MutedText = new(Color.FromArgb(180, 255, 255, 255));

    private readonly Border _island;
    private readonly DispatcherTimer _clockTimer;
    private readonly DispatcherTimer _savedDismissTimer;

    private string _serial = "";
    private string _state = "idle";
    private string _phoneNumber = "";
    private string? _contactName;
    private bool _isAudioOnHost;
    private bool _isAudioSupported = true;
    private bool _askingRecordConsent;
    private string? _savedToastPath;
    private DateTimeOffset? _connectedAt;

    public CallOverlayWindow()
    {
        Title = "OpenMeld 通话灵动岛";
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
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 26.0,
                ShadowDepth = 6.0,
                Direction = 270,
                Opacity = 0.32
            }
        };

        Content = new Grid
        {
            Margin = new Thickness(20.0, 10.0, 20.0, 20.0),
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
        bool? isAudioSupportedOpt = null)
    {
        if (!MeldPreferences.Instance.PhoneCallsEnabled) return;

        _serial = serial;
        string normState = (state ?? "idle").Trim().ToLowerInvariant();
        _phoneNumber = number ?? "";
        _contactName = contactName;
        _isAudioSupported = isAudioSupportedOpt ?? true;

        bool directActive = MeldClientController.Instance.DirectCalls.IsAudioOnHost;
        _isAudioOnHost = isAudioOnHostOpt ?? (directActive || route is "host" or "pc" or "bluetooth");

        if (normState == "active" && _state != "active")
        {
            _connectedAt = DateTimeOffset.UtcNow;
        }
        _state = normState;

        if (_state is "idle" or "ended")
        {
            _clockTimer.Stop();
            _connectedAt = null;
            _askingRecordConsent = false;
            MeldClientController.Instance.DirectCalls.SetHostAudioActive(_serial, false, notifyAndroid: false);

            if (MeldClientController.Instance.DirectCalls.IsRecording)
            {
                _ = MeldClientController.Instance.DirectCalls.StopRecordingAsync();
                return; // RecordingSaved event will present the 6s saved toast pill!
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
        _savedToastPath = savedFilePath;
        _askingRecordConsent = false;
        RebuildIslandContent();
        PresentWithoutActivation();
        _savedDismissTimer.Stop();
        _savedDismissTimer.Start();
    }

    private void PresentWithoutActivation()
    {
        if (!IsVisible)
        {
            Show();
        }
        RepositionTopCenter();
    }

    private void RepositionTopCenter()
    {
        var work = SystemParameters.WorkArea;
        double w = ActualWidth > 40 ? ActualWidth : 420;
        Left = Math.Round(work.Left + (work.Width - w) / 2.0);
        Top = Math.Round(work.Top + 4.0);
    }

    private void RebuildIslandContent()
    {
        if (!string.IsNullOrEmpty(_savedToastPath))
        {
            _island.CornerRadius = new CornerRadius(28.0);
            _island.Width = double.NaN;
            _island.Child = BuildSavedToastView(_savedToastPath);
            return;
        }

        if (_askingRecordConsent)
        {
            _island.CornerRadius = new CornerRadius(24.0);
            _island.Width = 440.0;
            _island.Child = BuildRecordingConsentNotice();
            return;
        }

        bool expanded = _isAudioOnHost && _state != "ringing";
        if (expanded)
        {
            _island.CornerRadius = new CornerRadius(24.0);
            _island.Width = 480.0;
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
        var identity = BuildIdentityStack(maxWidth: 195.0);
        identity.Margin = new Thickness(12, 0, 12, 0);
        row.Children.Add(identity);

        if (_state == "ringing")
        {
            var declineBtn = BuildCircleButton("✖", DeclineRed, 38.0, "拒绝来电", OnHangUpClicked);
            declineBtn.Margin = new Thickness(0, 0, 8, 0);
            row.Children.Add(declineBtn);

            var answerBtn = BuildCircleButton("📞", AnswerGreen, 38.0, "在电脑接听 (16kHz 原生双向语音)", OnAnswerOnPcClicked);
            answerBtn.Margin = new Thickness(0, 0, 8, 0);
            row.Children.Add(answerBtn);
        }
        else
        {
            var switchBtn = BuildCapsuleButton(
                "💻 切至电脑通话",
                _isAudioSupported ? AccentBlue : PillOffBg,
                () => SwitchAudioRoute(toHost: true));
            switchBtn.IsEnabled = _isAudioSupported;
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

        var identity = BuildIdentityStack(maxWidth: 320.0);
        identity.Margin = new Thickness(12, 0, 12, 0);
        Grid.SetColumn(identity, 1);
        topGrid.Children.Add(identity);

        var hangupBtn = BuildCircleButton("✖", DeclineRed, 44.0, "挂断电话", OnHangUpClicked);
        Grid.SetColumn(hangupBtn, 2);
        topGrid.Children.Add(hangupBtn);
        outer.Children.Add(topGrid);

        var actionsGrid = new UniformGrid { Columns = 3 };
        bool recording = MeldClientController.Instance.DirectCalls.IsRecording;
        bool muted = MeldClientController.Instance.DirectCalls.IsMuted;

        actionsGrid.Children.Add(BuildBottomActionPill(
            recording ? "⏹ 录音中" : "⏺ 录音",
            recording ? DeclineRed : PillOffBg,
            OnToggleRecordClicked));

        actionsGrid.Children.Add(BuildBottomActionPill(
            muted ? "🔇 已静音" : "🎙 静音",
            muted ? AccentBlue : PillOffBg,
            OnToggleMuteClicked));

        actionsGrid.Children.Add(BuildBottomActionPill(
            "📱 切回手机",
            PillOffBg,
            () => SwitchAudioRoute(toHost: false)));

        outer.Children.Add(actionsGrid);
        return outer;
    }

    private FrameworkElement BuildRecordingConsentNotice()
    {
        var stack = new StackPanel { Margin = new Thickness(18, 16, 18, 16) };
        stack.Children.Add(new TextBlock
        {
            Text = "⏺ 开启双向通话本地录音",
            FontSize = 14.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White,
            Margin = new Thickness(0, 0, 0, 6)
        });
        stack.Children.Add(new TextBlock
        {
            Text = "录音文件将混合双端语音并保存在您的电脑本地「文档\\OpenMeld\\CallRecordings」目录，不会上传任何云端。请遵守当地通话录音知情法规。",
            FontSize = 12,
            Foreground = MutedText,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        });

        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = BuildCapsuleButton("取消", PillOffBg, () =>
        {
            _askingRecordConsent = false;
            RebuildIslandContent();
        });
        cancel.Margin = new Thickness(0, 0, 8, 0);
        btns.Children.Add(cancel);

        btns.Children.Add(BuildCapsuleButton("知悉并开始录音", DeclineRed, () =>
        {
            MeldPreferences.Instance.CallRecordingConsentAccepted = true;
            _askingRecordConsent = false;
            MeldClientController.Instance.DirectCalls.StartRecording(_phoneNumber);
            RebuildIslandContent();
        }));
        stack.Children.Add(btns);
        return stack;
    }

    private FrameworkElement BuildSavedToastView(string savedPath)
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(14, 10, 14, 10),
            VerticalAlignment = VerticalAlignment.Center
        };
        row.Children.Add(new TextBlock
        {
            Text = $"✅ 通话录音已保存 ({Path.GetExtension(savedPath).ToUpperInvariant().TrimStart('.')})",
            Foreground = Brushes.White,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 12, 0)
        });

        var openBtn = BuildCapsuleButton("打开录音位置", AccentBlue, () =>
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
        openBtn.Margin = new Thickness(0, 0, 8, 0);
        row.Children.Add(openBtn);
        row.Children.Add(BuildDismissXButton());
        return row;
    }

    private Border BuildAvatar(double size)
    {
        string display = !string.IsNullOrWhiteSpace(_contactName) ? _contactName! : (_phoneNumber.Length > 0 ? _phoneNumber : "📞");
        string initial = display.Trim().Length > 0 ? display.Trim()[..1].ToUpperInvariant() : "📞";
        return new Border
        {
            Width = size,
            Height = size,
            CornerRadius = new CornerRadius(size / 2.0),
            Background = new SolidColorBrush(Color.FromArgb(48, 59, 130, 246)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(70, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = char.IsLetter(initial[0]) ? initial : "📞",
                FontSize = size * 0.42,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
    }

    private StackPanel BuildIdentityStack(double maxWidth)
    {
        string primary = !string.IsNullOrWhiteSpace(_contactName)
            ? _contactName!
            : (!string.IsNullOrWhiteSpace(_phoneNumber) ? _phoneNumber : "手机通话");

        string durationStr = "";
        if (_state == "active" && _connectedAt.HasValue)
        {
            TimeSpan elapsed = DateTimeOffset.UtcNow - _connectedAt.Value;
            durationStr = elapsed.TotalHours >= 1
                ? $"{(int)elapsed.TotalHours:D2}:{elapsed.Minutes:D2}:{elapsed.Seconds:D2}"
                : $"{elapsed.Minutes:D2}:{elapsed.Seconds:D2}";
        }

        string statusPart = _state switch
        {
            "ringing" => "来电响铃中",
            "dialing" => "正在拨号...",
            "holding" => "通话保持",
            "active" => !string.IsNullOrEmpty(durationStr) ? durationStr : "通话中",
            _ => _state
        };

        string devName = MeldPreferences.Instance.GetDeviceDisplayName(_serial, _serial);
        string sub = !string.IsNullOrWhiteSpace(_contactName) && !string.IsNullOrWhiteSpace(_phoneNumber)
            ? $"{_phoneNumber} · {statusPart} · {devName}"
            : $"{statusPart} · {devName}";

        return new StackPanel
        {
            MaxWidth = maxWidth,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock
                {
                    Text = primary,
                    FontSize = 14,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = Brushes.White,
                    TextTrimming = TextTrimming.CharacterEllipsis
                },
                new TextBlock
                {
                    Text = sub,
                    FontSize = 11.5,
                    Foreground = MutedText,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(0, 1, 0, 0)
                }
            }
        };
    }

    private void OnAnswerOnPcClicked()
    {
        if (string.IsNullOrEmpty(_serial)) return;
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
            direct.StartRecording(_phoneNumber);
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

    private static Button BuildCircleButton(string glyph, Brush bg, double diameter, string tooltip, Action onClick)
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
                Child = new TextBlock
                {
                    Text = glyph,
                    FontSize = diameter * 0.38,
                    Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            }
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static Button BuildCapsuleButton(string text, Brush bg, Action onClick)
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

    private static Button BuildBottomActionPill(string text, Brush bg, Action onClick)
    {
        var btn = new Button
        {
            Focusable = false,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            Margin = new Thickness(3, 0, 3, 0),
            Cursor = Cursors.Hand,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Content = new Border
            {
                Height = 36.0,
                CornerRadius = new CornerRadius(18.0),
                Background = bg,
                Child = new TextBlock
                {
                    Text = text,
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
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
            ToolTip = "收起横幅",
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
                Child = new TextBlock
                {
                    Text = "✕",
                    FontSize = 11,
                    Foreground = MutedText,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            }
        };
        btn.Click += (_, _) =>
        {
            _savedToastPath = null;
            _savedDismissTimer.Stop();
            Hide();
        };
        return btn;
    }
}

/// <summary>
/// 1:1 AndroMeld VerificationCodeFeedback centered frameless HUD pill (1.9s auto-dismiss).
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
            FontWeight = FontWeights.SemiBold
        };

        Content = new Grid
        {
            Margin = new Thickness(16),
            Children =
            {
                new Border
                {
                    CornerRadius = new CornerRadius(18),
                    Padding = new Thickness(18, 10, 18, 10),
                    Background = new SolidColorBrush(Color.FromArgb(235, 24, 24, 28)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(55, 255, 255, 255)),
                    BorderThickness = new Thickness(1),
                    Effect = new DropShadowEffect { BlurRadius = 20, ShadowDepth = 4, Opacity = 0.28 },
                    Child = _label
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
            _instance._label.Text = $"📋 验证码 {otpCode} 已复制";
            if (!_instance.IsVisible) _instance.Show();
            _instance.CenterOnPrimaryScreen();
            _instance._timer.Stop();
            _instance._timer.Start();
        });
    }

    private void CenterOnPrimaryScreen()
    {
        var work = SystemParameters.WorkArea;
        double w = ActualWidth > 40 ? ActualWidth : 220;
        double h = ActualHeight > 20 ? ActualHeight : 60;
        Left = Math.Round(work.Left + (work.Width - w) / 2.0);
        Top = Math.Round(work.Top + work.Height * 0.78 - h / 2.0);
    }
}
