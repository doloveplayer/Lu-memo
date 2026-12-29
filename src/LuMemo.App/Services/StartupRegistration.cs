using Microsoft.Win32;

namespace LuMemo.App.Services;

/// <summary>
/// Manages per-user Windows auto-start registration under HKCU\...\Run (no admin privileges required).
/// </summary>
public static class StartupRegistration
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppValueName = "LuMemo";

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            return key?.GetValue(AppValueName) is string val && !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    public static bool SetEnabled(bool enabled, string? workspacePath = null)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            if (key == null)
                return false;

            if (!enabled)
            {
                if (key.GetValue(AppValueName) != null)
                    key.DeleteValue(AppValueName, throwOnMissingValue: false);
                return true;
            }

            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath))
                return false;

            string cmd = string.IsNullOrWhiteSpace(workspacePath)
                ? $"\"{exePath}\" --docked-only"
                : $"\"{exePath}\" --workspace \"{workspacePath}\" --docked-only";
            key.SetValue(AppValueName, cmd, RegistryValueKind.String);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
