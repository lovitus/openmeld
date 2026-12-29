using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using OpenMeld.Desktop.Services;

namespace OpenMeld.Desktop.Windows;

/// <summary>
/// Toggleable 310 DIP "Android Use" Supervised AI MCP Drawer attached to the left side of PhoneScreenWindow.
/// Displays live AI MCP execution steps (Observe, Click, Type, Swipe, Key, Launch), Pause/Resume takeover toggle,
/// and step-click [ref] bounding-box / tap-vector overlay preview.
/// </summary>
public sealed class McpConsolePanel : Border
{
    public const double DrawerWidthDip = 310.0;

    private readonly string _serial;
    private readonly TextBlock _taskTitleText;
    private readonly Ellipse _statusDot;
    private readonly TextBlock _statusLabel;
    private readonly Button _pauseResumeBtn;
    private readonly StackPanel _stepsStack;
    private string? _selectedStepId;

    public event Action<McpStepRecord>? StepReplaySelected;

    public McpConsolePanel(string serial)
    {
        _serial = serial;
        Width = DrawerWidthDip;
        Background = FluentTheme.SurfaceBrush;
        BorderBrush = FluentTheme.BorderBrushSubtle;
        BorderThickness = new Thickness(0, 0, 1, 0);

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Header
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // Controls bar
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // Timeline

        // Row 0: Task Title + Status Dot
        var headerStack = new StackPanel { Margin = new Thickness(14, 12, 14, 8) };
        var brandRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
        var botIcon = FluentTheme.Icon(FluentIconKind.BotMcp, 14.0, FluentTheme.AccentBrush);
        botIcon.Margin = new Thickness(0, 0, 6, 0);
        brandRow.Children.Add(botIcon);
        brandRow.Children.Add(new TextBlock
        {
            Text = "Android Use · AI 监督控制台",
            FontSize = 11.5,
            FontWeight = FontWeights.Bold,
            Foreground = FluentTheme.AccentBrush,
            VerticalAlignment = VerticalAlignment.Center
        });
        headerStack.Children.Add(brandRow);

        _taskTitleText = new TextBlock
        {
            Text = "等待 AI Agent 连接与执行",
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = FluentTheme.TextPrimaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        headerStack.Children.Add(_taskTitleText);

        var statusRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        _statusDot = new Ellipse
        {
            Width = 7,
            Height = 7,
            Fill = FluentTheme.SuccessBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0)
        };
        _statusLabel = new TextBlock
        {
            Text = "空闲就绪 · 点击任意步骤预览 [ref] 选框",
            FontSize = 10.5,
            Foreground = FluentTheme.TextSecondaryBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        statusRow.Children.Add(_statusDot);
        statusRow.Children.Add(_statusLabel);
        headerStack.Children.Add(statusRow);

        Grid.SetRow(headerStack, 0);
        root.Children.Add(headerStack);

        // Row 1: Supervised Pause/Resume + Demo Observe + Clear Bar
        var toolbarBorder = new Border
        {
            BorderBrush = FluentTheme.BorderBrushSubtle,
            BorderThickness = new Thickness(0, 1, 0, 1),
            Padding = new Thickness(12, 7, 12, 7),
            Background = new SolidColorBrush(Color.FromArgb(40, 12, 16, 24))
        };
        var toolbarDock = new DockPanel();

        var clearBtn = new Button
        {
            Style = FluentTheme.TryGetStyle("FluentCapsuleButton"),
            Height = 25,
            Padding = new Thickness(8, 2, 8, 2),
            Content = FluentTheme.Icon(FluentIconKind.Trash, 11.5, FluentTheme.TextSecondaryBrush),
            ToolTip = "清空步骤记录",
            Focusable = false
        };
        clearBtn.Click += (_, _) =>
        {
            _selectedStepId = null;
            MeldClientController.Instance.ClearMcpSteps(_serial);
        };
        DockPanel.SetDock(clearBtn, Dock.Right);
        toolbarDock.Children.Add(clearBtn);

        var observeBtn = new Button
        {
            Style = FluentTheme.TryGetStyle("FluentCapsuleButton"),
            Height = 25,
            Padding = new Thickness(9, 2, 9, 2),
            Margin = new Thickness(0, 0, 6, 0),
            Content = "快照测试",
            ToolTip = "记录一次屏幕观察步骤并预览 [ref] 选框叠加",
            Focusable = false
        };
        observeBtn.Click += (_, _) => TriggerInteractiveSnapshotProbe();
        DockPanel.SetDock(observeBtn, Dock.Right);
        toolbarDock.Children.Add(observeBtn);

        _pauseResumeBtn = new Button
        {
            Style = FluentTheme.TryGetStyle("FluentCapsuleButton"),
            Height = 25,
            Padding = new Thickness(10, 2, 10, 2),
            HorizontalAlignment = HorizontalAlignment.Left,
            Focusable = false
        };
        _pauseResumeBtn.Click += (_, _) =>
        {
            bool nowPaused = !MeldClientController.Instance.IsMcpPaused(_serial);
            MeldClientController.Instance.SetMcpPaused(
                _serial,
                nowPaused,
                nowPaused ? "用户手动暂停并接管手机控制" : "已恢复 AI 控机执行权限");
        };
        toolbarDock.Children.Add(_pauseResumeBtn);
        toolbarBorder.Child = toolbarDock;
        Grid.SetRow(toolbarBorder, 1);
        root.Children.Add(toolbarBorder);

        // Row 2: Scrollable Steps Timeline
        _stepsStack = new StackPanel { Margin = new Thickness(10, 10, 10, 12) };
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _stepsStack
        };
        Grid.SetRow(scroll, 2);
        root.Children.Add(scroll);

        Child = root;

        Loaded += (_, _) =>
        {
            MeldClientController.Instance.McpActivityChanged += OnControllerMcpChanged;
            RefreshTimeline();
        };
        Unloaded += (_, _) =>
        {
            MeldClientController.Instance.McpActivityChanged -= OnControllerMcpChanged;
        };
    }

    private void OnControllerMcpChanged(string changedSerial)
    {
        if (changedSerial != _serial) return;
        Dispatcher.BeginInvoke(RefreshTimeline);
    }

    private void TriggerInteractiveSnapshotProbe()
    {
        var info = MeldClientController.Instance.GetDeviceInfo(_serial);
        int w = info?.PhysicalWidth > 0 ? info.PhysicalWidth : 1080;
        int h = info?.PhysicalHeight > 0 ? info.PhysicalHeight : 2400;
        var fg = MeldClientController.Instance.GetLatestForegroundApp(_serial);

        var probeStep = new McpStepRecord
        {
            TaskName = "实时无障碍界面树巡检",
            Command = "observe",
            State = "completed",
            PackageName = fg?.PackageName ?? "",
            RefId = 1,
            ElementBoundsPx = new Rect(w * 0.10, h * 0.12, w * 0.80, h * 0.11),
            TapPx = new Point(w * 0.50, h * 0.175),
            Summary = $"[1] container \"{fg?.Label ?? "当前活动窗口"}\" @{w / 2},{(int)(h * 0.175)} (点击预览 [ref] 选框)"
        };
        MeldClientController.Instance.SendControl(_serial, new { type = "mcp_observe_request", display_id = 0 });
        MeldClientController.Instance.RecordMcpStep(_serial, probeStep);
        _selectedStepId = probeStep.Id;
        StepReplaySelected?.Invoke(probeStep);
    }

    public void RefreshTimeline()
    {
        bool paused = MeldClientController.Instance.IsMcpPaused(_serial);
        var steps = MeldClientController.Instance.GetMcpSteps(_serial);

        _pauseResumeBtn.Content = FluentTheme.IconLabel(
            paused ? FluentIconKind.Play : FluentIconKind.Pause,
            paused ? "恢复 AI 控机" : "暂停接管",
            10.5,
            Brushes.White,
            4.5,
            11.0);
        _pauseResumeBtn.Background = paused
            ? FluentTheme.AccentBrush
            : new SolidColorBrush(Color.FromArgb(45, 245, 158, 11));

        if (paused)
        {
            _statusDot.Fill = new SolidColorBrush(Color.FromRgb(245, 158, 11));
            _statusLabel.Text = "已暂停 — 用户人工接管中";
        }
        else if (steps.Count > 0 && steps[^1].State is "started" or "queued")
        {
            _statusDot.Fill = FluentTheme.AccentBrush;
            _statusLabel.Text = "AI Agent 正在执行操作...";
        }
        else
        {
            _statusDot.Fill = FluentTheme.SuccessBrush;
            _statusLabel.Text = steps.Count > 0 ? $"已完成 {steps.Count} 步 · 点击步骤回放选框" : "空闲就绪 · 监听 MCP 通道";
        }

        if (steps.Count > 0 && !string.IsNullOrWhiteSpace(steps[^1].TaskName))
        {
            _taskTitleText.Text = steps[^1].TaskName;
        }

        _stepsStack.Children.Clear();
        if (steps.Count == 0)
        {
            var emptyBox = new Border
            {
                CornerRadius = new CornerRadius(10),
                Background = FluentTheme.CardBrush,
                BorderBrush = FluentTheme.BorderBrushSubtle,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(14),
                Margin = new Thickness(2, 12, 2, 0),
                Child = new StackPanel
                {
                    Children =
                    {
                        new TextBlock
                        {
                            Text = "尚无 AI 执行步骤",
                            FontSize = 12,
                            FontWeight = FontWeights.SemiBold,
                            Foreground = FluentTheme.TextPrimaryBrush,
                            Margin = new Thickness(0, 0, 0, 4)
                        },
                        new TextBlock
                        {
                            Text = "当 Claude / Cursor 等客户端通过 openmeld-mcp-server 调用 Observe、Click、Type、Swipe 时，每一步操作都会在此处实时展示，点击任意步骤即可在右侧画面高亮对应 [ref] 元素边框。",
                            FontSize = 11,
                            Foreground = FluentTheme.TextSecondaryBrush,
                            TextWrapping = TextWrapping.Wrap
                        }
                    }
                }
            };
            _stepsStack.Children.Add(emptyBox);
            return;
        }

        foreach (var step in steps.Reverse())
        {
            _stepsStack.Children.Add(BuildStepRow(step));
        }
    }

    private Button BuildStepRow(McpStepRecord step)
    {
        bool isSelected = step.Id == _selectedStepId;
        var (cmdLabel, badgeBrush) = FormatCommandMeta(step.Command, step.State);

        var topDock = new DockPanel();
        topDock.Children.Add(new TextBlock
        {
            Text = step.Timestamp.ToLocalTime().ToString("HH:mm:ss"),
            FontSize = 10,
            FontFamily = new FontFamily("Consolas"),
            Foreground = FluentTheme.TextMutedBrush,
            VerticalAlignment = VerticalAlignment.Center
        });
        DockPanel.SetDock(topDock.Children[0], Dock.Right);

        var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
        titleRow.Children.Add(new Border
        {
            Width = 7,
            Height = 7,
            CornerRadius = new CornerRadius(3.5),
            Background = badgeBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0)
        });
        titleRow.Children.Add(new TextBlock
        {
            Text = step.RefId.HasValue ? $"{cmdLabel}  [ref={step.RefId.Value}]" : cmdLabel,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = FluentTheme.TextPrimaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        topDock.Children.Add(titleRow);

        var bodyStack = new StackPanel();
        bodyStack.Children.Add(topDock);
        if (!string.IsNullOrWhiteSpace(step.Summary))
        {
            bodyStack.Children.Add(new TextBlock
            {
                Text = step.Summary,
                FontSize = 11,
                Foreground = FluentTheme.TextSecondaryBrush,
                TextWrapping = TextWrapping.Wrap,
                MaxHeight = 46,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(13, 3, 0, 0)
            });
        }

        var btn = new Button
        {
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = isSelected ? FluentTheme.AccentSoftBrush : FluentTheme.CardBrush,
            BorderBrush = isSelected ? FluentTheme.AccentBrush : FluentTheme.BorderBrushSubtle,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 7),
            Focusable = false,
            ToolTip = "点击在手机画面上高亮此步骤的 [ref] 选框或触控轨迹",
            Content = bodyStack
        };
        btn.Click += (_, _) =>
        {
            _selectedStepId = step.Id;
            StepReplaySelected?.Invoke(step);
            RefreshTimeline();
        };
        return btn;
    }

    private static (string Label, Brush ColorBrush) FormatCommandMeta(string command, string state)
    {
        string lower = (command ?? "").ToLowerInvariant();
        string label = lower switch
        {
            "observe" or "phone_observe" or "phone_screen" => "Observe · 观察界面",
            "click" or "tap" or "phone_tap" or "phone_click" => "Click · 点击元素",
            "long_press" or "phone_long_press" => "LongPress · 长按",
            "type" or "phone_type" => "Type · 输入文本",
            "swipe" or "phone_swipe" or "scroll" => "Swipe · 滑动手势",
            "key" or "phone_key" or "phone_press_key" => "Key · 系统按键",
            "launch" or "phone_launch" or "phone_launch_app" => "Launch · 启动应用",
            "pause" => "Pause · 用户接管",
            "resume" => "Resume · 恢复控机",
            _ => command ?? "MCP Step"
        };

        Brush color = state switch
        {
            "failed" or "policyDenied" => FluentTheme.DangerBrush,
            "waitingForUser" => new SolidColorBrush(Color.FromRgb(245, 158, 11)),
            "started" or "queued" => FluentTheme.AccentBrush,
            _ => FluentTheme.SuccessBrush
        };
        return (label, color);
    }
}
