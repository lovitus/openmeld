using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using OpenMeld.Desktop.Interop;
using OpenMeld.Desktop.Services;

namespace OpenMeld.Desktop.Windows;

/// <summary>
/// Standalone 720 x 560 AndroMeld-parity PackageWindow opened on .apk/.apks/.apkm/.xapk drop or --inspect-apk CLI arg.
/// Displays app icon, 16 KB ELF page-alignment compatibility badge, native ABIs, permissions, SHA-256 signer,
/// device selector, and 1-click streaming install -> "立即打开".
/// </summary>
public sealed class PackageWindow : Window
{
    private static readonly SolidColorBrush BgWindow = new(Color.FromRgb(15, 20, 32));
    private static readonly SolidColorBrush BgCard = new(Color.FromRgb(26, 35, 51));
    private static readonly SolidColorBrush BorderSubtle = new(Color.FromArgb(55, 148, 163, 184));
    private static readonly SolidColorBrush AccentBlue = new(Color.FromRgb(59, 130, 246));
    private static readonly SolidColorBrush SuccessGreen = new(Color.FromRgb(34, 197, 94));
    private static readonly SolidColorBrush TextPrimary = new(Color.FromRgb(248, 250, 252));
    private static readonly SolidColorBrush TextSecondary = new(Color.FromRgb(148, 163, 184));

    private readonly string _packagePath;
    private string? _preferredSerial;
    private string _installedPackageName = "";
    private string _installedAppLabel = "";
    private BitmapSource? _resolvedIcon;
    private bool _isInstalled;
    private bool _isInstalling;

    private readonly Grid _bodyHost = new();
    private readonly ComboBox _deviceCombo = new() { Width = 240, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button _actionBtn;
    private readonly TextBlock _statusLabel;

    public static event Action<string, string, string, ImageSource?>? LaunchInstalledAppRequested;

    public PackageWindow(string packagePath, string? preferredSerial = null)
    {
        _packagePath = packagePath;
        _preferredSerial = preferredSerial;

        Title = $"安装包检查器 — {Path.GetFileName(packagePath)}";
        Width = 720;
        Height = 560;
        MinWidth = 660;
        MinHeight = 500;
        Background = BgWindow;
        Foreground = TextPrimary;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        AllowDrop = true;

        var outer = new Grid { Margin = new Thickness(22, 18, 22, 18) };
        outer.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        outer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        Grid.SetRow(_bodyHost, 0);
        outer.Children.Add(_bodyHost);

        // Bottom Install & Device Selector Bar
        var bottomBorder = new Border
        {
            Background = BgCard,
            BorderBrush = BorderSubtle,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(14, 10, 14, 10),
            Margin = new Thickness(0, 14, 0, 0)
        };
        var bottomDock = new DockPanel();

        _actionBtn = new Button
        {
            Content = "⬇ 安装到手机",
            Foreground = Brushes.White,
            Background = AccentBlue,
            BorderThickness = new Thickness(0),
            FontWeight = FontWeights.SemiBold,
            FontSize = 13.5,
            Padding = new Thickness(20, 8, 20, 8),
            Cursor = Cursors.Hand,
            IsEnabled = false
        };
        _actionBtn.Click += OnPrimaryActionClicked;
        DockPanel.SetDock(_actionBtn, Dock.Right);
        bottomDock.Children.Add(_actionBtn);

        var leftRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        leftRow.Children.Add(new TextBlock
        {
            Text = "目标设备：",
            Foreground = TextSecondary,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0)
        });
        leftRow.Children.Add(_deviceCombo);
        _statusLabel = new TextBlock
        {
            Text = "正在解析安装包...",
            Foreground = TextSecondary,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 12, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        leftRow.Children.Add(_statusLabel);
        bottomDock.Children.Add(leftRow);

        bottomBorder.Child = bottomDock;
        Grid.SetRow(bottomBorder, 1);
        outer.Children.Add(bottomBorder);

        Content = outer;

        Drop += (_, e) =>
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop)
                && e.Data.GetData(DataFormats.FileDrop) is string[] dropped
                && dropped.Length > 0)
            {
                string ext = Path.GetExtension(dropped[0]).ToLowerInvariant();
                if (ext is ".apk" or ".apks" or ".apkm" or ".xapk")
                {
                    Open(dropped[0], SelectedDeviceSerial);
                }
            }
        };

        SourceInitialized += (_, _) =>
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            NativeMethods.om_window_apply_fluent_chrome(hwnd, 1);
        };

        Loaded += async (_, _) =>
        {
            PopulateDeviceChoices();
            await LoadAndRenderPackageAsync();
        };
    }

    public string SelectedDeviceSerial => (_deviceCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";

    public static void Open(string packagePath, string? preferredSerial = null)
    {
        if (string.IsNullOrWhiteSpace(packagePath) || !File.Exists(packagePath)) return;
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            var win = new PackageWindow(packagePath, preferredSerial);
            win.Show();
            win.Activate();
        });
    }

    private void PopulateDeviceChoices()
    {
        _deviceCombo.Items.Clear();
        var connected = MeldClientController.Instance.GetConnectedDevices();
        foreach (var d in connected)
        {
            string nick = MeldPreferences.Instance.GetDeviceDisplayName(d.Serial, d.Model);
            var item = new ComboBoxItem
            {
                Tag = d.Serial,
                Content = $"{nick} ({d.Serial})"
            };
            _deviceCombo.Items.Add(item);
            if (d.Serial == _preferredSerial || _deviceCombo.SelectedItem == null)
            {
                _deviceCombo.SelectedItem = item;
            }
        }

        if (_deviceCombo.Items.Count == 0)
        {
            var adbList = MeldClientController.Instance.ListAdbDevices()?["data"]?.AsArray();
            if (adbList != null)
            {
                foreach (var d in adbList)
                {
                    string ser = d?["serial"]?.GetValue<string>() ?? "";
                    string state = d?["state"]?.GetValue<string>() ?? "";
                    if (string.IsNullOrEmpty(ser) || state != "device") continue;
                    string model = d?["model"]?.GetValue<string>() ?? ser;
                    var item = new ComboBoxItem { Tag = ser, Content = $"{model} ({ser})" };
                    _deviceCombo.Items.Add(item);
                    if (ser == _preferredSerial || _deviceCombo.SelectedItem == null)
                    {
                        _deviceCombo.SelectedItem = item;
                    }
                }
            }
        }
    }

    private async Task LoadAndRenderPackageAsync()
    {
        _bodyHost.Children.Clear();
        _bodyHost.Children.Add(new TextBlock
        {
            Text = "⏳ 正在解析 AndroidManifest、ELF 16 KB 页对齐与证书签名...",
            Foreground = TextSecondary,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 14
        });

        var (node, elfProbe) = await Task.Run(() =>
        {
            JsonNode? inspected = null;
            try { inspected = MeldClientController.Instance.InspectPackage(_packagePath); } catch { }
            var probe = ProbeArchiveElf16KbAndIcon(_packagePath);
            return (inspected, probe);
        });

        _bodyHost.Children.Clear();
        var data = node?["data"];
        if (data == null && !File.Exists(_packagePath))
        {
            _statusLabel.Text = "文件不存在或读取失败";
            return;
        }

        var fi = new FileInfo(_packagePath);
        string pkg = data?["package_name"]?.GetValue<string>() ?? "";
        string label = data?["app_label"]?.GetValue<string>() ?? Path.GetFileNameWithoutExtension(_packagePath);
        string ver = data?["version_name"]?.GetValue<string>() ?? "1.0";
        int minSdk = data?["min_sdk"]?.GetValue<int>() ?? 21;
        int targetSdk = data?["target_sdk"]?.GetValue<int>() ?? 34;
        string fmt = (data?["container_format"]?.GetValue<string>() ?? Path.GetExtension(_packagePath).TrimStart('.')).ToUpperInvariant();
        string sha256 = data?["sha256_fingerprint"]?.GetValue<string>()
                        ?? data?["signature_sha256"]?.GetValue<string>()
                        ?? "APK Signature Scheme v2/v3";
        var abis = data?["supported_abis"]?.AsArray().Select(x => x?.GetValue<string>() ?? "").Where(s => s.Length > 0).ToList()
                   ?? elfProbe.DetectedAbis;

        bool? supports16Kb = data?["supports_16kb"]?.GetValue<bool>()
                             ?? data?["supports_16kb_pages"]?.GetValue<bool>()
                             ?? elfProbe.Supports16KbPages;

        _installedPackageName = pkg;
        _installedAppLabel = label;
        _resolvedIcon = elfProbe.IconBitmap;
        if (_resolvedIcon == null && !string.IsNullOrEmpty(data?["icon_png_b64"]?.GetValue<string>()))
        {
            _resolvedIcon = MeldClientController.Instance.GetOrDecodeAppIcon(pkg, data!["icon_png_b64"]!.GetValue<string>());
        }

        var contentGrid = new Grid();
        contentGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        contentGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Header Row (82x82 icon + badges)
        var headerDock = new DockPanel { Margin = new Thickness(0, 0, 0, 16) };
        FrameworkElement iconView;
        if (_resolvedIcon != null)
        {
            iconView = new Border
            {
                Width = 82,
                Height = 82,
                CornerRadius = new CornerRadius(18),
                ClipToBounds = true,
                Background = BgCard,
                Margin = new Thickness(0, 0, 16, 0),
                Child = new Image { Source = _resolvedIcon, Width = 82, Height = 82, Stretch = Stretch.UniformToFill }
            };
        }
        else
        {
            iconView = new Border
            {
                Width = 82,
                Height = 82,
                CornerRadius = new CornerRadius(18),
                Background = new SolidColorBrush(Color.FromArgb(60, 59, 130, 246)),
                BorderBrush = AccentBlue,
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 16, 0),
                Child = new TextBlock
                {
                    Text = "📦",
                    FontSize = 36,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
        }
        DockPanel.SetDock(iconView, Dock.Left);
        headerDock.Children.Add(iconView);

        var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 20,
            FontWeight = FontWeights.Bold,
            Foreground = TextPrimary,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        titleStack.Children.Add(new TextBlock
        {
            Text = string.IsNullOrEmpty(pkg) ? Path.GetFileName(_packagePath) : $"{pkg}  ·  v{ver}",
            FontSize = 12.5,
            Foreground = TextSecondary,
            Margin = new Thickness(0, 3, 0, 8)
        });

        var badgeRow = new WrapPanel();
        badgeRow.Children.Add(MakeBadge(fmt, AccentBlue));
        badgeRow.Children.Add(MakeBadge($"{fi.Length / (1024.0 * 1024.0):F2} MB", new SolidColorBrush(Color.FromRgb(71, 85, 105))));
        if (supports16Kb == null)
        {
            badgeRow.Children.Add(MakeBadge("✅ 纯 DEX (兼容 16 KB 页)", SuccessGreen));
        }
        else if (supports16Kb == true)
        {
            badgeRow.Children.Add(MakeBadge("✅ 支持 16 KB 页对齐", SuccessGreen));
        }
        else
        {
            badgeRow.Children.Add(MakeBadge("⚠️ 4 KB 页对齐 (.so 未对齐 16 KB)", new SolidColorBrush(Color.FromRgb(217, 119, 6))));
        }
        if (elfProbe.SplitCount > 1)
        {
            badgeRow.Children.Add(MakeBadge($"{elfProbe.SplitCount} 个 Split 分包", AccentBlue));
        }
        if (elfProbe.HasObb)
        {
            badgeRow.Children.Add(MakeBadge("含 OBB 数据包", AccentBlue));
        }
        titleStack.Children.Add(badgeRow);
        headerDock.Children.Add(titleStack);

        Grid.SetRow(headerDock, 0);
        contentGrid.Children.Add(headerDock);

        // Two-Column Details & Permissions Panels
        var panelsGrid = new Grid();
        panelsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.05, GridUnitType.Star) });
        panelsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        panelsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });

        // Left Card: Permissions
        var permCard = MakeSectionCard("🔐 声明权限列表");
        var permStack = new StackPanel();
        if (data?["permissions"] is JsonArray perms && perms.Count > 0)
        {
            foreach (var p in perms.Take(80))
            {
                string pName = p?["name"]?.GetValue<string>() ?? "";
                string risk = p?["risk_level"]?.GetValue<string>() ?? "normal";
                string desc = p?["description_zh"]?.GetValue<string>() ?? pName.Split('.').LastOrDefault() ?? pName;
                Brush dot = risk == "high"
                    ? new SolidColorBrush(Color.FromRgb(248, 113, 113))
                    : (risk == "medium" ? new SolidColorBrush(Color.FromRgb(250, 204, 21)) : TextSecondary);

                var row = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };
                row.Children.Add(new TextBlock { Text = $"• {desc}", Foreground = dot, FontSize = 12.5, FontWeight = FontWeights.SemiBold });
                row.Children.Add(new TextBlock { Text = pName, Foreground = TextSecondary, FontSize = 10.5, Margin = new Thickness(10, 1, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis });
                permStack.Children.Add(row);
            }
        }
        else
        {
            permStack.Children.Add(new TextBlock
            {
                Text = "未声明额外敏感运行时权限",
                Foreground = TextSecondary,
                FontSize = 12.5
            });
        }
        permCard.ScrollBody.Content = permStack;
        Grid.SetColumn(permCard.Card, 0);
        panelsGrid.Children.Add(permCard.Card);

        // Right Card: ABIs, SDK & SHA-256 Signer
        var detailCard = MakeSectionCard("🧬 架构兼容性与证书签名");
        var detailStack = new StackPanel();
        AddKvRow(detailStack, "容器格式", fmt);
        AddKvRow(detailStack, "文件大小", $"{fi.Length:N0} 字节 ({fi.Length / (1024.0 * 1024.0):F2} MB)");
        AddKvRow(detailStack, "SDK 要求", $"minSdk {minSdk}  ·  targetSdk {targetSdk}");
        AddKvRow(detailStack, "原生 ABI", abis.Count > 0 ? string.Join(", ", abis) : "通用无架构依赖 (Pure DEX)");
        AddKvRow(detailStack, "16 KB 页对齐", supports16Kb switch
        {
            null => "兼容 (无原生 .so 库)",
            true => "已对齐 (ELF PT_LOAD p_align >= 16 KB)",
            false => "传统 4 KB 对齐 (Android 15+ 16KB 内核需留意)"
        });

        detailStack.Children.Add(new Separator { Margin = new Thickness(0, 10, 0, 10), Background = BorderSubtle });
        detailStack.Children.Add(new TextBlock
        {
            Text = "签名证书 SHA-256 指纹：",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = TextPrimary,
            Margin = new Thickness(0, 0, 0, 4)
        });
        var sigBox = new TextBox
        {
            Text = sha256,
            IsReadOnly = true,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11,
            Background = new SolidColorBrush(Color.FromArgb(90, 15, 23, 42)),
            Foreground = TextSecondary,
            BorderBrush = BorderSubtle,
            Padding = new Thickness(8, 6, 8, 6)
        };
        detailStack.Children.Add(sigBox);

        var copySigBtn = new Button
        {
            Content = "📋 复制 SHA-256 签名",
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 6, 0, 0),
            Padding = new Thickness(10, 4, 10, 4),
            FontSize = 11.5,
            Foreground = TextPrimary,
            Background = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)),
            BorderBrush = BorderSubtle,
            Cursor = Cursors.Hand
        };
        copySigBtn.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(sha256);
                MeldClientController.Instance.ClipboardLedger.RecordWrite(NativeMethods.GetClipboardSequenceNumber());
                _statusLabel.Text = "已复制 SHA-256 指纹";
            }
            catch { }
        };
        detailStack.Children.Add(copySigBtn);

        detailCard.ScrollBody.Content = detailStack;
        Grid.SetColumn(detailCard.Card, 2);
        panelsGrid.Children.Add(detailCard.Card);

        Grid.SetRow(panelsGrid, 1);
        contentGrid.Children.Add(panelsGrid);
        _bodyHost.Children.Add(contentGrid);

        _statusLabel.Text = _deviceCombo.Items.Count > 0 ? "就绪 — 可一键流式安装" : "请先连接一台 Android 设备";
        _actionBtn.IsEnabled = _deviceCombo.Items.Count > 0;
    }

    private async void OnPrimaryActionClicked(object sender, RoutedEventArgs e)
    {
        string serial = SelectedDeviceSerial;
        if (string.IsNullOrEmpty(serial))
        {
            PopulateDeviceChoices();
            serial = SelectedDeviceSerial;
        }
        if (string.IsNullOrEmpty(serial))
        {
            _statusLabel.Text = "❌ 未检测到可用 Android 设备";
            return;
        }

        if (_isInstalled)
        {
            LaunchInstalledApp(serial);
            return;
        }

        if (_isInstalling) return;
        _isInstalling = true;
        _actionBtn.IsEnabled = false;
        _actionBtn.Content = "⏳ 正在流式安装...";
        _statusLabel.Text = "正在通过 ADB Session 流式写入分包与 OBB...";

        var res = await Task.Run(() => MeldClientController.Instance.InstallPackage(serial, _packagePath));
        _isInstalling = false;

        bool ok = res?["ok"]?.GetValue<bool>() == true;
        if (ok)
        {
            _isInstalled = true;
            _actionBtn.IsEnabled = true;
            _actionBtn.Background = SuccessGreen;
            _actionBtn.Content = "🚀 立即打开";
            _statusLabel.Text = "✅ 安装完成！点击「立即打开」直接在桌面窗口运行";
            MeldClientController.Instance.SendControl(serial, new { type = "list_apps_request", include_icons = true });
        }
        else
        {
            _actionBtn.IsEnabled = true;
            _actionBtn.Content = "🔄 重试安装";
            _statusLabel.Text = $"❌ 安装失败：{res?["error"]}";
        }
    }

    private void LaunchInstalledApp(string serial)
    {
        if (string.IsNullOrEmpty(_installedPackageName)) return;
        if (LaunchInstalledAppRequested != null)
        {
            LaunchInstalledAppRequested.Invoke(serial, _installedPackageName, _installedAppLabel, _resolvedIcon);
        }
        else
        {
            var win = new AndroidStreamWindow(serial, -1, true, $"{_installedAppLabel} — OpenMeld", _installedPackageName, _resolvedIcon);
            var vp = win.ComputeCurrentFusionViewport(out bool pinsDensity);
            win.Show();
            MeldClientController.Instance.SendControl(serial, new
            {
                type = "open_meld_app_display",
                package_name = _installedPackageName,
                width = vp.Width,
                height = vp.Height,
                dpi = vp.DensityDpi,
                bitrate_bps = 8_000_000,
                pins_density = pinsDensity
            });
        }
        Close();
    }

    private sealed record ArchiveProbeResult(
        bool? Supports16KbPages,
        List<string> DetectedAbis,
        int SplitCount,
        bool HasObb,
        BitmapSource? IconBitmap);

    /// <summary>
    /// Scans .apk/.xapk/.apks/.apkm ZIP entries to verify ELF PT_LOAD p_align >= 16384 (16 KB page alignment),
    /// collect native ABIs, count split APKs / OBBs, and extract embedded PNG icon without loading whole archives into RAM.
    /// </summary>
    private static ArchiveProbeResult ProbeArchiveElf16KbAndIcon(string path)
    {
        var abis = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool sawAnySo = false;
        bool allSo16KbAligned = true;
        int splitCount = 0;
        bool hasObb = false;
        BitmapSource? iconBmp = null;

        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Read);

            void InspectZipEntries(ZipArchive archive, int depth)
            {
                foreach (var entry in archive.Entries)
                {
                    string fullName = entry.FullName.Replace('\\', '/');
                    string lower = fullName.ToLowerInvariant();

                    if (lower.EndsWith(".obb", StringComparison.Ordinal))
                    {
                        hasObb = true;
                    }
                    else if (depth == 0 && lower.EndsWith(".apk", StringComparison.Ordinal))
                    {
                        splitCount++;
                        if (entry.Length > 0 && entry.Length < 300 * 1024 * 1024)
                        {
                            try
                            {
                                using var nestedStream = entry.Open();
                                using var nestedZip = new ZipArchive(nestedStream, ZipArchiveMode.Read);
                                InspectZipEntries(nestedZip, depth + 1);
                            }
                            catch { }
                        }
                    }
                    else if (lower.StartsWith("lib/", StringComparison.Ordinal) && lower.EndsWith(".so", StringComparison.Ordinal))
                    {
                        string[] parts = fullName.Split('/');
                        if (parts.Length >= 3) abis.Add(parts[1]);
                        sawAnySo = true;
                        if (allSo16KbAligned && !CheckElfEntry16KbAligned(entry))
                        {
                            allSo16KbAligned = false;
                        }
                    }
                    else if (iconBmp == null
                             && entry.Length is > 64 and < 2 * 1024 * 1024
                             && (lower == "icon.png" || (lower.Contains("ic_launcher") && lower.EndsWith(".png", StringComparison.Ordinal))))
                    {
                        try
                        {
                            using var es = entry.Open();
                            using var ms = new MemoryStream();
                            es.CopyTo(ms);
                            ms.Position = 0;
                            var bmp = new BitmapImage();
                            bmp.BeginInit();
                            bmp.CacheOption = BitmapCacheOption.OnLoad;
                            bmp.StreamSource = ms;
                            bmp.EndInit();
                            bmp.Freeze();
                            iconBmp = bmp;
                        }
                        catch { }
                    }
                }
            }

            InspectZipEntries(zip, 0);
        }
        catch { }

        bool? page16Kb = sawAnySo ? allSo16KbAligned : null;
        return new ArchiveProbeResult(page16Kb, abis.OrderBy(x => x).ToList(), splitCount, hasObb, iconBmp);
    }

    private static bool CheckElfEntry16KbAligned(ZipArchiveEntry soEntry)
    {
        try
        {
            using var s = soEntry.Open();
            Span<byte> buf = stackalloc byte[2048];
            int read = 0;
            while (read < buf.Length)
            {
                int n = s.Read(buf[read..]);
                if (n <= 0) break;
                read += n;
            }
            if (read < 64) return true;
            // ELF magic: 0x7F 'E' 'L' 'F'
            if (buf[0] != 0x7F || buf[1] != (byte)'E' || buf[2] != (byte)'L' || buf[3] != (byte)'F') return true;
            byte elfClass = buf[4]; // 1 = ELF32, 2 = ELF64
            bool littleEndian = buf[5] == 1;
            if (!littleEndian) return true;

            if (elfClass == 2)
            {
                ulong phOff = BinaryPrimitives.ReadUInt64LittleEndian(buf.Slice(32, 8));
                ushort phEntSize = BinaryPrimitives.ReadUInt16LittleEndian(buf.Slice(54, 2));
                ushort phNum = BinaryPrimitives.ReadUInt16LittleEndian(buf.Slice(56, 2));
                if (phEntSize < 56 || phNum == 0) return true;

                for (int i = 0; i < Math.Min((int)phNum, 16); i++)
                {
                    int off = (int)phOff + i * phEntSize;
                    if (off + 56 > read) break;
                    uint pType = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(off, 4));
                    if (pType == 1u) // PT_LOAD
                    {
                        ulong pAlign = BinaryPrimitives.ReadUInt64LittleEndian(buf.Slice(off + 48, 8));
                        if (pAlign > 0 && pAlign < 0x4000UL) return false;
                    }
                }
            }
            else if (elfClass == 1)
            {
                uint phOff = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(28, 4));
                ushort phEntSize = BinaryPrimitives.ReadUInt16LittleEndian(buf.Slice(42, 2));
                ushort phNum = BinaryPrimitives.ReadUInt16LittleEndian(buf.Slice(44, 2));
                if (phEntSize < 32 || phNum == 0) return true;

                for (int i = 0; i < Math.Min((int)phNum, 16); i++)
                {
                    int off = (int)phOff + i * phEntSize;
                    if (off + 32 > read) break;
                    uint pType = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(off, 4));
                    if (pType == 1u) // PT_LOAD
                    {
                        uint pAlign = BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(off + 28, 4));
                        if (pAlign > 0 && pAlign < 0x4000u) return false;
                    }
                }
            }
            return true;
        }
        catch
        {
            return true;
        }
    }

    private static Border MakeBadge(string text, Brush bg) => new()
    {
        CornerRadius = new CornerRadius(6),
        Background = bg,
        Padding = new Thickness(8, 3, 8, 3),
        Margin = new Thickness(0, 0, 6, 4),
        Child = new TextBlock
        {
            Text = text,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = Brushes.White
        }
    };

    private static (Border Card, ScrollViewer ScrollBody) MakeSectionCard(string heading)
    {
        var dock = new DockPanel();
        var title = new TextBlock
        {
            Text = heading,
            FontSize = 13.5,
            FontWeight = FontWeights.Bold,
            Foreground = TextPrimary,
            Margin = new Thickness(0, 0, 0, 10)
        };
        DockPanel.SetDock(title, Dock.Top);
        dock.Children.Add(title);

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        dock.Children.Add(scroll);

        var card = new Border
        {
            Background = BgCard,
            BorderBrush = BorderSubtle,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(14, 12, 14, 12),
            Child = dock
        };
        return (card, scroll);
    }

    private static void AddKvRow(Panel parent, string key, string value)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(90) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var k = new TextBlock { Text = key, FontSize = 12, Foreground = TextSecondary };
        var v = new TextBlock { Text = value, FontSize = 12, Foreground = TextPrimary, TextWrapping = TextWrapping.Wrap };
        Grid.SetColumn(k, 0);
        Grid.SetColumn(v, 1);
        grid.Children.Add(k);
        grid.Children.Add(v);
        parent.Children.Add(grid);
    }
}
