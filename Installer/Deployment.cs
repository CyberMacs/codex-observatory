using System.Diagnostics;
namespace OpenAIWorkTankInstaller;
internal static class Deployment
{
    internal static string Target => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexObservatoryPublic");
    internal static string AppPath => Path.Combine(Target, "OpenAIWorkTank.exe");
    internal static string UninstallerPath => Path.Combine(Target, "Uninstall.exe");
    internal const string RunKey = "Software\\Microsoft\\Windows\\CurrentVersion\\Run";
    internal const string UninstallKey = "Software\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\CodexObservatoryPublic";
    internal static void RemoveProgramFiles(string target)
    {
        // Deliberately never remove directories recursively or touch unknown files.
        File.Delete(Path.Combine(target, "OpenAIWorkTank.exe"));
        File.Delete(Path.Combine(target, "Uninstall.exe"));
        File.Delete(Path.Combine(target, "CodexQuota.exe"));
        if (Directory.Exists(target) && !Directory.EnumerateFileSystemEntries(target).Any()) Directory.Delete(target);
    }
    internal static void StopInstalledApp()
    {
        foreach (var process in Process.GetProcessesByName("OpenAIWorkTank"))
        {
            using (process)
            {
                string? path;
                try { path = process.MainModule?.FileName; }
                catch (InvalidOperationException) { continue; }
                catch (System.ComponentModel.Win32Exception) { continue; }
                if (!string.Equals(path, AppPath, StringComparison.OrdinalIgnoreCase)) continue;
                process.CloseMainWindow();
                if (!process.WaitForExit(2000)) { process.Kill(true); if (!process.WaitForExit(10000)) throw new IOException("A telepített alkalmazás nem állt le."); }
            }
        }
    }
}
