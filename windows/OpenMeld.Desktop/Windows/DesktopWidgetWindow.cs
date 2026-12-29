using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using OpenMeld.Desktop.Interop;
using OpenMeld.Desktop.Services;

namespace OpenMeld.Desktop.Windows;

/// <summary>
/// Borderless desktop-pinned Android Widget window parented to Progman/WorkerW -> SHELLDLL_DefView
/// (immune to Win+D "Show Desktop", survives Explorer TaskbarCreated restarts,
/// snaps to a 92x92 DIP desktop grid with layout persistence, and forwards taps &amp; wheel scrolls).
/// </summary>
public sealed class DesktopWidgetWindow : Window
{
    public const double GridCellDip = 92.0;
    public const double OuterMarginDip = 22.0;
    public const double GutterDip = 12.0;

    private static readonly object LayoutLock = new();
    private static string LayoutFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "OpenMeld",
        "widgets_layout.json");

    private readonly string _serial;
    private readonly int _widgetId;
    private int _remoteW = 320;
    private int _remoteH = 180;
    private bool _pinToDesktopLayer = true;
    private bool _moveMode;
    private uint _taskbarCreatedMsg;

    private readonly Image _image;
    private readonly Border _card;

    public DesktopWidgetWindow(string serial, int widgetId, string title, byte[] initialPng, int w, int h)
    {
        _serial = serial;
        _widgetId = widgetId;
        _remoteW = Math.Max(1, w);
        _remoteH = Math.Max(1, h);

        int cellsW = Math.Clamp((int)Math.Round(w * 0.75 / GridCellDip), 2, 6);
        int cellsH = Math.Clamp((int)Math.Round(h * 0.75 / GridCellDip), 2, 5);

        Title = $"Widget - {title}";
        Width = cellsW * GridCellDip - GutterDip;
        Height = cellsH * GridCellDip - GutterDip;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        WindowStartupLocation = WindowStartupLocation.Manual;

        RestoreOrPlaceOnGrid();

        _image = new Image { Stretch = Stretch.Uniform };
        UpdateBitmap(w, h, initialPng);

        _card = new Border
        {
            CornerRadius = new CornerRadius(16),
            Background = new SolidColorBrush(Color.FromArgb(215, 24, 24, 28)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(45, 255, 255, 255)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(6),
            Effect = new DropShadowEffect { BlurRadius = 16, ShadowDepth = 4, Opacity = 0.25 },
            Child = _image
        };

        var ctxMenu = new ContextMenu();
        var moveItem = new MenuItem { Header = "拖动调整位置 (或按住 Alt 拖动)", IsCheckable = true };
        moveItem.Click += (_, _) =>
        {
            _moveMode = moveItem.IsChecked;
            _card.BorderBrush = _moveMode
                ? new SolidColorBrush(Color.FromRgb(59, 130, 246))
                : new SolidColorBrush(Color.FromArgb(45, 255, 255, 255));
        };
        var desktopPinItem = new MenuItem { Header = "钉在桌面壁纸层 (免疫 Win+D 显示桌面)", IsCheckable = true, IsChecked = true };
        desktopPinItem.Click += (_, _) =>
        {
            _pinToDesktopLayer = desktopPinItem.IsChecked;
            BindToDesktopShellLayer();
        };
        var snapItem = new MenuItem { Header = "对齐 92×92 桌面网格" };
        snapItem.Click += (_, _) => SnapToDesktopGridAndPersist();
        var closeItem = new MenuItem { Header = "移除此桌面小组件" };
        closeItem.Click += (_, _) => Close();

        ctxMenu.Items.Add(moveItem);
        ctxMenu.Items.Add(desktopPinItem);
        ctxMenu.Items.Add(snapItem);
        ctxMenu.Items.Add(new Separator());
        ctxMenu.Items.Add(closeItem);
        _card.ContextMenu = ctxMenu;

        _card.MouseLeftButtonDown += (_, e) =>
        {
            if (_moveMode || (Keyboard.Modifiers & ModifierKeys.Alt) != 0)
            {
                try { DragMove(); } catch { }
                SnapToDesktopGridAndPersist();
                if (_moveMode)
                {
                    _moveMode = false;
                    moveItem.IsChecked = false;
                    _card.BorderBrush = new SolidColorBrush(Color.FromArgb(45, 255, 255, 255));
                }
                return;
            }
            var pt = e.GetPosition(_image);
            float ax = (float)(pt.X / Math.Max(1.0, _image.ActualWidth) * _remoteW);
            float ay = (float)(pt.Y / Math.Max(1.0, _image.ActualHeight) * _remoteH);
            MeldClientController.Instance.SendControl(_serial, new
            {
                type = "widget_tap",
                widget_id = _widgetId,
                x = ax,
                y = ay
            });
        };

        _card.MouseWheel += (_, e) =>
        {
            var pt = e.GetPosition(_image);
            float ax = (float)(pt.X / Math.Max(1.0, _image.ActualWidth) * _remoteW);
            float ay = (float)(pt.Y / Math.Max(1.0, _image.ActualHeight) * _remoteH);
            float dy = e.Delta / 120.0f;
            MeldClientController.Instance.SendControl(_serial, new
            {
                type = "widget_scroll",
                widget_id = _widgetId,
                x = ax,
                y = ay,
                dx = 0.0f,
                dy
            });
        };

        Content = new Grid
        {
            Margin = new Thickness(8),
            Children = { _card }
        };

        SourceInitialized += (_, _) =>
        {
            _taskbarCreatedMsg = NativeMethods.RegisterWindowMessageW("TaskbarCreated");
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            HwndSource.FromHwnd(hwnd)?.AddHook(WidgetWndProc);
            BindToDesktopShellLayer();
        };

        MeldClientController.Instance.RegisterWidgetSink(_widgetId, (nw, nh, png) =>
        {
            Dispatcher.BeginInvoke(() => UpdateBitmap(nw, nh, png));
        });
    }

    private IntPtr WidgetWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_taskbarCreatedMsg != 0 && (uint)msg == _taskbarCreatedMsg)
        {
            // Explorer restarted: re-attach to the new SHELLDLL_DefView host!
            Dispatcher.BeginInvoke(BindToDesktopShellLayer);
        }
        return IntPtr.Zero;
    }

    private void BindToDesktopShellLayer()
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;

        long ex = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE).ToInt64();
        ex |= NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_NOACTIVATE;
        NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, new IntPtr(ex));

        if (_pinToDesktopLayer)
        {
            IntPtr desktopShell = NativeMethods.FindDesktopShellViewSafe();
            if (desktopShell != IntPtr.Zero)
            {
                Topmost = false;
                NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWLP_HWNDPARENT, desktopShell);
            }
        }
        else
        {
            NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWLP_HWNDPARENT, IntPtr.Zero);
            Topmost = true;
        }
    }

    private string WidgetStorageKey => $"{_serial}:{_widgetId}";

    private void RestoreOrPlaceOnGrid()
    {
        var work = SystemParameters.WorkArea;
        var layouts = LoadSavedLayouts();
        if (layouts.TryGetValue(WidgetStorageKey, out var pos))
        {
            Left = Math.Clamp(pos.Left, work.Left, Math.Max(work.Left, work.Right - Width));
            Top = Math.Clamp(pos.Top, work.Top, Math.Max(work.Top, work.Bottom - Height));
            return;
        }

        int col = Math.Max(0, (int)((work.Width - OuterMarginDip * 2) / GridCellDip) - 3);
        int row = Math.Abs(_widgetId) % 4;
        Left = work.Left + OuterMarginDip + col * GridCellDip;
        Top = work.Top + OuterMarginDip + row * GridCellDip;
    }

    private void SnapToDesktopGridAndPersist()
    {
        var work = SystemParameters.WorkArea;
        int col = Math.Max(0, (int)Math.Round((Left - work.Left - OuterMarginDip) / GridCellDip));
        int row = Math.Max(0, (int)Math.Round((Top - work.Top - OuterMarginDip) / GridCellDip));

        Left = Math.Clamp(work.Left + OuterMarginDip + col * GridCellDip, work.Left + 4, Math.Max(work.Left + 4, work.Right - Width - 4));
        Top = Math.Clamp(work.Top + OuterMarginDip + row * GridCellDip, work.Top + 4, Math.Max(work.Top + 4, work.Bottom - Height - 4));

        lock (LayoutLock)
        {
            try
            {
                var layouts = LoadSavedLayouts();
                layouts[WidgetStorageKey] = new SavedWidgetPos(Left, Top);
                Directory.CreateDirectory(Path.GetDirectoryName(LayoutFilePath)!);
                File.WriteAllText(LayoutFilePath, JsonSerializer.Serialize(layouts));
            }
            catch { }
        }
    }

    private sealed record SavedWidgetPos(double Left, double Top);

    private static Dictionary<string, SavedWidgetPos> LoadSavedLayouts()
    {
        try
        {
            if (File.Exists(LayoutFilePath))
            {
                return JsonSerializer.Deserialize<Dictionary<string, SavedWidgetPos>>(File.ReadAllText(LayoutFilePath))
                       ?? new Dictionary<string, SavedWidgetPos>();
            }
        }
        catch { }
        return new Dictionary<string, SavedWidgetPos>();
    }

    private void UpdateBitmap(int w, int h, byte[] png)
    {
        if (png.Length == 0) return;
        _remoteW = Math.Max(1, w);
        _remoteH = Math.Max(1, h);
        try
        {
            using var ms = new MemoryStream(png);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            _image.Source = bmp;
        }
        catch { }
    }

    protected override void OnClosed(EventArgs e)
    {
        MeldClientController.Instance.UnregisterWidgetSink(_widgetId);
        MeldClientController.Instance.SendControl(_serial, new { type = "unbind_widget", widget_id = _widgetId });
        base.OnClosed(e);
    }
}
