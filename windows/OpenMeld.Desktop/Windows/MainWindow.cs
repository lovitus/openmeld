using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using OpenMeld.Desktop.Interop;
using OpenMeld.Desktop.Services;

namespace OpenMeld.Desktop.Windows;

public sealed class MainWindow : Window
{
    private readonly System.Windows.Controls.ComboBox _deviceCombo = new() { Width = 340, Margin = new Thickness(0, 0, 8, 0) };
    private readonly TextBlock _deviceSpecBanner = new() { Margin = new Thickness(0, 8, 0, 8), Opacity = 0.88 };
    private readonly Border _handoffBar;
    private readonly TextBlock _handoffLabel = new() { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
    private string _currentHandoffPackage = "";

    private readonly System.Windows.Controls.TextBox _appSearchBox = new() { Width = 260, Margin = new Thickness(0, 0, 8, 0) };
    private readonly WrapPanel _appsWrapPanel = new();
    private JsonArray _cachedApps = new();

    private readonly StackPanel _notificationsPanel = new();
    private readonly System.Windows.Controls.TextBox _dialBox = new() { Width = 240, FontSize = 16, Margin = new Thickness(0, 0, 8, 0) };
    private readonly TextBlock _btCallStatus = new() { Margin = new Thickness(0, 6, 0, 10) };

    private readonly TextBlock _storageSummaryText = new() { Margin = new Thickness(0, 8, 0, 8), TextWrapping = TextWrapping.Wrap };
    private readonly System.Windows.Controls.TextBox _apkInspectorOutput = new()
    {
        IsReadOnly = true,
        Height = 180,
        TextWrapping = TextWrapping.Wrap,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    };
    private string? _selectedPackagePath;

    private readonly WrapPanel _widgetsWrapPanel = new();
    private readonly TextBlock _webHostStatusText = new() { Margin = new Thickness(0, 6, 0, 6) };
    private readonly System.Windows.Controls.TextBox _mcpConfigBox = new() { IsReadOnly = true, Height = 120, FontFamily = new System.Windows.Media.FontFamily("Consolas") };
    private readonly System.Windows.Controls.TextBox _logBox = new() { IsReadOnly = true, Height = 120, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontFamily = new System.Windows.Media.FontFamily("Consolas") };

    private IncomingCallBannerWindow? _callBanner;
    private HwndSource? _hwndSource;
    private bool _suppressNextClipboardBroadcast;

    public string SelectedSerial => (_deviceCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";

    public MainWindow()
    {
        Title = "OpenMeld — Android × Windows 原生无缝协同中心";
        Width = 1040;
        Height = 760;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var root = new Grid { Margin = new Thickness(16) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Header Bar: Device Selector + Quick Connect + Main Screen Mirror
        var headerRow = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
        headerRow.Children.Add(new TextBlock { Text = "当前设备：", VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 6, 0) });
        headerRow.Children.Add(_deviceCombo);
        headerRow.Children.Add(MakeButton("🔄 刷新 ADB", RefreshDevices));
        headerRow.Children.Add(MakeButton("⚡ 一键连接并挂载", ConnectSelectedDevice));
        headerRow.Children.Add(MakeButton("📱 打开主屏镜像", OpenMainScreenForSelectedDevice));
        headerRow.Children.Add(MakeButton("📂 在资源管理器中打开", OpenMountedExplorerFolder));
        Grid.SetRow(headerRow, 0);
        root.Children.Add(headerRow);

        // Device Specs & App Handoff ("Continue on PC") Banner
        var subHeader = new StackPanel();
        subHeader.Children.Add(_deviceSpecBanner);
        var handoffInner = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
        handoffInner.Children.Add(_handoffLabel);
        handoffInner.Children.Add(MakeButton("在独立桌面窗口接力打开 ↗", () =>
        {
            if (!string.IsNullOrEmpty(_currentHandoffPackage))
            {
                OpenAppInMeldWindow(_currentHandoffPackage, _currentHandoffPackage);
            }
        }));
        _handoffBar = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 6, 12, 6),
            Margin = new Thickness(0, 0, 0, 10),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(40, 59, 130, 246)),
            Child = handoffInner,
            Visibility = Visibility.Collapsed
        };
        subHeader.Children.Add(_handoffBar);
        Grid.SetRow(subHeader, 1);
        root.Children.Add(subHeader);

        // 5 Core Feature Tabs
        var tabs = new TabControl();
        tabs.Items.Add(BuildMeldAppsTab());
        tabs.Items.Add(BuildNotificationsAndConnectTab());
        tabs.Items.Add(BuildPhoneCallsTab());
        tabs.Items.Add(BuildFilesStorageAndApkTab());
        tabs.Items.Add(BuildCameraWidgetsWebAndMcpTab());
        Grid.SetRow(tabs, 2);
        root.Children.Add(tabs);

        // Bottom Collapsible Diagnostic Log
        var logExpander = new Expander { Header = "运行状态与安全音量保护日志", IsExpanded = false, Margin = new Thickness(0, 10, 0, 0), Content = _logBox };
        Grid.SetRow(logExpander, 3);
        root.Children.Add(logExpander);

        Content = root;

        MeldClientController.Instance.LogAppended += line =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                _logBox.AppendText(line + Environment.NewLine);
                _logBox.ScrollToEnd();
            });
        };
        MeldClientController.Instance.ControlMessageReceived += OnDeviceControlMessage;
        MeldClientController.Instance.UnboundWidgetFrameReceived += (ser, wid, w, h, png) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                var win = new DesktopWidgetWindow(ser, wid, $"Widget #{wid}", png, w, h);
                win.Show();
            });
        };

        SourceInitialized += OnWindowSourceInitialized;
        Loaded += (_, _) =>
        {
            RefreshDevices();
            PopulateMcpConfigSnippet();
        };
    }

    private TabItem BuildMeldAppsTab()
    {
        var panel = new DockPanel { Margin = new Thickness(10) };
        var top = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
        _appSearchBox.TextChanged += (_, _) => RenderAppsGrid();
        top.Children.Add(new TextBlock { Text = "搜索手机应用：", VerticalAlignment = VerticalAlignment.Center });
        top.Children.Add(_appSearchBox);
        top.Children.Add(MakeButton("拉取应用列表", RequestInstalledApps));
        top.Children.Add(MakeButton("📌 同步全部应用到 Windows 开始菜单", () =>
        {
            if (!string.IsNullOrEmpty(SelectedSerial) && _cachedApps.Count > 0)
            {
                int n = MeldClientController.Instance.SyncStartMenuShortcuts(SelectedSerial, _cachedApps);
                System.Windows.MessageBox.Show($"已生成 {n} 个开始菜单快捷方式！按 Win 键即可直接搜索启动手机应用独立窗口。", "开始菜单融合完成");
            }
        }));
        DockPanel.SetDock(top, Dock.Top);
        panel.Children.Add(top);

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _appsWrapPanel };
        panel.Children.Add(scroll);
        return new TabItem { Header = "🪟 应用独立多开 (Meld 模式)", Content = panel };
    }

    private TabItem BuildNotificationsAndConnectTab()
    {
        var grid = new Grid { Margin = new Thickness(10) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.2, GridUnitType.Star) });

        // Left: Wireless Pairing & Tailscale / P2P Remote Connection
        var connStack = new StackPanel { Margin = new Thickness(0, 0, 16, 0) };
        connStack.Children.Add(new TextBlock { Text = "无线调试配对 (同局域网免数据线)", FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 6) });
        var pairIpBox = new System.Windows.Controls.TextBox { Text = "192.168.1.100:37000", Margin = new Thickness(0, 0, 0, 6) };
        var pairCodeBox = new System.Windows.Controls.TextBox { Text = "123456", Margin = new Thickness(0, 0, 0, 6) };
        connStack.Children.Add(new TextBlock { Text = "配对 IP:端口：" });
        connStack.Children.Add(pairIpBox);
        connStack.Children.Add(new TextBlock { Text = "6 位无线配对码：" });
        connStack.Children.Add(pairCodeBox);
        connStack.Children.Add(MakeButton("执行无线 ADB 配对", () =>
        {
            var res = MeldClientController.Instance.PairWirelessAdb(pairIpBox.Text.Trim(), pairCodeBox.Text.Trim());
            MeldClientController.Instance.Log($"无线配对结果: {res}");
            RefreshDevices();
        }));

        connStack.Children.Add(new Separator { Margin = new Thickness(0, 14, 0, 14) });
        connStack.Children.Add(new TextBlock { Text = "局域网 Wi-Fi / 异地 Tailscale P2P 直连 (免云端流量限制)", FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 6) });
        var remoteEndpointBox = new System.Windows.Controls.TextBox { Text = "100.64.0.2:27185", Margin = new Thickness(0, 0, 0, 8) };
        connStack.Children.Add(new TextBlock { Text = "手机局域网或 Tailscale/WireGuard IP:27185：" });
        connStack.Children.Add(remoteEndpointBox);
        connStack.Children.Add(MakeButton("建立加密直连会话", () =>
        {
            string ep = remoteEndpointBox.Text.Trim();
            MeldClientController.Instance.ConnectWirelessOrP2p(ep, ep);
        }));
        Grid.SetColumn(connStack, 0);
        grid.Children.Add(connStack);

        // Right: Live Notification Center (OTP Copy + Inline Reply)
        var notifDock = new DockPanel();
        var notifTitle = new TextBlock
        {
            Text = "🔔 手机实时通知中心 (支持验证码一键复制 & 框内直接回复)",
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(0, 0, 0, 8)
        };
        DockPanel.SetDock(notifTitle, Dock.Top);
        notifDock.Children.Add(notifTitle);
        notifDock.Children.Add(new ScrollViewer { Content = _notificationsPanel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Grid.SetColumn(notifDock, 1);
        grid.Children.Add(notifDock);

        return new TabItem { Header = "📡 无线/远程连接 & 通知中心", Content = grid };
    }

    private TabItem BuildPhoneCallsTab()
    {
        var stack = new StackPanel { Margin = new Thickness(12) };
        stack.Children.Add(new TextBlock
        {
            Text = "📞 电脑接打电话 & 蓝牙 HFP 双向语音网关",
            FontSize = 16,
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(0, 0, 0, 6)
        });
        _btCallStatus.Text = "蓝牙语音状态：点击下方「连接手机蓝牙免提音频」即可将手机蜂窝通话语音双向接入电脑麦克风与音箱。";
        stack.Children.Add(_btCallStatus);

        var btRow = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 14) };
        btRow.Children.Add(MakeButton("🎧 连接手机蓝牙免提音频 (Windows HFP Gateway)", async () =>
        {
            var (ok, msg) = await MeldClientController.Instance.CallAudio.ConnectBluetoothHandsFreeAsync();
            _btCallStatus.Text = msg;
            MeldClientController.Instance.Log(msg);
        }));
        btRow.Children.Add(MakeButton("📂 打开通话录音目录", () =>
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "OpenMeld", "CallRecordings");
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
        }));
        stack.Children.Add(btRow);

        var dialRow = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
        dialRow.Children.Add(_dialBox);
        dialRow.Children.Add(MakeButton("📞 立即拨号", () =>
        {
            string num = _dialBox.Text.Trim();
            if (!string.IsNullOrEmpty(SelectedSerial) && !string.IsNullOrEmpty(num))
            {
                MeldClientController.Instance.SendControl(SelectedSerial, new { type = "call_command", action = "dial", argument = num });
                EnsureCallBanner().UpdateCallState(SelectedSerial, "dialing", num, null, false, "bluetooth");
            }
        }));
        dialRow.Children.Add(MakeButton("✖ 挂断当前通话", () =>
        {
            if (!string.IsNullOrEmpty(SelectedSerial))
            {
                MeldClientController.Instance.SendControl(SelectedSerial, new { type = "call_command", action = "hangup" });
            }
        }));
        stack.Children.Add(dialRow);

        // Numeric Keypad (also sends DTMF tones during active call)
        var keypad = new UniformGrid { Columns = 3, Width = 260, HorizontalAlignment = System.Windows.HorizontalAlignment.Left };
        foreach (string key in new[] { "1", "2", "3", "4", "5", "6", "7", "8", "9", "*", "0", "#" })
        {
            string k = key;
            var btn = new System.Windows.Controls.Button { Content = k, FontSize = 16, Padding = new Thickness(12), Margin = new Thickness(3) };
            btn.Click += (_, _) =>
            {
                _dialBox.Text += k;
                if (!string.IsNullOrEmpty(SelectedSerial))
                {
                    MeldClientController.Instance.SendControl(SelectedSerial, new { type = "call_command", action = "send_dtmf", argument = k });
                }
            };
            keypad.Children.Add(btn);
        }
        stack.Children.Add(keypad);

        return new TabItem { Header = "📞 电话与蓝牙语音", Content = stack };
    }

    private TabItem BuildFilesStorageAndApkTab()
    {
        var stack = new StackPanel { Margin = new Thickness(12) };
        stack.Children.Add(new TextBlock { Text = "📁 资源管理器挂载 & 手机存储空间分析", FontWeight = FontWeights.Bold, FontSize = 15 });
        var fsBtnRow = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 6) };
        fsBtnRow.Children.Add(MakeButton("📂 打开已挂载的手机存储 (资源管理器侧边栏)", OpenMountedExplorerFolder));
        fsBtnRow.Children.Add(MakeButton("📊 扫描分析手机存储占用与大文件", () =>
        {
            if (string.IsNullOrEmpty(SelectedSerial)) return;
            _storageSummaryText.Text = "正在扫描手机存储目录与大文件占用...";
            MeldClientController.Instance.SendControl(SelectedSerial, new
            {
                type = "storage_analyze_request",
                req_id = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                root_path = "/storage/emulated/0"
            });
        }));
        stack.Children.Add(fsBtnRow);
        stack.Children.Add(_storageSummaryText);

        stack.Children.Add(new Separator { Margin = new Thickness(0, 12, 0, 12) });
        stack.Children.Add(new TextBlock { Text = "📦 APK / APKS / APKM / XAPK 安装包权限与兼容性检查器", FontWeight = FontWeights.Bold, FontSize = 15 });
        var apkBtnRow = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 8) };
        apkBtnRow.Children.Add(MakeButton("选择安装包预览权限与签名...", () =>
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "Android Packages (*.apk;*.apks;*.apkm;*.xapk)|*.apk;*.apks;*.apkm;*.xapk|All Files (*.*)|*.*"
            };
            if (dlg.ShowDialog() == true)
            {
                _selectedPackagePath = dlg.FileName;
                var info = MeldClientController.Instance.InspectPackage(_selectedPackagePath);
                _apkInspectorOutput.Text = info?.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }) ?? "解析失败";
            }
        }));
        apkBtnRow.Children.Add(MakeButton("⬇ 一键安装至当前手机 (支持 Split 分包 & OBB)", async () =>
        {
            if (string.IsNullOrEmpty(SelectedSerial) || string.IsNullOrEmpty(_selectedPackagePath)) return;
            _apkInspectorOutput.AppendText("\n正在流式安装至设备...\n");
            string ser = SelectedSerial;
            string pkgPath = _selectedPackagePath;
            var res = await Task.Run(() => MeldClientController.Instance.InstallPackage(ser, pkgPath));
            _apkInspectorOutput.AppendText($"安装结果: {res}\n");
        }));
        stack.Children.Add(apkBtnRow);
        stack.Children.Add(_apkInspectorOutput);

        return new TabItem { Header = "📁 文件挂载 · 存储分析 · APK 安装", Content = new ScrollViewer { Content = stack } };
    }

    private TabItem BuildCameraWidgetsWebAndMcpTab()
    {
        var stack = new StackPanel { Margin = new Thickness(12) };

        // 1. Android Camera as PC Webcam
        stack.Children.Add(new TextBlock { Text = "📷 手机前后镜头充当电脑高清摄像头", FontWeight = FontWeights.Bold, FontSize = 15 });
        var camRow = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 12) };
        camRow.Children.Add(MakeButton("启用后置主摄 (720p@30)", () =>
        {
            if (!string.IsNullOrEmpty(SelectedSerial)) MeldClientController.Instance.ToggleVirtualCamera(SelectedSerial, true, false);
        }));
        camRow.Children.Add(MakeButton("启用前置镜头", () =>
        {
            if (!string.IsNullOrEmpty(SelectedSerial)) MeldClientController.Instance.ToggleVirtualCamera(SelectedSerial, true, true);
        }));
        camRow.Children.Add(MakeButton("停止摄像头", () =>
        {
            if (!string.IsNullOrEmpty(SelectedSerial)) MeldClientController.Instance.ToggleVirtualCamera(SelectedSerial, false, false);
        }));
        stack.Children.Add(camRow);

        // 2. Desktop Pinned Android Widgets
        stack.Children.Add(new TextBlock { Text = "🧩 手机桌面小组件钉到电脑桌面", FontWeight = FontWeights.Bold, FontSize = 15 });
        stack.Children.Add(MakeButton("获取手机可用小组件列表", () =>
        {
            if (!string.IsNullOrEmpty(SelectedSerial))
            {
                MeldClientController.Instance.SendControl(SelectedSerial, new { type = "list_widgets_request" });
            }
        }));
        stack.Children.Add(_widgetsWrapPanel);

        stack.Children.Add(new Separator { Margin = new Thickness(0, 12, 0, 12) });

        // 3. Zero-Install Web Desktop
        stack.Children.Add(new TextBlock { Text = "🌐 免安装浏览器 Web 桌面 (供局域网其他电脑 / iPad / Linux 浏览器输入连接码即用)", FontWeight = FontWeights.Bold, FontSize = 15 });
        var webRow = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 4) };
        webRow.Children.Add(MakeButton("启动 Web 桌面网关", () =>
        {
            var res = MeldClientController.Instance.StartWebDesktop(27184);
            if (res?["ok"]?.GetValue<bool>() == true)
            {
                string code = res["data"]?["pairing_code"]?.GetValue<string>() ?? "";
                _webHostStatusText.Text = $"Web 桌面已就绪：http://127.0.0.1:27184  |  6 位授权连接码：{code}";
            }
            else
            {
                _webHostStatusText.Text = $"启动失败：{res}";
            }
        }));
        webRow.Children.Add(MakeButton("停止 Web 网关", () =>
        {
            MeldClientController.Instance.StopWebDesktop();
            _webHostStatusText.Text = "Web 桌面网关已关闭";
        }));
        stack.Children.Add(webRow);
        stack.Children.Add(_webHostStatusText);

        stack.Children.Add(new Separator { Margin = new Thickness(0, 12, 0, 12) });

        // 4. Android Use: Built-in 9-Tool MCP Server
        stack.Children.Add(new TextBlock { Text = "🤖 Android Use — 内置 AI 控机 MCP Server (9 个 phone_* 工具，闲置 60 秒自动关闭无障碍)", FontWeight = FontWeights.Bold, FontSize = 15, Margin = new Thickness(0, 0, 0, 6) });
        stack.Children.Add(_mcpConfigBox);
        stack.Children.Add(MakeButton("复制 MCP JSON 配置 (支持 Claude Code / Codex / Cursor / Antigravity)", () =>
        {
            System.Windows.Clipboard.SetText(_mcpConfigBox.Text);
        }));

        return new TabItem { Header = "📷 摄像头 · 小组件 · Web · AI MCP", Content = new ScrollViewer { Content = stack } };
    }

    private void PopulateMcpConfigSnippet()
    {
        string mcpExe = Path.Combine(AppContext.BaseDirectory, "openmeld-mcp-server.exe").Replace("\\", "\\\\");
        _mcpConfigBox.Text = "{\n  \"mcpServers\": {\n    \"openmeld-android-use\": {\n      \"command\": \"" + mcpExe + "\",\n      \"args\": []\n    }\n  }\n}";
    }

    public void RefreshDevices()
    {
        _deviceCombo.Items.Clear();
        var res = MeldClientController.Instance.ListAdbDevices();
        var arr = res?["data"]?.AsArray();
        if (arr == null) return;
        foreach (var d in arr)
        {
            string serial = d?["serial"]?.GetValue<string>() ?? "";
            string state = d?["state"]?.GetValue<string>() ?? "";
            string model = d?["model"]?.GetValue<string>() ?? serial;
            string transport = d?["transport_type"]?.GetValue<string>() ?? "usb";
            var item = new ComboBoxItem
            {
                Tag = serial,
                Content = $"{model} [{serial}] ({transport.ToUpperInvariant()} · {state})"
            };
            _deviceCombo.Items.Add(item);
            if (state == "device" && _deviceCombo.SelectedItem == null)
            {
                _deviceCombo.SelectedItem = item;
            }
        }
    }

    public void ConnectSelectedDevice()
    {
        string serial = SelectedSerial;
        if (string.IsNullOrEmpty(serial)) return;
        var res = MeldClientController.Instance.ConnectUsb(serial);
        if (res?["ok"]?.GetValue<bool>() == true)
        {
            RequestInstalledApps();
        }
    }

    public async Task AutoConnectAndOpenMeldAppAsync(string packageName)
    {
        RefreshDevices();
        string serial = SelectedSerial;
        if (string.IsNullOrEmpty(serial)) return;
        await Task.Run(() => MeldClientController.Instance.ConnectUsb(serial));
        OpenAppInMeldWindow(packageName, packageName);
    }

    public void OpenMainScreenForSelectedDevice()
    {
        string serial = SelectedSerial;
        if (string.IsNullOrEmpty(serial)) return;
        var win = new AndroidStreamWindow(serial, 0, false, $"Phone Screen — {serial}");
        win.Show();
        MeldClientController.Instance.SendControl(serial, new
        {
            type = "open_main_display",
            max_size = 1440,
            bitrate_bps = 8_000_000,
            max_fps = 60
        });
    }

    public void OpenAppInMeldWindow(string packageName, string label)
    {
        string serial = SelectedSerial;
        if (string.IsNullOrEmpty(serial)) return;
        var win = new AndroidStreamWindow(serial, -1, true, $"{label} — OpenMeld", packageName);
        win.Show();
        MeldClientController.Instance.SendControl(serial, new
        {
            type = "open_meld_app_display",
            package_name = packageName,
            width = 960,
            height = 1280,
            dpi = 220,
            bitrate_bps = 6_000_000
        });
    }

    private void RequestInstalledApps()
    {
        if (string.IsNullOrEmpty(SelectedSerial)) return;
        MeldClientController.Instance.SendControl(SelectedSerial, new
        {
            type = "list_apps_request",
            include_icons = false
        });
    }

    private void OpenMountedExplorerFolder()
    {
        string serial = SelectedSerial;
        if (string.IsNullOrEmpty(serial)) return;
        string? path = MeldClientController.Instance.GetMountedPath(serial);
        if (!string.IsNullOrEmpty(path) && Directory.Exists(path))
        {
            Process.Start(new ProcessStartInfo("explorer.exe", path) { UseShellExecute = true });
        }
    }

    private void RenderAppsGrid()
    {
        _appsWrapPanel.Children.Clear();
        string q = _appSearchBox.Text.Trim();
        foreach (var app in _cachedApps)
        {
            string pkg = app?["package_name"]?.GetValue<string>() ?? "";
            string label = app?["label"]?.GetValue<string>() ?? pkg;
            if (!string.IsNullOrEmpty(q)
                && !label.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !pkg.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var btn = new System.Windows.Controls.Button
            {
                Width = 195,
                Height = 58,
                Margin = new Thickness(5),
                HorizontalContentAlignment = System.Windows.HorizontalAlignment.Left,
                Padding = new Thickness(10, 6, 10, 6),
                Content = new StackPanel
                {
                    Children =
                    {
                        new TextBlock { Text = label, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                        new TextBlock { Text = pkg, FontSize = 11, Opacity = 0.68, TextTrimming = TextTrimming.CharacterEllipsis }
                    }
                }
            };
            btn.Click += (_, _) => OpenAppInMeldWindow(pkg, label);
            _appsWrapPanel.Children.Add(btn);
        }
    }

    private IncomingCallBannerWindow EnsureCallBanner()
    {
        _callBanner ??= new IncomingCallBannerWindow();
        return _callBanner;
    }

    private void OnDeviceControlMessage(string serial, JsonNode node)
    {
        string type = node["type"]?.GetValue<string>() ?? "";
        Dispatcher.BeginInvoke(() =>
        {
            switch (type)
            {
                case "device_hello":
                {
                    string mfg = node["manufacturer"]?.GetValue<string>() ?? "";
                    string model = node["model"]?.GetValue<string>() ?? serial;
                    string rel = node["android_release"]?.GetValue<string>() ?? "";
                    int sdk = node["sdk_int"]?.GetValue<int>() ?? 0;
                    string rom = node["rom_flavor"]?.GetValue<string>() ?? "";
                    int pw = node["physical_width"]?.GetValue<int>() ?? 0;
                    int ph = node["physical_height"]?.GetValue<int>() ?? 0;
                    bool multi = node["supports_multi_display"]?.GetValue<bool>() ?? false;
                    _deviceSpecBanner.Text = $"已连接：{mfg} {model} · Android {rel} (SDK {sdk}, {rom}) · {pw}×{ph} · 独立多窗口 Meld 模式：{(multi ? "已就绪" : "受限")}";
                    _ = MeldClientController.Instance.MountDeviceInExplorerAsync(serial, model);
                    break;
                }
                case "list_apps_response":
                {
                    if (node["apps"] is JsonArray arr)
                    {
                        _cachedApps = JsonNode.Parse(arr.ToJsonString())!.AsArray();
                        RenderAppsGrid();
                    }
                    break;
                }
                case "foreground_app_changed":
                {
                    string pkg = node["package_name"]?.GetValue<string>() ?? "";
                    if (!string.IsNullOrEmpty(pkg) && !pkg.Contains("launcher"))
                    {
                        _currentHandoffPackage = pkg;
                        _handoffLabel.Text = $"✨ 应用接力 (Handoff)：手机正在使用 {pkg}";
                        _handoffBar.Visibility = Visibility.Visible;
                    }
                    break;
                }
                case "notification_posted":
                {
                    AddNotificationCard(serial, node);
                    break;
                }
                case "call_state_changed":
                {
                    string state = node["state"]?.GetValue<string>() ?? "idle";
                    string num = node["phone_number"]?.GetValue<string>() ?? "";
                    string? cname = node["contact_name"]?.GetValue<string>();
                    bool muted = node["is_muted"]?.GetValue<bool>() ?? false;
                    string route = node["audio_route"]?.GetValue<string>() ?? "phone";
                    EnsureCallBanner().UpdateCallState(serial, state, num, cname, muted, route);
                    break;
                }
                case "storage_analyze_response":
                {
                    ulong total = node["total_bytes"]?.GetValue<ulong>() ?? 0;
                    ulong free = node["free_bytes"]?.GetValue<ulong>() ?? 0;
                    var lines = new List<string>
                    {
                        $"总空间：{total / (1024.0 * 1024 * 1024):F1} GB  |  可用：{free / (1024.0 * 1024 * 1024):F1} GB"
                    };
                    if (node["categories"] is JsonArray cats)
                    {
                        foreach (var c in cats)
                        {
                            string cn = c?["category"]?.GetValue<string>() ?? "";
                            ulong cb = c?["bytes"]?.GetValue<ulong>() ?? 0;
                            lines.Add($"  • {cn}: {cb / (1024.0 * 1024):F1} MB");
                        }
                    }
                    if (node["largest_files"] is JsonArray top && top.Count > 0)
                    {
                        lines.Add("最大文件 Top 10：");
                        foreach (var f in top.Take(10))
                        {
                            string fp = f?["path"]?.GetValue<string>() ?? "";
                            ulong fb = f?["bytes"]?.GetValue<ulong>() ?? 0;
                            lines.Add($"  - {fb / (1024.0 * 1024):F1} MB  {fp}");
                        }
                    }
                    _storageSummaryText.Text = string.Join(Environment.NewLine, lines);
                    break;
                }
                case "list_widgets_response":
                {
                    _widgetsWrapPanel.Children.Clear();
                    if (node["providers"] is JsonArray provs)
                    {
                        foreach (var p in provs)
                        {
                            string prov = p?["provider"]?.GetValue<string>() ?? "";
                            string label = p?["label"]?.GetValue<string>() ?? prov;
                            int mw = p?["min_width_dp"]?.GetValue<int>() ?? 240;
                            int mh = p?["min_height_dp"]?.GetValue<int>() ?? 140;
                            var b = MakeButton($"➕ {label}", () =>
                            {
                                MeldClientController.Instance.SendControl(serial, new
                                {
                                    type = "bind_widget",
                                    provider = prov,
                                    width_dp = Math.Max(200, mw),
                                    height_dp = Math.Max(120, mh)
                                });
                            });
                            _widgetsWrapPanel.Children.Add(b);
                        }
                    }
                    break;
                }
                case "clipboard_update":
                {
                    _suppressNextClipboardBroadcast = true;
                    break;
                }
            }
        });
    }

    private void AddNotificationCard(string serial, JsonNode node)
    {
        string key = node["key"]?.GetValue<string>() ?? "";
        string appName = node["app_name"]?.GetValue<string>() ?? "";
        string title = node["title"]?.GetValue<string>() ?? "";
        string body = node["body"]?.GetValue<string>() ?? "";
        string? otp = node["otp_code"]?.GetValue<string>();
        bool canReply = node["can_reply"]?.GetValue<bool>() ?? false;

        var cardStack = new StackPanel();
        cardStack.Children.Add(new TextBlock { Text = $"{appName} · {title}", FontWeight = FontWeights.SemiBold });
        cardStack.Children.Add(new TextBlock { Text = body, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 6) });

        var actionsRow = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
        if (!string.IsNullOrEmpty(otp))
        {
            actionsRow.Children.Add(MakeButton($"📋 复制验证码 {otp}", () => System.Windows.Clipboard.SetText(otp)));
        }
        if (canReply)
        {
            var replyBox = new System.Windows.Controls.TextBox { Width = 180, Margin = new Thickness(0, 0, 6, 0) };
            actionsRow.Children.Add(replyBox);
            actionsRow.Children.Add(MakeButton("直接回复", () =>
            {
                string txt = replyBox.Text.Trim();
                if (!string.IsNullOrEmpty(txt))
                {
                    MeldClientController.Instance.SendControl(serial, new { type = "notification_reply", key, reply_text = txt });
                    replyBox.Clear();
                }
            }));
        }
        cardStack.Children.Add(actionsRow);

        var border = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10),
            Margin = new Thickness(0, 0, 0, 8),
            BorderThickness = new Thickness(1),
            BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(60, 148, 163, 184)),
            Child = cardStack
        };
        _notificationsPanel.Children.Insert(0, border);
        while (_notificationsPanel.Children.Count > 50)
        {
            _notificationsPanel.Children.RemoveAt(_notificationsPanel.Children.Count - 1);
        }
    }

    private void OnWindowSourceInitialized(object? sender, EventArgs e)
    {
        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        NativeMethods.om_window_apply_fluent_chrome(hwnd, 1);
        NativeMethods.AddClipboardFormatListener(hwnd);
        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WndProcHook);
    }

    private IntPtr WndProcHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_CLIPBOARDUPDATE)
        {
            if (_suppressNextClipboardBroadcast)
            {
                _suppressNextClipboardBroadcast = false;
            }
            else if (!string.IsNullOrEmpty(SelectedSerial))
            {
                MeldClientController.Instance.PushDesktopClipboardToDevice(SelectedSerial);
            }
        }
        return IntPtr.Zero;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Long-running daemon behavior: closing main dashboard hides to system tray with working-set trim
        e.Cancel = true;
        if (System.Windows.Application.Current is App app)
        {
            app.MinimizeToTray();
        }
    }

    private static System.Windows.Controls.Button MakeButton(string text, Action onClick)
    {
        var b = new System.Windows.Controls.Button
        {
            Content = text,
            Padding = new Thickness(11, 5, 11, 5),
            Margin = new Thickness(0, 0, 8, 4)
        };
        b.Click += (_, _) => onClick();
        return b;
    }
}
