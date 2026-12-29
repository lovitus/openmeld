using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using OpenMeld.Desktop.Services;

namespace OpenMeld.Desktop.Windows;

/// <summary>
/// Interactive StorageDrillDown view (1:1 StorageDrillDown.cs parity):
/// - Breadcrumb back bar ([← 返回] + 存储 &gt; Category + Total Bytes),
/// - 200px Squarified Treemap with mouse-following hover tooltip,
/// - Per-app (App + Data + Cache) breakdown list with Open &amp; Uninstall actions,
/// - Largest files list with Reveal in Explorer &amp; Delete actions.
/// </summary>
public sealed class StorageDrillDownControl : Border
{
    private static readonly Color[] Palette =
    {
        Color.FromRgb(59, 130, 246),
        Color.FromRgb(168, 85, 247),
        Color.FromRgb(245, 158, 11),
        Color.FromRgb(16, 185, 129),
        Color.FromRgb(236, 72, 153),
        Color.FromRgb(14, 165, 233)
    };

    public sealed record AppStorageItem(
        string PackageName,
        string Label,
        ulong AppBytes,
        ulong DataBytes,
        ulong CacheBytes)
    {
        public ulong TotalBytes => AppBytes + DataBytes + CacheBytes;
    }

    public sealed record FileStorageItem(string RemotePath, ulong Bytes);

    public StorageDrillDownControl(
        string serial,
        string categoryTitle,
        ulong categoryBytes,
        IReadOnlyList<AppStorageItem> apps,
        IReadOnlyList<FileStorageItem> files,
        Action onBack,
        Action<string> onRevealInExplorer,
        Action<string, string> onOpenApp)
    {
        Background = FluentTheme.CardBrush;
        BorderBrush = FluentTheme.BorderBrushSubtle;
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(11);
        Padding = new Thickness(12);

        var rootStack = new StackPanel();

        // 1. Breadcrumb Navigation Header
        var navGrid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        navGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        navGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        navGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var backBtn = new Button
        {
            Style = FluentTheme.TryGetStyle("FluentCapsuleButton"),
            Height = 26,
            Padding = new Thickness(9, 2, 10, 2),
            Content = FluentTheme.IconLabel(FluentIconKind.Back, "返回", 11.0, FluentTheme.TextPrimaryBrush, 3.5, 11.5),
            ToolTip = "返回存储环形图总览"
        };
        backBtn.Click += (_, _) => onBack();
        Grid.SetColumn(backBtn, 0);
        navGrid.Children.Add(backBtn);

        var crumbRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 8, 0)
        };
        crumbRow.Children.Add(new TextBlock
        {
            Text = "内部存储",
            FontSize = 11.5,
            Foreground = FluentTheme.TextSecondaryBrush,
            VerticalAlignment = VerticalAlignment.Center
        });
        var chev = FluentTheme.Icon(FluentIconKind.ChevronRight, 10.0, FluentTheme.TextMutedBrush);
        chev.Margin = new Thickness(4, 0, 4, 0);
        crumbRow.Children.Add(chev);
        crumbRow.Children.Add(new TextBlock
        {
            Text = categoryTitle,
            FontSize = 12,
            FontWeight = FontWeights.Bold,
            Foreground = FluentTheme.TextPrimaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        });
        Grid.SetColumn(crumbRow, 1);
        navGrid.Children.Add(crumbRow);

        var totalBadge = new TextBlock
        {
            Text = FormatBytes(categoryBytes),
            FontSize = 12,
            FontWeight = FontWeights.Bold,
            Foreground = FluentTheme.AccentBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(totalBadge, 2);
        navGrid.Children.Add(totalBadge);
        rootStack.Children.Add(navGrid);

        bool showAppsFirst = categoryTitle.Contains("应用", StringComparison.OrdinalIgnoreCase)
            || (apps.Count > 0 && files.Count == 0);

        // 2. Build Treemap Inputs + 200px Squarified Treemap with Floating Hover Tooltip
        var treemapInputs = new List<TreemapInput>();
        if (showAppsFirst && apps.Count > 0)
        {
            int idx = 0;
            foreach (var a in apps.OrderByDescending(x => x.TotalBytes).Take(16))
            {
                if (a.TotalBytes == 0) continue;
                treemapInputs.Add(new TreemapInput(
                    a.Label,
                    $"应用 {FormatBytes(a.AppBytes)} · 数据 {FormatBytes(a.DataBytes)} · 缓存 {FormatBytes(a.CacheBytes)}",
                    a.TotalBytes,
                    Palette[idx++ % Palette.Length],
                    "app:" + a.PackageName));
            }
        }
        else if (files.Count > 0)
        {
            int idx = 0;
            foreach (var f in files.OrderByDescending(x => x.Bytes).Take(16))
            {
                if (f.Bytes == 0) continue;
                string fn = Path.GetFileName(f.RemotePath);
                if (string.IsNullOrEmpty(fn)) fn = f.RemotePath;
                treemapInputs.Add(new TreemapInput(
                    fn,
                    FormatBytes(f.Bytes),
                    f.Bytes,
                    Palette[idx++ % Palette.Length],
                    f.RemotePath));
            }
        }

        if (treemapInputs.Count > 0)
        {
            const double mapW = 302.0;
            const double mapH = 200.0;
            var mapCanvas = new Canvas
            {
                Width = mapW,
                Height = mapH,
                ClipToBounds = true,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 10)
            };

            var hoverTipText = new TextBlock
            {
                FontSize = 11,
                Foreground = Brushes.White,
                TextWrapping = TextWrapping.NoWrap
            };
            var hoverTipBorder = new Border
            {
                CornerRadius = new CornerRadius(7),
                Padding = new Thickness(8, 5, 8, 5),
                Background = new SolidColorBrush(Color.FromArgb(238, 15, 22, 36)),
                BorderBrush = FluentTheme.BorderBrushStrong,
                BorderThickness = new Thickness(1),
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed,
                Effect = new DropShadowEffect { BlurRadius = 10, ShadowDepth = 3, Opacity = 0.35 },
                Child = hoverTipText
            };

            double sumWeights = Math.Max(1.0, treemapInputs.Sum(x => x.Weight));
            var cells = SquarifiedTreemap.Layout(treemapInputs, mapW, mapH);
            foreach (var cell in cells)
            {
                if (cell.Bounds.Width < 3 || cell.Bounds.Height < 3) continue;
                var tile = new Border
                {
                    Width = Math.Max(2, cell.Bounds.Width - 2),
                    Height = Math.Max(2, cell.Bounds.Height - 2),
                    CornerRadius = new CornerRadius(5),
                    Background = new SolidColorBrush(Color.FromArgb(210, cell.Item.Color.R, cell.Item.Color.G, cell.Item.Color.B)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(72, 255, 255, 255)),
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(5, 3, 5, 3),
                    ClipToBounds = true,
                    Cursor = Cursors.Hand
                };

                if (cell.Bounds.Width >= 42 && cell.Bounds.Height >= 24)
                {
                    var lbl = new StackPanel();
                    lbl.Children.Add(new TextBlock
                    {
                        Text = cell.Item.Label,
                        FontSize = 10.5,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = Brushes.White,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    });
                    if (cell.Bounds.Height >= 38)
                    {
                        lbl.Children.Add(new TextBlock
                        {
                            Text = FormatBytes((ulong)cell.Item.Weight),
                            FontSize = 9.5,
                            Foreground = new SolidColorBrush(Color.FromArgb(215, 255, 255, 255))
                        });
                    }
                    tile.Child = lbl;
                }

                var captured = cell.Item;
                tile.MouseMove += (_, e) =>
                {
                    double pct = captured.Weight / sumWeights * 100.0;
                    hoverTipText.Text = $"{captured.Label}  ·  {FormatBytes((ulong)captured.Weight)} ({pct:F1}%)\n{captured.Subtitle}";
                    hoverTipBorder.Visibility = Visibility.Visible;
                    hoverTipBorder.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    Point pt = e.GetPosition(mapCanvas);
                    double tx = Math.Clamp(pt.X + 10, 2, Math.Max(2, mapW - hoverTipBorder.DesiredSize.Width - 2));
                    double ty = pt.Y + 14 + hoverTipBorder.DesiredSize.Height > mapH
                        ? Math.Max(2, pt.Y - hoverTipBorder.DesiredSize.Height - 8)
                        : pt.Y + 14;
                    Canvas.SetLeft(hoverTipBorder, tx);
                    Canvas.SetTop(hoverTipBorder, ty);
                };
                tile.MouseLeave += (_, _) => hoverTipBorder.Visibility = Visibility.Collapsed;
                tile.MouseLeftButtonDown += (_, _) =>
                {
                    string tag = captured.TagPath ?? "";
                    if (tag.StartsWith("app:", StringComparison.Ordinal))
                    {
                        onOpenApp(tag["app:".Length..], captured.Label);
                    }
                    else if (!string.IsNullOrEmpty(tag))
                    {
                        onRevealInExplorer(tag);
                    }
                };

                Canvas.SetLeft(tile, cell.Bounds.X + 1);
                Canvas.SetTop(tile, cell.Bounds.Y + 1);
                mapCanvas.Children.Add(tile);
            }
            mapCanvas.Children.Add(hoverTipBorder);
            rootStack.Children.Add(mapCanvas);
        }

        // 3. Per-App Storage List (App + Data + Cache)
        if (apps.Count > 0 && (showAppsFirst || categoryTitle.Contains("全部", StringComparison.Ordinal)))
        {
            rootStack.Children.Add(new TextBlock
            {
                Text = "应用存储明细 (安装包 + 用户数据 + 缓存)",
                FontSize = 11.5,
                FontWeight = FontWeights.Bold,
                Foreground = FluentTheme.TextSecondaryBrush,
                Margin = new Thickness(0, 2, 0, 6)
            });

            ulong maxAppBytes = Math.Max(1UL, apps.Max(a => a.TotalBytes));
            foreach (var app in apps.OrderByDescending(a => a.TotalBytes).Take(25))
            {
                rootStack.Children.Add(BuildAppRow(serial, app, maxAppBytes, onOpenApp));
            }
        }

        // 4. Largest Files List (Reveal in Explorer & Delete)
        if (files.Count > 0 && (!showAppsFirst || apps.Count == 0))
        {
            rootStack.Children.Add(new TextBlock
            {
                Text = "大文件与目录明细",
                FontSize = 11.5,
                FontWeight = FontWeights.Bold,
                Foreground = FluentTheme.TextSecondaryBrush,
                Margin = new Thickness(0, 4, 0, 6)
            });

            foreach (var file in files.OrderByDescending(f => f.Bytes).Take(25))
            {
                rootStack.Children.Add(BuildFileRow(serial, file, onRevealInExplorer));
            }
        }

        Child = rootStack;
    }

    private static Border BuildAppRow(
        string serial,
        AppStorageItem app,
        ulong maxBytes,
        Action<string, string> onOpenApp)
    {
        var bmp = MeldClientController.Instance.GetOrDecodeAppIcon(app.PackageName, null);
        var stack = new StackPanel();

        var topDock = new DockPanel();
        var uninstallBtn = new Button
        {
            Style = FluentTheme.TryGetStyle("FluentCapsuleButton"),
            Height = 22,
            Padding = new Thickness(7, 1, 7, 1),
            Content = "卸载应用",
            FontSize = 10.5,
            Foreground = new SolidColorBrush(Color.FromRgb(252, 165, 165)),
            ToolTip = $"请求卸载 {app.Label} ({app.PackageName})"
        };
        uninstallBtn.Click += (_, _) =>
        {
            MeldClientController.Instance.SendControl(serial, new
            {
                type = "uninstall_package_request",
                package_name = app.PackageName
            });
            uninstallBtn.IsEnabled = false;
            uninstallBtn.Content = "已发送卸载";
        };
        DockPanel.SetDock(uninstallBtn, Dock.Right);
        topDock.Children.Add(uninstallBtn);

        var openBtn = new Button
        {
            Style = FluentTheme.TryGetStyle("FluentCapsuleButton"),
            Height = 22,
            Padding = new Thickness(7, 1, 7, 1),
            Margin = new Thickness(0, 0, 4, 0),
            Content = "打开",
            FontSize = 10.5
        };
        openBtn.Click += (_, _) => onOpenApp(app.PackageName, app.Label);
        DockPanel.SetDock(openBtn, Dock.Right);
        topDock.Children.Add(openBtn);

        if (bmp != null)
        {
            var img = new Image { Source = bmp, Width = 18, Height = 18, Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(img, Dock.Left);
            topDock.Children.Add(img);
        }

        topDock.Children.Add(new TextBlock
        {
            Text = $"{app.Label} · {FormatBytes(app.TotalBytes)}",
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = FluentTheme.TextPrimaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        });
        stack.Children.Add(topDock);

        stack.Children.Add(new TextBlock
        {
            Text = $"程序 {FormatBytes(app.AppBytes)}  |  数据 {FormatBytes(app.DataBytes)}  |  缓存 {FormatBytes(app.CacheBytes)}",
            FontSize = 10,
            Foreground = FluentTheme.TextSecondaryBrush,
            Margin = new Thickness(0, 3, 0, 4)
        });

        double barRatio = Math.Clamp((double)app.TotalBytes / maxBytes, 0.04, 1.0);
        stack.Children.Add(new Border
        {
            Height = 4,
            CornerRadius = new CornerRadius(2),
            Background = FluentTheme.CanvasBrush,
            Child = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                Width = Math.Round(270.0 * barRatio),
                CornerRadius = new CornerRadius(2),
                Background = FluentTheme.AccentBrush
            }
        });

        return new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = FluentTheme.SurfaceBrush,
            BorderBrush = FluentTheme.BorderBrushSubtle,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(9, 7, 9, 7),
            Margin = new Thickness(0, 0, 0, 5),
            Child = stack
        };
    }

    private static Border BuildFileRow(string serial, FileStorageItem file, Action<string> onReveal)
    {
        var rowBorder = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = FluentTheme.SurfaceBrush,
            BorderBrush = FluentTheme.BorderBrushSubtle,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(9, 7, 9, 7),
            Margin = new Thickness(0, 0, 0, 5)
        };

        var dock = new DockPanel();
        var delBtn = new Button
        {
            Style = FluentTheme.TryGetStyle("FluentRailButton"),
            Width = 24,
            Height = 24,
            Content = FluentTheme.Icon(FluentIconKind.Trash, 11.5, FluentTheme.TextSecondaryBrush),
            ToolTip = "从手机删除此文件"
        };
        delBtn.Click += (_, _) =>
        {
            MeldClientController.Instance.SendControl(serial, new
            {
                type = "fs_mutate_request",
                req_id = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                op = "delete",
                path = file.RemotePath
            });
            rowBorder.Visibility = Visibility.Collapsed;
        };
        DockPanel.SetDock(delBtn, Dock.Right);
        dock.Children.Add(delBtn);

        var revealBtn = new Button
        {
            Style = FluentTheme.TryGetStyle("FluentCapsuleButton"),
            Height = 23,
            Padding = new Thickness(8, 1, 8, 1),
            Margin = new Thickness(0, 0, 4, 0),
            Content = "在资源管理器定位",
            FontSize = 10.5
        };
        revealBtn.Click += (_, _) => onReveal(file.RemotePath);
        DockPanel.SetDock(revealBtn, Dock.Right);
        dock.Children.Add(revealBtn);

        string name = Path.GetFileName(file.RemotePath);
        if (string.IsNullOrEmpty(name)) name = file.RemotePath;

        var infoStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        infoStack.Children.Add(new TextBlock
        {
            Text = $"{name}  ({FormatBytes(file.Bytes)})",
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = FluentTheme.TextPrimaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        infoStack.Children.Add(new TextBlock
        {
            Text = file.RemotePath,
            FontSize = 9.5,
            Foreground = FluentTheme.TextMutedBrush,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        dock.Children.Add(infoStack);

        rowBorder.Child = dock;
        return rowBorder;
    }

    public static string FormatBytes(ulong bytes)
    {
        if (bytes >= 1024UL * 1024 * 1024) return $"{bytes / (1024.0 * 1024 * 1024):F1} GB";
        if (bytes >= 1024UL * 1024) return $"{bytes / (1024.0 * 1024):F1} MB";
        if (bytes >= 1024UL) return $"{bytes / 1024.0:F0} KB";
        return $"{bytes} B";
    }
}
