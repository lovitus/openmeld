using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using System.Text.Json.Nodes;
using OpenMeld.Desktop.Interop;
using OpenMeld.Desktop.Services;

namespace OpenMeld.Desktop.Windows;

/// <summary>
/// Standalone hardware-accelerated Android window supporting BOTH Main Phone Screen (displayId = 0)
/// and Meld / Fusion Mode independent per-app windows with dynamic resize, cursor-following IME,
/// trackpad gestures (smooth scroll, pinch zoom, predictive back), safe low-volume audio, and bidirectional drag-and-drop.
/// </summary>
public sealed class AndroidStreamWindow : Window
{
    private readonly string _serial;
    private int _displayId;
    private readonly bool _isMeldVirtualApp;
    private readonly string? _packageName;

    private int _remoteWidth = 960;
    private int _remoteHeight = 1280;
    private readonly int _dpi = 220;

    private readonly StreamHostControl _streamHost;
    private readonly Border _dragOutBanner;
    private readonly TextBlock _dragOutText;
    private readonly DispatcherTimer _resizeDebounce;
    private List<string> _stagedDragOutLocalFiles = new();

    private bool _pointerDown;
    private bool _predictiveBackActive;
    private float _pinchSpan = 120f;
    private byte[]? _cachedCodecConfigNal;

    public AndroidStreamWindow(string serial, int initialDisplayId, bool isMeldVirtualApp, string title, string? packageName = null)
    {
        _serial = serial;
        _displayId = initialDisplayId;
        _isMeldVirtualApp = isMeldVirtualApp;
        _packageName = packageName;

        Title = title;
        Width = isMeldVirtualApp ? 460 : 440;
        Height = isMeldVirtualApp ? 820 : 860;
        MinWidth = 280;
        MinHeight = 360;
        AllowDrop = true;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var rootGrid = new Grid();
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Top Window Toolbar (Layout Presets + Safe Audio Control)
        var topBar = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            Margin = new Thickness(8, 6, 8, 6)
        };
        if (_isMeldVirtualApp)
        {
            AddBarButton(topBar, "竖屏", () => ApplyLayoutPreset(460, 820));
            AddBarButton(topBar, "横屏", () => ApplyLayoutPreset(860, 520));
            AddBarButton(topBar, "宽屏平板", () => ApplyLayoutPreset(1080, 760));
            AddBarButton(topBar, "兼容缩放", () =>
            {
                MeldClientController.Instance.SendControl(_serial, new
                {
                    type = "resize_virtual_display",
                    display_id = _displayId,
                    width = 1080,
                    height = 1920,
                    dpi = 360
                });
            });
        }

        var audioCheck = new System.Windows.Controls.CheckBox
        {
            Content = "音频 (安全低音 2%)",
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 6, 0)
        };
        var volSlider = new Slider
        {
            Minimum = 0.01,
            Maximum = 1.0,
            Value = 0.02, // Hard default 2% safe low volume
            Width = 90,
            VerticalAlignment = VerticalAlignment.Center
        };
        audioCheck.Checked += (_, _) => MeldClientController.Instance.SetAudioForwarding(_serial, true, (float)volSlider.Value);
        audioCheck.Unchecked += (_, _) => MeldClientController.Instance.SetAudioForwarding(_serial, false);
        volSlider.ValueChanged += (_, args) =>
        {
            audioCheck.Content = $"音频 ({(int)(args.NewValue * 100)}%)";
            MeldClientController.Instance.UpdateAudioVolume((float)args.NewValue);
        };
        topBar.Children.Add(audioCheck);
        topBar.Children.Add(volSlider);
        Grid.SetRow(topBar, 0);
        rootGrid.Children.Add(topBar);

        // Bidirectional Drag-Out Banner (appears when user shares/drags a file from Android app)
        _dragOutText = new TextBlock
        {
            Text = "按住此处将手机文件直接拖出到电脑桌面或文件夹",
            VerticalAlignment = VerticalAlignment.Center,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(8, 4, 8, 4)
        };
        _dragOutBanner = new Border
        {
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(28, 100, 242)),
            CornerRadius = new CornerRadius(6),
            Margin = new Thickness(8, 0, 8, 4),
            Child = _dragOutText,
            Visibility = Visibility.Collapsed,
            Cursor = System.Windows.Input.Cursors.Hand
        };
        _dragOutBanner.MouseLeftButtonDown += OnDragOutBannerMouseDown;
        Grid.SetRow(_dragOutBanner, 1);
        rootGrid.Children.Add(_dragOutBanner);

        // Native D3D11 + MediaFoundation Video Surface Container
        var surfaceContainer = new Grid { Background = System.Windows.Media.Brushes.Black };
        _streamHost = new StreamHostControl();
        _streamHost.ImeComposingChanged += comp =>
        {
            MeldClientController.Instance.SendControl(_serial, new
            {
                type = "ime_set_composing",
                display_id = _displayId,
                text = comp
            });
        };
        _streamHost.ImeTextCommitted += txt =>
        {
            MeldClientController.Instance.SendControl(_serial, new
            {
                type = "ime_commit_text",
                display_id = _displayId,
                text = txt
            });
        };
        surfaceContainer.Children.Add(_streamHost);

        // Transparent Input Overlay capturing Mouse, Wheel/Trackpad Scroll, Pinch & Predictive Back
        var inputOverlay = new Border { Background = System.Windows.Media.Brushes.Transparent };
        inputOverlay.MouseDown += OnOverlayMouseDown;
        inputOverlay.MouseMove += OnOverlayMouseMove;
        inputOverlay.MouseUp += OnOverlayMouseUp;
        inputOverlay.MouseWheel += OnOverlayMouseWheel;
        surfaceContainer.Children.Add(inputOverlay);

        Grid.SetRow(surfaceContainer, 2);
        rootGrid.Children.Add(surfaceContainer);

        // Bottom Android Navigation Bar
        var navBar = new UniformGrid { Columns = 3, Margin = new Thickness(8, 6, 8, 6) };
        AddBarButton(navBar, "◀ 返回", () => SendAndroidKey(4));     // KEYCODE_BACK
        AddBarButton(navBar, "● 主页", () => SendAndroidKey(3));     // KEYCODE_HOME
        AddBarButton(navBar, "■ 多任务", () => SendAndroidKey(187)); // KEYCODE_APP_SWITCH
        Grid.SetRow(navBar, 3);
        rootGrid.Children.Add(navBar);

        Content = rootGrid;

        _resizeDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _resizeDebounce.Tick += (_, _) =>
        {
            _resizeDebounce.Stop();
            if (_isMeldVirtualApp && _displayId > 0)
            {
                int targetW = Math.Max(360, ((int)(ActualWidth * 1.75) / 8) * 8);
                int targetH = Math.Max(480, ((int)((ActualHeight - 90) * 1.75) / 8) * 8);
                MeldClientController.Instance.SendControl(_serial, new
                {
                    type = "resize_virtual_display",
                    display_id = _displayId,
                    width = targetW,
                    height = targetH,
                    dpi = _dpi
                });
            }
        };

        SizeChanged += (_, _) =>
        {
            if (_isMeldVirtualApp && IsLoaded)
            {
                _resizeDebounce.Stop();
                _resizeDebounce.Start();
            }
        };

        Drop += OnFileDroppedIntoWindow;
        KeyDown += OnWindowKeyDown;
        SourceInitialized += (_, _) =>
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            NativeMethods.om_window_apply_fluent_chrome(hwnd, 1);
        };

        MeldClientController.Instance.ControlMessageReceived += OnControlEvent;
        if (_displayId >= 0)
        {
            BindDisplayId(_displayId);
        }
    }

    public void BindDisplayId(int displayId)
    {
        if (_displayId >= 0)
        {
            MeldClientController.Instance.UnregisterVideoSink(_serial, _displayId);
        }
        _displayId = displayId;
        MeldClientController.Instance.RegisterVideoSink(_serial, _displayId, OnVideoPacket);
    }

    private void OnVideoPacket(VideoPacket pkt)
    {
        if (pkt.Width > 0 && pkt.Height > 0)
        {
            _remoteWidth = pkt.Width;
            _remoteHeight = pkt.Height;
        }
        if (pkt.IsConfig)
        {
            _cachedCodecConfigNal = pkt.NalBytes;
        }
        _streamHost.SubmitH264Nal(pkt.NalBytes, pkt.PtsUs);
    }

    private void OnControlEvent(string serial, JsonNode node)
    {
        if (serial != _serial) return;
        string type = node["type"]?.GetValue<string>() ?? "";
        if (type == "display_opened")
        {
            string? openedPkg = node["package_name"]?.GetValue<string>();
            int id = node["display_id"]?.GetValue<int>() ?? 0;
            if (_isMeldVirtualApp && _displayId < 0 && openedPkg == _packageName)
            {
                _remoteWidth = node["width"]?.GetValue<int>() ?? 960;
                _remoteHeight = node["height"]?.GetValue<int>() ?? 1280;
                BindDisplayId(id);
            }
        }
        else if (type == "ime_caret_updated")
        {
            int id = node["display_id"]?.GetValue<int>() ?? 0;
            if (id == _displayId && (node["active"]?.GetValue<bool>() ?? false))
            {
                float cx = node["caret_x"]?.GetValue<float>() ?? 0f;
                float cy = node["caret_y"]?.GetValue<float>() ?? 0f;
                float ch = node["caret_height"]?.GetValue<float>() ?? 24f;
                Dispatcher.BeginInvoke(() =>
                {
                    double viewW = Math.Max(1.0, _streamHost.ActualWidth);
                    double viewH = Math.Max(1.0, _streamHost.ActualHeight);
                    int localX = (int)(cx / Math.Max(1, _remoteWidth) * viewW);
                    int localY = (int)(cy / Math.Max(1, _remoteHeight) * viewH);
                    int localH = Math.Max(16, (int)(ch / Math.Max(1, _remoteHeight) * viewH));
                    _streamHost.UpdateImeCaretPosition(localX, localY, localH);
                });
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
                            _dragOutText.Text = $"📤 手机已就绪 {downloaded.Count} 个文件 ({System.IO.Path.GetFileName(downloaded[0])}) — 按住直接拖到桌面/文件夹";
                            _dragOutBanner.Visibility = Visibility.Visible;
                        });
                    }
                });
            }
        }
    }

    private (float X, float Y) MapToAndroidCoords(System.Windows.Point pt, FrameworkElement el)
    {
        double w = Math.Max(1.0, el.ActualWidth);
        double h = Math.Max(1.0, el.ActualHeight);
        float ax = (float)(Math.Clamp(pt.X / w, 0.0, 1.0) * _remoteWidth);
        float ay = (float)(Math.Clamp(pt.Y / h, 0.0, 1.0) * _remoteHeight);
        return (ax, ay);
    }

    private void OnOverlayMouseDown(object sender, MouseButtonEventArgs e)
    {
        _streamHost.FocusNativeSurface();
        if (e.ChangedButton == MouseButton.Right)
        {
            SendAndroidKey(4); // Right-click -> Android Back
            return;
        }
        if (e.ChangedButton != MouseButton.Left || _displayId < 0) return;

        var el = (FrameworkElement)sender;
        el.CaptureMouse();
        _pointerDown = true;
        var pt = e.GetPosition(el);
        var (ax, ay) = MapToAndroidCoords(pt, el);

        // Edge swipe within left 14px triggers Android 14+ Predictive Back preview gesture
        _predictiveBackActive = pt.X <= 14.0;
        byte kind = _predictiveBackActive ? (byte)4 : (byte)0;
        MeldClientController.Instance.SendFastInput(_serial, kind, _displayId, 0, 1, _predictiveBackActive ? 2f : ax, ay);
    }

    private void OnOverlayMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_pointerDown || _displayId < 0) return;
        var el = (FrameworkElement)sender;
        var (ax, ay) = MapToAndroidCoords(e.GetPosition(el), el);
        byte kind = _predictiveBackActive ? (byte)4 : (byte)0;
        MeldClientController.Instance.SendFastInput(_serial, kind, _displayId, 2, 1, ax, ay);
    }

    private void OnOverlayMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_pointerDown || e.ChangedButton != MouseButton.Left) return;
        var el = (FrameworkElement)sender;
        el.ReleaseMouseCapture();
        _pointerDown = false;
        if (_displayId >= 0)
        {
            var (ax, ay) = MapToAndroidCoords(e.GetPosition(el), el);
            byte kind = _predictiveBackActive ? (byte)4 : (byte)0;
            MeldClientController.Instance.SendFastInput(_serial, kind, _displayId, 1, 1, ax, ay);
        }
        _predictiveBackActive = false;
    }

    private void OnOverlayMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (_displayId < 0) return;
        var el = (FrameworkElement)sender;
        var (ax, ay) = MapToAndroidCoords(e.GetPosition(el), el);

        // Ctrl + Wheel / Trackpad Pinch -> Synthesize 2-finger pinch-to-zoom around cursor!
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            float startSpan = 120f;
            _pinchSpan = Math.Clamp(startSpan + (e.Delta > 0 ? 45f : -45f), 40f, 320f);
            MeldClientController.Instance.SendFastInput(_serial, 3, _displayId, 0, 2, ax - startSpan, ay, ax + startSpan, ay);
            MeldClientController.Instance.SendFastInput(_serial, 3, _displayId, 2, 2, ax - _pinchSpan, ay, ax + _pinchSpan, ay);
            MeldClientController.Instance.SendFastInput(_serial, 3, _displayId, 1, 2, ax - _pinchSpan, ay, ax + _pinchSpan, ay);
            return;
        }

        float vScroll = e.Delta / 120f;
        MeldClientController.Instance.SendFastInput(_serial, 1, _displayId, 2, 1, ax, ay, 0, 0, 0, vScroll);
    }

    private void OnWindowKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (_displayId < 0) return;
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0 && e.Key == Key.V)
        {
            MeldClientController.Instance.PushDesktopClipboardToDevice(_serial);
            SendAndroidKey(279); // KEYCODE_PASTE
            e.Handled = true;
            return;
        }
        int? androidKey = e.Key switch
        {
            Key.Back => 67,     // KEYCODE_DEL
            Key.Return => 66,   // KEYCODE_ENTER
            Key.Escape => 4,    // KEYCODE_BACK
            Key.Tab => 61,      // KEYCODE_TAB
            Key.Up => 19,
            Key.Down => 20,
            Key.Left => 21,
            Key.Right => 22,
            _ => null
        };
        if (androidKey.HasValue)
        {
            SendAndroidKey(androidKey.Value);
            e.Handled = true;
        }
    }

    private void SendAndroidKey(int keycode)
    {
        if (_displayId < 0) return;
        MeldClientController.Instance.SendFastInput(_serial, 2, _displayId, 0, 0, 0, 0, 0, 0, 0, 0, keycode, 0);
        MeldClientController.Instance.SendFastInput(_serial, 2, _displayId, 1, 0, 0, 0, 0, 0, 0, 0, keycode, 0);
    }

    private void ApplyLayoutPreset(double winW, double winH)
    {
        Width = winW;
        Height = winH;
    }

    private void OnFileDroppedIntoWindow(object sender, System.Windows.DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(System.Windows.DataFormats.FileDrop)) return;
        if (e.Data.GetData(System.Windows.DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            var pt = e.GetPosition(this);
            _ = Task.Run(() =>
            {
                foreach (string f in files)
                {
                    if (System.IO.File.Exists(f))
                    {
                        MeldClientController.Instance.UploadDroppedFileToAndroid(_serial, Math.Max(0, _displayId), f, (float)pt.X, (float)pt.Y);
                    }
                }
            });
        }
    }

    private void OnDragOutBannerMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_stagedDragOutLocalFiles.Count == 0) return;
        var dataObj = new System.Windows.DataObject();
        var col = new StringCollection();
        col.AddRange(_stagedDragOutLocalFiles.ToArray());
        dataObj.SetFileDropList(col);
        DragDrop.DoDragDrop(_dragOutBanner, dataObj, System.Windows.DragDropEffects.Copy);
        _dragOutBanner.Visibility = Visibility.Collapsed;
    }

    private static void AddBarButton(System.Windows.Controls.Panel parent, string text, Action onClick)
    {
        var btn = new System.Windows.Controls.Button
        {
            Content = text,
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(0, 0, 6, 0)
        };
        btn.Click += (_, _) => onClick();
        parent.Children.Add(btn);
    }

    protected override void OnClosed(EventArgs e)
    {
        _resizeDebounce.Stop();
        MeldClientController.Instance.ControlMessageReceived -= OnControlEvent;
        if (_displayId >= 0)
        {
            MeldClientController.Instance.UnregisterVideoSink(_serial, _displayId);
            MeldClientController.Instance.SendControl(_serial, new { type = "close_display", display_id = _displayId });
        }
        base.OnClosed(e);
    }
}
