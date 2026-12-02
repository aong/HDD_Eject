using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Xml.Linq;
using SafeEject.Models;

namespace SafeEject.Services;

/// <summary>
/// Reads Windows Kernel-PnP Event ID 225 from the System Event Log to identify
/// the EXACT process (including Protected Processes, COM Surrogates, Explorer /factory helpers,
/// and System PID 4) that vetoed a device removal/ejection request.
/// </summary>
public static class KernelPnPReader
{
    public static List<LockingProcessInfo> ReadRecentVetoProcesses(DateTime sinceUtc)
    {
        var resultsByPid = new Dictionary<int, LockingProcessInfo>();

        try
        {
            string sinceIso = sinceUtc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
            string queryXml =
                $"*[System[Provider[@Name='Microsoft-Windows-Kernel-PnP'] and (EventID=225) and TimeCreated[@SystemTime>='{sinceIso}']]]";

            var query = new EventLogQuery("System", PathType.LogName, queryXml)
            {
                ReverseDirection = true
            };

            using var reader = new EventLogReader(query);
            int inspected = 0;
            while (inspected < 20)
            {
                using var record = reader.ReadEvent();
                if (record is null) break;
                inspected++;

                var parsed = ParseEvent225(record.ToXml());
                if (parsed is null) continue;

                if (!resultsByPid.ContainsKey(parsed.ProcessId))
                {
                    resultsByPid[parsed.ProcessId] = parsed;
                }
            }
        }
        catch
        {
            // Event log service unavailable or access denied — fall back gracefully
        }

        return resultsByPid.Values.ToList();
    }

    private static LockingProcessInfo? ParseEvent225(string xml)
    {
        try
        {
            var doc = XDocument.Parse(xml);
            XNamespace ns = doc.Root?.Name.Namespace ?? XNamespace.None;
            var dataElements = doc.Descendants(ns + "Data");

            int pid = -1;
            string rawProcessName = string.Empty;
            string commandLine = string.Empty;
            string deviceInstance = string.Empty;

            foreach (var el in dataElements)
            {
                string? name = el.Attribute("Name")?.Value;
                string value = el.Value.Trim();

                switch (name)
                {
                    case "ProcessId":
                        int.TryParse(value, out pid);
                        break;
                    case "ProcessName":
                        rawProcessName = value;
                        break;
                    case "CommandLine":
                        commandLine = value;
                        break;
                    case "DeviceInstance":
                        deviceInstance = value;
                        break;
                }
            }

            if (pid < 0)
                return null;

            string shortName = string.IsNullOrWhiteSpace(rawProcessName)
                ? (pid == 4 ? "System" : $"PID {pid}")
                : Path.GetFileNameWithoutExtension(rawProcessName);

            bool isExplorerFactory =
                shortName.Equals("explorer", StringComparison.OrdinalIgnoreCase)
                && commandLine.Contains("/factory", StringComparison.OrdinalIgnoreCase);

            bool isDllHost = shortName.Equals("dllhost", StringComparison.OrdinalIgnoreCase);

            bool isSecurityProtected = IsProtectedSecurityProcess(shortName, rawProcessName, commandLine);

            LockCategory category;
            if (pid <= 4 || shortName.Equals("System", StringComparison.OrdinalIgnoreCase))
            {
                category = LockCategory.SystemCritical;
            }
            else if (isSecurityProtected)
            {
                category = LockCategory.SecurityProtected;
            }
            else if (isExplorerFactory)
            {
                category = LockCategory.Explorer;
            }
            else if (shortName.Equals("explorer", StringComparison.OrdinalIgnoreCase))
            {
                category = LockCategory.Explorer;
            }
            else if (isDllHost)
            {
                category = LockCategory.WindowsService;
            }
            else
            {
                category = LockCategory.UserApp;
            }

            var lockedPaths = new List<string>();
            if (!string.IsNullOrWhiteSpace(commandLine))
            {
                lockedPaths.Add($"[Kernel-PnP 225] {commandLine}");
            }
            else if (!string.IsNullOrWhiteSpace(deviceInstance))
            {
                lockedPaths.Add($"[Kernel-PnP 225] อุปกรณ์ที่ถูกล็อก: {deviceInstance}");
            }

            string windowTitle = string.Empty;
            if (isExplorerFactory)
            {
                windowTitle = "Explorer Background Helper (/factory)";
            }
            else if (isDllHost)
            {
                windowTitle = "COM Surrogate (Thumbnail / Shell Extension)";
            }
            else if (isSecurityProtected)
            {
                windowTitle = "Antivirus / Firewall Protected Service";
            }
            else if (pid == 4)
            {
                windowTitle = "Windows Kernel (NTFS / Write Cache)";
            }

            return new LockingProcessInfo
            {
                ProcessId = pid,
                ProcessName = shortName,
                WindowTitle = windowTitle,
                ExecutablePath = rawProcessName,
                CommandLine = commandLine,
                Category = category,
                IsExplorerFactoryHelper = isExplorerFactory,
                IsSelected = category is LockCategory.UserApp or LockCategory.Explorer || isDllHost,
                LockedPaths = lockedPaths
            };
        }
        catch
        {
            return null;
        }
    }

    private static bool IsProtectedSecurityProcess(string shortName, string rawProcessName, string commandLine)
    {
        string[] knownSecurityProcs =
        {
            "mc-fw-host", "mcshield", "mfefire", "mfevtps", "mcapexe", "mcupdmgr", "mc-wps",
            "msmpeng", "nissrv", "securityhealthservice",
            "ekrn", "avp", "avpui", "bdservicehost", "bdagent",
            "avastsvc", "avgsvc", "nortonsecurity", "ns", "mbamservice"
        };

        if (knownSecurityProcs.Any(p => shortName.Equals(p, StringComparison.OrdinalIgnoreCase)))
            return true;

        string combined = $"{rawProcessName} {commandLine}";
        string[] knownSecurityFolders =
        {
            "\\McAfee\\", "\\Windows Defender\\", "\\Kaspersky", "\\Bitdefender\\",
            "\\ESET\\", "\\Avast Software\\", "\\AVG\\", "\\Norton", "\\Malwarebytes\\"
        };

        return knownSecurityFolders.Any(f => combined.Contains(f, StringComparison.OrdinalIgnoreCase));
    }
}
