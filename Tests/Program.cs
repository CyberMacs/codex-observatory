using OpenAIWorkTank.Codex;
using OpenAIWorkTank.Tray;
using OpenAIWorkTankInstaller;
using OpenAIWorkTank.App;

var tests = new List<(string Name, Action Run)>
{
    ("Uninstall keeps logs and unrelated files", () => {
        var target = Path.Combine(Path.GetTempPath(), "OpenAIWorkTank-removal-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(target, "logs"));
        File.WriteAllText(Path.Combine(target, "OpenAIWorkTank.exe"), "test payload");
        File.WriteAllText(Path.Combine(target, "Uninstall.exe"), "test uninstaller");
        File.WriteAllText(Path.Combine(target, "keep.txt"), "user file");
        File.WriteAllText(Path.Combine(target, "logs", "keep.log"), "diagnostics");
        Deployment.RemoveProgramFiles(target);
        Assert(!File.Exists(Path.Combine(target, "OpenAIWorkTank.exe")) && !File.Exists(Path.Combine(target, "Uninstall.exe")));
        Assert(File.ReadAllText(Path.Combine(target, "keep.txt")) == "user file" && File.ReadAllText(Path.Combine(target, "logs", "keep.log")) == "diagnostics");
        // Only delete the two fixtures created by this test, without recursion.
        File.Delete(Path.Combine(target, "keep.txt")); File.Delete(Path.Combine(target, "logs", "keep.log"));
        Directory.Delete(Path.Combine(target, "logs")); Directory.Delete(target);
    }),
    ("Long server error fits NotifyIcon.Text", () => { using var tray = new TrayController(showIcon: false); tray.SetState("App Server unavailable: {code:-32603,message:failed to fetch codex rate limits}" + new string('x', 5000)); }),
    ("Short tooltip preserved", () => Assert(TrayText.Limit("Connected") == "Connected")),
    ("Tray menu name has the version and the tooltip groups both quotas", () =>
    {
        Assert(ReleaseInfo.DisplayName.Contains($"v{ReleaseInfo.Version}") && ReleaseInfo.DisplayName.Length <= 63);
        var status = TrayText.QuotaTooltip(null, null, null, null, false, new string('x', 200));
        var reset = new DateTimeOffset(2026, 12, 4, 22, 32, 0, TimeSpan.FromHours(3));
        var quota = TrayText.QuotaTooltip(100, 100, reset, reset.AddMinutes(7), true, "Connected");
        Assert(status.Length <= 63 && !status.Contains(ReleaseInfo.Version));
        Assert(quota == "Heti 100% régi\nReset 12.04 22:32\n\n5 órás 100%\nReset 12.04 22:39" && quota.Length <= 63);
    }),
    ("Tooltip handles UTF16 boundary", () => Assert(!char.IsHighSurrogate(TrayText.Limit(new string('x', 61) + "🤖" + new string('x', 200))[^2]))),
    ("Tooltip removes nulls and stays bounded", () => Assert(!TrayText.Limit(new string('x', 1000) + "\0").Contains('\0') && TrayText.Limit(new string('x', 1000)).Length <= 63)),
    ("Weekly secondary is selected", () => Assert(WeeklyQuotaSelector.Select([Bucket("codex", 300, 20, 10080, 27)]).WeeklyRemaining == 73)),
    ("Codex weekly wins among buckets", () => Assert(WeeklyQuotaSelector.Select([Bucket("other", 10080, 10), Bucket("codex", 10080, 35)]).WeeklyRemaining == 65)),
    ("Five hour never becomes weekly", () => Assert(WeeklyQuotaSelector.Select([Bucket("codex", 300, 20)]).Weekly is null)),
    ("100 percent used produces zero", () => Assert(WeeklyQuotaSelector.Select([Bucket("codex", 10080, 100)]).WeeklyRemaining == 0)),
    ("Out of range usage is clamped", () => Assert(WeeklyQuotaSelector.Select([Bucket("codex", 10080, -12)]).WeeklyRemaining == 100 && WeeklyQuotaSelector.Select([Bucket("codex", 10080, 120)]).WeeklyRemaining == 0)),
    ("Missing duration is unavailable", () => Assert(WeeklyQuotaSelector.Select([new RateLimitBucket("codex", null, new RateLimitWindow(20, null, null), null)]).Weekly is null)),
    ("Codex CLI discovery recovers from an obsolete WindowsApps path", () =>
    {
        var root = Path.Combine(Path.GetTempPath(), "observatory-discovery-" + Guid.NewGuid().ToString("N"));
        var stable = Path.Combine(root, "Programs", "OpenAI", "Codex", "bin", "codex.exe");
        var legacy = Path.Combine(root, "OpenAI", "Codex", "bin", "codex.exe");
        var packaged = Path.Combine(root, "WindowsApps", "OpenAI.Codex_current", "app", "resources", "codex.exe");
        foreach (var file in new[] { stable, legacy, packaged })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, "test path");
        }
        var missing = Path.Combine(root, "WindowsApps", "OpenAI.Codex_old", "app");
        var path = Path.GetDirectoryName(packaged) + Path.PathSeparator + Path.GetDirectoryName(stable);
        Assert(CodexAppServerClient.FindExecutables(missing, root, path).SequenceEqual(new[] { stable, packaged, legacy }));
        var folder = Path.GetDirectoryName(Path.GetDirectoryName(packaged))!;
        Assert(CodexAppServerClient.FindExecutables(folder, root, path).First() == packaged);
        Assert(CodexAppServerClient.FindExecutables(packaged, root, path).First() == packaged);
        File.Delete(stable);
        Assert(CodexAppServerClient.FindExecutables(missing, root, path).First() == packaged);
    }),
};
foreach (var test in tests) { test.Run(); Console.WriteLine("PASS " + test.Name); }
Console.WriteLine($"{tests.Count} quota, tray and uninstaller tests passed.");
SynchronizationContext.SetSynchronizationContext(null);
await ObservatoryTests.RunAsync();

static RateLimitBucket Bucket(string id, long primaryDuration, int primaryUsed, long? secondaryDuration = null, int secondaryUsed = 0) => new(id, null, new RateLimitWindow(primaryUsed, primaryDuration, null), secondaryDuration is null ? null : new RateLimitWindow(secondaryUsed, secondaryDuration, null));
static void Assert(bool condition) { if (!condition) throw new Exception("Assertion failed."); }
