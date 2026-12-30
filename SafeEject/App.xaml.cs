using System.Drawing;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using SafeEject.Models;
using SafeEject.Native;
using SafeEject.Services;
using SafeEject.Utils;
using Forms = System.Windows.Forms;

namespace SafeEject;

public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;
    private Forms.NotifyIcon? _notifyIcon;
    private Icon? _trayIcon;
    private MainWindow? _mainWindow;

    private volatile List<ExternalDiskInfo> _cachedDisks = new();
    private volatile bool _cachedStartupEnabled;

    public ExternalDiskService DiskService { get; } = new();
    public HandleScannerService ScannerService { get; } = new();
    public StartupService StartupService { get; } = new();
    public SafeEjectService EjectService { get; }

    public App()
    {
        EjectService = new SafeEjectService(ScannerService);
    }

    public void UpdateCachedDisks(List<ExternalDiskInfo> disks) => _cachedDisks = disks;
    public void UpdateCachedStartup(bool enabled) => _cachedStartupEnabled = enabled;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Prevent WPF DirectX black-window bug on hybrid GPU laptops after sleep or hidden tray start
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

        base.OnStartup(e);

        // 1. On-demand elevated helper mode (Store-compliant: only invoked when user clicks Deep Unlock)
        if (e.Args.Length >= 3 && e.Args[0].Equals("--admin-action", StringComparison.OrdinalIgnoreCase))
        {
            int code = AdminHelperService.ExecuteElevatedAction(e.Args[1], e.Args[2]);
            Shutdown(code);
            return;
        }

        // 2. Silent CLI flags used by standalone Windows Installer / Uninstaller
        if (e.Args.Any(a => a.Equals("--install-startup", StringComparison.OrdinalIgnoreCase)))
        {
            var (ok, _) = StartupService.SetEnabled(true);
            Shutdown(ok ? 0 : 1);
            return;
        }

        if (e.Args.Any(a => a.Equals("--uninstall-startup", StringComparison.OrdinalIgnoreCase)))
        {
            StartupService.SetEnabled(false);
            Shutdown(0);
            return;
        }

        _singleInstanceMutex = new Mutex(true, "Local\\SafeEject_SingleInstance_Mutex", out bool createdNew);
        if (!createdNew)
        {
            System.Windows.MessageBox.Show(
                LocalizationService.Instance.Get("AlreadyRunning"),
                "SafeEject",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown();
            return;
        }

        // Enable SeDebugPrivilege if already elevated (silently no-op in Standard User mode)
        Win32Native.EnableDebugPrivilege();

        _mainWindow = new MainWindow(this);
        SetupTrayIcon();

        _ = Task.Run(() =>
        {
            try { _cachedDisks = DiskService.GetExternalDisks(); } catch { }
            try { _cachedStartupEnabled = StartupService.IsEnabled(); } catch { }
        });

        bool startMinimized = e.Args.Any(a =>
            a.Equals("--minimized", StringComparison.OrdinalIgnoreCase)
            || a.Equals("/minimized", StringComparison.OrdinalIgnoreCase));

        if (!startMinimized)
        {
            _mainWindow.Show();
        }
    }

    private void SetupTrayIcon()
    {
        _trayIcon = TrayIconFactory.CreateEjectIcon();
        _notifyIcon = new Forms.NotifyIcon
        {
            Icon = _trayIcon,
            Text = "SafeEject",
            Visible = true
        };

        _notifyIcon.MouseClick += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Left)
            {
                Dispatcher.BeginInvoke(ToggleMainWindow);
            }
        };

        var menu = new Forms.ContextMenuStrip();
        menu.Opening += (_, _) => RebuildTrayMenu(menu);
        _notifyIcon.ContextMenuStrip = menu;
    }

    private void RebuildTrayMenu(Forms.ContextMenuStrip menu)
    {
        var L = LocalizationService.Instance;
        menu.Items.Clear();

        menu.Items.Add(new Forms.ToolStripMenuItem(L.TrayHeader) { Enabled = false });

        var disks = _cachedDisks;
        if (disks.Count == 0)
        {
            menu.Items.Add(new Forms.ToolStripMenuItem(L.TrayNoDrives) { Enabled = false });
        }
        else
        {
            foreach (var disk in disks)
            {
                var captured = disk;
                var label = $"⏏ {L.BtnEject} {disk.DriveLettersSummary} — {disk.FriendlyName} ({disk.TotalSizeFormatted})";
                var item = new Forms.ToolStripMenuItem(label);
                item.Click += async (_, _) =>
                {
                    await Dispatcher.InvokeAsync(async () =>
                    {
                        ShowMainWindow();
                        if (_mainWindow is not null)
                        {
                            await _mainWindow.SmartEjectDiskAsync(captured);
                        }
                    });
                };
                menu.Items.Add(item);
            }
        }

        menu.Items.Add(new Forms.ToolStripSeparator());

        var openItem = new Forms.ToolStripMenuItem(L.TrayOpen);
        openItem.Click += (_, _) => Dispatcher.BeginInvoke(ShowMainWindow);
        menu.Items.Add(openItem);

        var refreshItem = new Forms.ToolStripMenuItem(L.TrayRefresh);
        refreshItem.Click += (_, _) => Dispatcher.BeginInvoke(() => _ = _mainWindow?.RefreshDisksAsync());
        menu.Items.Add(refreshItem);

        var startupItem = new Forms.ToolStripMenuItem(L.TrayStartup)
        {
            Checked = !StartupService.IsRunningAsMsix() && _cachedStartupEnabled
        };
        startupItem.Click += (_, _) =>
        {
            bool target = !startupItem.Checked;
            _ = Task.Run(() =>
            {
                var (ok, msg) = StartupService.SetEnabled(target);
                if (ok && !StartupService.IsRunningAsMsix()) _cachedStartupEnabled = target;
                Dispatcher.BeginInvoke(() =>
                {
                    _ = _mainWindow?.SyncStartupCheckboxAsync();
                    ShowTrayNotification("SafeEject", msg, isError: !ok);
                });
            });
        };
        menu.Items.Add(startupItem);

        menu.Items.Add(new Forms.ToolStripSeparator());

        var exitItem = new Forms.ToolStripMenuItem(L.TrayExit);
        exitItem.Click += (_, _) => Dispatcher.BeginInvoke(ExitApplication);
        menu.Items.Add(exitItem);

        _ = Task.Run(() =>
        {
            try { _cachedDisks = DiskService.GetExternalDisks(); } catch { }
            try { _cachedStartupEnabled = StartupService.IsEnabled(); } catch { }
        });
    }

    public void ShowTrayNotification(string title, string message, bool isError = false)
    {
        if (_notifyIcon is null) return;
        _notifyIcon.ShowBalloonTip(
            4000,
            title,
            message,
            isError ? Forms.ToolTipIcon.Warning : Forms.ToolTipIcon.Info);
    }

    public void ToggleMainWindow()
    {
        if (_mainWindow is null) return;
        if (_mainWindow.IsVisible && _mainWindow.WindowState != WindowState.Minimized)
        {
            _mainWindow.Hide();
        }
        else
        {
            ShowMainWindow();
        }
    }

    public void ShowMainWindow()
    {
        if (_mainWindow is null) return;
        _mainWindow.Show();
        if (_mainWindow.WindowState == WindowState.Minimized)
            _mainWindow.WindowState = WindowState.Normal;
        _mainWindow.Activate();

        _ = _mainWindow.RefreshDisksAsync();
        _ = _mainWindow.SyncStartupCheckboxAsync();
    }

    public void ExitApplication()
    {
        if (_mainWindow is not null)
        {
            _mainWindow.AllowClose = true;
            _mainWindow.Close();
        }

        if (_notifyIcon is not null)
        {
            _notifyIcon.Visible = false;
            _notifyIcon.Dispose();
            _notifyIcon = null;
        }

        _trayIcon?.Dispose();
        _singleInstanceMutex?.ReleaseMutex();
        _singleInstanceMutex?.Dispose();
        Shutdown();
    }
}
