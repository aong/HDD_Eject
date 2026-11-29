using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using SafeEject.Models;
using SafeEject.Native;

namespace SafeEject.Services;

/// <summary>
/// Scans all system-wide open file handles using NtQuerySystemInformation(SystemExtendedHandleInformation)
/// plus open Windows Explorer windows via Shell.Application COM, to identify every process
/// holding locks on any partition of an external disk.
/// </summary>
public class HandleScannerService
{
    private static readonly HashSet<string> CriticalSystemProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "Registry", "smss", "csrss", "wininit", "services",
        "lsass", "winlogon", "svchost", "dwm", "fontdrvhost", "Memory Compression"
    };

    private static readonly HashSet<string> WindowsServiceProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "SearchIndexer", "SearchProtocolHost", "SearchFilterHost",
        "MsMpEng", "NisSrv", "TiWorker", "TrustedInstaller",
        "WmiPrvSE", "VSSVC", "dllhost", "RuntimeBroker", "ShellExperienceHost"
    };

    private ushort? _cachedFileObjectTypeIndex;

    public List<LockingProcessInfo> ScanDiskLocks(ExternalDiskInfo disk, CancellationToken cancellationToken = default)
    {
        var resultsByPid = new Dictionary<int, LockingProcessInfo>();
        int currentPid = Environment.ProcessId;

        var volumeMappings = disk.Volumes
            .Where(v => !string.IsNullOrWhiteSpace(v.NtDevicePath))
            .Select(v => (
                NtPrefix: v.NtDevicePath.TrimEnd('\\'),
                DriveLetter: v.DriveLetter.TrimEnd('\\')
            ))
            .ToList();

        // 1. Scan open Windows Explorer windows browsing any of the disk's drive letters
        var explorerUrlsByDrive = FindExplorerWindowsOnDisk(disk);
        if (explorerUrlsByDrive.Count > 0)
        {
            var explorerProcs = Process.GetProcessesByName("explorer");
            int explorerPid = explorerProcs.FirstOrDefault()?.Id ?? -1;
            foreach (var p in explorerProcs) p.Dispose();

            if (explorerPid > 0)
            {
                resultsByPid[explorerPid] = new LockingProcessInfo
                {
                    ProcessId = explorerPid,
                    ProcessName = "explorer",
                    WindowTitle = "Windows File Explorer",
                    ExecutablePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
                    Category = LockCategory.Explorer,
                    IsExplorerWindowOnly = true,
                    IsSelected = true,
                    LockedPaths = explorerUrlsByDrive
                };
            }
        }

        if (volumeMappings.Count == 0)
            return resultsByPid.Values.ToList();

        // 2. Scan kernel handle table across all processes
        ushort? fileTypeIndex = GetFileObjectTypeIndex();
        var handlesByPid = EnumerateSystemHandlesGroupedByPid(fileTypeIndex, currentPid);

        IntPtr currentProcessHandle = Win32Native.GetCurrentProcess();

        foreach (var (pid, handles) in handlesByPid)
        {
            if (cancellationToken.IsCancellationRequested)
                break;

            if (pid == 0)
                continue;

            // PID 4 (System) cannot be opened with PROCESS_DUP_HANDLE from user-mode,
            // so skip DuplicateHandle for PID 4.
            if (pid == 4)
                continue;

            IntPtr hProcess = Win32Native.OpenProcess(
                Win32Native.PROCESS_DUP_HANDLE | Win32Native.PROCESS_QUERY_LIMITED_INFORMATION,
                false,
                pid);

            if (hProcess == IntPtr.Zero)
                continue;

            try
            {
                List<string>? matchedPaths = null;

                foreach (var handleVal in handles)
                {
                    if (cancellationToken.IsCancellationRequested)
                        break;

                    if (!Win32Native.DuplicateHandle(
                        hProcess,
                        handleVal,
                        currentProcessHandle,
                        out IntPtr dupHandle,
                        0,
                        false,
                        Win32Native.DUPLICATE_SAME_ACCESS))
                    {
                        continue;
                    }

                    try
                    {
                        // CRITICAL SAFETY CHECK:
                        // Only inspect FILE_TYPE_DISK handles. Calling NtQueryObject(ObjectNameInformation)
                        // on synchronous named pipes (FILE_TYPE_PIPE) can deadlock permanently!
                        if (Win32Native.GetFileType(dupHandle) != Win32Native.FILE_TYPE_DISK)
                            continue;

                        string? ntPath = QueryObjectNameSafe(dupHandle);
                        if (string.IsNullOrEmpty(ntPath))
                            continue;

                        foreach (var (ntPrefix, driveLetter) in volumeMappings)
                        {
                            if (IsPathOnVolume(ntPath, ntPrefix))
                            {
                                string dosPath = ConvertNtPathToDosPath(ntPath, ntPrefix, driveLetter);
                                matchedPaths ??= new List<string>();
                                if (!matchedPaths.Contains(dosPath, StringComparer.OrdinalIgnoreCase))
                                {
                                    matchedPaths.Add(dosPath);
                                }
                                break;
                            }
                        }
                    }
                    finally
                    {
                        Win32Native.CloseHandle(dupHandle);
                    }
                }

                if (matchedPaths is { Count: > 0 })
                {
                    if (resultsByPid.TryGetValue(pid, out var existing))
                    {
                        existing.IsExplorerWindowOnly = false;
                        foreach (var path in matchedPaths)
                        {
                            if (!existing.LockedPaths.Contains(path, StringComparer.OrdinalIgnoreCase))
                                existing.LockedPaths.Add(path);
                        }
                    }
                    else
                    {
                        var info = BuildProcessInfo(pid, hProcess, matchedPaths);
                        resultsByPid[pid] = info;
                    }
                }
            }
            finally
            {
                Win32Native.CloseHandle(hProcess);
            }
        }

        return resultsByPid.Values
            .OrderBy(p => p.Category)
            .ThenBy(p => p.ProcessName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Closes only Windows Explorer windows/tabs whose current location is on the target external disk.
    /// Does NOT kill explorer.exe or the taskbar.
    /// </summary>
    public int CloseExplorerWindowsForDisk(ExternalDiskInfo disk)
    {
        int closedCount = 0;
        var drivePrefixes = disk.Volumes
            .Select(v => v.DriveLetter.TrimEnd('\\').ToUpperInvariant() + "\\")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (drivePrefixes.Count == 0)
            return 0;

        try
        {
            Type? shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType is null) return 0;

            dynamic? shell = Activator.CreateInstance(shellType);
            if (shell is null) return 0;

            try
            {
                dynamic windows = shell.Windows();
                int count = windows.Count;
                var toClose = new List<dynamic>();

                for (int i = 0; i < count; i++)
                {
                    try
                    {
                        dynamic win = windows.Item(i);
                        string? url = win?.LocationURL as string;
                        if (string.IsNullOrWhiteSpace(url) || !url.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
                            continue;

                        string localPath = Uri.UnescapeDataString(new Uri(url).LocalPath);
                        if (drivePrefixes.Any(prefix => localPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                                                        || localPath.Equals(prefix.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)))
                        {
                            toClose.Add(win);
                        }
                    }
                    catch
                    {
                        // Ignore inaccessible shell window
                    }
                }

                foreach (var win in toClose)
                {
                    try
                    {
                        win.Quit();
                        closedCount++;
                    }
                    catch
                    {
                        // Ignore
                    }
                }
            }
            finally
            {
                Marshal.FinalReleaseComObject(shell);
            }
        }
        catch
        {
            // COM automation unavailable
        }

        return closedCount;
    }

    private static List<string> FindExplorerWindowsOnDisk(ExternalDiskInfo disk)
    {
        var matches = new List<string>();
        var drivePrefixes = disk.Volumes
            .Select(v => v.DriveLetter.TrimEnd('\\').ToUpperInvariant() + "\\")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (drivePrefixes.Count == 0)
            return matches;

        try
        {
            Type? shellType = Type.GetTypeFromProgID("Shell.Application");
            if (shellType is null) return matches;

            dynamic? shell = Activator.CreateInstance(shellType);
            if (shell is null) return matches;

            try
            {
                dynamic windows = shell.Windows();
                int count = windows.Count;

                for (int i = 0; i < count; i++)
                {
                    try
                    {
                        dynamic win = windows.Item(i);
                        string? url = win?.LocationURL as string;
                        if (string.IsNullOrWhiteSpace(url) || !url.StartsWith("file:///", StringComparison.OrdinalIgnoreCase))
                            continue;

                        string localPath = Uri.UnescapeDataString(new Uri(url).LocalPath);
                        if (drivePrefixes.Any(prefix => localPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                                                        || localPath.Equals(prefix.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)))
                        {
                            matches.Add($"[หน้าต่าง Explorer] {localPath}");
                        }
                    }
                    catch
                    {
                        // Ignore individual shell window errors
                    }
                }
            }
            finally
            {
                Marshal.FinalReleaseComObject(shell);
            }
        }
        catch
        {
            // Ignore COM errors
        }

        return matches;
    }

    private static LockingProcessInfo BuildProcessInfo(int pid, IntPtr hProcess, List<string> matchedPaths)
    {
        string name = $"PID {pid}";
        string title = string.Empty;
        string exePath = string.Empty;

        try
        {
            using var proc = Process.GetProcessById(pid);
            name = proc.ProcessName;
            title = proc.MainWindowTitle ?? string.Empty;
        }
        catch
        {
            // Process may have exited or denied info
        }

        try
        {
            var sb = new StringBuilder(1024);
            uint len = (uint)sb.Capacity;
            if (Win32Native.QueryFullProcessImageNameW(hProcess, 0, sb, ref len))
            {
                exePath = sb.ToString();
            }
        }
        catch
        {
            // Ignore
        }

        var category = ClassifyProcess(pid, name);
        return new LockingProcessInfo
        {
            ProcessId = pid,
            ProcessName = name,
            WindowTitle = title,
            ExecutablePath = exePath,
            Category = category,
            LockedPaths = matchedPaths,
            IsSelected = category is LockCategory.UserApp or LockCategory.Explorer
        };
    }

    private static LockCategory ClassifyProcess(int pid, string processName)
    {
        if (pid <= 4 || CriticalSystemProcesses.Contains(processName))
            return LockCategory.SystemCritical;

        if (processName.Equals("explorer", StringComparison.OrdinalIgnoreCase))
            return LockCategory.Explorer;

        if (WindowsServiceProcesses.Contains(processName))
            return LockCategory.WindowsService;

        return LockCategory.UserApp;
    }

    private static bool IsPathOnVolume(string ntPath, string ntVolumePrefix)
    {
        if (!ntPath.StartsWith(ntVolumePrefix, StringComparison.OrdinalIgnoreCase))
            return false;

        // Exact boundary check so "\Device\HarddiskVolume1" doesn't match "\Device\HarddiskVolume10"
        return ntPath.Length == ntVolumePrefix.Length || ntPath[ntVolumePrefix.Length] == '\\';
    }

    private static string ConvertNtPathToDosPath(string ntPath, string ntVolumePrefix, string driveLetter)
    {
        if (ntPath.Length == ntVolumePrefix.Length)
            return driveLetter + "\\";

        return driveLetter + ntPath.Substring(ntVolumePrefix.Length);
    }

    /// <summary>
    /// Dynamically determines the kernel ObjectTypeIndex for "File" objects on this Windows boot
    /// by opening a dummy handle to NUL and locating it in the system handle table.
    /// </summary>
    private ushort? GetFileObjectTypeIndex()
    {
        if (_cachedFileObjectTypeIndex.HasValue)
            return _cachedFileObjectTypeIndex.Value;

        using var nulHandle = Win32Native.CreateFileW(
            "NUL",
            Win32Native.GENERIC_READ,
            Win32Native.FILE_SHARE_READ | Win32Native.FILE_SHARE_WRITE,
            IntPtr.Zero,
            Win32Native.OPEN_EXISTING,
            0,
            IntPtr.Zero);

        if (nulHandle.IsInvalid)
            return null;

        ulong myPid = (ulong)Environment.ProcessId;
        ulong targetHandleVal = (ulong)nulHandle.DangerousGetHandle().ToInt64();

        IntPtr buffer = QuerySystemHandleTable(out int handleCount);
        if (buffer == IntPtr.Zero)
            return null;

        try
        {
            int entrySize = Marshal.SizeOf<Win32Native.SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX>();
            IntPtr entryPtr = IntPtr.Add(buffer, IntPtr.Size * 2);

            for (int i = 0; i < handleCount; i++)
            {
                var entry = Marshal.PtrToStructure<Win32Native.SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX>(entryPtr);
                if (entry.UniqueProcessId.ToUInt64() == myPid && entry.HandleValue.ToUInt64() == targetHandleVal)
                {
                    _cachedFileObjectTypeIndex = entry.ObjectTypeIndex;
                    return entry.ObjectTypeIndex;
                }
                entryPtr = IntPtr.Add(entryPtr, entrySize);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        return null;
    }

    private static Dictionary<int, List<IntPtr>> EnumerateSystemHandlesGroupedByPid(ushort? fileTypeIndex, int excludePid)
    {
        var result = new Dictionary<int, List<IntPtr>>();
        IntPtr buffer = QuerySystemHandleTable(out int handleCount);
        if (buffer == IntPtr.Zero)
            return result;

        try
        {
            int entrySize = Marshal.SizeOf<Win32Native.SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX>();
            IntPtr entryPtr = IntPtr.Add(buffer, IntPtr.Size * 2);

            for (int i = 0; i < handleCount; i++)
            {
                var entry = Marshal.PtrToStructure<Win32Native.SYSTEM_HANDLE_TABLE_ENTRY_INFO_EX>(entryPtr);
                entryPtr = IntPtr.Add(entryPtr, entrySize);

                if (fileTypeIndex.HasValue && entry.ObjectTypeIndex != fileTypeIndex.Value)
                    continue;

                int pid = unchecked((int)entry.UniqueProcessId.ToUInt64());
                if (pid == excludePid || pid <= 0)
                    continue;

                if (!result.TryGetValue(pid, out var list))
                {
                    list = new List<IntPtr>();
                    result[pid] = list;
                }

                list.Add(new IntPtr(unchecked((long)entry.HandleValue.ToUInt64())));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        return result;
    }

    private static IntPtr QuerySystemHandleTable(out int handleCount)
    {
        handleCount = 0;
        int bufferSize = 1024 * 1024 * 4; // Start with 4 MB
        IntPtr buffer = Marshal.AllocHGlobal(bufferSize);

        for (int attempt = 0; attempt < 8; attempt++)
        {
            int status = Win32Native.NtQuerySystemInformation(
                Win32Native.SystemExtendedHandleInformation,
                buffer,
                bufferSize,
                out int returnLength);

            if (status == 0)
            {
                long count = IntPtr.Size == 8 ? Marshal.ReadInt64(buffer) : Marshal.ReadInt32(buffer);
                handleCount = (int)Math.Min(count, int.MaxValue);
                return buffer;
            }

            if (status == Win32Native.STATUS_INFO_LENGTH_MISMATCH)
            {
                Marshal.FreeHGlobal(buffer);
                bufferSize = Math.Max(returnLength + 1024 * 1024, bufferSize * 2);
                buffer = Marshal.AllocHGlobal(bufferSize);
                continue;
            }

            Marshal.FreeHGlobal(buffer);
            return IntPtr.Zero;
        }

        Marshal.FreeHGlobal(buffer);
        return IntPtr.Zero;
    }

    private static string? QueryObjectNameSafe(IntPtr dupHandle)
    {
        const int bufferSize = 2048;
        IntPtr buffer = Marshal.AllocHGlobal(bufferSize);
        try
        {
            int status = Win32Native.NtQueryObject(
                dupHandle,
                Win32Native.ObjectNameInformation,
                buffer,
                bufferSize,
                out _);

            if (status != 0)
                return null;

            var uniStr = Marshal.PtrToStructure<Win32Native.UNICODE_STRING>(buffer);
            if (uniStr.Length == 0 || uniStr.Buffer == IntPtr.Zero)
                return null;

            return Marshal.PtrToStringUni(uniStr.Buffer, uniStr.Length / 2);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}
