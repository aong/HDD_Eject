using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace SafeEject.Services;

/// <summary>
/// Store-compliant Startup manager:
/// - Inside MSIX (Microsoft Store): opens Windows Settings -> Startup Apps (backed by AppxManifest StartupTask).
/// - Outside MSIX (standalone / Inno Setup): uses HKCU Run key (works cleanly as Standard User / asInvoker!).
/// </summary>
public class StartupService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "SafeEject";

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetCurrentPackageFullName(ref int packageFullNameLength, StringBuilder? packageFullName);

    public bool IsRunningAsMsix()
    {
        int len = 0;
        int res = GetCurrentPackageFullName(ref len, null);
        // APPMODEL_ERROR_NO_PACKAGE = 15700; ERROR_INSUFFICIENT_BUFFER = 122 means we ARE in an MSIX package
        return res == 122 || res == 0;
    }

    public bool IsEnabled()
    {
        if (IsRunningAsMsix())
            return false;

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            var val = key?.GetValue(RunValueName) as string;
            return !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    public (bool Success, string Message) SetEnabled(bool enable)
    {
        if (IsRunningAsMsix())
        {
            try
            {
                Process.Start(new ProcessStartInfo("ms-settings:startupapps") { UseShellExecute = true });
                return (true, LocalizationService.Instance.Get("MsixStartupOpened"));
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }

        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            if (key is null)
                return (false, "Cannot open HKCU Run registry key.");

            if (enable)
            {
                string? exePath = Environment.ProcessPath;
                if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
                    return (false, "Executable path not found.");

                key.SetValue(RunValueName, $"\"{exePath}\" --minimized", RegistryValueKind.String);
                return (true, LocalizationService.Instance.Get("ChkRunAtStartup") + " ✓");
            }
            else
            {
                key.DeleteValue(RunValueName, throwOnMissingValue: false);
                return (true, LocalizationService.Instance.Get("ChkRunAtStartup") + " (Off)");
            }
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }
}
