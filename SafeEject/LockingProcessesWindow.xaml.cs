using System.Windows;
using SafeEject.Models;

namespace SafeEject;

public enum LockingDialogAction
{
    Cancel,
    Rescan,
    CloseSelectedAndEject,
    FlushDismountAndEject
}

public partial class LockingProcessesWindow : Window
{
    private readonly ExternalDiskInfo _disk;
    private readonly List<LockingProcessInfo> _processes;

    public LockingDialogAction UserAction { get; private set; } = LockingDialogAction.Cancel;

    public List<LockingProcessInfo> SelectedProcesses =>
        _processes.Where(p => p.IsSelected && p.CanSafelyClose).ToList();

    public LockingProcessesWindow(ExternalDiskInfo disk, List<LockingProcessInfo> processes)
    {
        InitializeComponent();
        _disk = disk;
        _processes = processes;

        TxtHeaderTitle.Text = $"พบ {processes.Count} โปรเซสกำลังใช้งาน \"{disk.FriendlyName}\" ({disk.DriveLettersSummary})";
        ProcessListControl.ItemsSource = _processes;

        bool hasClosable = _processes.Any(p => p.CanSafelyClose);
        BtnCloseAndEject.IsEnabled = hasClosable;
    }

    private void BtnRescan_Click(object sender, RoutedEventArgs e)
    {
        UserAction = LockingDialogAction.Rescan;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        UserAction = LockingDialogAction.Cancel;
        Close();
    }

    private void BtnFlushDismount_Click(object sender, RoutedEventArgs e)
    {
        var confirm = System.Windows.MessageBox.Show(
            $"ต้องการทำ Flush Write Cache → Dismount Volume {_disk.DriveLettersSummary} → Hardware Safe Eject ทันทีหรือไม่?\n\n" +
            "เหมาะสำหรับเคสที่ไม่มีโปรแกรมผู้ใช้กำลังคัดลอก/บันทึกไฟล์อยู่แล้ว แต่ติดแอนตี้ไวรัส (เช่น McAfee) หรือ System (PID 4) ที่ปิดไม่ได้",
            "ยืนยัน Flush + Dismount & Eject",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
            return;

        UserAction = LockingDialogAction.FlushDismountAndEject;
        Close();
    }

    private void BtnCloseAndEject_Click(object sender, RoutedEventArgs e)
    {
        var selected = SelectedProcesses;
        if (selected.Count == 0)
        {
            var proceed = System.Windows.MessageBox.Show(
                "คุณไม่ได้เลือกรายการโปรเซสที่จะปิด ต้องการลอง Eject ทันทีโดยไม่ปิดโปรเซสหรือไม่?",
                "ยืนยันการ Eject",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);

            if (proceed != MessageBoxResult.Yes)
                return;
        }

        UserAction = LockingDialogAction.CloseSelectedAndEject;
        Close();
    }
}
