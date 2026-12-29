using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using OpenMeld.Desktop.Interop;
using OpenMeld.Desktop.Services;

namespace OpenMeld.Desktop.Windows;

/// <summary>
/// Sleek top-right floating Phone Call notification & active call controller window.
/// Supports Answer, Decline, Hangup, Microphone Mute, PC Bluetooth HFP <-> Phone audio routing,
/// and local WAV call recording.
/// </summary>
public sealed class IncomingCallBannerWindow : Window
{
    private string _serial = "";
    private string _phoneNumber = "";
    private bool _isMuted;
    private bool _onBluetooth = true;

    private readonly TextBlock _callerTitle;
    private readonly TextBlock _callStateText;
    private readonly System.Windows.Controls.Button _answerBtn;
    private readonly System.Windows.Controls.Button _hangupBtn;
    private readonly System.Windows.Controls.Button _muteBtn;
    private readonly System.Windows.Controls.Button _routeBtn;
    private readonly System.Windows.Controls.Button _recordBtn;

    public IncomingCallBannerWindow()
    {
        Title = "OpenMeld 通话控制";
        Icon = FluentTheme.BrandAppIconImageSource;
        Width = 390;
        Height = 165;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        ShowInTaskbar = false;
        WindowStyle = WindowStyle.ToolWindow;

        var workArea = SystemParameters.WorkArea;
        Left = workArea.Right - Width - 20;
        Top = workArea.Top + 20;

        var root = new StackPanel { Margin = new Thickness(14) };
        _callerTitle = new TextBlock
        {
            FontSize = 17,
            FontWeight = FontWeights.Bold,
            Text = "未知来电"
        };
        _callStateText = new TextBlock
        {
            FontSize = 13,
            Opacity = 0.8,
            Margin = new Thickness(0, 4, 0, 12),
            Text = "正在响铃..."
        };
        root.Children.Add(_callerTitle);
        root.Children.Add(_callStateText);

        var btnRow1 = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        _answerBtn = MakeBtn("接听", () => SendCallAction("answer", null));
        _answerBtn.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(22, 163, 74));
        _hangupBtn = MakeBtn("挂断", () => SendCallAction("hangup", null));
        _hangupBtn.Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(220, 38, 38));

        _muteBtn = MakeBtn("静音", () =>
        {
            _isMuted = !_isMuted;
            _muteBtn.Content = _isMuted ? "已静音" : "静音";
            SendCallAction("set_mute", _isMuted ? "true" : "false");
        });

        btnRow1.Children.Add(_answerBtn);
        btnRow1.Children.Add(_hangupBtn);
        btnRow1.Children.Add(_muteBtn);
        root.Children.Add(btnRow1);

        var btnRow2 = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
        _routeBtn = MakeBtn("切至电脑蓝牙", async () =>
        {
            _onBluetooth = !_onBluetooth;
            if (_onBluetooth)
            {
                await MeldClientController.Instance.CallAudio.ConnectBluetoothHandsFreeAsync();
                SendCallAction("route_to_bluetooth", null);
                _routeBtn.Content = "切回手机听筒";
            }
            else
            {
                SendCallAction("route_to_phone", null);
                _routeBtn.Content = "切至电脑蓝牙";
            }
        });

        _recordBtn = MakeBtn("录音", () =>
        {
            var svc = MeldClientController.Instance.CallAudio;
            if (!svc.IsRecordingCall)
            {
                svc.StartCallRecording(_phoneNumber);
                _recordBtn.Content = "停止录音";
            }
            else
            {
                string? saved = svc.StopCallRecording();
                _recordBtn.Content = "录音";
                if (saved != null)
                {
                    MeldClientController.Instance.Log($"通话录音已保存至: {saved}");
                }
            }
        });

        btnRow2.Children.Add(_routeBtn);
        btnRow2.Children.Add(_recordBtn);
        root.Children.Add(btnRow2);

        Content = root;
        SourceInitialized += (_, _) =>
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            NativeMethods.om_window_apply_fluent_chrome(hwnd, 1);
        };
    }

    public void UpdateCallState(string serial, string state, string number, string? contactName, bool muted, string route)
    {
        _serial = serial;
        _phoneNumber = number;
        _isMuted = muted;
        _onBluetooth = route == "bluetooth";

        _callerTitle.Text = !string.IsNullOrWhiteSpace(contactName)
            ? $"{contactName} ({number})"
            : (string.IsNullOrWhiteSpace(number) ? "手机通话" : number);

        _callStateText.Text = state switch
        {
            "ringing" => "来电响铃中 — 可直接在电脑接听",
            "dialing" => "正在拨号呼叫...",
            "active" => $"通话中 · 音频通道：{(route == "bluetooth" ? "电脑蓝牙免提" : "手机端")}",
            _ => "通话已结束"
        };

        _answerBtn.Visibility = state == "ringing" ? Visibility.Visible : Visibility.Collapsed;
        _muteBtn.Content = _isMuted ? "已静音" : "静音";
        _routeBtn.Content = _onBluetooth ? "切回手机听筒" : "切至电脑蓝牙";

        if (state == "idle" || state == "ended")
        {
            MeldClientController.Instance.CallAudio.StopCallRecording();
            _recordBtn.Content = "录音";
            Hide();
        }
        else
        {
            if (!IsVisible) Show();
        }
    }

    private void SendCallAction(string action, string? argument)
    {
        if (string.IsNullOrEmpty(_serial)) return;
        MeldClientController.Instance.SendControl(_serial, new
        {
            type = "call_command",
            action,
            argument
        });
    }

    private static System.Windows.Controls.Button MakeBtn(string label, Action onClick)
    {
        var b = new System.Windows.Controls.Button
        {
            Content = label,
            Padding = new Thickness(10, 5, 10, 5),
            Margin = new Thickness(0, 0, 8, 0)
        };
        b.Click += (_, _) => onClick();
        return b;
    }
}
