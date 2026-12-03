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

    // Cached snapshots so right-clicking the System Tray never blocks the UI thread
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
        // Prevent WPF DirectX black-window bug on hybrid GPU laptops (e.g. after sleep or hidden tray start)
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

        base.OnStartup(e);

        // Silent CLI flags used by the Windows Installer / Uninstaller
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
                "SafeEject กำลังทำงานอยู่ใน System Tray (มุมขวาล่าง) แล้วครับ",
                "SafeEject",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
            Shutdown();
            return;
        }

        // Enable SeDebugPrivilege for accurate cross-process handle inspection
        Win32Native.EnableDebugPrivilege();

        _mainWindow = new MainWindow(this);
        SetupTrayIcon();

        // Warm up cached disk list and startup status in the background (never block UI thread)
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
            Text = "SafeEject — ถอด External HDD อย่างปลอดภัย",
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
        menu.Items.Clear();

        var header = new Forms.ToolStripMenuItem("External Drives ที่เชื่อมต่ออยู่") { Enabled = false };
        menu.Items.Add(header);

        var disks = _cachedDisks;
        if (disks.Count == 0)
        {
            menu.Items.Add(new Forms.ToolStripMenuItem("  (ไม่พบ External HDD / USB)") { Enabled = false });
        }
        else
        {
            foreach (var disk in disks)
            {
                var captured = disk;
                var label = $"⏏ Eject {disk.DriveLettersSummary} — {disk.FriendlyName} ({disk.TotalSizeFormatted})";
                var item = new Forms.ToolStripMenuItem(label);
                item.Click += async (_, _) =>
                {
                    await Dispatcher.InvokeAsync(async () =>
                    {
                        ShowMainWindow();
                        if (_mainWindow is not null)
                        {
                            await _mainWindow.ExecuteSafeEjectFlowAsync(captured);
                        }
                    });
                };
                menu.Items.Add(item);
            }
        }

        menu.Items.Add(new Forms.ToolStripSeparator());

        var openItem = new Forms.ToolStripMenuItem("เปิดหน้าต่าง SafeEject");
        openItem.Click += (_, _) => Dispatcher.BeginInvoke(ShowMainWindow);
        menu.Items.Add(openItem);

        var refreshItem = new Forms.ToolStripMenuItem("รีเฟรชรายการไดรฟ์");
        refreshItem.Click += (_, _) => Dispatcher.BeginInvoke(() => _ = _mainWindow?.RefreshDisksAsync());
        menu.Items.Add(refreshItem);

        var startupItem = new Forms.ToolStripMenuItem("เปิดอัตโนมัติตอนบูต Windows")
        {
            Checked = _cachedStartupEnabled
        };
        startupItem.Click += (_, _) =>
        {
            bool target = !startupItem.Checked;
            _ = Task.Run(() =>
            {
                var (ok, msg) = StartupService.SetEnabled(target);
                if (ok) _cachedStartupEnabled = target;
                Dispatcher.BeginInvoke(() =>
                {
                    _ = _mainWindow?.SyncStartupCheckboxAsync();
                    ShowTrayNotification(ok ? "ตั้งค่า Startup" : "ตั้งค่า Startup ไม่สำเร็จ", msg, isError: !ok);
                });
            });
        };
        menu.Items.Add(startupItem);

        menu.Items.Add(new Forms.ToolStripSeparator());

        var exitItem = new Forms.ToolStripMenuItem("ออกจากโปรแกรม");
        exitItem.Click += (_, _) => Dispatcher.BeginInvoke(ExitApplication);
        menu.Items.Add(exitItem);

        // Refresh cache in background for next menu open (0ms UI block)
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

        // Refresh asynchronously AFTER window is visible so UI paints immediately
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
