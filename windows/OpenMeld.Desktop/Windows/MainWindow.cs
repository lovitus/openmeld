using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using OpenMeld.Desktop.Interop;
using OpenMeld.Desktop.Services;

namespace OpenMeld.Desktop.Windows;

public sealed class MainWindow : Window
{
    private static readonly SolidColorBrush BgCanvas = new(Color.FromRgb(11, 15, 25));
    private static readonly SolidColorBrush BgSidebar = new(Color.FromRgb(17, 24, 39));
    private static readonly SolidColorBrush BgCard = new(Color.FromRgb(30, 41, 59));
    private static readonly SolidColorBrush BorderSubtle = new(Color.FromArgb(55, 148, 163, 184));
    private static readonly SolidColorBrush AccentBlue = new(Color.FromRgb(59, 130, 246));
    private static readonly SolidColorBrush TextPrimary = new(Color.FromRgb(248, 250, 252));
    private static readonly SolidColorBrush TextSecondary = new(Color.FromRgb(148, 163, 184));

    private readonly ComboBox _deviceCombo = new() { Width = 320, Margin = new Thickness(0, 0, 8, 0) };
    private readonly TextBlock _deviceStatusBadge = new() { FontSize = 12.5, Foreground = TextSecondary, VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _handoffBar;
    private readonly TextBlock _handoffLabel = new() { Foreground = TextPrimary, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
    private string _currentHandoffPackage = "";
    private int _connectedDeviceSdk = 34;

    private readonly ContentControl _pageHost = new();
    private readonly List<Button> _navButtons = new();
    private readonly FrameworkElement[] _pages;

    private readonly TextBox _appSearchBox = new() { Width = 260, Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 0, 8, 0) };
    private readonly CheckBox _showSystemAppsCheck = new() { Content = "显示系统应用", Foreground = TextSecondary, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 12, 0) };
    private readonly WrapPanel _appsWrapPanel = new();
    private JsonArray _cachedApps = new();

    private readonly StackPanel _notificationsPanel = new();
    private readonly TextBox _dialBox = new() { Width = 240, FontSize = 17, Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 0, 8, 0) };
    private readonly TextBlock _btCallStatus = new() { Foreground = TextSecondary, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 12) };

    private readonly StackPanel _storageVisualPanel = new() { Margin = new Thickness(0, 10, 0, 10) };
    private readonly StackPanel _apkInspectorCard = new() { Margin = new Thickness(0, 8, 0, 8) };
    private string? _selectedPackagePath;

    private readonly WrapPanel _widgetsWrapPanel = new() { Margin = new Thickness(0, 8, 0, 8) };
    private readonly TextBlock _webHostStatusText = new() { Foreground = AccentBlue, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 6, 0, 6) };
    private readonly TextBox _mcpConfigBox = new() { IsReadOnly = true, Height = 110, FontFamily = new FontFamily("Consolas"), Padding = new Thickness(8) };
    private readonly TextBox _logBox = new() { IsReadOnly = true, Height = 96, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontFamily = new FontFamily("Consolas"), FontSize = 11.5 };

    private IncomingCallBannerWindow? _callBanner;
    private CameraPreviewWindow? _cameraWindow;
    private HwndSource? _hwndSource;
    private bool _suppressNextClipboardBroadcast;
    private bool _autoConnectedOnce;

    public string SelectedSerial => (_deviceCombo.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "";

    public MainWindow()
    {
        Title = "OpenMeld — Android × Windows 原生无缝协同中心";
        Width = 1120;
        Height = 780;
        MinWidth = 900;
        MinHeight = 620;
        AllowDrop = true;
        Background = BgCanvas;
        Foreground = TextPrimary;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        _pages = new FrameworkElement[]
        {
            BuildMeldAppsPage(),
            BuildConnectAndNotificationsPage(),
            BuildPhoneCallsPage(),
            BuildFilesStorageAndApkPage(),
            BuildCameraWidgetsWebAndMcpPage()
        };

        var outerGrid = new Grid();
        outerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(225) });
        outerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // Left Windows 11 Fluent Navigation Rail
        var sidebar = new Border
        {
            Background = BgSidebar,
            BorderBrush = BorderSubtle,
            BorderThickness = new Thickness(0, 0, 1, 0),
            Padding = new Thickness(12, 16, 12, 16)
        };
        var navStack = new DockPanel();

        var brandHeader = new StackPanel { Margin = new Thickness(8, 0, 8, 18) };
        brandHeader.Children.Add(new TextBlock { Text = "OpenMeld", FontSize = 21, FontWeight = FontWeights.Bold, Foreground = TextPrimary });
        brandHeader.Children.Add(new TextBlock { Text = "Android 原生桌面连续互通", FontSize = 11.5, Foreground = TextSecondary, Margin = new Thickness(0, 2, 0, 0) });
        DockPanel.SetDock(brandHeader, Dock.Top);
        navStack.Children.Add(brandHeader);

        var quickActionsBottom = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom };
        quickActionsBottom.Children.Add(MakePrimaryButton("📱 打开手机主屏镜像", OpenMainScreenForSelectedDevice));
        quickActionsBottom.Children.Add(MakeSubtleButton("📂 打开资源管理器挂载盘", OpenMountedExplorerFolder));
        DockPanel.SetDock(quickActionsBottom, Dock.Bottom);
        navStack.Children.Add(quickActionsBottom);

        var menuItemsStack = new StackPanel();
        AddNavItem(menuItemsStack, "🪟  应用独立成窗 (Meld)", 0);
        AddNavItem(menuItemsStack, "🔔  通知 · 无线与异地连接", 1);
        AddNavItem(menuItemsStack, "📞  电话拨号与蓝牙语音", 2);
        AddNavItem(menuItemsStack, "📁  存储分析与安装包", 3);
        AddNavItem(menuItemsStack, "📷  摄像头 · 小组件 · MCP", 4);
        navStack.Children.Add(menuItemsStack);
        sidebar.Child = navStack;
        Grid.SetColumn(sidebar, 0);
        outerGrid.Children.Add(sidebar);

        // Right Workspace Area
        var contentGrid = new Grid { Margin = new Thickness(18, 14, 18, 12) };
        contentGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        contentGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        contentGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        contentGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // Top Device Connection Bar
        var topCard = CreateCard(new Thickness(12, 10, 12, 10));
        var topWrap = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        topWrap.Children.Add(_deviceCombo);
        topWrap.Children.Add(MakePrimaryButton("⚡ 连接 / 重连", () => ConnectSelectedDevice(true)));
        topWrap.Children.Add(MakeSubtleButton("🔄 刷新设备", () => RefreshDevices(false)));
        topWrap.Children.Add(_deviceStatusBadge);
        topCard.Child = topWrap;
        Grid.SetRow(topCard, 0);
        contentGrid.Children.Add(topCard);

        // App Handoff ("Continue on PC") Live Pill
        var handoffRow = new DockPanel();
        var handoffBtn = MakePrimaryButton("在独立窗口接力继续 ↗", () =>
        {
            if (!string.IsNullOrEmpty(_currentHandoffPackage))
            {
                OpenAppInMeldWindow(_currentHandoffPackage, _currentHandoffPackage);
            }
        });
        DockPanel.SetDock(handoffBtn, Dock.Right);
        handoffRow.Children.Add(handoffBtn);
        handoffRow.Children.Add(_handoffLabel);
        _handoffBar = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 8, 14, 8),
            Margin = new Thickness(0, 10, 0, 4),
            Background = new SolidColorBrush(Color.FromArgb(45, 59, 130, 246)),
            BorderBrush = AccentBlue,
            BorderThickness = new Thickness(1),
            Child = handoffRow,
            Visibility = Visibility.Collapsed
        };
        Grid.SetRow(_handoffBar, 1);
        contentGrid.Children.Add(_handoffBar);

        _pageHost.Margin = new Thickness(0, 10, 0, 6);
        Grid.SetRow(_pageHost, 2);
        contentGrid.Children.Add(_pageHost);

        var logExpander = new Expander
        {
            Header = new TextBlock { Text = "运行日志与 2% 安全音量保护状态", Foreground = TextSecondary, FontSize = 12 },
            IsExpanded = false,
            Content = _logBox
        };
        Grid.SetRow(logExpander, 3);
        contentGrid.Children.Add(logExpander);

        Grid.SetColumn(contentGrid, 1);
        outerGrid.Children.Add(contentGrid);
        Content = outerGrid;

        SwitchPage(0);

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
            Dispatcher.BeginInvoke(() => new DesktopWidgetWindow(ser, wid, $"Widget #{wid}", png, w, h).Show());
        };

        Drop += OnMainWindowPackageDrop;
        SourceInitialized += OnWindowSourceInitialized;
        Loaded += (_, _) =>
        {
            PopulateMcpConfigSnippet();
            RefreshDevices(autoConnectFirstOnline: true);
        };
    }

    private void AddNavItem(Panel parent, string title, int index)
    {
        var btn = new Button
        {
            Content = title,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 0, 0, 4),
            FontSize = 13.5,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand
        };
        btn.Click += (_, _) => SwitchPage(index);
        _navButtons.Add(btn);
        parent.Children.Add(btn);
    }

    private void SwitchPage(int index)
    {
        _pageHost.Content = _pages[index];
        for (int i = 0; i < _navButtons.Count; i++)
        {
            bool active = (i == index);
            _navButtons[i].Background = active ? AccentBlue : Brushes.Transparent;
            _navButtons[i].Foreground = active ? Brushes.White : TextSecondary;
            _navButtons[i].FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private FrameworkElement BuildMeldAppsPage()
    {
        var dock = new DockPanel();
        var bar = new WrapPanel { Margin = new Thickness(0, 0, 0, 12), VerticalAlignment = VerticalAlignment.Center };
        _appSearchBox.TextChanged += (_, _) => RenderAppsGrid();
        _showSystemAppsCheck.Checked += (_, _) => RenderAppsGrid();
        _showSystemAppsCheck.Unchecked += (_, _) => RenderAppsGrid();

        bar.Children.Add(new TextBlock { Text = "🔍 搜索手机应用：", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) });
        bar.Children.Add(_appSearchBox);
        bar.Children.Add(_showSystemAppsCheck);
        bar.Children.Add(MakeSubtleButton("🔄 刷新图标与应用", RequestInstalledApps));
        bar.Children.Add(MakeSubtleButton("📌 同步应用到 Windows 开始菜单", () =>
        {
            if (!string.IsNullOrEmpty(SelectedSerial) && _cachedApps.Count > 0)
            {
                int n = MeldClientController.Instance.SyncStartMenuShortcuts(SelectedSerial, _cachedApps);
                MessageBox.Show($"已将 {n} 个手机应用写入 Windows 开始菜单！按下键盘 Win 键输入应用名即可独立窗口化启动。", "开始菜单融合完成");
            }
        }));
        DockPanel.SetDock(bar, Dock.Top);
        dock.Children.Add(bar);

        dock.Children.Add(new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = _appsWrapPanel
        });
        return dock;
    }

    private FrameworkElement BuildConnectAndNotificationsPage()
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.25, GridUnitType.Star) });

        var leftCard = CreateCard(new Thickness(16));
        leftCard.Margin = new Thickness(0, 0, 12, 0);
        var connStack = new StackPanel();
        connStack.Children.Add(SectionTitle("📡 无线调试配对 (免数据线自动重连)"));
        var pairIpBox = new TextBox { Text = "192.168.1.100:37000", Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 4, 0, 8) };
        var pairCodeBox = new TextBox { Text = "123456", Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 4, 0, 10) };
        connStack.Children.Add(new TextBlock { Text = "手机「无线调试 -> 使用配对码配对」IP:端口", Foreground = TextSecondary, FontSize = 12 });
        connStack.Children.Add(pairIpBox);
        connStack.Children.Add(new TextBlock { Text = "6 位数字配对码", Foreground = TextSecondary, FontSize = 12 });
        connStack.Children.Add(pairCodeBox);
        connStack.Children.Add(MakePrimaryButton("执行无线配对", () =>
        {
            var res = MeldClientController.Instance.PairWirelessAdb(pairIpBox.Text.Trim(), pairCodeBox.Text.Trim());
            MeldClientController.Instance.Log($"无线配对: {res}");
            RefreshDevices(false);
        }));

        connStack.Children.Add(new Separator { Margin = new Thickness(0, 16, 0, 16), Background = BorderSubtle });
        connStack.Children.Add(SectionTitle("🌍 局域网 Wi-Fi / 异地 Tailscale P2P 加密直连"));
        connStack.Children.Add(new TextBlock { Text = "手机局域网 IP 或 Tailscale/WireGuard 虚拟网 IP:27185（免中继流量费）", Foreground = TextSecondary, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 6) });
        var remoteBox = new TextBox { Text = "100.64.0.2:27185", Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 0, 0, 10) };
        connStack.Children.Add(remoteBox);
        connStack.Children.Add(MakePrimaryButton("建立点对点直连", () =>
        {
            string ep = remoteBox.Text.Trim();
            var res = MeldClientController.Instance.ConnectWirelessOrP2p(ep, ep);
            if (res?["ok"]?.GetValue<bool>() == true) RequestInstalledApps();
        }));
        leftCard.Child = connStack;
        Grid.SetColumn(leftCard, 0);
        grid.Children.Add(leftCard);

        var rightCard = CreateCard(new Thickness(16));
        var notifDock = new DockPanel();
        var nTitle = SectionTitle("🔔 手机实时通知中心 (系统弹窗 · 验证码一键复制 · 框内直接回复)");
        DockPanel.SetDock(nTitle, Dock.Top);
        notifDock.Children.Add(nTitle);
        notifDock.Children.Add(new ScrollViewer { Content = _notificationsPanel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        rightCard.Child = notifDock;
        Grid.SetColumn(rightCard, 1);
        grid.Children.Add(rightCard);

        return grid;
    }

    private FrameworkElement BuildPhoneCallsPage()
    {
        var card = CreateCard(new Thickness(20));
        var stack = new StackPanel();
        stack.Children.Add(SectionTitle("📞 电脑接打电话 & Windows 蓝牙 HFP 免提双向语音网关"));
        _btCallStatus.Text = "提示：手机与电脑配对一次蓝牙后，点击「连接手机蓝牙免提音频」即可使用电脑耳机与麦克风双向接打电话，并支持本地 WAV 录音。";
        stack.Children.Add(_btCallStatus);

        var btRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 16) };
        btRow.Children.Add(MakePrimaryButton("🎧 连接手机蓝牙免提音频 (HFP Gateway)", async () =>
        {
            var (_, msg) = await MeldClientController.Instance.CallAudio.ConnectBluetoothHandsFreeAsync();
            _btCallStatus.Text = msg;
            MeldClientController.Instance.Log(msg);
        }));
        btRow.Children.Add(MakeSubtleButton("📂 打开本地通话录音文件夹", () =>
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "OpenMeld", "CallRecordings");
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
        }));
        stack.Children.Add(btRow);

        var dialRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 14) };
        dialRow.Children.Add(_dialBox);
        dialRow.Children.Add(MakePrimaryButton("📞 发起呼叫", () =>
        {
            string num = _dialBox.Text.Trim();
            if (!string.IsNullOrEmpty(SelectedSerial) && !string.IsNullOrEmpty(num))
            {
                MeldClientController.Instance.SendControl(SelectedSerial, new { type = "call_command", action = "dial", argument = num });
                EnsureCallBanner().UpdateCallState(SelectedSerial, "dialing", num, null, false, "bluetooth");
            }
        }));
        dialRow.Children.Add(MakeSubtleButton("✖ 挂断", () =>
        {
            if (!string.IsNullOrEmpty(SelectedSerial))
            {
                MeldClientController.Instance.SendControl(SelectedSerial, new { type = "call_command", action = "hangup" });
            }
        }));
        stack.Children.Add(dialRow);

        var keypad = new UniformGrid { Columns = 3, Width = 255, HorizontalAlignment = HorizontalAlignment.Left };
        foreach (string key in new[] { "1", "2", "3", "4", "5", "6", "7", "8", "9", "*", "0", "#" })
        {
            string k = key;
            var btn = MakeSubtleButton(k, () =>
            {
                _dialBox.Text += k;
                if (!string.IsNullOrEmpty(SelectedSerial))
                {
                    MeldClientController.Instance.SendControl(SelectedSerial, new { type = "call_command", action = "send_dtmf", argument = k });
                }
            });
            btn.FontSize = 16;
            btn.Margin = new Thickness(3);
            keypad.Children.Add(btn);
        }
        stack.Children.Add(keypad);
        card.Child = stack;
        return card;
    }

    private FrameworkElement BuildFilesStorageAndApkPage()
    {
        var stack = new StackPanel();

        var storageCard = CreateCard(new Thickness(16));
        storageCard.Margin = new Thickness(0, 0, 0, 12);
        var stInner = new StackPanel();
        stInner.Children.Add(SectionTitle("📁 资源管理器侧边栏原生挂载 (支持任意深度目录 & 双向读写) + 存储分析"));
        var fsRow = new WrapPanel { Margin = new Thickness(0, 8, 0, 4) };
        fsRow.Children.Add(MakePrimaryButton("📂 在 Windows 资源管理器打开手机存储", OpenMountedExplorerFolder));
        fsRow.Children.Add(MakeSubtleButton("📊 扫描存储分类占用与大文件", () =>
        {
            if (string.IsNullOrEmpty(SelectedSerial)) return;
            _storageVisualPanel.Children.Clear();
            _storageVisualPanel.Children.Add(new TextBlock { Text = "正在高速扫描手机存储空间与大文件...", Foreground = TextSecondary });
            MeldClientController.Instance.SendControl(SelectedSerial, new
            {
                type = "storage_analyze_request",
                req_id = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                root_path = "/storage/emulated/0"
            });
        }));
        stInner.Children.Add(fsRow);
        stInner.Children.Add(_storageVisualPanel);
        storageCard.Child = stInner;
        stack.Children.Add(storageCard);

        var apkCard = CreateCard(new Thickness(16));
        var apkInner = new StackPanel();
        apkInner.Children.Add(SectionTitle("📦 APK / APKS / APKM / XAPK 安装包检查器 (支持直接拖入窗口预览权限与架构兼容性)"));
        var apkRow = new WrapPanel { Margin = new Thickness(0, 8, 0, 6) };
        apkRow.Children.Add(MakeSubtleButton("选择 APK / XAPK 安装包...", () =>
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "Android Packages (*.apk;*.apks;*.apkm;*.xapk)|*.apk;*.apks;*.apkm;*.xapk|All Files (*.*)|*.*"
            };
            if (dlg.ShowDialog() == true) InspectAndRenderPackage(dlg.FileName);
        }));
        apkRow.Children.Add(MakePrimaryButton("⬇ 一键安装至手机 (自动处理分包 & OBB)", async () =>
        {
            if (string.IsNullOrEmpty(SelectedSerial) || string.IsNullOrEmpty(_selectedPackagePath)) return;
            string ser = SelectedSerial;
            string path = _selectedPackagePath;
            _apkInspectorCard.Children.Add(new TextBlock { Text = "⏳ 正在通过 ADB Session 流式安装...", Foreground = AccentBlue, Margin = new Thickness(0, 6, 0, 0) });
            var res = await Task.Run(() => MeldClientController.Instance.InstallPackage(ser, path));
            bool ok = res?["ok"]?.GetValue<bool>() == true;
            _apkInspectorCard.Children.Add(new TextBlock
            {
                Text = ok ? "✅ 安装成功！" : $"❌ 安装失败：{res?["error"]}",
                Foreground = ok ? Brushes.LightGreen : Brushes.Salmon,
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 4, 0, 0)
            });
            if (ok) RequestInstalledApps();
        }));
        apkInner.Children.Add(apkRow);
        apkInner.Children.Add(_apkInspectorCard);
        apkCard.Child = apkInner;
        stack.Children.Add(apkCard);

        return new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = stack };
    }

    private FrameworkElement BuildCameraWidgetsWebAndMcpPage()
    {
        var stack = new StackPanel();

        var camCard = CreateCard(new Thickness(16));
        camCard.Margin = new Thickness(0, 0, 0, 12);
        var camInner = new StackPanel();
        camInner.Children.Add(SectionTitle("📷 手机前后镜头充当电脑高清摄像头 (带 D3D11 实时硬件预览窗 & 虚拟相机)"));
        var camRow = new WrapPanel { Margin = new Thickness(0, 8, 0, 10) };
        camRow.Children.Add(MakePrimaryButton("🎥 开启后置主摄并打开实时监视窗", () => OpenLiveCameraMonitor(frontFacing: false)));
        camRow.Children.Add(MakeSubtleButton("🤳 开启前置镜头", () => OpenLiveCameraMonitor(frontFacing: true)));
        camRow.Children.Add(MakeSubtleButton("⏹ 关闭摄像头", () =>
        {
            _cameraWindow?.Close();
            _cameraWindow = null;
        }));
        camInner.Children.Add(camRow);

        camInner.Children.Add(SectionTitle("🧩 将手机桌面小组件钉到 Windows 桌面"));
        camInner.Children.Add(MakeSubtleButton("拉取手机可用小组件", () =>
        {
            if (!string.IsNullOrEmpty(SelectedSerial))
            {
                MeldClientController.Instance.SendControl(SelectedSerial, new { type = "list_widgets_request" });
            }
        }));
        camInner.Children.Add(_widgetsWrapPanel);
        camCard.Child = camInner;
        stack.Children.Add(camCard);

        var webMcpCard = CreateCard(new Thickness(16));
        var wmInner = new StackPanel();
        wmInner.Children.Add(SectionTitle("🌐 免安装浏览器 Web 桌面 (局域网其他电脑 / iPad / Linux 浏览器输入 6 位码直连)"));
        var webRow = new WrapPanel { Margin = new Thickness(0, 6, 0, 4) };
        webRow.Children.Add(MakePrimaryButton("启动 Web 桌面网关", () =>
        {
            var res = MeldClientController.Instance.StartWebDesktop(27184);
            if (res?["ok"]?.GetValue<bool>() == true)
            {
                string code = res["data"]?["pairing_code"]?.GetValue<string>() ?? "";
                _webHostStatusText.Text = $"已就绪：http://127.0.0.1:27184  |  6 位授权连接码：{code}";
            }
        }));
        webRow.Children.Add(MakeSubtleButton("关闭 Web 网关", () =>
        {
            MeldClientController.Instance.StopWebDesktop();
            _webHostStatusText.Text = "Web 桌面网关已停止";
        }));
        wmInner.Children.Add(webRow);
        wmInner.Children.Add(_webHostStatusText);

        wmInner.Children.Add(new Separator { Margin = new Thickness(0, 12, 0, 12), Background = BorderSubtle });
        wmInner.Children.Add(SectionTitle("🤖 Android Use — 内置 AI 控机 MCP Server (9 个 phone_* 工具，闲置 60s 自动关闭无障碍)"));
        wmInner.Children.Add(_mcpConfigBox);
        wmInner.Children.Add(MakeSubtleButton("📋 一键复制 MCP 配置 JSON", () => Clipboard.SetText(_mcpConfigBox.Text)));
        webMcpCard.Child = wmInner;
        stack.Children.Add(webMcpCard);

        return new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = stack };
    }

    private void OpenLiveCameraMonitor(bool frontFacing)
    {
        if (string.IsNullOrEmpty(SelectedSerial)) return;
        MeldClientController.Instance.ToggleVirtualCamera(SelectedSerial, true, frontFacing);
        if (_cameraWindow == null || !_cameraWindow.IsLoaded)
        {
            _cameraWindow = new CameraPreviewWindow(SelectedSerial, frontFacing);
            _cameraWindow.Closed += (_, _) => _cameraWindow = null;
            _cameraWindow.Show();
        }
        else
        {
            _cameraWindow.Activate();
        }
    }

    private void InspectAndRenderPackage(string filePath)
    {
        _selectedPackagePath = filePath;
        _apkInspectorCard.Children.Clear();
        var res = MeldClientController.Instance.InspectPackage(filePath);
        var data = res?["data"];
        if (data == null)
        {
            _apkInspectorCard.Children.Add(new TextBlock { Text = $"解析失败：{res?["error"]}", Foreground = Brushes.Salmon });
            return;
        }

        string pkg = data["package_name"]?.GetValue<string>() ?? "";
        string label = data["app_label"]?.GetValue<string>() ?? Path.GetFileNameWithoutExtension(filePath);
        string ver = data["version_name"]?.GetValue<string>() ?? "";
        int minSdk = data["min_sdk"]?.GetValue<int>() ?? 0;
        int targetSdk = data["target_sdk"]?.GetValue<int>() ?? 0;
        string fmt = data["container_format"]?.GetValue<string>() ?? "APK";
        string sig = data["signature_sha256"]?.GetValue<string>() ?? "未检出 V1 证书摘要";
        var abis = data["supported_abis"]?.AsArray().Select(x => x?.GetValue<string>()).Where(x => x != null).ToList() ?? new();

        bool sdkCompat = minSdk <= _connectedDeviceSdk;
        _apkInspectorCard.Children.Add(new TextBlock
        {
            Text = $"[{fmt}] {label} ({pkg})  v{ver}",
            FontSize = 15,
            FontWeight = FontWeights.Bold,
            Foreground = TextPrimary
        });
        _apkInspectorCard.Children.Add(new TextBlock
        {
            Text = $"最低 SDK: {minSdk} · 目标 SDK: {targetSdk} · 原生架构: {(abis.Count > 0 ? string.Join(", ", abis) : "通用 Java/DEX")} · 设备兼容性: {(sdkCompat ? "✅ 兼容当前设备" : "⚠️ 低于设备 SDK 要求")}",
            Foreground = sdkCompat ? Brushes.LightGreen : Brushes.Orange,
            Margin = new Thickness(0, 4, 0, 2)
        });
        _apkInspectorCard.Children.Add(new TextBlock
        {
            Text = $"签名指纹: {sig}",
            FontSize = 11.5,
            Foreground = TextSecondary,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 0, 0, 8)
        });

        if (data["permissions"] is JsonArray perms && perms.Count > 0)
        {
            _apkInspectorCard.Children.Add(new TextBlock { Text = $"声明权限 ({perms.Count} 项)：", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
            foreach (var p in perms.Take(16))
            {
                string pName = p?["name"]?.GetValue<string>() ?? "";
                string risk = p?["risk_level"]?.GetValue<string>() ?? "normal";
                string desc = p?["description_zh"]?.GetValue<string>() ?? "";
                Brush badgeColor = risk == "high" ? Brushes.Salmon : (risk == "medium" ? Brushes.Gold : TextSecondary);
                _apkInspectorCard.Children.Add(new TextBlock
                {
                    Text = $"  • {desc} ({pName.Split('.').LastOrDefault()})",
                    Foreground = badgeColor,
                    FontSize = 12
                });
            }
        }
    }

    private void OnMainWindowPackageDrop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            string f = files[0];
            string ext = Path.GetExtension(f).ToLowerInvariant();
            if (ext is ".apk" or ".apks" or ".apkm" or ".xapk")
            {
                SwitchPage(3);
                InspectAndRenderPackage(f);
            }
        }
    }

    private void PopulateMcpConfigSnippet()
    {
        string mcpExe = Path.Combine(AppContext.BaseDirectory, "openmeld-mcp-server.exe").Replace("\\", "\\\\");
        _mcpConfigBox.Text = "{\n  \"mcpServers\": {\n    \"openmeld-android-use\": {\n      \"command\": \"" + mcpExe + "\",\n      \"args\": []\n    }\n  }\n}";
    }

    public void RefreshDevices(bool autoConnectFirstOnline)
    {
        string prevSerial = SelectedSerial;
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
            if (serial == prevSerial || (state == "device" && _deviceCombo.SelectedItem == null))
            {
                _deviceCombo.SelectedItem = item;
            }
        }

        if (autoConnectFirstOnline && !_autoConnectedOnce && !string.IsNullOrEmpty(SelectedSerial))
        {
            _autoConnectedOnce = true;
            ConnectSelectedDevice(true);
        }
    }

    public async void ConnectSelectedDevice(bool fetchApps)
    {
        string serial = SelectedSerial;
        if (string.IsNullOrEmpty(serial)) return;
        _deviceStatusBadge.Text = "⏳ 正在建立特权通道与挂载文件...";
        var res = await Task.Run(() => MeldClientController.Instance.ConnectUsb(serial));
        if (res?["ok"]?.GetValue<bool>() == true && fetchApps)
        {
            RequestInstalledApps();
        }
        else if (res?["ok"]?.GetValue<bool>() != true)
        {
            _deviceStatusBadge.Text = $"❌ 连接失败: {res?["error"]}";
        }
    }

    public async Task AutoConnectAndOpenMeldAppAsync(string packageName)
    {
        RefreshDevices(false);
        string serial = SelectedSerial;
        if (string.IsNullOrEmpty(serial)) return;
        await Task.Run(() => MeldClientController.Instance.ConnectUsb(serial));
        OpenAppInMeldWindow(packageName, packageName);
    }

    public void OpenMainScreenForSelectedDevice()
    {
        string serial = SelectedSerial;
        if (string.IsNullOrEmpty(serial)) return;
        var win = new AndroidStreamWindow(serial, 0, false, $"手机主屏镜像 — {serial}");
        win.Show();
        MeldClientController.Instance.SendControl(serial, new
        {
            type = "open_main_display",
            max_size = 1600,
            bitrate_bps = 10_000_000,
            max_fps = 60
        });
    }

    public void OpenAppInMeldWindow(string packageName, string label, ImageSource? appIcon = null)
    {
        string serial = SelectedSerial;
        if (string.IsNullOrEmpty(serial)) return;
        var win = new AndroidStreamWindow(serial, -1, true, $"{label} — OpenMeld", packageName, appIcon);
        win.Show();
        MeldClientController.Instance.SendControl(serial, new
        {
            type = "open_meld_app_display",
            package_name = packageName,
            width = 720,
            height = 1080,
            dpi = 260,
            bitrate_bps = 8_000_000
        });
    }

    private void RequestInstalledApps()
    {
        if (string.IsNullOrEmpty(SelectedSerial)) return;
        MeldClientController.Instance.SendControl(SelectedSerial, new
        {
            type = "list_apps_request",
            include_icons = true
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
        bool showSys = _showSystemAppsCheck.IsChecked == true;

        var sorted = _cachedApps
            .Where(a => a != null)
            .OrderBy(a => a?["is_system"]?.GetValue<bool>() ?? false)
            .ThenBy(a => a?["label"]?.GetValue<string>() ?? "");

        foreach (var app in sorted)
        {
            bool isSys = app?["is_system"]?.GetValue<bool>() ?? false;
            string pkg = app?["package_name"]?.GetValue<string>() ?? "";
            string label = app?["label"]?.GetValue<string>() ?? pkg;
            if (!showSys && isSys && !pkg.Contains("settings") && !pkg.Contains("gallery") && !pkg.Contains("vending") && !pkg.Contains("files"))
            {
                continue;
            }
            if (!string.IsNullOrEmpty(q)
                && !label.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !pkg.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string? iconB64 = app?["icon_png_b64"]?.GetValue<string>();
            var bmpIcon = MeldClientController.Instance.GetOrDecodeAppIcon(pkg, iconB64);

            FrameworkElement iconElem;
            if (bmpIcon != null)
            {
                iconElem = new Image
                {
                    Source = bmpIcon,
                    Width = 40,
                    Height = 40,
                    Margin = new Thickness(0, 0, 10, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
            }
            else
            {
                iconElem = new Border
                {
                    Width = 40,
                    Height = 40,
                    CornerRadius = new CornerRadius(10),
                    Background = AccentBlue,
                    Margin = new Thickness(0, 0, 10, 0),
                    Child = new TextBlock
                    {
                        Text = label.Length > 0 ? label[..1].ToUpperInvariant() : "A",
                        Foreground = Brushes.White,
                        FontWeight = FontWeights.Bold,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };
            }

            var row = new DockPanel();
            DockPanel.SetDock(iconElem, Dock.Left);
            row.Children.Add(iconElem);
            row.Children.Add(new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new TextBlock { Text = label, Foreground = TextPrimary, FontWeight = FontWeights.SemiBold, FontSize = 13.5, TextTrimming = TextTrimming.CharacterEllipsis },
                    new TextBlock { Text = pkg, Foreground = TextSecondary, FontSize = 11, TextTrimming = TextTrimming.CharacterEllipsis }
                }
            });

            var cardBtn = new Button
            {
                Width = 228,
                Height = 66,
                Margin = new Thickness(0, 0, 10, 10),
                Padding = new Thickness(12, 8, 12, 8),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Background = BgCard,
                BorderBrush = BorderSubtle,
                BorderThickness = new Thickness(1),
                Cursor = Cursors.Hand,
                Content = row
            };
            cardBtn.Click += (_, _) => OpenAppInMeldWindow(pkg, label, bmpIcon);

            var ctx = new ContextMenu();
            var m1 = new MenuItem { Header = "🪟 在独立桌面窗口打开 (Meld 模式)" };
            m1.Click += (_, _) => OpenAppInMeldWindow(pkg, label, bmpIcon);
            var m2 = new MenuItem { Header = "📱 在手机物理主屏上启动" };
            m2.Click += (_, _) =>
            {
                if (!string.IsNullOrEmpty(SelectedSerial))
                {
                    MeldClientController.Instance.SendControl(SelectedSerial, new { type = "launch_app", package_name = pkg, in_meld_window = false, width = 0, height = 0, dpi = 0 });
                }
            };
            ctx.Items.Add(m1);
            ctx.Items.Add(m2);
            cardBtn.ContextMenu = ctx;

            _appsWrapPanel.Children.Add(cardBtn);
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
                    _connectedDeviceSdk = node["sdk_int"]?.GetValue<int>() ?? 34;
                    string rom = node["rom_flavor"]?.GetValue<string>() ?? "";
                    int pw = node["physical_width"]?.GetValue<int>() ?? 0;
                    int ph = node["physical_height"]?.GetValue<int>() ?? 0;
                    bool multi = node["supports_multi_display"]?.GetValue<bool>() ?? false;
                    _deviceStatusBadge.Foreground = Brushes.LightGreen;
                    _deviceStatusBadge.Text = $"● {mfg} {model} · Android {rel} ({rom}) · {pw}×{ph} · 融合多窗：{(multi ? "支持" : "受限")}";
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
                    if (!string.IsNullOrEmpty(pkg) && !pkg.Contains("launcher") && !pkg.Contains("systemui"))
                    {
                        _currentHandoffPackage = pkg;
                        _handoffLabel.Text = $"✨ 应用接力 (Handoff)：手机当前正在打开 {pkg}";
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
                    RenderStorageAnalysis(node);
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
                            _widgetsWrapPanel.Children.Add(MakeSubtleButton($"➕ {label}", () =>
                            {
                                MeldClientController.Instance.SendControl(serial, new
                                {
                                    type = "bind_widget",
                                    provider = prov,
                                    width_dp = Math.Max(200, mw),
                                    height_dp = Math.Max(120, mh)
                                });
                            }));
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

    private void RenderStorageAnalysis(JsonNode node)
    {
        _storageVisualPanel.Children.Clear();
        ulong total = node["total_bytes"]?.GetValue<ulong>() ?? 1;
        ulong free = node["free_bytes"]?.GetValue<ulong>() ?? 0;
        ulong used = total > free ? (total - free) : 0;
        double usedRatio = Math.Clamp((double)used / Math.Max(1UL, total), 0.0, 1.0);

        _storageVisualPanel.Children.Add(new TextBlock
        {
            Text = $"已用 {used / (1024.0 * 1024 * 1024):F1} GB / 总计 {total / (1024.0 * 1024 * 1024):F1} GB  (可用 {free / (1024.0 * 1024 * 1024):F1} GB)",
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 6)
        });
        _storageVisualPanel.Children.Add(new ProgressBar
        {
            Minimum = 0,
            Maximum = 1,
            Value = usedRatio,
            Height = 12,
            Margin = new Thickness(0, 0, 0, 10)
        });

        if (node["categories"] is JsonArray cats)
        {
            var catWrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
            foreach (var c in cats)
            {
                string cn = c?["category"]?.GetValue<string>() ?? "";
                ulong cb = c?["bytes"]?.GetValue<ulong>() ?? 0;
                catWrap.Children.Add(new Border
                {
                    Background = BgSidebar,
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(10, 6, 10, 6),
                    Margin = new Thickness(0, 0, 8, 6),
                    Child = new TextBlock { Text = $"{cn}: {cb / (1024.0 * 1024):F1} MB", FontSize = 12, Foreground = TextPrimary }
                });
            }
            _storageVisualPanel.Children.Add(catWrap);
        }

        if (node["largest_files"] is JsonArray top && top.Count > 0)
        {
            _storageVisualPanel.Children.Add(new TextBlock { Text = "大文件 Top 12：", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 2, 0, 4) });
            foreach (var f in top.Take(12))
            {
                string fp = f?["path"]?.GetValue<string>() ?? "";
                ulong fb = f?["bytes"]?.GetValue<ulong>() ?? 0;
                _storageVisualPanel.Children.Add(new TextBlock
                {
                    Text = $"  • {fb / (1024.0 * 1024):F1} MB   {fp}",
                    FontSize = 12,
                    Foreground = TextSecondary,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
            }
        }
    }

    private void AddNotificationCard(string serial, JsonNode node)
    {
        string key = node["key"]?.GetValue<string>() ?? "";
        string pkg = node["package_name"]?.GetValue<string>() ?? "";
        string appName = node["app_name"]?.GetValue<string>() ?? "";
        string title = node["title"]?.GetValue<string>() ?? "";
        string body = node["body"]?.GetValue<string>() ?? "";
        string? otp = node["otp_code"]?.GetValue<string>();
        bool canReply = node["can_reply"]?.GetValue<bool>() ?? false;

        var cardStack = new StackPanel();
        cardStack.Children.Add(new TextBlock { Text = $"{appName} · {title}", FontWeight = FontWeights.SemiBold, Foreground = TextPrimary });
        cardStack.Children.Add(new TextBlock { Text = body, Foreground = TextSecondary, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 8) });

        var actionsRow = new WrapPanel();
        if (!string.IsNullOrEmpty(otp))
        {
            actionsRow.Children.Add(MakePrimaryButton($"📋 复制验证码 {otp}", () => Clipboard.SetText(otp)));
        }
        if (!string.IsNullOrEmpty(pkg))
        {
            actionsRow.Children.Add(MakeSubtleButton("🪟 打开该应用", () => OpenAppInMeldWindow(pkg, appName)));
        }
        if (canReply)
        {
            var replyBox = new TextBox { Width = 170, Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 0, 6, 4) };
            actionsRow.Children.Add(replyBox);
            actionsRow.Children.Add(MakePrimaryButton("发送回复", () =>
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
            Background = BgSidebar,
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 0, 0, 8),
            BorderThickness = new Thickness(1),
            BorderBrush = BorderSubtle,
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
        e.Cancel = true;
        if (Application.Current is App app)
        {
            app.MinimizeToTray();
        }
    }

    private static Border CreateCard(Thickness padding) => new()
    {
        Background = BgCard,
        BorderBrush = BorderSubtle,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(12),
        Padding = padding
    };

    private static TextBlock SectionTitle(string text) => new()
    {
        Text = text,
        FontSize = 14.5,
        FontWeight = FontWeights.Bold,
        Foreground = TextPrimary,
        Margin = new Thickness(0, 0, 0, 6)
    };

    private static Button MakePrimaryButton(string text, Action onClick)
    {
        var b = new Button
        {
            Content = text,
            Foreground = Brushes.White,
            Background = AccentBlue,
            BorderThickness = new Thickness(0),
            FontWeight = FontWeights.SemiBold,
            Padding = new Thickness(13, 6, 13, 6),
            Margin = new Thickness(0, 0, 8, 6),
            Cursor = Cursors.Hand
        };
        b.Click += (_, _) => onClick();
        return b;
    }

    private static Button MakeSubtleButton(string text, Action onClick)
    {
        var b = new Button
        {
            Content = text,
            Foreground = TextPrimary,
            Background = new SolidColorBrush(Color.FromArgb(40, 255, 255, 255)),
            BorderBrush = BorderSubtle,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 6, 12, 6),
            Margin = new Thickness(0, 0, 8, 6),
            Cursor = Cursors.Hand
        };
        b.Click += (_, _) => onClick();
        return b;
    }
}
