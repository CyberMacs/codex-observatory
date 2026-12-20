using System;
using System.IO;
using System.Windows.Forms;
using Microsoft.Win32;
using System.Diagnostics;
using OpenAIWorkTank.App;

namespace OpenAIWorkTankInstaller;

internal static class Program
{
    [STAThread] static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        try
        {
            if (args.Length == 2 && args[0] == "--extract-to") { Directory.CreateDirectory(args[1]); Extract(args[1]); return 0; }
            if (MessageBox.Show($"{ReleaseInfo.DisplayName} telepítése vagy frissítése?\nA Windows-indítás a tálcamenüben állítható.", ReleaseInfo.DisplayName, MessageBoxButtons.OKCancel) != DialogResult.OK) return 0;
            var target = Deployment.Target;
            Directory.CreateDirectory(target);
            var executable = Path.Combine(target, "OpenAIWorkTank.exe");
            Deployment.StopInstalledApp();
            Extract(target);
            using (var startup = Registry.CurrentUser.OpenSubKey(Deployment.RunKey, true))
                if (startup?.GetValue("CodexObservatoryPublic") is string)
                    startup.SetValue("CodexObservatoryPublic", $"\"{executable}\"");
            using (var key = Registry.CurrentUser.CreateSubKey(Deployment.UninstallKey))
            {
                key.SetValue("DisplayName", ReleaseInfo.DisplayName); key.SetValue("DisplayVersion", ReleaseInfo.Version);
                key.SetValue("Publisher", "OpenAI Work Tank community project");
                key.SetValue("InstallLocation", target); key.SetValue("DisplayIcon", executable);
                key.SetValue("UninstallString", $"\"{Deployment.UninstallerPath}\"");
                key.SetValue("NoModify", 1, RegistryValueKind.DWord); key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            }
            Process.Start(new ProcessStartInfo(executable) { UseShellExecute = true });
            MessageBox.Show($"A telepítés elkészült.\n\nHelye: {target}\nA Windows-indítás a tálcamenüben állítható.\nEltávolítás: Windows Beállítások → Alkalmazások → {ReleaseInfo.DisplayName}.", ReleaseInfo.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return 0;
        }
        catch (Exception ex) { MessageBox.Show("A telepítés nem sikerült:\n" + ex.Message, ReleaseInfo.DisplayName, MessageBoxButtons.OK, MessageBoxIcon.Error); return 1; }
    }
    private static void Extract(string target)
    {
        foreach (var name in new[] { "OpenAIWorkTank.exe", "CodexQuota.exe", "Uninstall.exe" })
        {
            using var source = typeof(Program).Assembly.GetManifestResourceStream(name) ?? throw new InvalidOperationException("Hiányzó erőforrás: " + name);
            var staged = Path.Combine(target, name + ".new");
            using (var destination = File.Create(staged)) source.CopyTo(destination);
            File.Move(staged, Path.Combine(target, name), true);
        }
    }
}


