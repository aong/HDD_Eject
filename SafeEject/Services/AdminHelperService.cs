using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using SafeEject.Models;
using SafeEject.Native;

namespace SafeEject.Services;

public class AdminActionRequest
{
    public string Action { get; set; } = string.Empty; // "deep-unlock" | "deep-scan"
    public int DeviceNumber { get; set; }
}

public class AdminActionResponse
{
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public string? Details { get; set; }
    public List<LockingProcessInfo> BlockingProcesses { get; set; } = new();
}

/// <summary>
/// Store-compliant on-demand elevation helper.
/// The main app runs as Standard User (asInvoker); only when the user explicitly triggers
/// "Deep Unlock & Eject (Admin)" does this helper spawn an elevated child process via UAC (runas)
/// to run FlushFileBuffers -> FSCTL_DISMOUNT_VOLUME -> IOCTL_VOLUME_OFFLINE ->
/// IOCTL_DISK_SET_DISK_ATTRIBUTES(Offline, non-persistent) -> CM_Request_Device_EjectW.
/// </summary>
public static class AdminHelperService
{
    public static bool IsCurrentProcessElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }

    public static async Task<EjectResult> InvokeElevatedDeepUnlockAsync(
        ExternalDiskInfo disk,
        SafeEjectService localService,
        IProgress<string>? progress = null)
    {
        // If already elevated, execute directly in-process with zero extra UAC prompt
        if (IsCurrentProcessElevated())
        {
            return await localService.FlushDismountAndEjectAsync(disk, progress);
        }

        return await Task.Run(() =>
        {
            string tempDir = Path.GetTempPath();
            string reqPath = Path.Combine(tempDir, $"safeeject_req_{Guid.NewGuid():N}.json");
            string resPath = Path.Combine(tempDir, $"safeeject_res_{Guid.NewGuid():N}.json");

            try
            {
                var req = new AdminActionRequest
                {
                    Action = "deep-unlock",
                    DeviceNumber = disk.DeviceNumber
                };
                File.WriteAllText(reqPath, JsonSerializer.Serialize(req), Encoding.UTF8);

                string? exePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exePath))
                    return new EjectResult { Success = false, Message = "Executable path not found." };

                var psi = new ProcessStartInfo
                {
                    FileName = exePath,
                    Arguments = $"--admin-action \"{reqPath}\" \"{resPath}\"",
                    UseShellExecute = true,
                    Verb = "runas"
                };

                using var proc = Process.Start(psi);
                if (proc is null)
                    return new EjectResult { Success = false, Message = "Could not start elevated helper." };

                proc.WaitForExit(45000);

                if (File.Exists(resPath))
                {
                    var resp = JsonSerializer.Deserialize<AdminActionResponse>(File.ReadAllText(resPath, Encoding.UTF8));
                    if (resp is not null)
                    {
                        return new EjectResult
                        {
                            Success = resp.Success,
                            Message = resp.Message,
                            Details = resp.Details,
                            BlockingProcesses = resp.BlockingProcesses
                        };
                    }
                }

                return new EjectResult
                {
                    Success = false,
                    Message = $"Elevated helper exited with code {proc.ExitCode}."
                };
            }
            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                return new EjectResult { Success = false, Message = "UAC permission request was cancelled." };
            }
            catch (Exception ex)
            {
                return new EjectResult { Success = false, Message = ex.Message };
            }
            finally
            {
                try { if (File.Exists(reqPath)) File.Delete(reqPath); } catch { }
                try { if (File.Exists(resPath)) File.Delete(resPath); } catch { }
            }
        });
    }

    /// <summary>
    /// Runs inside the elevated child process (--admin-action reqPath resPath).
    /// </summary>
    public static int ExecuteElevatedAction(string reqPath, string resPath)
    {
        try
        {
            Win32Native.EnableDebugPrivilege();

            if (!File.Exists(reqPath))
                return 10;

            var req = JsonSerializer.Deserialize<AdminActionRequest>(File.ReadAllText(reqPath, Encoding.UTF8));
            if (req is null)
                return 11;

            var diskService = new ExternalDiskService();
            var scanner = new HandleScannerService();
            var ejectService = new SafeEjectService(scanner);

            var disk = diskService.GetExternalDisks().FirstOrDefault(d => d.DeviceNumber == req.DeviceNumber);
            if (disk is null)
            {
                WriteResponse(resPath, new AdminActionResponse
                {
                    Success = true,
                    Message = "Drive is already disconnected."
                });
                return 0;
            }

            if (req.Action == "deep-unlock")
            {
                var result = ejectService.FlushDismountAndEjectAsync(disk).GetAwaiter().GetResult();
                WriteResponse(resPath, new AdminActionResponse
                {
                    Success = result.Success,
                    Message = result.Message,
                    Details = result.Details,
                    BlockingProcesses = result.BlockingProcesses
                });
                return result.Success ? 0 : 1;
            }

            return 12;
        }
        catch (Exception ex)
        {
            WriteResponse(resPath, new AdminActionResponse
            {
                Success = false,
                Message = ex.Message
            });
            return 99;
        }
    }

    private static void WriteResponse(string resPath, AdminActionResponse resp)
    {
        try
        {
            File.WriteAllText(resPath, JsonSerializer.Serialize(resp), Encoding.UTF8);
        }
        catch { }
    }
}
