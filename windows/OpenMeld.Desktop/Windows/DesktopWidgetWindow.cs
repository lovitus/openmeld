using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OpenMeld.Desktop.Services;

namespace OpenMeld.Desktop.Windows;

/// <summary>
/// Borderless desktop-pinned Android Widget window displaying live AppWidgetHost snapshots
/// and forwarding mouse taps directly to the Android widget view.
/// </summary>
public sealed class DesktopWidgetWindow : Window
{
    private readonly string _serial;
    private readonly int _widgetId;
    private int _remoteW = 320;
    private int _remoteH = 180;
    private readonly System.Windows.Controls.Image _image;

    public DesktopWidgetWindow(string serial, int widgetId, string title, byte[] initialPng, int w, int h)
    {
        _serial = serial;
        _widgetId = widgetId;
        _remoteW = Math.Max(1, w);
        _remoteH = Math.Max(1, h);

        Title = $"Widget - {title}";
        Width = Math.Clamp(w * 0.75, 180, 520);
        Height = Math.Clamp(h * 0.75, 110, 420);
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = System.Windows.Media.Brushes.Transparent;
        ShowInTaskbar = false;

        _image = new System.Windows.Controls.Image { Stretch = Stretch.Uniform };
        UpdateBitmap(w, h, initialPng);

        var card = new Border
        {
            CornerRadius = new CornerRadius(14),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(200, 24, 24, 28)),
            Padding = new Thickness(6),
            Child = _image
        };

        var ctxMenu = new ContextMenu();
        var closeItem = new MenuItem { Header = "移除此桌面小组件" };
        closeItem.Click += (_, _) => Close();
        ctxMenu.Items.Add(closeItem);
        card.ContextMenu = ctxMenu;

        card.MouseLeftButtonDown += (s, e) =>
        {
            if (Keyboard.Modifiers == ModifierKeys.Alt)
            {
                DragMove();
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

        Content = card;
        MeldClientController.Instance.RegisterWidgetSink(_widgetId, (nw, nh, png) =>
        {
            Dispatcher.BeginInvoke(() => UpdateBitmap(nw, nh, png));
        });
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
