using System.ComponentModel;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using OpenMeld.Desktop.Interop;
using OpenMeld.Desktop.Services;

namespace OpenMeld.Desktop.Windows;

/// <summary>
/// Multi-APK / APKS / APKM / XAPK sequential batch installer queue window (1:1 PackageBatch.cs parity).
/// Opened automatically when dropping 2+ package archives onto MainWindow or PackageWindow.
/// </summary>
public sealed class PackageBatchWindow : Window
{
    private enum BatchItemState
    {
        Pending,
        Installing,
        Installed,
        Failed,
        Skipped
    }

    private sealed class BatchEntry
    {
        public required string FilePath { get; init; }
        public BatchItemState State { get; set; } = BatchItemState.Pending;
        public string InstalledPackageName { get; set; } = "";
        public string InstalledLabel { get; set; } = "";
        public string ErrorText { get; set; } = "";
        public required TextBlock StatusText { get; init; }
        public required ContentControl ActionSlot { get; init; }
    }

    private readonly List<BatchEntry> _entries = new();
    private readonly ComboBox _deviceCombo = new() { Width = 220 };
    private readonly TextBlock _summaryLabel;
    private readonly Button _primaryBtn;
    private readonly Button _cancelBtn;

    private string? _preferredSerial;
    private bool _isRunning;
    private bool _hasStarted;
    private bool _stopAfterCurrent;

    public PackageBatchWindow(IReadOnlyList<string> packagePaths, string? preferredSerial = null)
    {
        _preferredSerial = preferredSerial;

        var uniquePaths = packagePaths
            .Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        Title = $"批量安装队列 ({uniquePaths.Count} 个安装包)";
        Icon = FluentTheme.BrandAppIconImageSource;
        Width = 510;
        Height = 460;
        MinWidth = 440;
        MinHeight = 360;
        Background = FluentTheme.CanvasBrush;
        Foreground = FluentTheme.TextPrimaryBrush;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var outer = new Grid { Margin = new Thickness(18, 16, 18, 16) };
        outer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Subtitle & Device row
        outer.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // Queue list
        outer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Action bar

        var topStack = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
        _summaryLabel = new TextBlock
        {
            Text = $"准备按顺序流式安装 {uniquePaths.Count} 个 Android 应用包：",
            FontSize = 12.5,
            Foreground = FluentTheme.TextSecondaryBrush,
            Margin = new Thickness(0, 0, 0, 10)
        };
        topStack.Children.Add(_summaryLabel);

        var targetDock = new DockPanel();
        targetDock.Children.Add(new TextBlock
        {
            Text = "安装到设备：",
            FontSize = 12,
            Foreground = FluentTheme.TextSecondaryBrush,
            VerticalAlignment = VerticalAlignment.Center
        });
        DockPanel.SetDock(_deviceCombo, Dock.Right);
        targetDock.Children.Add(_deviceCombo);
        topStack.Children.Add(targetDock);

        Grid.SetRow(topStack, 0);
        outer.Children.Add(topStack);

        var listStack = new StackPanel();
        foreach (string path in uniquePaths)
        {
            listStack.Children.Add(BuildQueueRow(path));
        }

        var listCard = new Border
        {
            CornerRadius = new CornerRadius(11),
            Background = FluentTheme.SurfaceBrush,
            BorderBrush = FluentTheme.BorderBrushSubtle,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 6, 10, 6),
            Child = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = listStack
            }
        };
        Grid.SetRow(listCard, 1);
        outer.Children.Add(listCard);

        var bottomDock = new DockPanel { Margin = new Thickness(0, 14, 0, 0) };
        var btnRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        _cancelBtn = new Button
        {
            Content = "取消",
            Padding = new Thickness(16, 7, 16, 7),
            Margin = new Thickness(0, 0, 8, 0)
        };
        _cancelBtn.Click += (_, _) =>
        {
            if (!_isRunning) Close();
        };
        btnRow.Children.Add(_cancelBtn);

        _primaryBtn = new Button
        {
            Style = FluentTheme.TryGetStyle("FluentPrimaryButton"),
            Content = "开始批量安装",
            Padding = new Thickness(18, 7, 18, 7)
        };
        _primaryBtn.Click += OnPrimaryClicked;
        btnRow.Children.Add(_primaryBtn);

        DockPanel.SetDock(btnRow, Dock.Right);
        bottomDock.Children.Add(btnRow);
        Grid.SetRow(bottomDock, 2);
        outer.Children.Add(bottomDock);

        Content = outer;

        SourceInitialized += (_, _) =>
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            NativeMethods.om_window_apply_fluent_chrome(hwnd, 1);
        };
        Loaded += async (_, _) =>
        {
            await PopulateDevicesAsync();
            UpdateActionButtons();
        };
    }

    public static void Open(IReadOnlyList<string> packagePaths, string? preferredSerial = null)
    {
        var valid = packagePaths
            .Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p))
            .ToArray();
        if (valid.Length == 0) return;
        if (valid.Length == 1)
        {
            PackageWindow.Open(valid[0], preferredSerial);
            return;
        }
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            var win = new PackageBatchWindow(valid, preferredSerial);
            win.Show();
            win.Activate();
        });
    }

    private string SelectedSerial => (_deviceCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";

    private Border BuildQueueRow(string filePath)
    {
        var grid = new Grid { Margin = new Thickness(2, 6, 2, 6) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var pkgIcon = FluentTheme.Icon(FluentIconKind.Package, 17.0, FluentTheme.AccentBrush);
        pkgIcon.Margin = new Thickness(2, 0, 10, 0);
        Grid.SetColumn(pkgIcon, 0);
        grid.Children.Add(pkgIcon);

        string extLabel = Path.GetExtension(filePath).TrimStart('.').ToUpperInvariant();
        var fi = new FileInfo(filePath);
        var statusText = new TextBlock
        {
            Text = $"{extLabel} · {fi.Length / (1024.0 * 1024.0):F2} MB · 等待安装",
            FontSize = 11,
            Foreground = FluentTheme.TextSecondaryBrush,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 0)
        };

        var infoStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        infoStack.Children.Add(new TextBlock
        {
            Text = Path.GetFileName(filePath),
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = FluentTheme.TextPrimaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = filePath
        });
        infoStack.Children.Add(statusText);
        Grid.SetColumn(infoStack, 1);
        grid.Children.Add(infoStack);

        var actionSlot = new ContentControl { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        Grid.SetColumn(actionSlot, 2);
        grid.Children.Add(actionSlot);

        _entries.Add(new BatchEntry
        {
            FilePath = filePath,
            StatusText = statusText,
            ActionSlot = actionSlot
        });

        return new Border
        {
            BorderBrush = FluentTheme.BorderBrushSubtle,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(2, 2, 2, 4),
            Child = grid
        };
    }

    private async Task PopulateDevicesAsync()
    {
        PopulateDevicesFromSnapshot(MeldClientController.Instance.GetCachedAdbDevices());
        if (_deviceCombo.Items.Count == 0)
        {
            var res = await MeldClientController.Instance.ListAdbDevicesAsync();
            PopulateDevicesFromSnapshot(res?["data"]?.AsArray());
        }
    }

    private void PopulateDevicesFromSnapshot(JsonArray? adb)
    {
        _deviceCombo.Items.Clear();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var d in MeldClientController.Instance.GetConnectedDevices())
        {
            seen.Add(d.Serial);
            string nick = MeldPreferences.Instance.GetDeviceDisplayName(d.Serial, d.Model);
            var item = new ComboBoxItem { Tag = d.Serial, Content = $"{nick} ({d.Serial})" };
            _deviceCombo.Items.Add(item);
            if (d.Serial == _preferredSerial || _deviceCombo.SelectedItem == null) _deviceCombo.SelectedItem = item;
        }
        if (adb != null)
        {
            foreach (var d in adb)
            {
                string ser = d?["serial"]?.GetValue<string>() ?? "";
                string st = d?["state"]?.GetValue<string>() ?? "";
                if (string.IsNullOrEmpty(ser) || st != "device" || !seen.Add(ser)) continue;
                string mdl = d?["model"]?.GetValue<string>() ?? ser;
                var item = new ComboBoxItem { Tag = ser, Content = $"{mdl} ({ser})" };
                _deviceCombo.Items.Add(item);
                if (ser == _preferredSerial || _deviceCombo.SelectedItem == null) _deviceCombo.SelectedItem = item;
            }
        }
    }

    private async void OnPrimaryClicked(object sender, RoutedEventArgs e)
    {
        if (_isRunning)
        {
            _stopAfterCurrent = true;
            _primaryBtn.IsEnabled = false;
            _summaryLabel.Text = "将在当前安装包写入完成后停止后续队列...";
            return;
        }

        if (_hasStarted)
        {
            Close();
            return;
        }

        string serial = SelectedSerial;
        if (string.IsNullOrEmpty(serial))
        {
            await PopulateDevicesAsync();
            serial = SelectedSerial;
        }
        if (string.IsNullOrEmpty(serial))
        {
            _summaryLabel.Text = "未找到已连接的 Android 设备，请先在主面板连接手机。";
            return;
        }

        _hasStarted = true;
        _isRunning = true;
        _deviceCombo.IsEnabled = false;
        _cancelBtn.Visibility = Visibility.Collapsed;
        UpdateActionButtons();

        int installedCount = 0;
        for (int i = 0; i < _entries.Count; i++)
        {
            var entry = _entries[i];
            if (_stopAfterCurrent)
            {
                entry.State = BatchItemState.Skipped;
                entry.StatusText.Text = "已跳过";
                continue;
            }

            entry.State = BatchItemState.Installing;
            entry.StatusText.Foreground = FluentTheme.AccentBrush;
            entry.StatusText.Text = "正在流式安装...";
            _summaryLabel.Text = $"正在安装 ({i + 1} / {_entries.Count})：{Path.GetFileName(entry.FilePath)}";
            UpdateActionButtons();

            var (inspectNode, installNode) = await Task.Run(() =>
            {
                JsonNode? meta = null;
                try { meta = MeldClientController.Instance.InspectPackage(entry.FilePath); } catch { }
                JsonNode? res = MeldClientController.Instance.InstallPackage(serial, entry.FilePath);
                return (meta, res);
            });

            if (installNode?["ok"]?.GetValue<bool>() == true)
            {
                installedCount++;
                entry.State = BatchItemState.Installed;
                entry.InstalledPackageName = inspectNode?["data"]?["package_name"]?.GetValue<string>()
                    ?? installNode?["data"]?["package_name"]?.GetValue<string>()
                    ?? "";
                entry.InstalledLabel = inspectNode?["data"]?["app_label"]?.GetValue<string>()
                    ?? Path.GetFileNameWithoutExtension(entry.FilePath);
                entry.StatusText.Foreground = FluentTheme.SuccessBrush;
                entry.StatusText.Text = "安装成功";

                if (!string.IsNullOrEmpty(entry.InstalledPackageName))
                {
                    string capturedPkg = entry.InstalledPackageName;
                    string capturedLbl = entry.InstalledLabel;
                    var launchBtn = new Button
                    {
                        Style = FluentTheme.TryGetStyle("FluentCapsuleButton"),
                        Height = 25,
                        Padding = new Thickness(10, 2, 10, 2),
                        Content = "启动"
                    };
                    launchBtn.Click += (_, _) =>
                    {
                        MeldClientController.Instance.RequestOpenFusionApp(serial, capturedPkg, capturedLbl);
                    };
                    entry.ActionSlot.Content = launchBtn;
                }
            }
            else
            {
                entry.State = BatchItemState.Failed;
                entry.ErrorText = installNode?["error"]?.GetValue<string>() ?? "安装失败";
                entry.StatusText.Foreground = FluentTheme.DangerBrush;
                entry.StatusText.Text = $"安装失败：{entry.ErrorText}";
            }
        }

        if (installedCount > 0)
        {
            MeldClientController.Instance.SendControl(serial, new { type = "list_apps_request", include_icons = true });
        }

        _isRunning = false;
        _summaryLabel.Text = $"批量安装完成：成功 {installedCount} / {_entries.Count} 个安装包";
        UpdateActionButtons();
    }

    private void UpdateActionButtons()
    {
        if (_isRunning)
        {
            bool hasPending = _entries.Any(x => x.State == BatchItemState.Pending);
            _primaryBtn.Content = hasPending ? "当前包完成后停止" : "正在收尾...";
            _primaryBtn.IsEnabled = hasPending && !_stopAfterCurrent;
        }
        else if (_hasStarted)
        {
            _primaryBtn.Content = "完成";
            _primaryBtn.IsEnabled = true;
        }
        else
        {
            _primaryBtn.Content = "开始批量安装";
            _primaryBtn.IsEnabled = _deviceCombo.Items.Count > 0 && _entries.Count > 0;
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_isRunning)
        {
            e.Cancel = true;
            return;
        }
        base.OnClosing(e);
    }
}
