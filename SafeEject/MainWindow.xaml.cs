using System.ComponentModel;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using SafeEject.Models;
using SafeEject.Native;
using SafeEject.Services;

namespace SafeEject;

public partial class MainWindow : Window
{
    private readonly App _app;
    private readonly DispatcherTimer _deviceChangeDebounce;
    private List<ExternalDiskInfo> _currentDisks = new();
    private bool _isRefreshing;

    public bool AllowClose { get; set; }

    public MainWindow(App app)
    {
        InitializeComponent();
        _app = app;

        CmbLanguage.ItemsSource = LocalizationService.SupportedLanguages;
        CmbLanguage.SelectedValue = LocalizationService.Instance.CurrentLanguage;

        _deviceChangeDebounce = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(700)
        };
        _deviceChangeDebounce.Tick += async (_, _) =>
        {
            _deviceChangeDebounce.Stop();
            if (!_currentDisks.Any(d => d.IsBusy))
                await RefreshDisksAsync();
        };

        UpdatePrivilegeBadge();
        Loaded += async (_, _) =>
        {
            await SyncStartupCheckboxAsync();
            await RefreshDisksAsync();
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            source.AddHook(WndProc);
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == Win32Native.WM_DEVICECHANGE)
        {
            int evt = wParam.ToInt32();
            if (evt is Win32Native.DBT_DEVICEARRIVAL
                or Win32Native.DBT_DEVICEREMOVECOMPLETE
                or Win32Native.DBT_DEVNODES_CHANGED)
            {
                _deviceChangeDebounce.Stop();
                _deviceChangeDebounce.Start();
            }
        }
        return IntPtr.Zero;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!AllowClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnClosing(e);
    }

    private void UpdatePrivilegeBadge()
    {
        var L = LocalizationService.Instance;
        bool isAdmin = AdminHelperService.IsCurrentProcessElevated();
        TxtPrivilegeBadge.Text = isAdmin ? L.ModeAdmin : L.ModeStandard;
        TxtPrivilegeBadge.Foreground = isAdmin
            ? (System.Windows.Media.Brush)FindResource("AccentGreen")
            : (System.Windows.Media.Brush)FindResource("TextSecondary");
    }

    private void CmbLanguage_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (CmbLanguage.SelectedValue is string code)
        {
            LocalizationService.Instance.CurrentLanguage = code;
            UpdatePrivilegeBadge();
            foreach (var d in _currentDisks)
                d.RefreshLocalizedText();
            TxtStatus.Text = _currentDisks.Count == 0
                ? LocalizationService.Instance.Get("StatusNoDisks")
                : LocalizationService.Instance.Format("StatusFoundDisks", _currentDisks.Count, DateTime.Now.ToString("HH:mm:ss"));
        }
    }

    public async Task RefreshDisksAsync()
    {
        if (_isRefreshing) return;
        _isRefreshing = true;
        BtnRefresh.IsEnabled = false;

        try
        {
            var disks = await Task.Run(() => _app.DiskService.GetExternalDisks());
            _currentDisks = disks;
            _app.UpdateCachedDisks(disks);
            DiskListControl.ItemsSource = disks;
            EmptyStatePanel.Visibility = disks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            TxtStatus.Text = disks.Count == 0
                ? LocalizationService.Instance.Get("StatusNoDisks")
                : LocalizationService.Instance.Format("StatusFoundDisks", disks.Count, DateTime.Now.ToString("HH:mm:ss"));
        }
        catch (Exception ex)
        {
            TxtStatus.Text = ex.Message;
        }
        finally
        {
            _isRefreshing = false;
            BtnRefresh.IsEnabled = true;
        }
    }

    public async Task SyncStartupCheckboxAsync()
    {
        try
        {
            if (_app.StartupService.IsRunningAsMsix())
            {
                ChkRunAtStartup.IsChecked = false;
                return;
            }
            bool enabled = await Task.Run(() => _app.StartupService.IsEnabled());
            _app.UpdateCachedStartup(enabled);
            ChkRunAtStartup.IsChecked = enabled;
        }
        catch { }
    }

    private async void ChkRunAtStartup_Click(object sender, RoutedEventArgs e)
    {
        if (_app.StartupService.IsRunningAsMsix())
        {
            ChkRunAtStartup.IsChecked = false;
            var (_, msg) = _app.StartupService.SetEnabled(true);
            TxtStatus.Text = msg;
            return;
        }

        bool desired = ChkRunAtStartup.IsChecked == true;
        ChkRunAtStartup.IsEnabled = false;

        try
        {
            var (ok, msg) = await Task.Run(() => _app.StartupService.SetEnabled(desired));
            TxtStatus.Text = msg;

            if (ok)
                _app.UpdateCachedStartup(desired);
            else
                ChkRunAtStartup.IsChecked = !desired;
        }
        finally
        {
            ChkRunAtStartup.IsEnabled = true;
        }
    }

    private async void BtnRefresh_Click(object sender, RoutedEventArgs e) => await RefreshDisksAsync();
    private void BtnHideToTray_Click(object sender, RoutedEventArgs e) => Hide();

    private void BtnDismissPanel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button { Tag: ExternalDiskInfo disk })
            disk.ClearInlinePanel();
    }

    private async void BtnScanDisk_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: ExternalDiskInfo disk } || disk.IsBusy)
            return;

        var L = LocalizationService.Instance;
        disk.IsBusy = true;
        disk.BusyMessage = L.Format("StatusScanning", disk.DriveLettersSummary);
        TxtStatus.Text = disk.BusyMessage;

        try
        {
            var blockers = await Task.Run(() => _app.ScannerService.ScanDiskLocks(disk));
            disk.IsBusy = false;

            if (blockers.Count == 0)
            {
                string clearMsg = L.Format("StatusNoLocks", disk.DriveLettersSummary);
                TxtStatus.Text = clearMsg;
                disk.SetBlockers(Array.Empty<LockingProcessInfo>(), clearMsg, isSuccess: true);
            }
            else
            {
                string warnMsg = L.Format("StatusBlockedCount", blockers.Count, disk.DriveLettersSummary);
                TxtStatus.Text = warnMsg;
                disk.SetBlockers(blockers, warnMsg, isSuccess: false);
            }
        }
        catch (Exception ex)
        {
            disk.IsBusy = false;
            TxtStatus.Text = ex.Message;
        }
    }

    private async void BtnEjectDisk_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: ExternalDiskInfo disk } || disk.IsBusy)
            return;

        await SmartEjectDiskAsync(disk);
    }

    /// <summary>
    /// One-Click Smart Eject:
    /// Runs inline on the disk card. If clean -> ejects & notifies.
    /// If blocked -> expands the inline panel right inside the card with exact blockers & 1-click actions.
    /// </summary>
    public async Task SmartEjectDiskAsync(ExternalDiskInfo disk, bool skipPreScan = false)
    {
        if (disk.IsBusy) return;

        var L = LocalizationService.Instance;
        var progress = new Progress<string>(msg =>
        {
            disk.BusyMessage = msg;
            TxtStatus.Text = msg;
        });

        disk.IsBusy = true;
        disk.BusyMessage = L.Format("StatusEjecting", disk.DriveLettersSummary);

        try
        {
            var result = await _app.EjectService.TrySafeEjectAsync(disk, skipPreScan: skipPreScan, progress: progress);
            disk.IsBusy = false;

            if (result.Success)
            {
                string okMsg = L.Format("StatusEjectSuccess", disk.FriendlyName, disk.DriveLettersSummary);
                TxtStatus.Text = okMsg;
                _app.ShowTrayNotification(L.Get("TraySuccessTitle"), okMsg, isError: false);
                await RefreshDisksAsync();
                return;
            }

            // Blocked -> expand inline panel smoothly right inside this disk card
            string banner;
            if (result.BlockingProcesses.Count > 0 && result.BlockingProcesses.All(p => !p.CanSafelyClose))
            {
                string names = string.Join(", ", result.BlockingProcesses.Select(p => $"{p.ProcessName} (PID {p.ProcessId})"));
                banner = L.Format("StatusSystemOnlyBlock", names, disk.DriveLettersSummary);
            }
            else if (result.BlockingProcesses.Count > 0)
            {
                banner = L.Format("StatusBlockedCount", result.BlockingProcesses.Count, disk.DriveLettersSummary);
            }
            else
            {
                banner = L.Format("StatusVetoGeneric", result.Message);
            }

            TxtStatus.Text = banner;
            disk.SetBlockers(result.BlockingProcesses, banner, isSuccess: false);
        }
        catch (Exception ex)
        {
            disk.IsBusy = false;
            TxtStatus.Text = ex.Message;
            disk.SetBlockers(Array.Empty<LockingProcessInfo>(), ex.Message, isSuccess: false);
        }
    }

    private async void BtnInlineCloseAndEject_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: ExternalDiskInfo disk } || disk.IsBusy)
            return;

        var selected = disk.BlockingProcesses.Where(p => p.IsSelected && p.CanSafelyClose).ToList();
        var L = LocalizationService.Instance;
        var progress = new Progress<string>(msg =>
        {
            disk.BusyMessage = msg;
            TxtStatus.Text = msg;
        });

        disk.IsBusy = true;
        disk.BusyMessage = L.Get("StatusClosing");

        try
        {
            await _app.EjectService.CloseSelectedProcessesAsync(disk, selected, progress);
            disk.IsBusy = false;
            await SmartEjectDiskAsync(disk, skipPreScan: true);
        }
        catch (Exception ex)
        {
            disk.IsBusy = false;
            TxtStatus.Text = ex.Message;
        }
    }

    private async void BtnInlineDeepUnlock_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button { Tag: ExternalDiskInfo disk } || disk.IsBusy)
            return;

        var L = LocalizationService.Instance;
        var confirm = System.Windows.MessageBox.Show(
            L.Format("ConfirmDeepUnlockBody", disk.FriendlyName, disk.DriveLettersSummary),
            L.Get("ConfirmDeepUnlockTitle"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
            return;

        var progress = new Progress<string>(msg =>
        {
            disk.BusyMessage = msg;
            TxtStatus.Text = msg;
        });

        disk.IsBusy = true;
        disk.BusyMessage = L.Format("StatusDeepUnlocking", disk.DriveLettersSummary);

        try
        {
            var result = await AdminHelperService.InvokeElevatedDeepUnlockAsync(disk, _app.EjectService, progress);
            disk.IsBusy = false;

            if (result.Success)
            {
                string okMsg = L.Format("StatusEjectSuccess", disk.FriendlyName, disk.DriveLettersSummary);
                TxtStatus.Text = okMsg;
                _app.ShowTrayNotification(L.Get("TraySuccessTitle"), okMsg, isError: false);
                await RefreshDisksAsync();
                return;
            }

            string banner = string.IsNullOrWhiteSpace(result.Details)
                ? result.Message
                : $"{result.Message} ({result.Details})";
            TxtStatus.Text = banner;
            disk.SetBlockers(result.BlockingProcesses, banner, isSuccess: false);
        }
        catch (Exception ex)
        {
            disk.IsBusy = false;
            TxtStatus.Text = ex.Message;
        }
    }
}
