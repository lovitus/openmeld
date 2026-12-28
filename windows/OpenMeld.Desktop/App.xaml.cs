using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using OpenMeld.Desktop.Services;
using OpenMeld.Desktop.Windows;
using Forms = System.Windows.Forms;

namespace OpenMeld.Desktop;

public partial class App : System.Windows.Application
{
    private Forms.NotifyIcon? _trayIcon;
    private MainWindow? _mainWindow;

    [DllImport("psapi.dll")]
    private static extern int EmptyWorkingSet(IntPtr hProcess);

    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var controller = MeldClientController.Instance;
        controller.Initialize();

        // CLI mode 1: Automated E2E verification against a connected device (--verify-device <serial>)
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

        _mainWindow = new MainWindow();
        _mainWindow.Show();

        // CLI mode 2: Windows Start Menu Android App Shortcut (--launch-meld <package_name>)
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
        menu.Items.Add("打开 OpenMeld 主控台", null, (_, _) => RestoreMainWindow());
        menu.Items.Add("打开主屏镜像 (Phone Screen)", null, (_, _) =>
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
    }

    public void MinimizeToTray()
    {
        _mainWindow?.Hide();
        // Trim working set when resident in background tray for ultra-low 24/7 memory footprint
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
            if (_mainWindow == null)
            {
                _mainWindow = new MainWindow();
            }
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
