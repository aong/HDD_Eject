using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using SafeEject.Models;
using SafeEject.Native;

namespace SafeEject.Services;

/// <summary>
/// Performs multi-step safe hardware ejection for external HDDs (including multi-partition disks):
/// 1. Pre-scan user-mode handles & Explorer windows
/// 2. FlushFileBuffers on every volume so all dirty writes are committed to disk
/// 3. CM_Request_Device_EjectW on the USB/removable hardware node (broadcasts DBT_DEVICEQUERYREMOVE
///    so Explorer/Defender/Indexer release passive handles cleanly and the HDD parks its heads)
/// 4. On veto: reads Windows Kernel-PnP Event ID 225 + HandleScanner to pinpoint the EXACT culprit
///    (including Explorer /factory helpers, DllHost COM Surrogate, or System PID 4)
/// 5. Provides explicit user-confirmed Flush + FSCTL_DISMOUNT_VOLUME + Hardware Eject for
///    the case where ONLY System (PID 4) holds a passive NTFS volume mount.
/// </summary>
public class SafeEjectService
{
    private readonly HandleScannerService _scanner;

    public SafeEjectService(HandleScannerService scanner)
    {
        _scanner = scanner;
    }

    public async Task<EjectResult> TrySafeEjectAsync(
        ExternalDiskInfo disk,
        bool skipPreScan = false,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return await Task.Run(() =>
        {
            if (!skipPreScan)
            {
                progress?.Report($"กำลังสแกนหาโปรเซสที่ใช้งาน {disk.DriveLettersSummary} ...");
                var blockers = _scanner.ScanDiskLocks(disk, cancellationToken);
                if (blockers.Count > 0)
                {
                    return new EjectResult
                    {
                        Success = false,
                        Message = $"พบ {blockers.Count} โปรเซสกำลังใช้งานไดรฟ์ {disk.DriveLettersSummary} อยู่",
                        BlockingProcesses = blockers
                    };
                }
            }

            // Step 1: Flush OS write cache on every volume before requesting hardware removal
            FlushAllVolumes(disk, progress, cancellationToken);

            if (cancellationToken.IsCancellationRequested)
                return new EjectResult { Success = false, Message = "ผู้ใช้ยกเลิกการทำงาน" };

            // Step 2: Primary Hardware Safe Eject via CM_Request_Device_EjectW
            // Calling this BEFORE FSCTL_LOCK_VOLUME allows Windows to broadcast DBT_DEVICEQUERYREMOVE
            // so Explorer, Defender, and SearchIndexer automatically release passive handles.
            if (disk.RemovableParentDevInst != 0)
            {
                var attemptStartUtc = DateTime.UtcNow.AddSeconds(-1);
                var (ejected, cr, vetoType, vetoName) = RequestHardwareEject(disk, progress, retries: 3);

                if (ejected)
                {
                    return new EjectResult
                    {
                        Success = true,
                        Message = $"ถอด \"{disk.FriendlyName}\" ({disk.DriveLettersSummary}) ออกอย่างปลอดภัยแล้ว — สามารถดึงสาย USB ออกได้"
                    };
                }

                // Step 3: Vetoed — wait briefly for Kernel-PnP Event 225 to be written, then combine
                // Kernel-PnP Event 225 + HandleScanner results to identify the exact blocker!
                progress?.Report("Windows ปฏิเสธการถอด กำลังตรวจหาโปรเซสต้นเหตุจาก Kernel-PnP...");
                Thread.Sleep(300);

                var mergedBlockers = MergeBlockers(
                    _scanner.ScanDiskLocks(disk, cancellationToken),
                    KernelPnPReader.ReadRecentVetoProcesses(attemptStartUtc));

                string vetoDesc = Win32Native.GetVetoTypeDescription(vetoType);
                string vetoDetail = !string.IsNullOrWhiteSpace(vetoName) ? $" ({vetoName})" : string.Empty;

                bool onlyUnclosableBlocking = mergedBlockers.Count > 0 && mergedBlockers.All(p => !p.CanSafelyClose);
                string blockerNames = string.Join(", ", mergedBlockers.Select(p => $"{p.ProcessName} (PID {p.ProcessId})"));

                string msg = onlyUnclosableBlocking
                    ? $"ไม่พบโปรแกรมผู้ใช้ค้างอยู่ แต่โปรเซสระบบ/แอนตี้ไวรัส ({blockerNames}) ยังถือ Volume {disk.DriveLettersSummary} ค้างไว้"
                    : $"Windows ปฏิเสธการถอดฮาร์ดแวร์: {vetoDesc}{vetoDetail}";

                string details = onlyUnclosableBlocking
                    ? "โปรเซสแอนตี้ไวรัส (เช่น McAfee) หรือ System (PID 4) ไม่สามารถสั่งปิดได้โดยตรง — สามารถกด \"Yes\" เพื่อทำ Flush Cache + Dismount Volume และสั่งถอดฮาร์ดแวร์อย่างปลอดภัยได้"
                    : $"CM_Request_Device_EjectW คืนค่า 0x{cr:X}";

                return new EjectResult
                {
                    Success = false,
                    Message = msg,
                    Details = details,
                    BlockingProcesses = mergedBlockers
                };
            }

            // Fallback if no removable PnP node was resolved
            return ExecuteDismountAndEjectCore(disk, progress, cancellationToken);
        }, cancellationToken);
    }

    /// <summary>
    /// Explicitly user-confirmed safe dismount for cases where NO user apps hold files open,
    /// but Windows Kernel (System PID 4) keeps the NTFS volume mounted:
    /// FlushFileBuffers -> FSCTL_DISMOUNT_VOLUME -> close handles -> CM_Request_Device_EjectW.
    /// </summary>
    public async Task<EjectResult> FlushDismountAndEjectAsync(
        ExternalDiskInfo disk,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return await Task.Run(() => ExecuteDismountAndEjectCore(disk, progress, cancellationToken), cancellationToken);
    }

    private EjectResult ExecuteDismountAndEjectCore(
        ExternalDiskInfo disk,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        foreach (var vol in disk.Volumes)
        {
            if (cancellationToken.IsCancellationRequested)
                return new EjectResult { Success = false, Message = "ผู้ใช้ยกเลิกการทำงาน" };

            progress?.Report($"กำลัง Flush Write Cache และ Dismount Volume {vol.DriveLetter} ...");

            using var hVol = Win32Native.CreateFileW(
                $@"\\.\{vol.DriveLetter}",
                Win32Native.GENERIC_READ | Win32Native.GENERIC_WRITE,
                Win32Native.FILE_SHARE_READ | Win32Native.FILE_SHARE_WRITE,
                IntPtr.Zero,
                Win32Native.OPEN_EXISTING,
                0,
                IntPtr.Zero);

            if (hVol.IsInvalid)
                continue;

            // 1. Flush all dirty writes to disk platters first
            Win32Native.FlushFileBuffers(hVol);

            // 2. Try polite lock first (optional; if System PID 4 holds passive mount, proceed to dismount)
            Win32Native.DeviceIoControl(
                hVol,
                Win32Native.FSCTL_LOCK_VOLUME,
                IntPtr.Zero, 0,
                IntPtr.Zero, 0,
                out _,
                IntPtr.Zero);

            // 3. Dismount volume cleanly so NTFS/exFAT drops its kernel mount
            Win32Native.DeviceIoControl(
                hVol,
                Win32Native.FSCTL_DISMOUNT_VOLUME,
                IntPtr.Zero, 0,
                IntPtr.Zero, 0,
                out _,
                IntPtr.Zero);

            // 4. Take volume offline so Windows cannot auto-remount it before CM_Request_Device_EjectW runs
            Win32Native.DeviceIoControl(
                hVol,
                Win32Native.IOCTL_VOLUME_OFFLINE,
                IntPtr.Zero, 0,
                IntPtr.Zero, 0,
                out _,
                IntPtr.Zero);
        }

        // 5. Take the physical disk offline temporarily (Persist = 0 so it auto-mounts normally on next plug-in)
        SetPhysicalDiskOfflineTemporary(disk.DeviceNumber, progress);

        // Brief pause after closing dismounted volume & disk handles
        Thread.Sleep(350);

        if (disk.RemovableParentDevInst != 0)
        {
            var attemptStartUtc = DateTime.UtcNow.AddSeconds(-1);
            var (ejected, cr, vetoType, vetoName) = RequestHardwareEject(disk, progress, retries: 4);

            if (ejected)
            {
                return new EjectResult
                {
                    Success = true,
                    Message = $"Flush, Dismount และถอด \"{disk.FriendlyName}\" ({disk.DriveLettersSummary}) ออกอย่างปลอดภัยแล้ว — สามารถดึงสาย USB ออกได้"
                };
            }

            Thread.Sleep(250);
            var blockers = MergeBlockers(
                _scanner.ScanDiskLocks(disk, cancellationToken),
                KernelPnPReader.ReadRecentVetoProcesses(attemptStartUtc));

            string vetoDesc = Win32Native.GetVetoTypeDescription(vetoType);
            string vetoDetail = !string.IsNullOrWhiteSpace(vetoName) ? $" ({vetoName})" : string.Empty;

            return new EjectResult
            {
                Success = false,
                Message = $"Dismount Volume แล้ว แต่ Windows ยังปฏิเสธการถอดฮาร์ดแวร์: {vetoDesc}{vetoDetail}",
                Details = $"CM_Request_Device_EjectW คืนค่า 0x{cr:X} — ลองรอ 3-5 วินาทีแล้วกดลองอีกครั้ง",
                BlockingProcesses = blockers
            };
        }

        return new EjectResult
        {
            Success = true,
            Message = $"Flush และ Dismount \"{disk.FriendlyName}\" ({disk.DriveLettersSummary}) เรียบร้อยแล้ว"
        };
    }

    private static void FlushAllVolumes(ExternalDiskInfo disk, IProgress<string>? progress, CancellationToken cancellationToken)
    {
        foreach (var vol in disk.Volumes)
        {
            if (cancellationToken.IsCancellationRequested)
                return;

            progress?.Report($"กำลัง Flush Write Cache บน Volume {vol.DriveLetter} ...");

            using var hVol = Win32Native.CreateFileW(
                $@"\\.\{vol.DriveLetter}",
                Win32Native.GENERIC_READ | Win32Native.GENERIC_WRITE,
                Win32Native.FILE_SHARE_READ | Win32Native.FILE_SHARE_WRITE,
                IntPtr.Zero,
                Win32Native.OPEN_EXISTING,
                0,
                IntPtr.Zero);

            if (!hVol.IsInvalid)
            {
                Win32Native.FlushFileBuffers(hVol);
            }
        }
    }

    private static void SetPhysicalDiskOfflineTemporary(int deviceNumber, IProgress<string>? progress)
    {
        progress?.Report($"กำลังตั้ง PhysicalDrive{deviceNumber} เป็น Offline ชั่วคราว...");
        using var hDisk = Win32Native.CreateFileW(
            $@"\\.\PhysicalDrive{deviceNumber}",
            Win32Native.GENERIC_READ | Win32Native.GENERIC_WRITE,
            Win32Native.FILE_SHARE_READ | Win32Native.FILE_SHARE_WRITE,
            IntPtr.Zero,
            Win32Native.OPEN_EXISTING,
            0,
            IntPtr.Zero);

        if (hDisk.IsInvalid)
            return;

        int size = Marshal.SizeOf<Win32Native.SET_DISK_ATTRIBUTES>();
        var attrs = new Win32Native.SET_DISK_ATTRIBUTES
        {
            Version = (uint)size,
            Persist = 0, // Non-persistent: auto-mounts normally next time USB is plugged in
            Attributes = Win32Native.DISK_ATTRIBUTE_OFFLINE,
            AttributesMask = Win32Native.DISK_ATTRIBUTE_OFFLINE
        };

        IntPtr buf = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(attrs, buf, false);
            Win32Native.DeviceIoControl(
                hDisk,
                Win32Native.IOCTL_DISK_SET_DISK_ATTRIBUTES,
                buf,
                (uint)size,
                IntPtr.Zero,
                0,
                out _,
                IntPtr.Zero);
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    private static (bool Success, uint CrCode, int VetoType, string VetoName) RequestHardwareEject(
        ExternalDiskInfo disk,
        IProgress<string>? progress,
        int retries)
    {
        var vetoBuf = new char[512];
        int lastVetoType = 0;
        uint lastCr = 0;

        for (int attempt = 0; attempt < retries; attempt++)
        {
            progress?.Report(attempt == 0
                ? $"กำลังสั่ง Hardware Safe Eject สำหรับ {disk.FriendlyName} ..."
                : $"กำลังลอง Hardware Safe Eject อีกครั้ง ({attempt + 1}/{retries}) ...");

            Array.Clear(vetoBuf, 0, vetoBuf.Length);
            lastCr = Win32Native.CM_Request_Device_EjectW(
                disk.RemovableParentDevInst,
                out lastVetoType,
                vetoBuf,
                vetoBuf.Length,
                0);

            if (lastCr == Win32Native.CR_SUCCESS && lastVetoType == 0)
            {
                return (true, lastCr, 0, string.Empty);
            }

            Thread.Sleep(350);
        }

        int nullIdx = Array.IndexOf(vetoBuf, '\0');
        string cleanVetoName = nullIdx >= 0
            ? new string(vetoBuf, 0, nullIdx).Trim()
            : new string(vetoBuf).Trim();

        return (false, lastCr, lastVetoType, cleanVetoName);
    }

    private static List<LockingProcessInfo> MergeBlockers(
        List<LockingProcessInfo> scanned,
        List<LockingProcessInfo> kernelEvents)
    {
        var byPid = new Dictionary<int, LockingProcessInfo>();
        foreach (var item in scanned)
        {
            byPid[item.ProcessId] = item;
        }

        foreach (var ev in kernelEvents)
        {
            if (ev.ProcessId == Environment.ProcessId)
                continue;

            if (byPid.TryGetValue(ev.ProcessId, out var existing))
            {
                if (ev.IsExplorerFactoryHelper)
                {
                    existing.IsExplorerFactoryHelper = true;
                    existing.WindowTitle = ev.WindowTitle;
                    existing.CommandLine = ev.CommandLine;
                }
                foreach (var path in ev.LockedPaths)
                {
                    if (!existing.LockedPaths.Contains(path, StringComparer.OrdinalIgnoreCase))
                        existing.LockedPaths.Add(path);
                }
            }
            else
            {
                byPid[ev.ProcessId] = ev;
            }
        }

        return byPid.Values
            .OrderBy(p => p.Category)
            .ThenBy(p => p.ProcessName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Closes the user-selected locking processes safely:
    /// - Main Explorer: closes only Explorer windows browsing the target disk (never kills taskbar).
    /// - Explorer /factory helper: terminates only that isolated child PID (safe, taskbar unaffected).
    /// - UserApp / WindowsService: sends CloseMainWindow() first, waits up to 2s, then Kill() if still alive.
    /// - SystemCritical: NEVER closed.
    /// </summary>
    public async Task<(int ClosedCount, List<string> Warnings)> CloseSelectedProcessesAsync(
        ExternalDiskInfo disk,
        IEnumerable<LockingProcessInfo> selectedProcesses,
        IProgress<string>? progress = null)
    {
        return await Task.Run(() =>
        {
            int closedCount = 0;
            var warnings = new List<string>();

            foreach (var item in selectedProcesses)
            {
                if (!item.CanSafelyClose || item.Category == LockCategory.SystemCritical)
                {
                    warnings.Add($"ข้ามโปรเซสระบบ {item.ProcessName} (PID {item.ProcessId}) เพื่อความปลอดภัย");
                    continue;
                }

                // Main Explorer shell: close only matching folder windows via COM (never kill taskbar)
                if (item.Category == LockCategory.Explorer && !item.IsExplorerFactoryHelper)
                {
                    progress?.Report("กำลังปิดหน้าต่าง File Explorer ที่เปิดไดรฟ์นี้อยู่...");
                    int closedWin = _scanner.CloseExplorerWindowsForDisk(disk);
                    if (closedWin > 0)
                    {
                        closedCount += closedWin;
                    }
                    else if (!item.IsExplorerWindowOnly)
                    {
                        warnings.Add("Explorer ยังถือ handle ค้างอยู่แม้ไม่มีหน้าต่างเปิด — จะลอง Eject ต่อ");
                    }
                    continue;
                }

                // UserApp, WindowsService (e.g. DllHost COM Surrogate), or isolated Explorer /factory helper
                try
                {
                    using var proc = Process.GetProcessById(item.ProcessId);
                    if (proc.HasExited)
                    {
                        closedCount++;
                        continue;
                    }

                    progress?.Report($"กำลังปิด {item.ProcessName} (PID {item.ProcessId}) อย่างสุภาพ...");

                    bool exitedGracefully = false;
                    try
                    {
                        if (proc.CloseMainWindow())
                        {
                            exitedGracefully = proc.WaitForExit(2000);
                        }
                    }
                    catch
                    {
                        // Process might have no main window
                    }

                    if (!exitedGracefully && !proc.HasExited)
                    {
                        progress?.Report($"กำลังยุติโปรเซส {item.ProcessName} (PID {item.ProcessId})...");
                        proc.Kill(entireProcessTree: false);
                        proc.WaitForExit(3000);
                    }

                    closedCount++;
                }
                catch (ArgumentException)
                {
                    // Process already exited
                    closedCount++;
                }
                catch (Exception ex)
                {
                    warnings.Add($"ไม่สามารถปิด {item.ProcessName} (PID {item.ProcessId}): {ex.Message}");
                }
            }

            if (closedCount > 0)
            {
                Thread.Sleep(400);
            }

            return (closedCount, warnings);
        });
    }
}
