using System;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Reeled.Helpers;

namespace Reeled.Services;

/// <summary>
/// Keeps the .reeledproject file type (its icon and "open" command) registered for the installed copy. Setup
/// writes the same keys, but the in-app updater only replaces files, so a copy that was updated in place could
/// miss the file type or keep the app's icon on projects.
/// </summary>
internal static class ProjectFileRegistration
{
    private const string ProgId = "Reeled.Project";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Reeled";
    private const int SHCNE_ASSOCCHANGED = 0x08000000;

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);

    public static void Ensure()
    {
        try
        {
            string baseDir = AppContext.BaseDirectory.TrimEnd('\\');
            if (!IsInstalledCopy(baseDir)) return; // a development build must not take over the file type

            string exe = Path.Combine(baseDir, "Reeled.exe");
            string icon = Path.Combine(baseDir, "Assets", "ProjectIcon.ico");
            if (!File.Exists(exe) || !File.Exists(icon)) return;

            bool changed = SetDefault($@"Software\Classes\{ProgId}\DefaultIcon", $"\"{icon}\",0");
            changed |= SetDefault($@"Software\Classes\{ProgId}\shell\open\command", $"\"{exe}\" \"%1\"");
            changed |= SetDefault($@"Software\Classes\{ProgId}", "Reeled Project");
            changed |= SetDefault($@"Software\Classes\{EditorLauncher.ProjectExtension}", ProgId);
            using (var openWith = Registry.CurrentUser.CreateSubKey($@"Software\Classes\{EditorLauncher.ProjectExtension}\OpenWithProgids"))
            {
                if (openWith.GetValue(ProgId) == null)
                {
                    openWith.SetValue(ProgId, "");
                    changed = true;
                }
            }
            // Explorer drops its cached icons for the type
            if (changed) SHChangeNotify(SHCNE_ASSOCCHANGED, 0, IntPtr.Zero, IntPtr.Zero);
        }
        catch (Exception ex)
        {
            Log.Error("ProjectFileRegistration", ex);
        }
    }

    private static bool IsInstalledCopy(string baseDir)
    {
        using var key = Registry.CurrentUser.OpenSubKey(UninstallKey);
        return key?.GetValue("InstallLocation") is string location &&
               string.Equals(location.TrimEnd('\\'), baseDir, StringComparison.OrdinalIgnoreCase);
    }

    private static bool SetDefault(string path, string value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(path);
        if (key.GetValue("") as string == value) return false;
        key.SetValue("", value);
        return true;
    }
}
