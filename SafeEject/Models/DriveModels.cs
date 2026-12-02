using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace SafeEject.Models;

public class ExternalDiskInfo
{
    public int DeviceNumber { get; set; }
    public uint DiskDevInst { get; set; }
    public uint RemovableParentDevInst { get; set; }
    public string FriendlyName { get; set; } = "External Disk";
    public string BusType { get; set; } = "USB";
    public string SerialNumber { get; set; } = string.Empty;
    public long TotalSizeBytes { get; set; }
    public List<VolumeInfo> Volumes { get; set; } = new();

    public string DriveLettersSummary =>
        Volumes.Count > 0
            ? string.Join(", ", Volumes.Select(v => v.DriveLetter))
            : "(ไม่มี Drive Letter)";

    public string TotalSizeFormatted => FormatBytes(TotalSizeBytes);

    public string PartitionSummary =>
        Volumes.Count == 1
            ? "1 Partition"
            : $"{Volumes.Count} Partitions";

    public static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] units = { "B", "KB", "MB", "GB", "TB", "PB" };
        double size = bytes;
        int unit = 0;
        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }
        return $"{size:0.##} {units[unit]}";
    }
}

public class VolumeInfo
{
    public string DriveLetter { get; set; } = string.Empty; // e.g. "E:"
    public string RootPath => DriveLetter.EndsWith('\\') ? DriveLetter : DriveLetter + "\\";
    public string VolumeLabel { get; set; } = string.Empty;
    public string FileSystem { get; set; } = string.Empty;
    public long TotalSizeBytes { get; set; }
    public long FreeSpaceBytes { get; set; }
    public string NtDevicePath { get; set; } = string.Empty; // e.g. "\Device\HarddiskVolume5"
    public string VolumeGuidPath { get; set; } = string.Empty;

    public long UsedSizeBytes => Math.Max(0, TotalSizeBytes - FreeSpaceBytes);

    public double UsedPercent =>
        TotalSizeBytes > 0 ? Math.Clamp((double)UsedSizeBytes / TotalSizeBytes * 100.0, 0, 100) : 0;

    public string DisplayName =>
        string.IsNullOrWhiteSpace(VolumeLabel)
            ? $"Local Disk ({DriveLetter})"
            : $"{VolumeLabel} ({DriveLetter})";

    public string SpaceSummary =>
        TotalSizeBytes > 0
            ? $"ว่าง {ExternalDiskInfo.FormatBytes(FreeSpaceBytes)} / {ExternalDiskInfo.FormatBytes(TotalSizeBytes)} ({FileSystem})"
            : FileSystem;
}

public enum LockCategory
{
    UserApp,
    Explorer,
    WindowsService,
    SecurityProtected,
    SystemCritical
}

public class LockingProcessInfo : INotifyPropertyChanged
{
    private bool _isSelected;

    public int ProcessId { get; set; }
    public string ProcessName { get; set; } = string.Empty;
    public string WindowTitle { get; set; } = string.Empty;
    public string ExecutablePath { get; set; } = string.Empty;
    public string CommandLine { get; set; } = string.Empty;
    public LockCategory Category { get; set; }
    public List<string> LockedPaths { get; set; } = new();
    public bool IsExplorerWindowOnly { get; set; }
    public bool IsExplorerFactoryHelper { get; set; }

    public bool CanSafelyClose => Category is not (LockCategory.SystemCritical or LockCategory.SecurityProtected);

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                OnPropertyChanged();
            }
        }
    }

    public string DisplayTitle =>
        !string.IsNullOrWhiteSpace(WindowTitle) && !WindowTitle.Equals(ProcessName, StringComparison.OrdinalIgnoreCase)
            ? $"{ProcessName} — {WindowTitle}"
            : ProcessName;

    public string CategoryBadge => Category switch
    {
        LockCategory.UserApp => "แอปทั่วไป",
        LockCategory.Explorer when IsExplorerFactoryHelper => "Explorer Helper (ปิดได้อย่างปลอดภัย)",
        LockCategory.Explorer => "Explorer (ปิดเฉพาะหน้าต่าง)",
        LockCategory.WindowsService => "Windows Service / COM",
        LockCategory.SecurityProtected => "แอนตี้ไวรัส / ป้องกันตัวเอง (ปิดไม่ได้)",
        LockCategory.SystemCritical => "ระบบ (ห้ามปิด)",
        _ => "อื่นๆ"
    };

    public string CategoryHint => Category switch
    {
        LockCategory.UserApp => "จะส่งคำสั่งปิดหน้าต่างอย่างสุภาพก่อน หากไม่ตอบสนองจึงจะยุติโปรเซส",
        LockCategory.Explorer when IsExplorerFactoryHelper => "เป็นโปรเซสย่อยของ Explorer (/factory) สามารถปิดได้โดยไม่กระทบ Taskbar หรือหน้าจอหลัก",
        LockCategory.Explorer => "จะปิดเฉพาะหน้าต่าง File Explorer ที่เปิดไดรฟ์นี้อยู่ (ไม่ปิด Taskbar)",
        LockCategory.WindowsService => "เป็นเซอร์วิสเบื้องหลังของ Windows (เช่น COM Surrogate / Thumbnail / Indexer) ปิดได้ปลอดภัย",
        LockCategory.SecurityProtected => "เป็นเซอร์วิสแอนตี้ไวรัส/ไฟร์วอลล์ที่มีระบบป้องกันตัวเอง (Windows ไม่อนุญาตให้สั่ง Kill) — แนะนำให้กดปุ่ม \"Flush + Dismount & Eject\" แทน",
        LockCategory.SystemCritical => "โปรเซสสำคัญของระบบปฏิบัติการ (PID 4) ห้ามสั่งปิด — กดปุ่ม \"Flush + Dismount & Eject\" แทนได้",
        _ => string.Empty
    };

    public string LockedPathsPreview
    {
        get
        {
            if (LockedPaths.Count == 0) return "(ถือ Handle ระดับ Volume / โฟลเดอร์ราก)";
            var shown = LockedPaths.Take(5).ToList();
            if (LockedPaths.Count > 5)
            {
                shown.Add($"... และอีก {LockedPaths.Count - 5} รายการ");
            }
            return string.Join(Environment.NewLine, shown);
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public class EjectResult
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public string? Details { get; set; }
    public List<LockingProcessInfo> BlockingProcesses { get; set; } = new();
    public bool NeedsUserConfirmation => !Success && BlockingProcesses.Any(p => p.CanSafelyClose);
    public bool IsSystemOnlyBlock => !Success && (BlockingProcesses.Count == 0 || BlockingProcesses.All(p => !p.CanSafelyClose));
}
