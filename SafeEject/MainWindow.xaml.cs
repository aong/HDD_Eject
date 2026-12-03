using System.ComponentModel;
using System.Security.Principal;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using SafeEject.Models;
using SafeEject.Native;

namespace SafeEject;

public partial class MainWindow : Window
{
    private readonly App _app;
    private readonly DispatcherTimer _deviceChangeDebounce;
    private bool _isBusy;
    private bool _isRefreshing;

    public bool AllowClose { get; set; }

    public MainWindow(App app)
    {
        InitializeComponent();
        _app = app;

        _deviceChangeDebounce = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(700)
        };
        _deviceChangeDebounce.Tick += async (_, _) =>
        {
            _deviceChangeDebounce.Stop();
            if (!_isBusy)
                await RefreshDisksAsync();
        };

        UpdateAdminBadge();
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

    private void UpdateAdminBadge()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        bool isAdmin = principal.IsInRole(WindowsBuiltInRole.Administrator);
        TxtAdminBadge.Text = isAdmin ? "Administrator ✓" : "Standard User (สิทธิ์จำกัด)";
    }

    public async Task RefreshDisksAsync()
    {
        if (_isRefreshing) return;
        _isRefreshing = true;
        BtnRefresh.IsEnabled = false;
        if (!_isBusy)
            TxtStatus.Text = "กำลังค้นหา External HDD / USB ...";

        try
        {
            var disks = await Task.Run(() => _app.DiskService.GetExternalDisks());
            _app.UpdateCachedDisks(disks);
            DiskListControl.ItemsSource = disks;
            EmptyStatePanel.Visibility = disks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (!_isBusy)
            {
                TxtStatus.Text = disks.Count == 0
                    ? "ไม่พบ External HDD / USB ที่เชื่อมต่ออยู่"
                    : $"พบ External Disk จำนวน {disks.Count} ลูก (อัปเดตล่าสุด {DateTime.Now:HH:mm:ss})";
            }
        }
        catch (Exception ex)
        {
            TxtStatus.Text = $"เกิดข้อผิดพลาดในการอ่านรายการไดรฟ์: {ex.Message}";
        }
        finally
        {
            _isRefreshing = false;
            if (!_isBusy)
                BtnRefresh.IsEnabled = true;
        }
    }

    private void SetBusy(bool busy, string? message = null)
    {
        _isBusy = busy;
        ProgressBanner.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        BtnRefresh.IsEnabled = !busy && !_isRefreshing;
        DiskListControl.IsEnabled = !busy;
        if (!string.IsNullOrWhiteSpace(message))
        {
            TxtProgress.Text = message;
            TxtStatus.Text = message;
        }
    }

    private async void BtnRefresh_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        await RefreshDisksAsync();
    }

    private void BtnHideToTray_Click(object sender, RoutedEventArgs e)
    {
        Hide();
    }

    public async Task SyncStartupCheckboxAsync()
    {
        try
        {
            bool enabled = await Task.Run(() => _app.StartupService.IsEnabled());
            _app.UpdateCachedStartup(enabled);
            ChkRunAtStartup.IsChecked = enabled;
        }
        catch
        {
            // Ignore
        }
    }

    private async void ChkRunAtStartup_Click(object sender, RoutedEventArgs e)
    {
        bool desired = ChkRunAtStartup.IsChecked == true;
        ChkRunAtStartup.IsEnabled = false;
        TxtStatus.Text = desired ? "กำลังตั้งค่าเปิดอัตโนมัติตอนบูต..." : "กำลังปิดการเปิดอัตโนมัติ...";

        try
        {
            var (ok, msg) = await Task.Run(() => _app.StartupService.SetEnabled(desired));
            TxtStatus.Text = msg;

            if (ok)
            {
                _app.UpdateCachedStartup(desired);
            }
            else
            {
                ChkRunAtStartup.IsChecked = !desired;
                System.Windows.MessageBox.Show(msg, "ตั้งค่าเปิดอัตโนมัติไม่สำเร็จ", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        finally
        {
            ChkRunAtStartup.IsEnabled = true;
        }
    }

    private async void BtnScanDisk_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        if (sender is not System.Windows.Controls.Button { Tag: ExternalDiskInfo disk }) return;

        SetBusy(true, $"กำลังสแกนหาโปรเซสและไฟล์ที่ล็อก {disk.DriveLettersSummary} ...");
        try
        {
            var blockers = await Task.Run(() => _app.ScannerService.ScanDiskLocks(disk));
            SetBusy(false);

            if (blockers.Count == 0)
            {
                TxtStatus.Text = $"ไม่พบโปรเซสที่ล็อก {disk.DriveLettersSummary} — พร้อม Eject อย่างปลอดภัย";
                System.Windows.MessageBox.Show(
                    $"ไม่พบโปรแกรมหรือไฟล์ที่เปิดค้างอยู่บน \"{disk.FriendlyName}\" ({disk.DriveLettersSummary})\nสามารถกด Eject ได้อย่างปลอดภัยครับ",
                    "ผลการสแกน — ไม่พบตัวล็อก",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            else
            {
                await HandleBlockingProcessesDialogAsync(disk, blockers);
            }
        }
        catch (Exception ex)
        {
            SetBusy(false);
            System.Windows.MessageBox.Show($"เกิดข้อผิดพลาดในการสแกน: {ex.Message}", "SafeEject", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void BtnEjectDisk_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        if (sender is not System.Windows.Controls.Button { Tag: ExternalDiskInfo disk }) return;

        await ExecuteSafeEjectFlowAsync(disk);
    }

    public async Task ExecuteSafeEjectFlowAsync(ExternalDiskInfo disk)
    {
        if (_isBusy) return;

        var progress = new Progress<string>(msg =>
        {
            TxtProgress.Text = msg;
            TxtStatus.Text = msg;
        });

        SetBusy(true, $"กำลังเริ่มขั้นตอน Safe Eject สำหรับ {disk.FriendlyName} ({disk.DriveLettersSummary}) ...");
        try
        {
            var result = await _app.EjectService.TrySafeEjectAsync(disk, skipPreScan: false, progress: progress);
            SetBusy(false);

            if (result.Success)
            {
                TxtStatus.Text = result.Message;
                _app.ShowTrayNotification("SafeEject สำเร็จ", result.Message, isError: false);
                await RefreshDisksAsync();
                return;
            }

            if (result.NeedsUserConfirmation)
            {
                await HandleBlockingProcessesDialogAsync(disk, result.BlockingProcesses);
                return;
            }

            if (result.IsSystemOnlyBlock)
            {
                await HandleSystemOnlyBlockPromptAsync(disk, result);
                return;
            }

            // Failed without known user-mode handle blockers (e.g. kernel/driver veto)
            TxtStatus.Text = result.Message;
            string body = string.IsNullOrWhiteSpace(result.Details)
                ? result.Message
                : $"{result.Message}\n\nรายละเอียดเพิ่มเติม:\n{result.Details}";

            System.Windows.MessageBox.Show(body, "ยังไม่สามารถ Eject ได้", MessageBoxButton.OK, MessageBoxImage.Warning);
            await RefreshDisksAsync();
        }
        catch (Exception ex)
        {
            SetBusy(false);
            TxtStatus.Text = $"เกิดข้อผิดพลาด: {ex.Message}";
            System.Windows.MessageBox.Show($"เกิดข้อผิดพลาด: {ex.Message}", "SafeEject", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task HandleBlockingProcessesDialogAsync(ExternalDiskInfo disk, List<LockingProcessInfo> initialBlockers)
    {
        var currentBlockers = initialBlockers;

        while (true)
        {
            var dialog = new LockingProcessesWindow(disk, currentBlockers)
            {
                Owner = this
            };

            dialog.ShowDialog();

            if (dialog.UserAction == LockingDialogAction.Cancel)
            {
                TxtStatus.Text = "ยกเลิกการ Eject";
                return;
            }

            if (dialog.UserAction == LockingDialogAction.Rescan)
            {
                SetBusy(true, $"กำลังสแกนหาตัวล็อกบน {disk.DriveLettersSummary} อีกครั้ง...");
                currentBlockers = await Task.Run(() => _app.ScannerService.ScanDiskLocks(disk));
                SetBusy(false);

                if (currentBlockers.Count == 0)
                {
                    // All clear now -> proceed to eject!
                    await PerformEjectAfterCleanupAsync(disk);
                    return;
                }
                continue;
            }

            if (dialog.UserAction == LockingDialogAction.FlushDismountAndEject)
            {
                await ExecuteFlushDismountAndEjectAsync(disk);
                return;
            }

            if (dialog.UserAction == LockingDialogAction.CloseSelectedAndEject)
            {
                var selected = dialog.SelectedProcesses;
                var progress = new Progress<string>(msg =>
                {
                    TxtProgress.Text = msg;
                    TxtStatus.Text = msg;
                });

                SetBusy(true, "กำลังปิดโปรเซสที่ผู้ใช้ยืนยัน...");
                var (_, warnings) = await _app.EjectService.CloseSelectedProcessesAsync(disk, selected, progress);
                SetBusy(false);

                if (warnings.Count > 0)
                {
                    TxtStatus.Text = string.Join(" | ", warnings);
                }

                await PerformEjectAfterCleanupAsync(disk);
                return;
            }
        }
    }

    private async Task PerformEjectAfterCleanupAsync(ExternalDiskInfo disk)
    {
        var progress = new Progress<string>(msg =>
        {
            TxtProgress.Text = msg;
            TxtStatus.Text = msg;
        });

        SetBusy(true, $"กำลัง Flush Cache และ Eject \"{disk.FriendlyName}\" ...");
        var result = await _app.EjectService.TrySafeEjectAsync(disk, skipPreScan: true, progress: progress);
        SetBusy(false);

        if (result.Success)
        {
            TxtStatus.Text = result.Message;
            _app.ShowTrayNotification("SafeEject สำเร็จ", result.Message, isError: false);
            await RefreshDisksAsync();
            return;
        }

        if (result.NeedsUserConfirmation)
        {
            var retry = System.Windows.MessageBox.Show(
                $"{result.Message}\n\nยังมีโปรเซสที่ถือ Handle ค้างอยู่ ต้องการดูรายการเพื่อจัดการต่อหรือไม่?",
                "ยังมีโปรเซสล็อกไดรฟ์อยู่",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (retry == MessageBoxResult.Yes)
            {
                await HandleBlockingProcessesDialogAsync(disk, result.BlockingProcesses);
            }
            return;
        }

        if (result.IsSystemOnlyBlock)
        {
            await HandleSystemOnlyBlockPromptAsync(disk, result);
            return;
        }

        TxtStatus.Text = result.Message;
        string body = string.IsNullOrWhiteSpace(result.Details)
            ? result.Message
            : $"{result.Message}\n\nรายละเอียดเพิ่มเติม:\n{result.Details}";
        System.Windows.MessageBox.Show(body, "ยังไม่สามารถ Eject ได้", MessageBoxButton.OK, MessageBoxImage.Warning);
        await RefreshDisksAsync();
    }

    private async Task HandleSystemOnlyBlockPromptAsync(ExternalDiskInfo disk, EjectResult result)
    {
        string body =
            $"{result.Message}\n\n" +
            $"{(string.IsNullOrWhiteSpace(result.Details) ? string.Empty : result.Details + "\n\n")}" +
            $"ต้องการให้โปรแกรมทำขั้นตอน:\n" +
            $"1. Flush Write Cache ทั้งหมดลงจานดิสก์\n" +
            $"2. Dismount Volume {disk.DriveLettersSummary} เพื่อปลดล็อกของ System (PID 4)\n" +
            $"3. สั่ง Hardware Safe Eject ทันที\n\n" +
            $"กด \"Yes\" เพื่อดำเนินการต่อ (ปลอดภัยหากไม่มีการคัดลอกไฟล์ค้างอยู่)";

        var answer = System.Windows.MessageBox.Show(
            body,
            "System (PID 4) ถือ Volume ค้างไว้ — ต้องการ Flush & Dismount หรือไม่?",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (answer != MessageBoxResult.Yes)
        {
            TxtStatus.Text = "ยกเลิกการ Dismount";
            return;
        }

        await ExecuteFlushDismountAndEjectAsync(disk);
    }

    private async Task ExecuteFlushDismountAndEjectAsync(ExternalDiskInfo disk)
    {
        var progress = new Progress<string>(msg =>
        {
            TxtProgress.Text = msg;
            TxtStatus.Text = msg;
        });

        SetBusy(true, $"กำลัง Flush, Dismount และ Eject \"{disk.FriendlyName}\" ...");
        try
        {
            var dismountResult = await _app.EjectService.FlushDismountAndEjectAsync(disk, progress);
            SetBusy(false);

            if (dismountResult.Success)
            {
                TxtStatus.Text = dismountResult.Message;
                _app.ShowTrayNotification("SafeEject สำเร็จ", dismountResult.Message, isError: false);
                await RefreshDisksAsync();
                return;
            }

            if (dismountResult.NeedsUserConfirmation)
            {
                await HandleBlockingProcessesDialogAsync(disk, dismountResult.BlockingProcesses);
                return;
            }

            TxtStatus.Text = dismountResult.Message;
            System.Windows.MessageBox.Show(
                string.IsNullOrWhiteSpace(dismountResult.Details)
                    ? dismountResult.Message
                    : $"{dismountResult.Message}\n\n{dismountResult.Details}",
                "ยังไม่สามารถ Eject ได้",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            await RefreshDisksAsync();
        }
        catch (Exception ex)
        {
            SetBusy(false);
            TxtStatus.Text = $"เกิดข้อผิดพลาด: {ex.Message}";
            System.Windows.MessageBox.Show($"เกิดข้อผิดพลาด: {ex.Message}", "SafeEject", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
