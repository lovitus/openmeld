using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OpenMeld.Desktop.Interop;
using OpenMeld.Desktop.Services;

namespace OpenMeld.Desktop.Windows;

/// <summary>
/// Live D3D11 + MediaFoundation hardware-decoded Android Camera2 Webcam Monitor & Lens Switcher.
/// Allows real-time preview, instant Front <-> Rear lens switching, and 1-click HD snapshot.
/// </summary>
public sealed class CameraPreviewWindow : Window
{
    private readonly string _serial;
    private bool _frontFacing;
    private readonly StreamHostControl _surface;

    public CameraPreviewWindow(string serial, bool initialFrontFacing)
    {
        _serial = serial;
        _frontFacing = initialFrontFacing;

        Title = $"OpenMeld 手机高清镜头 — {(_frontFacing ? "前置" : "后置主摄")} (720p@30fps)";
        Icon = FluentTheme.BrandAppIconImageSource;
        Width = 760;
        Height = 490;
        Background = new SolidColorBrush(Color.FromRgb(15, 23, 42));
        Foreground = Brushes.White;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var bar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(12, 8, 12, 8)
        };
        var switchBtn = new Button
        {
            Content = FluentTheme.IconLabel(FluentIconKind.Rotate, "切换前后镜头", 12.5, FluentTheme.TextPrimaryBrush, 5.5, 12.0),
            Padding = new Thickness(12, 5, 12, 5),
            Margin = new Thickness(0, 0, 8, 0)
        };
        switchBtn.Click += (_, _) =>
        {
            _frontFacing = !_frontFacing;
            Title = $"OpenMeld 手机高清镜头 — {(_frontFacing ? "前置" : "后置主摄")} (720p@30fps)";
            MeldClientController.Instance.ToggleVirtualCamera(_serial, true, _frontFacing);
        };

        var snapBtn = new Button
        {
            Content = FluentTheme.IconLabel(FluentIconKind.Camera, "抓拍高清照片到剪贴板", 12.5, FluentTheme.TextPrimaryBrush, 5.5, 12.0),
            Padding = new Thickness(12, 5, 12, 5)
        };
        snapBtn.Click += (_, _) =>
        {
            var bmp = _surface.CaptureLosslessScreenshot();
            if (bmp != null)
            {
                Clipboard.SetImage(bmp);
                MeldClientController.Instance.ClipboardLedger.RecordWrite(NativeMethods.GetClipboardSequenceNumber());
                _ = Task.Run(() =>
                {
                    try
                    {
                        string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "OpenMeld");
                        Directory.CreateDirectory(dir);
                        string file = Path.Combine(dir, $"Cam_{DateTime.Now:yyyyMMdd_HHmmss}.png");
                        using var fs = new FileStream(file, FileMode.Create);
                        var enc = new PngBitmapEncoder();
                        enc.Frames.Add(BitmapFrame.Create(bmp));
                        enc.Save(fs);
                        MeldClientController.Instance.Log($"已抓拍手机镜头画面至剪贴板与文件: {file}");
                    }
                    catch { }
                });
            }
        };

        bar.Children.Add(switchBtn);
        bar.Children.Add(snapBtn);
        Grid.SetRow(bar, 0);
        root.Children.Add(bar);

        _surface = new StreamHostControl();
        Grid.SetRow(_surface, 1);
        root.Children.Add(_surface);

        Content = root;

        MeldClientController.Instance.RawCameraSink = (front, w, h, nalPtr, nalLen) =>
        {
            _surface.SubmitH264NalPtr(nalPtr, nalLen, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000, w, h);
        };

        SourceInitialized += (_, _) =>
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            NativeMethods.om_window_apply_fluent_chrome(hwnd, 1);
        };
    }

    protected override void OnClosed(EventArgs e)
    {
        MeldClientController.Instance.RawCameraSink = null;
        MeldClientController.Instance.CameraFrameSink = null;
        MeldClientController.Instance.ToggleVirtualCamera(_serial, false, _frontFacing);
        base.OnClosed(e);
    }
}
