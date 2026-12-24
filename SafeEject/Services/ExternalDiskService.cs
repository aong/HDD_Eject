using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using SafeEject.Models;
using SafeEject.Native;

namespace SafeEject.Services;

/// <summary>
/// Discovers external physical disks (USB, FireWire, SD, eSATA removable) and groups all
/// logical volumes / partitions belonging to the same physical disk together.
/// </summary>
public class ExternalDiskService
{
    private readonly string _systemDriveLetter;

    public ExternalDiskService()
    {
        var sysRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
        _systemDriveLetter = sysRoot.TrimEnd('\\').ToUpperInvariant();
    }

    public List<ExternalDiskInfo> GetExternalDisks()
    {
        // Map physical disk DeviceNumber -> (DiskDevInst, RemovableParentDevInst, FriendlyName)
        var diskNodes = EnumerateDiskDeviceNodes();
        var disksByNumber = new Dictionary<int, ExternalDiskInfo>();

        foreach (var drive in DriveInfo.GetDrives())
        {
            if (drive.DriveType is not (DriveType.Removable or DriveType.Fixed))
                continue;

            var letter = drive.Name.TrimEnd('\\').ToUpperInvariant(); // e.g. "E:"
            if (letter == _systemDriveLetter)
                continue;

            int? deviceNumber = GetPhysicalDeviceNumber($@"\\.\{letter}");
            if (deviceNumber is null)
                continue;

            int devNum = deviceNumber.Value;

            if (!disksByNumber.TryGetValue(devNum, out var diskInfo))
            {
                var (busType, vendor, product, serial, removableMedia) = QueryStorageDeviceDescriptor(devNum);
                diskNodes.TryGetValue(devNum, out var nodeInfo);

                bool isExternalBus = busType is 7 or 4 or 12 or 13 or 19; // USB, 1394, SD, MMC, UFS
                bool hasRemovableNode = nodeInfo.RemovableParentDevInst != 0;

                // Include if it's on an external bus OR marked removable by PnP/Windows
                if (!isExternalBus && !hasRemovableNode && !removableMedia && drive.DriveType != DriveType.Removable)
                    continue;

                // Never include the physical disk that hosts the OS drive!
                var sysDevNum = GetPhysicalDeviceNumber($@"\\.\{_systemDriveLetter}");
                if (sysDevNum.HasValue && sysDevNum.Value == devNum)
                    continue;

                string friendlyName = BuildFriendlyName(vendor, product, nodeInfo.FriendlyName, devNum);

                diskInfo = new ExternalDiskInfo
                {
                    DeviceNumber = devNum,
                    DiskDevInst = nodeInfo.DiskDevInst,
                    RemovableParentDevInst = nodeInfo.RemovableParentDevInst != 0
                        ? nodeInfo.RemovableParentDevInst
                        : nodeInfo.DiskDevInst,
                    FriendlyName = friendlyName,
                    BusType = Win32Native.GetBusTypeName(busType),
                    SerialNumber = serial,
                    TotalSizeBytes = GetPhysicalDiskLength(devNum),
                    Volumes = new List<VolumeInfo>()
                };

                disksByNumber[devNum] = diskInfo;
            }

            var vol = new VolumeInfo
            {
                DriveLetter = letter,
                NtDevicePath = QueryNtDevicePath(letter),
                VolumeGuidPath = QueryVolumeGuidPath(letter + "\\")
            };

            try
            {
                if (drive.IsReady)
                {
                    vol.VolumeLabel = drive.VolumeLabel ?? string.Empty;
                    vol.FileSystem = drive.DriveFormat ?? string.Empty;
                    vol.TotalSizeBytes = drive.TotalSize;
                    vol.FreeSpaceBytes = drive.AvailableFreeSpace;
                }
            }
            catch
            {
                // Drive might be unformatted / RAW or busy
            }

            diskInfo.Volumes.Add(vol);
        }

        // Sort volumes by drive letter and disks by first drive letter
        foreach (var disk in disksByNumber.Values)
        {
            disk.Volumes.Sort((a, b) => string.Compare(a.DriveLetter, b.DriveLetter, StringComparison.OrdinalIgnoreCase));
            if (disk.TotalSizeBytes <= 0)
            {
                disk.TotalSizeBytes = disk.Volumes.Sum(v => v.TotalSizeBytes);
            }
        }

        return disksByNumber.Values
            .OrderBy(d => d.DriveLettersSummary, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string BuildFriendlyName(string vendor, string product, string? pnpName, int devNum)
    {
        var combined = $"{vendor} {product}".Trim();
        if (!string.IsNullOrWhiteSpace(combined))
            return combined;
        if (!string.IsNullOrWhiteSpace(pnpName))
            return pnpName.Trim();
        return $"External Disk #{devNum}";
    }

    private static int? GetPhysicalDeviceNumber(string devicePath)
    {
        using var handle = Win32Native.CreateFileW(
            devicePath,
            0, // Metadata query only — does not require read/write access and won't lock the volume
            Win32Native.FILE_SHARE_READ | Win32Native.FILE_SHARE_WRITE,
            IntPtr.Zero,
            Win32Native.OPEN_EXISTING,
            0,
            IntPtr.Zero);

        if (handle.IsInvalid)
            return null;

        int size = Marshal.SizeOf<Win32Native.STORAGE_DEVICE_NUMBER>();
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (Win32Native.DeviceIoControl(
                handle,
                Win32Native.IOCTL_STORAGE_GET_DEVICE_NUMBER,
                IntPtr.Zero,
                0,
                buffer,
                (uint)size,
                out _,
                IntPtr.Zero))
            {
                var sdn = Marshal.PtrToStructure<Win32Native.STORAGE_DEVICE_NUMBER>(buffer);
                return (int)sdn.DeviceNumber;
            }
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static long GetPhysicalDiskLength(int deviceNumber)
    {
        using var handle = Win32Native.CreateFileW(
            $@"\\.\PhysicalDrive{deviceNumber}",
            Win32Native.GENERIC_READ,
            Win32Native.FILE_SHARE_READ | Win32Native.FILE_SHARE_WRITE,
            IntPtr.Zero,
            Win32Native.OPEN_EXISTING,
            0,
            IntPtr.Zero);

        if (handle.IsInvalid)
            return 0;

        IntPtr buffer = Marshal.AllocHGlobal(sizeof(long));
        try
        {
            if (Win32Native.DeviceIoControl(
                handle,
                Win32Native.IOCTL_DISK_GET_LENGTH_INFO,
                IntPtr.Zero,
                0,
                buffer,
                sizeof(long),
                out _,
                IntPtr.Zero))
            {
                return Marshal.ReadInt64(buffer);
            }
            return 0;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static (uint BusType, string Vendor, string Product, string Serial, bool RemovableMedia) QueryStorageDeviceDescriptor(int deviceNumber)
    {
        using var handle = Win32Native.CreateFileW(
            $@"\\.\PhysicalDrive{deviceNumber}",
            0,
            Win32Native.FILE_SHARE_READ | Win32Native.FILE_SHARE_WRITE,
            IntPtr.Zero,
            Win32Native.OPEN_EXISTING,
            0,
            IntPtr.Zero);

        if (handle.IsInvalid)
            return (0, string.Empty, string.Empty, string.Empty, false);

        var query = new Win32Native.STORAGE_PROPERTY_QUERY
        {
            PropertyId = 0, // StorageDeviceProperty
            QueryType = 0   // PropertyStandardQuery
        };

        int querySize = Marshal.SizeOf<Win32Native.STORAGE_PROPERTY_QUERY>();
        const int outSize = 1024;
        IntPtr queryPtr = Marshal.AllocHGlobal(querySize);
        IntPtr outPtr = Marshal.AllocHGlobal(outSize);
        try
        {
            Marshal.StructureToPtr(query, queryPtr, false);
            if (!Win32Native.DeviceIoControl(
                handle,
                Win32Native.IOCTL_STORAGE_QUERY_PROPERTY,
                queryPtr,
                (uint)querySize,
                outPtr,
                outSize,
                out uint bytesReturned,
                IntPtr.Zero) || bytesReturned < Marshal.SizeOf<Win32Native.STORAGE_DEVICE_DESCRIPTOR>())
            {
                return (0, string.Empty, string.Empty, string.Empty, false);
            }

            var desc = Marshal.PtrToStructure<Win32Native.STORAGE_DEVICE_DESCRIPTOR>(outPtr);
            string vendor = ReadAnsiStringAtOffset(outPtr, desc.VendorIdOffset, bytesReturned);
            string product = ReadAnsiStringAtOffset(outPtr, desc.ProductIdOffset, bytesReturned);
            string serial = ReadAnsiStringAtOffset(outPtr, desc.SerialNumberOffset, bytesReturned);
            return (desc.BusType, vendor, product, serial, desc.RemovableMedia != 0);
        }
        finally
        {
            Marshal.FreeHGlobal(queryPtr);
            Marshal.FreeHGlobal(outPtr);
        }
    }

    private static string ReadAnsiStringAtOffset(IntPtr basePtr, uint offset, uint totalBytes)
    {
        if (offset == 0 || offset >= totalBytes)
            return string.Empty;

        return (Marshal.PtrToStringAnsi(IntPtr.Add(basePtr, (int)offset)) ?? string.Empty).Trim();
    }

    private static string QueryNtDevicePath(string driveLetter)
    {
        var sb = new StringBuilder(512);
        uint res = Win32Native.QueryDosDeviceW(driveLetter, sb, (uint)sb.Capacity);
        return res > 0 ? sb.ToString() : string.Empty;
    }

    private static string QueryVolumeGuidPath(string rootPath)
    {
        var sb = new StringBuilder(128);
        return Win32Native.GetVolumeNameForVolumeMountPointW(rootPath, sb, (uint)sb.Capacity)
            ? sb.ToString()
            : string.Empty;
    }

    private readonly record struct DiskNodeInfo(uint DiskDevInst, uint RemovableParentDevInst, string? FriendlyName);

    private static Dictionary<int, DiskNodeInfo> EnumerateDiskDeviceNodes()
    {
        var result = new Dictionary<int, DiskNodeInfo>();
        Guid diskGuid = Win32Native.GUID_DEVINTERFACE_DISK;

        IntPtr hDevInfo = Win32Native.SetupDiGetClassDevsW(
            ref diskGuid,
            null,
            IntPtr.Zero,
            Win32Native.DIGCF_PRESENT | Win32Native.DIGCF_DEVICEINTERFACE);

        if (hDevInfo == IntPtr.Zero || hDevInfo == new IntPtr(-1))
            return result;

        try
        {
            uint index = 0;
            while (true)
            {
                var ifData = new Win32Native.SP_DEVICE_INTERFACE_DATA
                {
                    cbSize = Marshal.SizeOf<Win32Native.SP_DEVICE_INTERFACE_DATA>()
                };

                if (!Win32Native.SetupDiEnumDeviceInterfaces(hDevInfo, IntPtr.Zero, ref diskGuid, index++, ref ifData))
                    break;

                var devInfoData = new Win32Native.SP_DEVINFO_DATA
                {
                    cbSize = Marshal.SizeOf<Win32Native.SP_DEVINFO_DATA>()
                };

                // First call to get required buffer size
                Win32Native.SetupDiGetDeviceInterfaceDetailW(
                    hDevInfo,
                    ref ifData,
                    IntPtr.Zero,
                    0,
                    out uint requiredSize,
                    ref devInfoData);

                if (requiredSize == 0)
                    continue;

                IntPtr detailBuf = Marshal.AllocHGlobal((int)requiredSize);
                try
                {
                    // On x64 cbSize of SP_DEVICE_INTERFACE_DETAIL_DATA_W is 8; on x86 it is 6
                    Marshal.WriteInt32(detailBuf, IntPtr.Size == 8 ? 8 : 6);

                    if (!Win32Native.SetupDiGetDeviceInterfaceDetailW(
                        hDevInfo,
                        ref ifData,
                        detailBuf,
                        requiredSize,
                        out _,
                        ref devInfoData))
                    {
                        continue;
                    }

                    string? devicePath = Marshal.PtrToStringUni(IntPtr.Add(detailBuf, 4));
                    if (string.IsNullOrWhiteSpace(devicePath))
                        continue;

                    int? devNum = GetPhysicalDeviceNumber(devicePath);
                    if (!devNum.HasValue)
                        continue;

                    uint diskDevInst = devInfoData.DevInst;
                    uint removableAncestor = FindRemovableEjectTarget(diskDevInst);
                    string? friendlyName = GetDevNodeStringProperty(diskDevInst, Win32Native.CM_DRP_FRIENDLYNAME)
                                           ?? GetDevNodeStringProperty(diskDevInst, Win32Native.CM_DRP_DEVICEDESC);

                    result[devNum.Value] = new DiskNodeInfo(diskDevInst, removableAncestor, friendlyName);
                }
                finally
                {
                    Marshal.FreeHGlobal(detailBuf);
                }
            }
        }
        finally
        {
            Win32Native.SetupDiDestroyDeviceInfoList(hDevInfo);
        }

        return result;
    }

    /// <summary>
    /// Walks up the PnP device tree from the Disk device node to find the FIRST removable ancestor
    /// (the USB Mass Storage / UAS device node for THIS specific disk).
    /// Stopping at the first removable ancestor prevents accidentally walking up to a parent USB Hub!
    /// </summary>
    private static uint FindRemovableEjectTarget(uint diskDevInst)
    {
        // Check parent first (for USBSTOR\DISK and SCSI\DISK UAS drives, the immediate parent
        // is USB\VID_xxxx&PID_xxxx\serial, which is the exact device Windows Safely Remove ejects).
        uint current = diskDevInst;
        for (int depth = 0; depth < 3; depth++)
        {
            if (Win32Native.CM_Get_Parent(out uint parent, current, 0) != Win32Native.CR_SUCCESS || parent == 0)
                break;

            current = parent;
            if (IsDevNodeRemovable(current))
            {
                return current;
            }
        }

        // Fallback: if disk node itself is marked removable (e.g., SD card reader slot), use it
        return IsDevNodeRemovable(diskDevInst) ? diskDevInst : 0;
    }

    private static bool IsDevNodeRemovable(uint devInst)
    {
        if (Win32Native.CM_Get_DevNode_Status(out uint status, out _, devInst, 0) == Win32Native.CR_SUCCESS)
        {
            if ((status & Win32Native.DN_REMOVABLE) != 0)
                return true;
        }

        uint len = sizeof(uint);
        IntPtr buf = Marshal.AllocHGlobal(sizeof(uint));
        try
        {
            if (Win32Native.CM_Get_DevNode_Registry_PropertyW(
                devInst,
                Win32Native.CM_DRP_CAPABILITIES,
                out _,
                buf,
                ref len,
                0) == Win32Native.CR_SUCCESS)
            {
                uint caps = (uint)Marshal.ReadInt32(buf);
                return (caps & Win32Native.CM_DEVCAP_REMOVABLE) != 0;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }

        return false;
    }

    private static string? GetDevNodeStringProperty(uint devInst, uint property)
    {
        uint len = 512;
        IntPtr buf = Marshal.AllocHGlobal((int)len);
        try
        {
            if (Win32Native.CM_Get_DevNode_Registry_PropertyW(
                devInst,
                property,
                out _,
                buf,
                ref len,
                0) == Win32Native.CR_SUCCESS)
            {
                return Marshal.PtrToStringUni(buf);
            }
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }
}
