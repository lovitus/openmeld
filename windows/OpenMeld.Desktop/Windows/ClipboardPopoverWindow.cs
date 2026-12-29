using System.Collections.Specialized;
using System.IO;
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
/// Two-column dark Fluent Clipboard Popover matching PhoneScreenWindow.ClipboardPopover:
/// - Auto-Sync toggle,
/// - PC Clipboard &amp; Android Clipboard text/image preview cards,
/// - 1-click "粘贴到手机" / "复制到电脑",
/// - Drag-out image directly from either preview card into Explorer or chat/editor apps.
/// </summary>
public sealed class ClipboardPopoverWindow : Window
{
    private readonly string _serial;
    private readonly int _displayId;
    private readonly Action<string>? _onFeedback;
    private readonly StackPanel _columnsHost = new() { Orientation = Orientation.Horizontal };
    private readonly CheckBox _autoSyncCheck;
    private Point? _dragStartPoint;

    public ClipboardPopoverWindow(string serial, int displayId, Action<string>? onFeedback = null)
    {
        _serial = serial;
        _displayId = displayId;
        _onFeedback = onFeedback;

        Title = "双端剪贴板";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        Topmost = true;

        var outerStack = new StackPanel { Margin = new Thickness(16, 14, 16, 16) };

        // Header Row: Auto-Sync CheckBox + Close Button
        var topDock = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        var closeBtn = new Button
        {
            Style = FluentTheme.TryGetStyle("FluentRailButton"),
            Width = 26,
            Height = 26,
            Content = FluentTheme.Icon(FluentIconKind.Close, 11.0, FluentTheme.TextSecondaryBrush),
            ToolTip = "关闭"
        };
        closeBtn.Click += (_, _) => Close();
        DockPanel.SetDock(closeBtn, Dock.Right);
        topDock.Children.Add(closeBtn);

        _autoSyncCheck = new CheckBox
        {
            Content = "自动同步电脑与手机剪贴板 (文字 + 图片防回环)",
            IsChecked = MeldPreferences.Instance.ClipboardAutoSync,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = FluentTheme.TextPrimaryBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        _autoSyncCheck.Click += (_, _) =>
        {
            MeldPreferences.Instance.ClipboardAutoSync = _autoSyncCheck.IsChecked == true;
            RebuildColumns();
        };
        topDock.Children.Add(_autoSyncCheck);
        outerStack.Children.Add(topDock);

        outerStack.Children.Add(_columnsHost);

        var cardBorder = new Border
        {
            Margin = new Thickness(12),
            CornerRadius = new CornerRadius(14),
            Background = new SolidColorBrush(Color.FromArgb(246, 20, 27, 42)),
            BorderBrush = FluentTheme.BorderBrushStrong,
            BorderThickness = new Thickness(1),
            Effect = new DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 22,
                ShadowDepth = 6,
                Opacity = 0.42
            },
            Child = outerStack
        };
        Content = cardBorder;

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                Close();
                e.Handled = true;
            }
        };
        Deactivated += (_, _) =>
        {
            if (IsVisible && _dragStartPoint == null)
            {
                Close();
            }
        };

        Loaded += (_, _) => RebuildColumns();
    }

    public static void ShowNear(Window owner, FrameworkElement anchor, string serial, int displayId, Action<string>? onFeedback = null)
    {
        var pop = new ClipboardPopoverWindow(serial, displayId, onFeedback) { Owner = owner };
        pop.SourceInitialized += (_, _) => pop.PositionNearAnchor(owner, anchor);
        pop.SizeChanged += (_, _) => pop.PositionNearAnchor(owner, anchor);
        pop.Show();
        pop.Activate();
    }

    private void PositionNearAnchor(Window owner, FrameworkElement anchor)
    {
        try
        {
            Point anchorScreen = anchor.PointToScreen(new Point(0, anchor.ActualHeight + 4));
            var dpi = VisualTreeHelper.GetDpi(owner);
            double sx = dpi.DpiScaleX > 0.1 ? dpi.DpiScaleX : 1.0;
            double sy = dpi.DpiScaleY > 0.1 ? dpi.DpiScaleY : 1.0;

            IntPtr hwnd = new WindowInteropHelper(owner).Handle;
            var workPx = NativeMethods.GetMonitorWorkAreaForWindow(hwnd);
            Rect workDip = new(workPx.Left / sx, workPx.Top / sy, workPx.Width / sx, workPx.Height / sy);

            double w = ActualWidth > 80 ? ActualWidth : 540;
            double h = ActualHeight > 80 ? ActualHeight : 330;
            double targetLeft = anchorScreen.X / sx - w + anchor.ActualWidth + 16;
            double targetTop = anchorScreen.Y / sy;

            if (targetTop + h > workDip.Bottom - 8)
            {
                targetTop = Math.Max(workDip.Top + 8, (anchorScreen.Y / sy) - anchor.ActualHeight - h - 8);
            }
            Left = Math.Clamp(Math.Round(targetLeft), workDip.Left + 8, Math.Max(workDip.Left + 8, workDip.Right - w - 8));
            Top = Math.Clamp(Math.Round(targetTop), workDip.Top + 8, Math.Max(workDip.Top + 8, workDip.Bottom - h - 8));
        }
        catch { }
    }

    private void RebuildColumns()
    {
        _columnsHost.Children.Clear();
        string deviceName = MeldPreferences.Instance.GetDeviceDisplayName(_serial, _serial);

        var hostContent = MeldClientController.ExtractDesktopClipboardContent();
        BitmapSource? hostBmp = null;
        string? hostTempPng = null;
        if (hostContent?.PngBytes is { Length: > 0 })
        {
            try
            {
                using var ms = new MemoryStream(hostContent.PngBytes);
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.StreamSource = ms;
                bi.EndInit();
                bi.Freeze();
                hostBmp = bi;
                Directory.CreateDirectory(MeldClientController.Instance.ClipboardTempDir);
                hostTempPng = Path.Combine(MeldClientController.Instance.ClipboardTempDir, $"HostClip_{hostContent.Sha256Hex[..16]}.png");
                if (!File.Exists(hostTempPng))
                {
                    File.WriteAllBytes(hostTempPng, hostContent.PngBytes);
                }
            }
            catch { }
        }

        var deviceSnap = MeldClientController.Instance.GetLatestDeviceClipboard(_serial);

        var hostCol = BuildClipboardColumn(
            title: "电脑剪贴板",
            content: hostContent,
            previewBmp: hostBmp,
            dragPngPath: hostTempPng,
            emptyHint: "电脑剪贴板为空（支持文本与 10 MB 内图片）",
            actionLabel: $"粘贴到 {deviceName}",
            actionIcon: FluentIconKind.Send,
            actionEnabled: hostContent is { CanSend: true },
            isPrimaryAction: true,
            onAction: () =>
            {
                MeldClientController.Instance.PushDesktopClipboardToDevice(_serial, pasteNow: true, targetDisplayId: Math.Max(0, _displayId));
                _onFeedback?.Invoke("已将电脑剪贴板内容粘贴到手机");
                Close();
            });
        hostCol.Margin = new Thickness(0, 0, 14, 0);
        _columnsHost.Children.Add(hostCol);

        var deviceCol = BuildClipboardColumn(
            title: $"{deviceName} 剪贴板",
            content: deviceSnap?.Content,
            previewBmp: deviceSnap?.ImageBitmap,
            dragPngPath: deviceSnap?.TempPngPath,
            emptyHint: "手机剪贴板暂无已同步内容",
            actionLabel: "复制到电脑",
            actionIcon: FluentIconKind.Copy,
            actionEnabled: deviceSnap != null && deviceSnap.Content.CanSend,
            isPrimaryAction: false,
            onAction: () =>
            {
                if (deviceSnap != null)
                {
                    MeldClientController.Instance.CopyDeviceSnapshotToWindowsClipboard(deviceSnap);
                    _onFeedback?.Invoke("已复制到电脑剪贴板（同时支持画图与文件夹粘贴）");
                }
                Close();
            });
        _columnsHost.Children.Add(deviceCol);
    }

    private StackPanel BuildClipboardColumn(
        string title,
        ClipboardContent? content,
        BitmapSource? previewBmp,
        string? dragPngPath,
        string emptyHint,
        string actionLabel,
        FluentIconKind actionIcon,
        bool actionEnabled,
        bool isPrimaryAction,
        Action onAction)
    {
        var col = new StackPanel { Width = 242 };
        col.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = FluentTheme.TextPrimaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(2, 0, 0, 8)
        });

        FrameworkElement previewBody;
        if (previewBmp != null)
        {
            var img = new Image
            {
                Source = previewBmp,
                Stretch = Stretch.Uniform,
                Margin = new Thickness(10),
                Cursor = Cursors.Hand,
                ToolTip = "按住可直接拖出为 PNG 图片文件"
            };
            var imgGrid = new Grid();
            imgGrid.Children.Add(img);
            imgGrid.Children.Add(new Border
            {
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(8),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(6, 2, 6, 2),
                Background = new SolidColorBrush(Color.FromArgb(190, 12, 16, 24)),
                Child = new TextBlock
                {
                    Text = $"{previewBmp.PixelWidth}×{previewBmp.PixelHeight} (可拖出)",
                    FontSize = 10,
                    Foreground = FluentTheme.TextSecondaryBrush
                }
            });

            img.MouseLeftButtonDown += (_, e) => _dragStartPoint = e.GetPosition(img);
            img.MouseLeftButtonUp += (_, _) => _dragStartPoint = null;
            img.MouseMove += (_, e) =>
            {
                if (e.LeftButton != MouseButtonState.Pressed || !_dragStartPoint.HasValue) return;
                Vector diff = e.GetPosition(img) - _dragStartPoint.Value;
                if (Math.Abs(diff.X) < 5 && Math.Abs(diff.Y) < 5) return;
                _dragStartPoint = null;

                try
                {
                    var dataObj = new DataObject();
                    dataObj.SetImage(previewBmp);
                    if (!string.IsNullOrEmpty(dragPngPath) && File.Exists(dragPngPath))
                    {
                        var files = new StringCollection { dragPngPath };
                        dataObj.SetFileDropList(files);
                    }
                    DragDrop.DoDragDrop(img, dataObj, DragDropEffects.Copy);
                }
                catch { }
            };
            previewBody = imgGrid;
        }
        else if (!string.IsNullOrEmpty(content?.Text))
        {
            previewBody = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new Border
                {
                    Padding = new Thickness(12),
                    Child = new TextBlock
                    {
                        Text = content.Text,
                        FontSize = 12,
                        Foreground = FluentTheme.TextPrimaryBrush,
                        TextWrapping = TextWrapping.Wrap
                    }
                }
            };
        }
        else
        {
            previewBody = new TextBlock
            {
                Text = emptyHint,
                FontSize = 12,
                Foreground = FluentTheme.TextSecondaryBrush,
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = TextAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(16)
            };
        }

        col.Children.Add(new Border
        {
            Width = 242,
            Height = 200,
            CornerRadius = new CornerRadius(11),
            Background = FluentTheme.SurfaceBrush,
            BorderBrush = FluentTheme.BorderBrushSubtle,
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Child = previewBody
        });

        var actionBtn = new Button
        {
            Style = isPrimaryAction ? FluentTheme.TryGetStyle("FluentPrimaryButton") : null,
            Content = FluentTheme.IconLabel(actionIcon, actionLabel, 12.5, isPrimaryAction ? Brushes.White : FluentTheme.TextPrimaryBrush, 5.5, 12.0),
            IsEnabled = actionEnabled,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 9, 0, 0),
            Padding = new Thickness(10, 6, 10, 6)
        };
        actionBtn.Click += (_, _) => onAction();
        col.Children.Add(actionBtn);

        return col;
    }
}
