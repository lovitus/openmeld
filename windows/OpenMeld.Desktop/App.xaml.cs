using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using OpenMeld.Desktop.Services;
using OpenMeld.Desktop.Windows;
using Forms = System.Windows.Forms;

namespace OpenMeld.Desktop;

public partial class App : Application
{
    private Forms.NotifyIcon? _trayIcon;
    private MainWindow? _mainWindow;
    private string _latestToastOtp = "";

    [DllImport("psapi.dll")]
    private static extern int EmptyWorkingSet(IntPtr hProcess);

    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var controller = MeldClientController.Instance;
        controller.Initialize();

        for (int i = 0; i < e.Args.Length; i++)
        {
            if (e.Args[i] == "--verify-device" && i + 1 < e.Args.Length)
            {
                AttachConsole(-1);
                int exitCode = await controller.RunAutomatedDeviceVerificationAsync(e.Args[i + 1]);
                controller.Dispose();
                Environment.Exit(exitCode);
                return;
            }
        }

        SetupSystemTray();

        controller.DesktopToastRequested += (title, body, otp) =>
        {
            _latestToastOtp = otp;
            _trayIcon?.ShowBalloonTip(
                4500,
                title,
                string.IsNullOrEmpty(otp) ? body : $"{body}\n(点击此通知直接复制验证码 {otp})",
                Forms.ToolTipIcon.Info);
        };

        _mainWindow = new MainWindow();
        _mainWindow.Show();

        for (int i = 0; i < e.Args.Length; i++)
        {
            if (e.Args[i] == "--launch-meld" && i + 1 < e.Args.Length)
            {
                string pkg = e.Args[i + 1];
                await _mainWindow.AutoConnectAndOpenMeldAppAsync(pkg);
                break;
            }
        }
    }

    private void SetupSystemTray()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("打开 OpenMeld 协同中心", null, (_, _) => RestoreMainWindow());
        menu.Items.Add("打开手机主屏镜像 (Phone Screen)", null, (_, _) =>
        {
            Dispatcher.Invoke(() => _mainWindow?.OpenMainScreenForSelectedDevice());
        });
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("完全退出 OpenMeld", null, (_, _) => ExitCleanly());

        _trayIcon = new Forms.NotifyIcon
        {
            Icon = System.Drawing.SystemIcons.Application,
            Text = "OpenMeld — Android 原生桌面协同",
            ContextMenuStrip = menu,
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) => RestoreMainWindow();
        _trayIcon.BalloonTipClicked += (_, _) =>
        {
            if (!string.IsNullOrEmpty(_latestToastOtp))
            {
                Dispatcher.Invoke(() =>
                {
                    try { Clipboard.SetText(_latestToastOtp); } catch { }
                });
            }
            else
            {
                RestoreMainWindow();
            }
        };
    }

    public void MinimizeToTray()
    {
        _mainWindow?.Hide();
        try
        {
            GC.Collect(2, GCCollectionMode.Optimized, false);
            EmptyWorkingSet(Process.GetCurrentProcess().Handle);
        }
        catch { }
    }

    private void RestoreMainWindow()
    {
        Dispatcher.Invoke(() =>
        {
            _mainWindow ??= new MainWindow();
            _mainWindow.Show();
            if (_mainWindow.WindowState == WindowState.Minimized)
            {
                _mainWindow.WindowState = WindowState.Normal;
            }
            _mainWindow.Activate();
        });
    }

    public void ExitCleanly()
    {
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
        MeldClientController.Instance.Dispose();
        Shutdown(0);
    }
}
