using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using SafeEject.Services;

namespace SafeEject.Models;

public class ExternalDiskInfo : INotifyPropertyChanged
{
    private bool _isBusy;
    private string _busyMessage = string.Empty;
    private bool _isBlockerPanelOpen;
    private string _inlineBannerText = string.Empty;
    private bool _inlineBannerIsSuccess;

    public int DeviceNumber { get; set; }
    public uint DiskDevInst { get; set; }
    public uint RemovableParentDevInst { get; set; }
    public string FriendlyName { get; set; } = "External Disk";
    public string BusType { get; set; } = "USB";
    public string SerialNumber { get; set; } = string.Empty;
    public long TotalSizeBytes { get; set; }
    public List<VolumeInfo> Volumes { get; set; } = new();
    public ObservableCollection<LockingProcessInfo> BlockingProcesses { get; } = new();

    public bool IsBusy
    {
        get => _isBusy;
        set { if (_isBusy != value) { _isBusy = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsActionEnabled)); } }
    }

    public bool IsActionEnabled => !_isBusy;

    public string BusyMessage
    {
        get => _busyMessage;
        set { if (_busyMessage != value) { _busyMessage = value; OnPropertyChanged(); } }
    }

    public bool IsBlockerPanelOpen
    {
        get => _isBlockerPanelOpen;
        set { if (_isBlockerPanelOpen != value) { _isBlockerPanelOpen = value; OnPropertyChanged(); } }
    }

    public string InlineBannerText
    {
        get => _inlineBannerText;
        set { if (_inlineBannerText != value) { _inlineBannerText = value; OnPropertyChanged(); } }
    }

    public bool InlineBannerIsSuccess
    {
        get => _inlineBannerIsSuccess;
        set { if (_inlineBannerIsSuccess != value) { _inlineBannerIsSuccess = value; OnPropertyChanged(); } }
    }

    public bool HasClosableBlockers => BlockingProcesses.Any(p => p.CanSafelyClose);
    public bool HasAnyBlockers => BlockingProcesses.Count > 0;

    public void SetBlockers(IEnumerable<LockingProcessInfo> blockers, string bannerText, bool isSuccess = false)
    {
        BlockingProcesses.Clear();
        foreach (var b in blockers)
            BlockingProcesses.Add(b);

        InlineBannerText = bannerText;
        InlineBannerIsSuccess = isSuccess;
        IsBlockerPanelOpen = true;
        OnPropertyChanged(nameof(HasClosableBlockers));
        OnPropertyChanged(nameof(HasAnyBlockers));
    }

    public void ClearInlinePanel()
    {
        BlockingProcesses.Clear();
        InlineBannerText = string.Empty;
        IsBlockerPanelOpen = false;
        OnPropertyChanged(nameof(HasClosableBlockers));
        OnPropertyChanged(nameof(HasAnyBlockers));
    }

    public string DriveLettersSummary =>
        Volumes.Count > 0
            ? string.Join(", ", Volumes.Select(v => v.DriveLetter))
            : "(No Drive Letter)";

    public string TotalSizeFormatted => FormatBytes(TotalSizeBytes);

    public string PartitionSummary =>
        Volumes.Count == 1
            ? LocalizationService.Instance.Get("PartitionsSingle")
            : LocalizationService.Instance.Format("PartitionsMulti", Volumes.Count);

    public void RefreshLocalizedText()
    {
        OnPropertyChanged(nameof(PartitionSummary));
        foreach (var v in Volumes) v.RefreshLocalizedText();
        foreach (var p in BlockingProcesses) p.RefreshLocalizedText();
    }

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

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public class VolumeInfo : INotifyPropertyChanged
{
    public string DriveLetter { get; set; } = string.Empty;
    public string RootPath => DriveLetter.EndsWith('\\') ? DriveLetter : DriveLetter + "\\";
    public string VolumeLabel { get; set; } = string.Empty;
    public string FileSystem { get; set; } = string.Empty;
    public long TotalSizeBytes { get; set; }
    public long FreeSpaceBytes { get; set; }
    public string NtDevicePath { get; set; } = string.Empty;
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
            ? LocalizationService.Instance.Format("SpaceFormat",
                ExternalDiskInfo.FormatBytes(FreeSpaceBytes),
                ExternalDiskInfo.FormatBytes(TotalSizeBytes),
                FileSystem)
            : FileSystem;

    public void RefreshLocalizedText() => OnPropertyChanged(nameof(SpaceSummary));

    public event PropertyChangedEventHandler? PropertyChanged;
    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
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
        LockCategory.UserApp => LocalizationService.Instance.Get("CatUserApp"),
        LockCategory.Explorer when IsExplorerFactoryHelper => LocalizationService.Instance.Get("CatExplorerHelper"),
        LockCategory.Explorer => LocalizationService.Instance.Get("CatExplorer"),
        LockCategory.WindowsService => LocalizationService.Instance.Get("CatService"),
        LockCategory.SecurityProtected => LocalizationService.Instance.Get("CatSecurity"),
        LockCategory.SystemCritical => LocalizationService.Instance.Get("CatSystem"),
        _ => "Other"
    };

    public string CategoryHint => Category switch
    {
        LockCategory.UserApp => LocalizationService.Instance.Get("HintUserApp"),
        LockCategory.Explorer when IsExplorerFactoryHelper => LocalizationService.Instance.Get("HintExplorerHelper"),
        LockCategory.Explorer => LocalizationService.Instance.Get("HintExplorer"),
        LockCategory.WindowsService => LocalizationService.Instance.Get("HintService"),
        LockCategory.SecurityProtected => LocalizationService.Instance.Get("HintSecurity"),
        LockCategory.SystemCritical => LocalizationService.Instance.Get("HintSystem"),
        _ => string.Empty
    };

    public string LockedPathsPreview
    {
        get
        {
            if (LockedPaths.Count == 0) return "(Volume / Root handle)";
            var shown = LockedPaths.Take(3).ToList();
            if (LockedPaths.Count > 3)
                shown.Add($"+{LockedPaths.Count - 3} more...");
            return string.Join(Environment.NewLine, shown);
        }
    }

    public void RefreshLocalizedText()
    {
        OnPropertyChanged(nameof(CategoryBadge));
        OnPropertyChanged(nameof(CategoryHint));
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
