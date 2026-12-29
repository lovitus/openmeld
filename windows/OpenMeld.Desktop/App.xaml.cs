using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using OpenMeld.Desktop.Services;
using OpenMeld.Desktop.Windows;
using Forms = System.Windows.Forms;

namespace OpenMeld.Desktop;

public partial class App : Application
{
    private Forms.NotifyIcon? _trayIcon;
    private System.Drawing.Icon? _trayDrawingIcon;
    private MainWindow? _mainWindow;
    private string _latestToastOtp = "";

    [DllImport("psapi.dll")]
    private static extern int EmptyWorkingSet(IntPtr hProcess);

    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Out-of-process Explorer Shell Extension preview metadata bridge:
        // OpenMeld.exe --package-reader <inputPath> <resultPath> [locale] [originalFileName]
        for (int i = 0; i < e.Args.Length; i++)
        {
            if (e.Args[i] == "--package-reader")
            {
                int exitCode = PackageReaderCli.Run(e.Args[(i + 1)..]);
                Environment.Exit(exitCode);
                return;
            }
        }

        FluentTheme.ApplyGlobalResources(Resources);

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
        PackageWindow.LaunchInstalledAppRequested += (serial, pkg, label, icon) =>
        {
            Dispatcher.BeginInvoke(() => _mainWindow.OpenAppInMeldWindowForDevice(serial, pkg, label, icon));
        };
        controller.OpenFusionAppRequested += (serial, pkg, label, icon, besideWin, userId) =>
        {
            Dispatcher.BeginInvoke(() => _mainWindow.OpenAppInMeldWindowForDevice(
                serial,
                pkg,
                label,
                icon,
                forceNewSlot: besideWin != null,
                placeBesideWindow: besideWin,
                userId: userId));
        };

        // Check CLI arguments for --inspect-apk <path>, bare .apk/.xapk file association(s),
        // --launch-app <serial> <pkg> [--user <userId>], or --launch-meld <pkg> [--user <userId>]
        var inspectPkgPaths = new List<string>();
        WorkProfileAppIdentity.TryParseLaunchArguments(e.Args, out string? launchSerial, out string? launchMeldPkg, out int launchUserId);

        for (int i = 0; i < e.Args.Length; i++)
        {
            string arg = e.Args[i];
            if (arg == "--inspect-apk" && i + 1 < e.Args.Length)
            {
                inspectPkgPaths.Add(e.Args[++i]);
            }
            else if (arg == "--launch-app" && i + 2 < e.Args.Length)
            {
                i += 2;
            }
            else if (arg is "--launch-meld" or "--user" && i + 1 < e.Args.Length)
            {
                i++;
            }
            else if (!arg.StartsWith('-') && File.Exists(arg))
            {
                string ext = Path.GetExtension(arg).ToLowerInvariant();
                if (ext is ".apk" or ".apks" or ".apkm" or ".xapk")
                {
                    inspectPkgPaths.Add(arg);
                }
            }
        }

        _mainWindow.Show();

        if (inspectPkgPaths.Count > 1)
        {
            PackageBatchWindow.Open(inspectPkgPaths, _mainWindow.SelectedSerial);
        }
        else if (inspectPkgPaths.Count == 1 && File.Exists(inspectPkgPaths[0]))
        {
            PackageWindow.Open(inspectPkgPaths[0], _mainWindow.SelectedSerial);
        }

        if (!string.IsNullOrEmpty(launchMeldPkg))
        {
            await _mainWindow.AutoConnectAndOpenMeldAppAsync(launchMeldPkg, launchSerial, launchUserId);
        }
    }

    private void SetupSystemTray()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("打开 OpenMeld 独立面板", null, (_, _) => RestoreMainWindow());
        menu.Items.Add("托盘悬浮面板 (Tray Flyout)", null, (_, _) =>
        {
            Dispatcher.Invoke(() => _mainWindow?.ToggleTrayFlyout());
        });
        menu.Items.Add("打开手机主屏镜像 (Phone Screen)", null, (_, _) =>
        {
            Dispatcher.Invoke(() => _mainWindow?.OpenMainScreenForSelectedDevice());
        });
        menu.Items.Add("检查 APK / XAPK 安装包...", null, (_, _) =>
        {
            Dispatcher.Invoke(() =>
            {
                var dlg = new Microsoft.Win32.OpenFileDialog
                {
                    Filter = "Android Packages (*.apk;*.apks;*.apkm;*.xapk)|*.apk;*.apks;*.apkm;*.xapk|All Files (*.*)|*.*"
                };
                if (dlg.ShowDialog() == true)
                {
                    PackageWindow.Open(dlg.FileName, _mainWindow?.SelectedSerial);
                }
            });
        });
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("完全退出 OpenMeld", null, (_, _) => ExitCleanly());

        _trayDrawingIcon = FluentTheme.LoadBrandTrayIcon();
        _trayIcon = new Forms.NotifyIcon
        {
            Icon = _trayDrawingIcon,
            Text = "OpenMeld — Android 原生桌面协同",
            ContextMenuStrip = menu,
            Visible = true
        };
        _trayIcon.MouseClick += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Left)
            {
                Dispatcher.Invoke(() =>
                {
                    _mainWindow ??= new MainWindow();
                    _mainWindow.ToggleTrayFlyout();
                });
            }
        };
        _trayIcon.BalloonTipClicked += (_, _) =>
        {
            if (!string.IsNullOrEmpty(_latestToastOtp))
            {
                VerificationCodeFeedbackWindow.ShowCopied(_latestToastOtp);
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
            _mainWindow.PresentStandaloneWindow();
        });
    }

    protected override void OnExit(ExitEventArgs e)
    {
        MeldPreferences.Instance.FlushIfDirty();
        base.OnExit(e);
    }

    public void ExitCleanly()
    {
        MeldPreferences.Instance.FlushIfDirty();
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }
        if (_trayDrawingIcon != null && !ReferenceEquals(_trayDrawingIcon, System.Drawing.SystemIcons.Application))
        {
            try { _trayDrawingIcon.Dispose(); } catch { }
            _trayDrawingIcon = null;
        }
        MeldClientController.Instance.Dispose();
        Shutdown(0);
    }
}
