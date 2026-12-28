using System.Collections.Specialized;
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
/// Pure-native hardware-accelerated Android window supporting BOTH Main Phone Screen (aspect-locked + auto-rotation)
/// and Meld / Fusion Mode independent per-app windows (freeform dynamic VirtualDisplay resize + adaptive DPI),
/// direct Win32 keyboard & cursor-following Chinese IME, lossless screenshot, H.264 stream recording, and bidirectional drag-and-drop.
/// </summary>
public sealed class AndroidStreamWindow : Window
{
    private readonly string _serial;
    private int _displayId;
    private readonly bool _isMeldVirtualApp;
    private readonly string? _packageName;
    private readonly string _baseTitle;

    private int _remoteWidth = 960;
    private int _remoteHeight = 1280;
    private bool _hasInitialAspectSnap;
    private bool _programmaticSizing;

    private readonly StreamHostControl _streamHost;
    private readonly Border _dragOutBanner;
    private readonly TextBlock _dragOutText;
    private readonly TextBlock _resBadge;
    private readonly DispatcherTimer _resizeDebounce;
    private List<string> _stagedDragOutLocalFiles = new();

    private byte[]? _cachedSpsPps;
    private FileStream? _recordingStream;
    private readonly object _recLock = new();
    private Button? _recordBtn;
    private Button? _pinBtn;

    public AndroidStreamWindow(
        string serial,
        int initialDisplayId,
        bool isMeldVirtualApp,
        string title,
        string? packageName = null,
        ImageSource? appIcon = null)
    {
        _serial = serial;
        _displayId = initialDisplayId;
        _isMeldVirtualApp = isMeldVirtualApp;
        _packageName = packageName;
        _baseTitle = title;

        Title = title;
        if (appIcon != null) Icon = appIcon;

        Width = isMeldVirtualApp ? 496 : 520;
        Height = isMeldVirtualApp ? 808 : 860;
        MinWidth = 280;
        MinHeight = 340;
        AllowDrop = true;
        Background = new SolidColorBrush(Color.FromRgb(11, 15, 25));
        Foreground = new SolidColorBrush(Color.FromRgb(241, 245, 249));
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var rootGrid = new Grid();
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Modern Compact Window Toolbar
        var topBorder = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(17, 24, 39)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(50, 148, 163, 184)),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(8, 5, 8, 5)
        };
        var topDock = new DockPanel();

        var rightControls = new StackPanel { Orientation = Orientation.Horizontal };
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
            Width = 72,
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

        AddToolbarBtn(leftTools, "🔄 旋转", "一键横竖屏比例互换", ToggleOrientation);

        if (_isMeldVirtualApp)
        {
            AddToolbarBtn(leftTools, "竖屏", "手机竖屏比例 (430×820)", () => ApplyWindowPreset(430, 820));
            AddToolbarBtn(leftTools, "方屏", "折叠展开比例 (760×780)", () => ApplyWindowPreset(760, 780));
            AddToolbarBtn(leftTools, "横屏", "宽屏视频/阅读比例 (1040×640)", () => ApplyWindowPreset(1040, 640));
            AddToolbarBtn(leftTools, "平板", "平板双栏宽屏 (1240×800)", () => ApplyWindowPreset(1240, 800));
        }

        AddToolbarBtn(leftTools, "📷 截图", "无损截图复制到剪贴板并保存至图片目录", TakeScreenshot);
        _recordBtn = AddToolbarBtn(leftTools, "⏺ 录屏", "录制原始硬件 H.264 视频流", ToggleStreamRecording);

        topDock.Children.Add(leftTools);
        topBorder.Child = topDock;
        Grid.SetRow(topBorder, 0);
        rootGrid.Children.Add(topBorder);

        // Bidirectional Drag-Out Chip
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
        Grid.SetRow(_dragOutBanner, 1);
        rootGrid.Children.Add(_dragOutBanner);

        // Direct Win32 + D3D11 Surface (NO WPF overlay blocking Airspace!)
        _streamHost = new StreamHostControl();
        _streamHost.FastInputGenerated += (kind, action, pointers, x1, y1, x2, y2, sx, sy, kc, meta) =>
        {
            if (_displayId >= 0)
            {
                MeldClientController.Instance.SendFastInput(_serial, kind, _displayId, action, pointers, x1, y1, x2, y2, sx, sy, kc, meta);
            }
        };
        _streamHost.ImeComposingChanged += comp =>
        {
            if (_displayId >= 0)
            {
                MeldClientController.Instance.SendControl(_serial, new { type = "ime_set_composing", display_id = _displayId, text = comp });
            }
        };
        _streamHost.ImeTextCommitted += txt =>
        {
            if (_displayId >= 0)
            {
                MeldClientController.Instance.SendControl(_serial, new { type = "ime_commit_text", display_id = _displayId, text = txt });
            }
        };
        _streamHost.PasteRequested += () =>
        {
            if (_displayId >= 0)
            {
                MeldClientController.Instance.PushDesktopClipboardToDevice(_serial);
                SendAndroidKey(279); // KEYCODE_PASTE
            }
        };
        _streamHost.VideoResolutionChanged += (vw, vh) =>
        {
            Dispatcher.BeginInvoke(() => OnDecodedResolutionUpdated(vw, vh));
        };
        Grid.SetRow(_streamHost, 2);
        rootGrid.Children.Add(_streamHost);

        // Sleek Bottom Android Navigation Bar
        var navBorder = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(17, 24, 39)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(50, 148, 163, 184)),
            BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(10, 5, 10, 5)
        };
        var navBar = new UniformGrid { Columns = 3 };
        AddNavBtn(navBar, "◀ 返回", () => SendAndroidKey(4));
        AddNavBtn(navBar, "● 主页", () => SendAndroidKey(3));
        AddNavBtn(navBar, "■ 多任务", () => SendAndroidKey(187));
        navBorder.Child = navBar;
        Grid.SetRow(navBorder, 3);
        rootGrid.Children.Add(navBorder);

        Content = rootGrid;

        // Debounced VirtualDisplay resize for Meld Mode independent windows
        _resizeDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(160) };
        _resizeDebounce.Tick += (_, _) =>
        {
            _resizeDebounce.Stop();
            RequestMeldDisplayResizeToMatchSurface();
        };

        SizeChanged += (_, _) =>
        {
            if (_programmaticSizing || !IsLoaded) return;
            if (_isMeldVirtualApp && _displayId > 0)
            {
                _resizeDebounce.Stop();
                _resizeDebounce.Start();
            }
        };

        Loaded += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Input, () => _streamHost.FocusNativeSurface());
        Activated += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Input, () => _streamHost.FocusNativeSurface());
        PreviewTextInput += OnWindowFallbackTextInput;
        PreviewKeyDown += OnWindowFallbackKeyDown;
        Drop += OnFileDroppedIntoWindow;

        SourceInitialized += (_, _) =>
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            NativeMethods.om_window_apply_fluent_chrome(hwnd, 1);
            HwndSource.FromHwnd(hwnd)?.AddHook(TopWindowWndProc);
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
        if (pkt.IsConfig)
        {
            _cachedSpsPps = pkt.NalBytes;
        }
        lock (_recLock)
        {
            _recordingStream?.Write(pkt.NalBytes, 0, pkt.NalBytes.Length);
        }
        _streamHost.SubmitH264Nal(pkt.NalBytes, pkt.PtsUs);
    }

    private void OnDecodedResolutionUpdated(int vw, int vh)
    {
        if (vw <= 0 || vh <= 0) return;
        bool resolutionChanged = (vw != _remoteWidth || vh != _remoteHeight);
        _remoteWidth = vw;
        _remoteHeight = vh;
        _resBadge.Text = $"{vw}×{vh}";

        // Auto-adapt window proportions to exact video aspect ratio on Phone Screen (initial connect, foldable state change, or device rotation)
        if (!_isMeldVirtualApp && (!_hasInitialAspectSnap || resolutionChanged))
        {
            _hasInitialAspectSnap = true;
            SnapWindowToVideoAspectRatio(vw, vh);
        }
    }

    private void SnapWindowToVideoAspectRatio(int videoW, int videoH)
    {
        if (videoW <= 0 || videoH <= 0 || WindowState == WindowState.Maximized) return;
        double chromeW = Math.Max(0, ActualWidth - _streamHost.ActualWidth);
        double chromeH = Math.Max(0, ActualHeight - _streamHost.ActualHeight);
        if (chromeW < 4 || chromeW > 60) chromeW = 16;
        if (chromeH < 40 || chromeH > 160) chromeH = 88;

        Rect work = SystemParameters.WorkArea;
        double maxSurfW = work.Width * 0.80;
        double maxSurfH = work.Height * 0.80;

        double aspect = (double)videoW / videoH;
        double targetSurfH = maxSurfH;
        double targetSurfW = targetSurfH * aspect;
        if (targetSurfW > maxSurfW)
        {
            targetSurfW = maxSurfW;
            targetSurfH = targetSurfW / aspect;
        }

        double newWinW = Math.Round(targetSurfW + chromeW);
        double newWinH = Math.Round(targetSurfH + chromeH);

        _programmaticSizing = true;
        try
        {
            Width = newWinW;
            Height = newWinH;
            if (Left + newWinW > work.Right) Left = Math.Max(work.Left + 12, work.Right - newWinW - 16);
            if (Top + newWinH > work.Bottom) Top = Math.Max(work.Top + 12, work.Bottom - newWinH - 16);
        }
        finally
        {
            _programmaticSizing = false;
        }
    }

    private void RequestMeldDisplayResizeToMatchSurface()
    {
        if (!_isMeldVirtualApp || _displayId <= 0 || _streamHost.ActualWidth < 64 || _streamHost.ActualHeight < 64) return;
        var dpiInfo = VisualTreeHelper.GetDpi(this);
        int targetW = Math.Max(360, ((int)Math.Round(_streamHost.ActualWidth * dpiInfo.DpiScaleX * 1.25) / 8) * 8);
        int targetH = Math.Max(360, ((int)Math.Round(_streamHost.ActualHeight * dpiInfo.DpiScaleY * 1.25) / 8) * 8);
        if (Math.Abs(targetW - _remoteWidth) < 16 && Math.Abs(targetH - _remoteHeight) < 16) return;

        // Adaptive Android DPI: compact phone layout when narrow, spacious two-pane tablet UI when wide!
        int minSide = Math.Min(targetW, targetH);
        int adaptiveDpi = minSide >= 820 ? 210 : 260;

        MeldClientController.Instance.SendControl(_serial, new
        {
            type = "resize_virtual_display",
            display_id = _displayId,
            width = targetW,
            height = targetH,
            dpi = adaptiveDpi
        });
    }

    /// <summary>
    /// Enforces smooth, zero-black-bar aspect-ratio lock during interactive border/corner dragging on Phone Screen.
    /// </summary>
    private IntPtr TopWindowWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_SIZING && !_isMeldVirtualApp && _remoteWidth > 0 && _remoteHeight > 0)
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            int chromePxW = Math.Max(0, (int)Math.Round((ActualWidth - _streamHost.ActualWidth) * dpi.DpiScaleX));
            int chromePxH = Math.Max(0, (int)Math.Round((ActualHeight - _streamHost.ActualHeight) * dpi.DpiScaleY));
            double aspect = (double)_remoteWidth / _remoteHeight;

            var rc = Marshal.PtrToStructure<NativeMethods.Win32Rect>(lParam);
            int totalW = rc.Right - rc.Left;
            int totalH = rc.Bottom - rc.Top;
            int surfW = Math.Max(200, totalW - chromePxW);
            int surfH = Math.Max(200, totalH - chromePxH);

            int edge = wParam.ToInt32();
            if (edge == NativeMethods.WMSZ_LEFT || edge == NativeMethods.WMSZ_RIGHT)
            {
                int newSurfH = (int)Math.Round(surfW / aspect);
                rc.Bottom = rc.Top + newSurfH + chromePxH;
            }
            else
            {
                int newSurfW = (int)Math.Round(surfH * aspect);
                if (edge == NativeMethods.WMSZ_TOPLEFT || edge == NativeMethods.WMSZ_BOTTOMLEFT)
                {
                    rc.Left = rc.Right - (newSurfW + chromePxW);
                }
                else
                {
                    rc.Right = rc.Left + newSurfW + chromePxW;
                }
            }
            Marshal.StructureToPtr(rc, lParam, false);
            handled = true;
            return new IntPtr(1);
        }
        return IntPtr.Zero;
    }

    private void ToggleOrientation()
    {
        double chromeW = Math.Max(0, ActualWidth - _streamHost.ActualWidth);
        double chromeH = Math.Max(0, ActualHeight - _streamHost.ActualHeight);
        double curSurfW = Math.Max(260, _streamHost.ActualWidth);
        double curSurfH = Math.Max(260, _streamHost.ActualHeight);

        if (_isMeldVirtualApp)
        {
            Width = Math.Round(curSurfH + chromeW);
            Height = Math.Round(curSurfW + chromeH);
        }
        else
        {
            // Rotate the real Android physical screen; DisplayListener will auto-reopen stream & snap desktop window!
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

    private void OnWindowFallbackKeyDown(object sender, KeyEventArgs e)
    {
        if (_streamHost.IsNativeSurfaceFocused || _displayId < 0) return;
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0 && e.Key == Key.V)
        {
            MeldClientController.Instance.PushDesktopClipboardToDevice(_serial);
            SendAndroidKey(279);
            e.Handled = true;
            return;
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

    private void ApplyWindowPreset(double w, double h)
    {
        if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal;
        Width = w;
        Height = h;
    }

    private void TakeScreenshot()
    {
        var bmp = _streamHost.CaptureLosslessScreenshot();
        if (bmp == null) return;
        try
        {
            Clipboard.SetImage(bmp);
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "OpenMeld", "Screenshots");
            Directory.CreateDirectory(dir);
            string safe = string.Concat((_packageName ?? "PhoneScreen").Where(char.IsLetterOrDigit));
            string file = Path.Combine(dir, $"{safe}_{DateTime.Now:yyyyMMdd_HHmmss}.png");
            using var fs = new FileStream(file, FileMode.Create);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            enc.Save(fs);
            Title = $"{_baseTitle} — ✅ 已截图至剪贴板";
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
                Dispatcher.BeginInvoke(() =>
                {
                    if (w > 0 && h > 0) OnDecodedResolutionUpdated(w, h);
                    // Sync initial virtual display resolution to actual desktop window size
                    RequestMeldDisplayResizeToMatchSurface();
                    _streamHost.FocusNativeSurface();
                });
            }
            else if (id == _displayId && w > 0 && h > 0)
            {
                Dispatcher.BeginInvoke(() => OnDecodedResolutionUpdated(w, h));
            }
        }
        else if (type == "ime_caret_updated")
        {
            int id = node["display_id"]?.GetValue<int>() ?? 0;
            if ((id == _displayId || id == 0) && (node["active"]?.GetValue<bool>() ?? false))
            {
                float cx = node["caret_x"]?.GetValue<float>() ?? 0f;
                float cy = node["caret_y"]?.GetValue<float>() ?? 0f;
                float ch = node["caret_height"]?.GetValue<float>() ?? 24f;
                _streamHost.SetAndroidImeCaret(cx, cy, ch);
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
        MeldClientController.Instance.SendFastInput(_serial, 2, _displayId, 0, 0, 0, 0, 0, 0, 0, 0, keycode, 0);
        MeldClientController.Instance.SendFastInput(_serial, 2, _displayId, 1, 0, 0, 0, 0, 0, 0, 0, keycode, 0);
        _streamHost.FocusNativeSurface();
    }

    private void OnFileDroppedIntoWindow(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            var pt = e.GetPosition(this);
            _ = Task.Run(() =>
            {
                foreach (string f in files)
                {
                    if (File.Exists(f))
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
            FontSize = 12,
            Foreground = Brushes.White,
            Background = new SolidColorBrush(Color.FromArgb(45, 255, 255, 255)),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(8, 4, 8, 4),
            Margin = new Thickness(0, 0, 5, 0),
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
            FontSize = 12.5,
            Foreground = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
            Background = new SolidColorBrush(Color.FromArgb(30, 255, 255, 255)),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(10, 5, 10, 5),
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
        _resizeDebounce.Stop();
        lock (_recLock)
        {
            _recordingStream?.Dispose();
            _recordingStream = null;
        }
        MeldClientController.Instance.ControlMessageReceived -= OnControlEvent;
        if (_displayId >= 0)
        {
            MeldClientController.Instance.UnregisterVideoSink(_serial, _displayId);
            MeldClientController.Instance.SendControl(_serial, new { type = "close_display", display_id = _displayId });
        }
        base.OnClosed(e);
    }
}
