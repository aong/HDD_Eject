using System.Diagnostics;
using System.IO;
using System.Security;
using System.Security.Principal;
using System.Text;

namespace SafeEject.Services;

/// <summary>
/// Manages Run-at-Startup using Windows Task Scheduler (ONLOGON + 5s Delay + HighestAvailable).
/// Always installs/syncs SafeEject.exe to %LocalAppData%\SafeEject\SafeEject.exe on the OS drive (C:)
/// so startup never fails with ERROR_FILE_NOT_FOUND (0x80070002) if launched from an external HDD,
/// and so running SafeEject never locks an external drive.
/// </summary>
public class StartupService
{
    private const string TaskName = "SafeEject_AutoStart";

    public static string InstalledExePath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SafeEject",
            "SafeEject.exe");

    public bool IsEnabled()
    {
        try
        {
            var (exitCode, _) = RunSchtasks($"/Query /TN \"{TaskName}\"");
            return exitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public (bool Success, string Message) SetEnabled(bool enable)
    {
        return enable ? Enable() : Disable();
    }

    private static (bool Success, string Message) Enable()
    {
        string? currentExePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentExePath) || !File.Exists(currentExePath))
        {
            return (false, "ไม่พบตำแหน่งไฟล์ SafeEject.exe ปัจจุบัน");
        }

        string targetExePath;
        string systemDrive = (Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\").ToUpperInvariant();
        string currentDrive = (Path.GetPathRoot(currentExePath) ?? string.Empty).ToUpperInvariant();

        if (currentDrive == systemDrive)
        {
            // Already installed on the OS drive (e.g. C:\Program Files\SafeEject\SafeEject.exe)
            targetExePath = Path.GetFullPath(currentExePath);
        }
        else
        {
            // Running from an external/non-OS drive: copy to %LocalAppData%\SafeEject on C:
            targetExePath = InstalledExePath;
            try
            {
                string targetDir = Path.GetDirectoryName(targetExePath)!;
                Directory.CreateDirectory(targetDir);
                File.Copy(currentExePath, targetExePath, overwrite: true);
            }
            catch (Exception ex)
            {
                return (false, $"ไม่สามารถคัดลอกโปรแกรมไปยัง {targetExePath} ได้: {ex.Message}");
            }
        }

        string userId = WindowsIdentity.GetCurrent().Name;
        string workDir = Path.GetDirectoryName(targetExePath) ?? string.Empty;

        string xml = BuildTaskXml(
            userId: SecurityElement.Escape(userId) ?? userId,
            exePath: SecurityElement.Escape(targetExePath) ?? targetExePath,
            arguments: "--minimized",
            workingDirectory: SecurityElement.Escape(workDir) ?? workDir);

        string tempXmlPath = Path.Combine(Path.GetTempPath(), $"SafeEject_Task_{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(tempXmlPath, xml, Encoding.Unicode);
            var (exitCode, output) = RunSchtasks($"/Create /TN \"{TaskName}\" /XML \"{tempXmlPath}\" /F");

            if (exitCode == 0)
            {
                return (true, $"เปิดเริ่มอัตโนมัติแล้ว (ติดตั้งไว้ที่ {targetExePath} บนไดรฟ์ระบบ C: — ไม่ติดปัญหา External HDD ยังไม่พร้อมตอนบูต)");
            }

            return (false, $"ตั้งค่า Task Scheduler ไม่สำเร็จ (Exit {exitCode}): {output.Trim()}");
        }
        catch (Exception ex)
        {
            return (false, $"เกิดข้อผิดพลาดในการตั้งค่า Startup: {ex.Message}");
        }
        finally
        {
            try
            {
                if (File.Exists(tempXmlPath))
                    File.Delete(tempXmlPath);
            }
            catch
            {
                // Ignore temp cleanup error
            }
        }
    }

    private static (bool Success, string Message) Disable()
    {
        try
        {
            var (exitCode, output) = RunSchtasks($"/Delete /TN \"{TaskName}\" /F");
            if (exitCode == 0)
            {
                return (true, "ปิดการเริ่มอัตโนมัติตอนบูต Windows เรียบร้อยแล้ว");
            }

            if (output.Contains("cannot find", StringComparison.OrdinalIgnoreCase)
                || output.Contains("ไม่พบ", StringComparison.OrdinalIgnoreCase))
            {
                return (true, "ปิดการเริ่มอัตโนมัติตอนบูต Windows เรียบร้อยแล้ว");
            }

            return (false, $"ลบ Task Scheduler ไม่สำเร็จ (Exit {exitCode}): {output.Trim()}");
        }
        catch (Exception ex)
        {
            return (false, $"เกิดข้อผิดพลาดในการยกเลิก Startup: {ex.Message}");
        }
    }

    private static (int ExitCode, string Output) RunSchtasks(string arguments)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "schtasks.exe",
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("ไม่สามารถเรียก schtasks.exe ได้");
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();

        if (!proc.WaitForExit(5000))
        {
            try { proc.Kill(); } catch { }
            return (-1, "schtasks.exe timeout");
        }

        string stdout = stdoutTask.GetAwaiter().GetResult();
        string stderr = stderrTask.GetAwaiter().GetResult();

        return (proc.ExitCode, string.IsNullOrWhiteSpace(stderr) ? stdout : $"{stdout} {stderr}");
    }

    private static string BuildTaskXml(string userId, string exePath, string arguments, string workingDirectory)
    {
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>Starts SafeEject in the System Tray automatically at Windows logon with elevated privileges.</Description>
              </RegistrationInfo>
              <Triggers>
                <LogonTrigger>
                  <Enabled>true</Enabled>
                  <UserId>{userId}</UserId>
                  <Delay>PT5S</Delay>
                </LogonTrigger>
              </Triggers>
              <Principals>
                <Principal id="Author">
                  <UserId>{userId}</UserId>
                  <LogonType>InteractiveToken</LogonType>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>false</AllowHardTerminate>
                <StartWhenAvailable>true</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <IdleSettings>
                  <StopOnIdleEnd>false</StopOnIdleEnd>
                  <RestartOnIdle>false</RestartOnIdle>
                </IdleSettings>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <RunOnlyIfIdle>false</RunOnlyIfIdle>
                <WakeToRun>false</WakeToRun>
                <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
                <Priority>7</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{exePath}</Command>
                  <Arguments>{arguments}</Arguments>
                  <WorkingDirectory>{workingDirectory}</WorkingDirectory>
                </Exec>
              </Actions>
            </Task>
            """;
    }
}
