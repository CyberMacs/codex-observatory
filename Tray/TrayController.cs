using System.Diagnostics;
using OpenAIWorkTank.App;
using OpenAIWorkTank.Bridge;
using OpenAIWorkTank.Codex;
using OpenAIWorkTank.Services;

namespace OpenAIWorkTank.Tray;

public sealed class TrayController : IDisposable
{
    private readonly NotifyIcon _notifyIcon;
    private readonly ToolStripMenuItem _autoStart;
    private readonly StatusForm _statusForm;
    private readonly ToolStripLabel _weeklyDetails = new();
    private readonly ToolStripLabel _fiveDetails = new();
    private (int?, string, bool)? _iconState;
    private Icon? _icon;
    private QuotaSelection? _selection;
    private string _state = "Connecting…";
    private DateTimeOffset? _lastSuccessful;
    public event Func<Task>? RefreshRequested;
    public event Action? ExitRequested;
    public event Action? SharingRequested;
    public event Action<string>? ObservatoryRequested;
    public event Func<Task>? SyncRequested;
    public TrayController(bool showIcon = true)
    {
        _autoStart = new ToolStripMenuItem("Start with Windows", null, (sender, _) => AutoStartService.SetEnabled(((ToolStripMenuItem)sender!).Checked)) { Checked = AutoStartService.Enabled, CheckOnClick = true };
        var menu = new ContextMenuStrip();
        menu.Items.Add(ReleaseInfo.DisplayName, null, (_, _) => OpenObservatory("Áttekintés"));
        menu.Items.AddRange([_weeklyDetails, _fiveDetails, new ToolStripSeparator()]);
        foreach (var page in new[] { "Előzmények", "Modellek", "Projektek", "Beszélgetések", "Gépek", "Ajándékok", "Beállítások" })
            menu.Items.Add(page, null, (_, _) => OpenObservatory(page));
        menu.Items.Add("Szinkronizálás most", null, async (_, _) => { if (SyncRequested is not null) await SyncRequested(); });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Refresh now", null, async (_, _) => { if (RefreshRequested is not null) await RefreshRequested(); }); menu.Items.Add(_autoStart);
        menu.Items.Add("Open status/details", null, (_, _) => ShowDetails());
        menu.Items.Add("Windows tálcaikon-beállítások…", null, (_, _) =>
            Process.Start(new ProcessStartInfo("ms-settings:taskbar") { UseShellExecute = true })?.Dispose());
        menu.Items.Add("OpenAI Dots Híd…", null, (_, _) => SharingRequested?.Invoke()); menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Open logs", null, (_, _) => { Directory.CreateDirectory(AppPaths.Logs); Process.Start(new ProcessStartInfo("explorer.exe", AppPaths.Logs) { UseShellExecute = true }); }); menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => ExitRequested?.Invoke());
        _notifyIcon = new NotifyIcon { ContextMenuStrip = menu, Text = ReleaseInfo.DisplayName };
        _notifyIcon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) OpenObservatory("Áttekintés"); };
        _statusForm = new StatusForm();
        Render(initialRegistration: true);
        _notifyIcon.Visible = showIcon;
    }
    public void Update(QuotaSelection selection) { _selection = selection; _state = selection.Weekly is null ? "Weekly quota unavailable" : "Connected"; _lastSuccessful = DateTimeOffset.Now; Render(); }
    public void SetState(string state) { _state = state; if (!state.Equals("Connected", StringComparison.OrdinalIgnoreCase)) _selection = null; Render(); }
    private void Render(bool initialRegistration = false)
    {
        var stale = _lastSuccessful is { } last && DateTimeOffset.Now - last > TimeSpan.FromMinutes(5);
        var remaining = _selection?.WeeklyRemaining; var category = _state.Contains("not found", StringComparison.OrdinalIgnoreCase) ? "missing" : _state.Contains("auth", StringComparison.OrdinalIgnoreCase) ? "auth" : "";
        var five = _selection?.FiveHoursRemaining;
        var iconState = (remaining, category, stale);
        if (_iconState != iconState)
        {
            var replacement = DynamicTrayIconRenderer.Create(remaining, category, stale);
            var old = _icon; _icon = replacement; _notifyIcon.Icon = replacement; old?.Dispose();
            _iconState = iconState;
        }
        var weeklyReset = _selection?.Weekly?.ResetsAt is { } weekUnix ? LocalTime(weekUnix) : (DateTimeOffset?)null;
        var fiveReset = _selection?.FiveHours?.ResetsAt is { } fiveUnix ? LocalTime(fiveUnix) : (DateTimeOffset?)null;
        static string Details(string name, int? value, DateTimeOffset? reset) =>
            $"{name} · {(value is int p ? $"{p}%" : "—")} · Reset {reset?.ToString("yyyy-MM-dd HH:mm") ?? "—"}";
        _weeklyDetails.Text = Details("Heti", remaining, weeklyReset);
        _fiveDetails.Text = Details("5 órás", five, fiveReset);
        if (!initialRegistration)
        {
            _notifyIcon.Text = TrayText.QuotaTooltip(remaining, five, weeklyReset, fiveReset, stale, _state);
        }
        var manual = stale ? ManualResetQuota.Unavailable : ManualResetQuota.FromCount(
            _selection?.ManualResetCount, _selection?.ManualResetCredits);
        _statusForm.UpdateStatus(remaining, five, weeklyReset, fiveReset,
            manual, _state, _lastSuccessful, stale);
    }
    private void ShowDetails()
    {
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;
        _statusForm.Location = new Point(area.Right - _statusForm.Width - 12, area.Bottom - _statusForm.Height - 12);
        _statusForm.Show(); _statusForm.Activate();
    }
    private void OpenObservatory(string page)
    {
        if (ObservatoryRequested is not null) ObservatoryRequested(page);
        else ShowDetails();
    }
    public void Notify(string title, string message) => _notifyIcon.ShowBalloonTip(5000, title, message, ToolTipIcon.Info);
    internal static DateTimeOffset LocalTime(long unixSeconds) => DateTimeOffset.FromUnixTimeSeconds(unixSeconds).ToLocalTime();
    public void Dispose() { _notifyIcon.Visible = false; _notifyIcon.Dispose(); _icon?.Dispose(); _statusForm.Dispose(); }
}

internal sealed class StatusForm : Form
{
    private readonly Label _weekly = Label("WEEKLY", 18, 18, 300, 22, 10, FontStyle.Bold, Color.FromArgb(130, 210, 255));
    private readonly Label _weeklyValue = Label("?", 18, 42, 300, 58, 36, FontStyle.Bold, Color.White);
    private readonly ProgressBar _weeklyBar = new() { Left = 18, Top = 108, Width = 300, Height = 12, Style = ProgressBarStyle.Continuous };
    private readonly Label _reset = Label("Reset: unavailable", 18, 130, 300, 22, 10, FontStyle.Regular, Color.Gainsboro);
    private readonly Label _five = Label("5 HOURS: unavailable", 18, 170, 300, 25, 12, FontStyle.Bold, Color.Gainsboro);
    private readonly Label _fiveReset = Label("", 18, 195, 300, 22, 10, FontStyle.Regular, Color.Gainsboro);
    private readonly Label _manual = Label("Ajándék visszaállítások: nincs adat", 18, 222, 300, 24, 10, FontStyle.Regular, Color.Gainsboro);
    private readonly ListBox _expirations = new()
    {
        Left = 18, Top = 248, Width = 300, Height = 83, IntegralHeight = false,
        BackColor = Color.FromArgb(24, 40, 67), ForeColor = Color.Gainsboro, BorderStyle = BorderStyle.None,
        AccessibleName = "Ajándék visszaállítások lejáratai"
    };
    private readonly Label _connection = Label("● Connecting…", 18, 345, 300, 22, 10, FontStyle.Regular, Color.Gainsboro);
    public StatusForm()
    {
        Text = ReleaseInfo.DisplayName; FormBorderStyle = FormBorderStyle.FixedToolWindow; ShowInTaskbar = false; StartPosition = FormStartPosition.Manual; Size = new Size(352, 410); BackColor = Color.FromArgb(18, 30, 52); ForeColor = Color.White;
        Controls.AddRange([Label($"Codex Observatory v{ReleaseInfo.Version}", 18, 0, 300, 22, 10, FontStyle.Bold, Color.White), _weekly, _weeklyValue, _weeklyBar, _reset, _five, _fiveReset, _manual, _expirations, _connection]);
        Deactivate += (_, _) => Hide();
    }
    public void UpdateStatus(int? weekly, int? five, DateTimeOffset? reset, DateTimeOffset? fiveReset, ManualResetQuota manual, string state, DateTimeOffset? updated, bool stale)
    {
        if (InvokeRequired) { BeginInvoke(() => UpdateStatus(weekly, five, reset, fiveReset, manual, state, updated, stale)); return; }
        _weeklyValue.Text = weekly is null ? "Weekly quota unavailable" : $"{weekly}% remaining"; _weeklyValue.Font = new Font("Segoe UI", weekly is null ? 16 : 30, FontStyle.Bold); _weeklyBar.Value = weekly ?? 0;
        _reset.Text = $"Heti reset: {reset?.ToString("yyyy-MM-dd HH:mm") ?? "—"}";
        _five.Text = five is null ? "5 HOURS: unavailable" : $"5 HOURS: {five}% remaining";
        _fiveReset.Text = $"5 órás reset: {fiveReset?.ToString("yyyy-MM-dd HH:mm") ?? "—"}";
        UpdateManualResets(manual);
        _connection.Text = $"● {state}" + (stale && updated is not null ? $" (stale, last: {updated.Value:HH:mm})" : ""); _connection.ForeColor = weekly is null ? Color.Orange : Color.FromArgb(63, 220, 150);
    }

    private void UpdateManualResets(ManualResetQuota manual)
    {
        _manual.Text = manual.RemainingCount is { } count
            ? $"Ajándék visszaállítások: {count} db" : "Ajándék visszaállítások: nincs adat";

        var lines = new List<string>();
        if (manual.Credits is { } credits)
        {
            foreach (var credit in credits)
            {
                var expiry = QuotaSnapshot.ParseUtc(credit.ExpiresAtUtc)?.ToLocalTime();
                var text = expiry is { } time ? $"Lejárat: {time:yyyy-MM-dd HH:mm:ss zzz}" :
                    credit.ExpiryStatus == "no_expiry" ? "Nincs lejárat" : "Lejárat: nincs adat";
                lines.Add(text);
            }
        }
        var missing = manual.RemainingCount - (manual.Credits?.Count ?? 0);
        if (missing > 0) lines.Add($"{missing} ajándékhoz nincs részletes adat.");
        if (_expirations.Items.Cast<string>().SequenceEqual(lines)) return;

        var top = _expirations.TopIndex;
        _expirations.BeginUpdate();
        try
        {
            _expirations.Items.Clear();
            _expirations.Items.AddRange(lines.ToArray());
            if (lines.Count > 0) _expirations.TopIndex = Math.Clamp(top, 0, lines.Count - 1);
        }
        finally { _expirations.EndUpdate(); }
    }
    private static Label Label(string text, int left, int top, int width, int height, float size, FontStyle style, Color color) => new() { Text = text, Left = left, Top = top, Width = width, Height = height, Font = new Font("Segoe UI", size, style), ForeColor = color, BackColor = Color.Transparent };
}
