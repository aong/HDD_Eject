using System.Windows;
using SafeEject.Models;

namespace SafeEject;

public enum LockingDialogAction
{
    Cancel,
    Rescan,
    CloseSelectedAndEject
}

public partial class LockingProcessesWindow : Window
{
    private readonly List<LockingProcessInfo> _processes;

    public LockingDialogAction UserAction { get; private set; } = LockingDialogAction.Cancel;

    public List<LockingProcessInfo> SelectedProcesses =>
        _processes.Where(p => p.IsSelected && p.CanSafelyClose).ToList();

    public LockingProcessesWindow(ExternalDiskInfo disk, List<LockingProcessInfo> processes)
    {
        InitializeComponent();
        _processes = processes;

        TxtHeaderTitle.Text = $"พบ {processes.Count} โปรเซสกำลังใช้งาน \"{disk.FriendlyName}\" ({disk.DriveLettersSummary})";
        ProcessListControl.ItemsSource = _processes;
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
