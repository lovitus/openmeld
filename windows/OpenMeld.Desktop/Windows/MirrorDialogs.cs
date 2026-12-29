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

/// <summary>
/// In-Window App Switcher dialog (AppListWindow) allowing instant search &amp; launch/switch
/// of any installed Android app directly from a FusionWindow or PhoneScreenWindow.
/// </summary>
public sealed class AppListWindow : Window
{
    private readonly string _serial;
    private readonly Action<string, string, ImageSource?, bool> _onSelectApp;
    private readonly TextBox _searchBox = new();
    private readonly UniformGrid _grid = new() { Columns = 4 };
    private readonly CheckBox _newWindowCheck;

    public AppListWindow(
        string serial,
        bool defaultOpenInNewWindow,
        Action<string, string, ImageSource?, bool> onSelectApp)
    {
        _serial = serial;
        _onSelectApp = onSelectApp;

        Title = "切换或启动应用";
        Width = 368;
        Height = 510;
        MinWidth = 340;
        MinHeight = 400;
        Background = FluentTheme.CanvasBrush;
        Foreground = FluentTheme.TextPrimaryBrush;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var root = new Grid { Margin = new Thickness(14) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        _searchBox.TextChanged += (_, _) => PopulateApps();
        _searchBox.KeyDown += OnSearchBoxKeyDown;
        var searchHost = FluentTheme.CreateSearchInputBox(_searchBox, "搜索要切换或新开的应用(支持拼音)...");
        Grid.SetRow(searchHost, 0);
        root.Children.Add(searchHost);

        _newWindowCheck = new CheckBox
        {
            Content = "在新的独立融合窗口打开（取消则在当前窗口切换）",
            IsChecked = defaultOpenInNewWindow,
            FontSize = 11.5,
            Margin = new Thickness(2, 8, 2, 8)
        };
        Grid.SetRow(_newWindowCheck, 1);
        root.Children.Add(_newWindowCheck);

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _grid
        };
        Grid.SetRow(scroll, 2);
        root.Children.Add(scroll);

        Content = root;

        SourceInitialized += (_, _) =>
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            NativeMethods.om_window_apply_fluent_chrome(hwnd, 1);
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                Close();
                e.Handled = true;
            }
        };
        Loaded += (_, _) =>
        {
            if (MeldClientController.Instance.GetCachedApps(_serial).Count == 0)
            {
                MeldClientController.Instance.SendControl(_serial, new { type = "list_apps_request", include_icons = true });
            }
            MeldClientController.Instance.ControlMessageReceived += OnControlMsg;
            PopulateApps();
            _searchBox.Focus();
        };
        Closed += (_, _) => MeldClientController.Instance.ControlMessageReceived -= OnControlMsg;
    }

    private void OnControlMsg(string serial, JsonNode node)
    {
        if (serial == _serial && node["type"]?.GetValue<string>() == "list_apps_response")
        {
            Dispatcher.BeginInvoke(PopulateApps);
        }
    }

    private void OnSearchBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        string q = _searchBox.Text.Trim();
        if (string.IsNullOrEmpty(q)) return;

        foreach (var app in MeldClientController.Instance.GetCachedApps(_serial))
        {
            string pkg = app?["package_name"]?.GetValue<string>() ?? "";
            string label = app?["label"]?.GetValue<string>() ?? pkg;
            if (string.IsNullOrEmpty(pkg) || !AppSearchMatcher.Matches(label, pkg, q)) continue;
            var bmp = MeldClientController.Instance.GetOrDecodeAppIcon(pkg, app?["icon_png_b64"]?.GetValue<string>());
            _onSelectApp(pkg, label, bmp, _newWindowCheck.IsChecked == true);
            Close();
            e.Handled = true;
            return;
        }
    }

    private void PopulateApps()
    {
        _grid.Children.Clear();
        string q = _searchBox.Text.Trim();
        var apps = MeldClientController.Instance.GetCachedApps(_serial);
        var seenPackages = new HashSet<string>(StringComparer.Ordinal);

        var ordered = apps
            .Where(a => a != null)
            .OrderBy(a => a?["is_system"]?.GetValue<bool>() ?? false)
            .ThenBy(a => a?["label"]?.GetValue<string>() ?? "")
            .ToList();

        foreach (var app in ordered)
        {
            string pkg = app?["package_name"]?.GetValue<string>() ?? "";
            string label = app?["label"]?.GetValue<string>() ?? pkg;
            bool isSys = app?["is_system"]?.GetValue<bool>() ?? false;
            if (string.IsNullOrEmpty(pkg) || !seenPackages.Add(pkg)) continue;
            if (isSys && string.IsNullOrEmpty(q)
                && !pkg.Contains("settings", StringComparison.OrdinalIgnoreCase)
                && !pkg.Contains("gallery", StringComparison.OrdinalIgnoreCase)
                && !pkg.Contains("files", StringComparison.OrdinalIgnoreCase)
                && !pkg.Contains("vending", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (!string.IsNullOrEmpty(q) && !AppSearchMatcher.Matches(label, pkg, q))
            {
                continue;
            }

            string? iconB64 = app?["icon_png_b64"]?.GetValue<string>();
            var bmp = MeldClientController.Instance.GetOrDecodeAppIcon(pkg, iconB64);

            FrameworkElement iconView = bmp != null
                ? new Border
                {
                    Width = 38,
                    Height = 38,
                    CornerRadius = new CornerRadius(9),
                    ClipToBounds = true,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Child = new Image { Source = bmp, Width = 38, Height = 38, Stretch = Stretch.UniformToFill }
                }
                : new Border
                {
                    Width = 38,
                    Height = 38,
                    CornerRadius = new CornerRadius(9),
                    Background = FluentTheme.AccentBrush,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Child = new TextBlock
                    {
                        Text = label.Length > 0 ? label[..1].ToUpperInvariant() : "A",
                        FontWeight = FontWeights.Bold,
                        Foreground = Brushes.White,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    }
                };

            var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
            stack.Children.Add(iconView);
            stack.Children.Add(new TextBlock
            {
                Text = label,
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = FluentTheme.TextPrimaryBrush,
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                LineHeight = 13.0,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                MaxHeight = 26.5,
                MaxWidth = 70,
                Margin = new Thickness(0, 4, 0, 0)
            });

            var tile = new Button
            {
                Style = FluentTheme.TryGetStyle("FluentTileButton"),
                Height = 82,
                Margin = new Thickness(2.5),
                ToolTip = $"{label}\n{pkg}",
                Content = stack
            };
            tile.Click += (_, _) =>
            {
                bool openNew = _newWindowCheck.IsChecked == true;
                _onSelectApp(pkg, label, bmp, openNew);
                Close();
            };
            _grid.Children.Add(tile);
        }
    }
}

/// <summary>
/// Customizable NavigationShortcuts dialog allowing users to bind Back / Home / Recents
/// to any keyboard shortcut or Right / Middle / X1 / X2 mouse button.
/// </summary>
public sealed class NavigationShortcutsWindow : Window
{
    private NavigationAction? _capturingAction;
    private readonly Dictionary<NavigationAction, Button> _captureButtons = new();

    public NavigationShortcutsWindow()
    {
        Title = "自定义系统导航快捷键";
        Width = 430;
        Height = 345;
        ResizeMode = ResizeMode.NoResize;
        Background = FluentTheme.CanvasBrush;
        Foreground = FluentTheme.TextPrimaryBrush;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var root = new StackPanel { Margin = new Thickness(18, 16, 18, 16) };
        root.Children.Add(new TextBlock
        {
            Text = "点击任意导航项右侧的快捷键胶囊后，按下键盘组合键，或在捕获框上点击鼠标右键 / 中键 / 侧键 4 / 侧键 5 即可完成绑定：",
            FontSize = 12,
            Foreground = FluentTheme.TextSecondaryBrush,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 14)
        });

        foreach (NavigationAction action in Enum.GetValues<NavigationAction>())
        {
            root.Children.Add(BuildActionRow(action));
        }

        root.Children.Add(new TextBlock
        {
            Text = "提示：当鼠标右键未绑定为「返回」时，右键默认在画面内触发 600ms 原生长按菜单。",
            FontSize = 11,
            Foreground = FluentTheme.TextMutedBrush,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 14)
        });

        var bottomRow = new DockPanel();
        var doneBtn = new Button
        {
            Style = FluentTheme.TryGetStyle("FluentPrimaryButton"),
            Content = "完成",
            Padding = new Thickness(18, 6, 18, 6)
        };
        doneBtn.Click += (_, _) => Close();
        DockPanel.SetDock(doneBtn, Dock.Right);
        bottomRow.Children.Add(doneBtn);

        var resetAllBtn = new Button
        {
            Content = "全部恢复默认",
            Padding = new Thickness(12, 6, 12, 6),
            HorizontalAlignment = HorizontalAlignment.Left
        };
        resetAllBtn.Click += (_, _) =>
        {
            _capturingAction = null;
            foreach (NavigationAction a in Enum.GetValues<NavigationAction>())
            {
                NavigationShortcuts.Set(a, null);
            }
            RefreshLabels();
        };
        bottomRow.Children.Add(resetAllBtn);
        root.Children.Add(bottomRow);

        Content = root;

        PreviewKeyDown += OnCapturePreviewKeyDown;
        SourceInitialized += (_, _) =>
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            NativeMethods.om_window_apply_fluent_chrome(hwnd, 1);
        };
    }

    private Border BuildActionRow(NavigationAction action)
    {
        var dock = new DockPanel();

        var resetBtn = new Button
        {
            Style = FluentTheme.TryGetStyle("FluentCapsuleButton"),
            Content = "默认",
            FontSize = 11,
            Padding = new Thickness(8, 2, 8, 2),
            Margin = new Thickness(6, 0, 0, 0),
            ToolTip = $"恢复默认快捷键 ({NavigationShortcuts.Default(action).Label})"
        };
        resetBtn.Click += (_, _) =>
        {
            _capturingAction = null;
            NavigationShortcuts.Set(action, null);
            RefreshLabels();
        };
        DockPanel.SetDock(resetBtn, Dock.Right);
        dock.Children.Add(resetBtn);

        var capBtn = new Button
        {
            MinWidth = 148,
            Padding = new Thickness(12, 5, 12, 5),
            FontWeight = FontWeights.SemiBold,
            Content = NavigationShortcuts.Get(action).Label
        };
        capBtn.Click += (_, _) =>
        {
            _capturingAction = action;
            RefreshLabels();
        };
        capBtn.PreviewMouseDown += (_, e) =>
        {
            if (_capturingAction != action) return;
            ShortcutMouseButton? mb = e.ChangedButton switch
            {
                MouseButton.Right => ShortcutMouseButton.Right,
                MouseButton.Middle => ShortcutMouseButton.Middle,
                MouseButton.XButton1 => ShortcutMouseButton.X1,
                MouseButton.XButton2 => ShortcutMouseButton.X2,
                _ => null
            };
            if (mb.HasValue)
            {
                NavigationShortcuts.Set(action, new NavigationShortcut(Key.None, Keyboard.Modifiers, mb.Value));
                _capturingAction = null;
                RefreshLabels();
                e.Handled = true;
            }
        };
        _captureButtons[action] = capBtn;
        DockPanel.SetDock(capBtn, Dock.Right);
        dock.Children.Add(capBtn);

        FluentIconKind icon = action switch
        {
            NavigationAction.Back => FluentIconKind.Back,
            NavigationAction.Home => FluentIconKind.Home,
            _ => FluentIconKind.Recents
        };
        var titleRow = FluentTheme.IconLabel(icon, NavigationShortcuts.ActionDisplayName(action), 13.5, FluentTheme.TextPrimaryBrush, 7.0, 12.5);
        titleRow.HorizontalAlignment = HorizontalAlignment.Left;
        dock.Children.Add(titleRow);

        return new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = FluentTheme.CardBrush,
            BorderBrush = FluentTheme.BorderBrushSubtle,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 9, 10, 9),
            Margin = new Thickness(0, 0, 0, 8),
            Child = dock
        };
    }

    private void OnCapturePreviewKeyDown(object sender, KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (_capturingAction == null)
        {
            if (key == Key.Escape)
            {
                Close();
                e.Handled = true;
            }
            return;
        }

        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin)
        {
            return;
        }

        ModifierKeys mods = Keyboard.Modifiers;
        bool allowedSingleKey = key is Key.Escape or Key.Back or Key.Tab or Key.Return or Key.Space
            or Key.Left or Key.Right or Key.Up or Key.Down
            or (>= Key.F1 and <= Key.F12);

        if (mods == ModifierKeys.None && !allowedSingleKey)
        {
            // Require modifier for plain letter/number keys so normal typing is not hijacked
            return;
        }

        NavigationShortcuts.Set(_capturingAction.Value, new NavigationShortcut(key, mods, null));
        _capturingAction = null;
        RefreshLabels();
        e.Handled = true;
    }

    private void RefreshLabels()
    {
        foreach (var (action, btn) in _captureButtons)
        {
            bool active = _capturingAction == action;
            btn.Content = active ? "请按键或点鼠标键..." : NavigationShortcuts.Get(action).Label;
            btn.BorderBrush = active ? FluentTheme.AccentBrush : FluentTheme.BorderBrushSubtle;
            btn.Background = active ? FluentTheme.AccentSoftBrush : new SolidColorBrush(Color.FromArgb(36, 255, 255, 255));
        }
    }
}
