using System.Diagnostics;
using Microsoft.Win32;
using OpenAIWorkTankInstaller;
using OpenAIWorkTank.App;
internal static class Program
{
    [STAThread] static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        try
        {
            if (args.Length == 2 && args[0] == "--remove" && int.TryParse(args[1], out var parent))
            {
                if (string.Equals(Environment.ProcessPath, Deployment.UninstallerPath, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Az eltávolítót ideiglenes másolatból kell futtatni.");
                try { using var p = Process.GetProcessById(parent); if (!p.WaitForExit(15000)) throw new IOException("Az eltávolító előző példánya nem állt le."); } catch (ArgumentException) { }
                Deployment.StopInstalledApp();
                // Fixed filenames only; logs, other files and portable copies are preserved.
                Deployment.RemoveProgramFiles(Deployment.Target);
                using (var key = Registry.CurrentUser.OpenSubKey(Deployment.RunKey, true))
                    if (string.Equals((key?.GetValue("CodexObservatoryPublic") as string)?.Trim('"'), Deployment.AppPath, StringComparison.OrdinalIgnoreCase)) key!.DeleteValue("CodexObservatoryPublic", false);
                Registry.CurrentUser.DeleteSubKeyTree(Deployment.UninstallKey, false);
                MessageBox.Show("Az eltávolítás elkészült.\nA naplók, egyéb fájlok és portable példányok megmaradtak.", ReleaseInfo.DisplayName);
                return 0;
            }
            if (args.Length != 0) throw new ArgumentException("Ismeretlen paraméter.");
            if (MessageBox.Show($"Eltávolítod a telepített {ReleaseInfo.DisplayName} alkalmazást?\nA program leáll, az automatikus indítás megszűnik. A naplókat megtartjuk.", ReleaseInfo.DisplayName, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return 0;
            var helperDir = Path.Combine(Path.GetTempPath(), "OpenAIWorkTank-Uninstall-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(helperDir);
            var helper = Path.Combine(helperDir, "Uninstall.exe");
            File.Copy(Environment.ProcessPath!, helper);
            var start = new ProcessStartInfo(helper) { UseShellExecute = false, CreateNoWindow = true };
            start.ArgumentList.Add("--remove"); start.ArgumentList.Add(Environment.ProcessId.ToString());
            using var child = Process.Start(start) ?? throw new IOException("Az eltávolítás nem indítható.");
            // The helper remains in TEMP and can be reclaimed by ordinary Windows cleanup.
            return 0;
        }
        catch (Exception ex) { MessageBox.Show("Az eltávolítás nem sikerült:\n" + ex.Message, ReleaseInfo.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Error); return 1; }
    }
}
