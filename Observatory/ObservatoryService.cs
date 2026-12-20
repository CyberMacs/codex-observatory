using OpenAIWorkTank.Bridge;
using OpenAIWorkTank.Codex;

namespace OpenAIWorkTank.Observatory;

public sealed class ObservatoryService : IDisposable
{
    public static readonly (string Id, string Label)[] AlertKinds =
    [
        ("weekly", "Heti küszöbök (30%, 20%, 10%)"), ("five", "5 órás tartalék"), ("forecast", "Várható kimerülés"),
        ("gift", "Új ajándék"), ("expiry", "Lejárat (48, 24, 2 és 1 óra)"),
        ("weekly-reset", "Heti reset (1 óra)"), ("native", "Codex-hitelesítés"),
        ("collector", "Tartós helyi gyűjtési hiba"), ("drive", "Tartós megosztási hiba")
    ];
    private readonly TelemetryRepository store;
    private readonly SessionReader sessions;
    private readonly FolderSync drive;
    private readonly LocalBridge bridge;
    private readonly NativeUsageProvider native;
    private readonly CodexAppServerClient client;
    private readonly CancellationTokenSource stop = new();
    private readonly SemaphoreSlim localGate = new(1, 1);
    private readonly SemaphoreSlim nativeGate = new(1, 1);
    private readonly SemaphoreSlim syncGate = new(1, 1);
    private readonly object settingsGate = new();
    private readonly object noticeGate = new();
    private readonly string configPath;
    private Preferences preferences;
    private ObservatoryWindow? window;
    private bool disposed;

    public ObservatoryService(string directory, LocalBridge bridge, CodexAppServerClient client) :
        this(directory, bridge, client, true) { }

    internal ObservatoryService(string directory, LocalBridge bridge, CodexAppServerClient client, bool startWorkers)
    {
        this.bridge = bridge;
        this.client = client;
        configPath = Path.Combine(directory, "config.json");
        store = new TelemetryRepository(Path.Combine(directory, "observatory.sqlite"));
        sessions = new SessionReader(store);
        drive = new FolderSync(store);
        native = new NativeUsageProvider(store, client, sessions);
        var nodeId = Guid.NewGuid().ToString("D");
        preferences = store.Get<Preferences>("settings", "preferences") ??
            new Preferences(new Node(nodeId, "Node-" + nodeId[..8], "Local"));
        Save(preferences);
        client.FreshMeasurement += OnMeasurement;
        if (bridge.ReadMeasurement() is { } cached && cached.IsValidMeasurement() && Wire.Utc(cached.MeasuredAtUtc) is not null)
        {
            var sample = Observation.From(cached with { Status = "cached" }, preferences.Node, preferences.QuotaScopeId, "local_cache");
            store.Commit(Cell.Of("quota_snapshots", sample.EventId, sample.MeasuredAtUtc, sample));
        }
        if (startWorkers)
        {
            _ = Loop(async () => await ImportLocalAsync(false), () => Settings.SessionPollSeconds);
            _ = Loop(async () => await CollectNativeAsync(false), () => 60);
            _ = Loop(async () => await SyncAsync(), () => Settings.SharedSyncSeconds);
        }
    }

    public static string? ConfiguredExecutable(string directory)
    {
        try
        {
            var path = Path.Combine(directory, "config.json");
            return File.Exists(path) ? System.Text.Json.JsonSerializer.Deserialize<Preferences>(File.ReadAllText(path), Wire.Json)
                ?.CodexExecutable : null;
        }
        catch (Exception error) when (error is IOException or System.Text.Json.JsonException or UnauthorizedAccessException) { return null; }
    }

    public Preferences Settings { get { lock (settingsGate) return preferences; } }
    public event Action<string, string>? Alert;

    public void Save(Preferences settings)
    {
        lock (settingsGate)
        {
            var payload = Wire.Encode(settings);
            var temp = configPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try { File.WriteAllText(temp, payload); File.Move(temp, configPath, true); }
            finally { File.Delete(temp); }
            store.Commit(Cell.Of("settings", "preferences", Now(), settings, true));
            preferences = settings;
        }
    }

    public void ConfirmScope(string scope)
    {
        var observed = store.Get<Diagnostic>("settings", "pending-account")?.Detail;
        if (string.IsNullOrWhiteSpace(scope)) throw new ArgumentException("A kvótakör megadása kötelező.");
        if (Settings.ScopePaused && (observed is null || scope == Settings.QuotaScopeId))
            throw new InvalidOperationException("Fiókváltás után adj meg új kvótakör-azonosítót.");
        Save(Settings with { QuotaScopeId = scope, AccountBinding = observed ?? Settings.AccountBinding, ScopePaused = false });
    }

    public void Open(string page = "Áttekintés")
    {
        if (window is null || window.IsDisposed) window = new ObservatoryWindow(this);
        window.OpenPage(page);
        window.Show();
        if (window.WindowState == FormWindowState.Minimized) window.WindowState = FormWindowState.Normal;
        window.Activate();
    }

    public void MapProject(string localPath, string id, string name)
    {
        if (!Path.IsPathFullyQualified(localPath) || string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Teljes helyi mappa, azonosító és név szükséges.");
        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(localPath));
        store.Commit(Cell.Of("project_aliases", Wire.Id(normalized.ToUpperInvariant()), Now(),
            new SessionReader.ProjectAlias(normalized, new Project(id, name)), true));
    }

    private void OnMeasurement(QuotaSnapshot value, string? account)
    {
        _ = Task.Run(() =>
        {
            try
            {
                if (stop.IsCancellationRequested) return;
                var settings = Settings;
                if (account is { Length: > 0 })
                {
                    var binding = Wire.Id("observatory-account", account);
                    if (settings.AccountBinding is null)
                    {
                        settings = settings with { AccountBinding = binding };
                        Save(settings);
                    }
                    else if (settings.AccountBinding != binding)
                    {
                        store.Commit(Cell.Of("settings", "pending-account", Now(), new Diagnostic("Account", "PARTIAL", binding, Now()), true));
                        if (!settings.ScopePaused) Save(settings with { ScopePaused = true });
                        SetStatus("account", "Fiók", "PARTIAL", "Fiókváltás. Válassz új kvótakört a Beállításokban.");
                        return;
                    }
                }
                if (settings.ScopePaused) return;
                var sample = Observation.From(value, settings.Node, settings.QuotaScopeId);
                var previous = Analytics.MergeQuota(store.Read<Observation>("quota_snapshots",
                    Wire.Iso(sample.Time.AddDays(-8))), settings.QuotaScopeId).LastOrDefault(x => x.Time < sample.Time && x.Status == "fresh");
                var cells = new List<Cell> { Cell.Of("quota_snapshots", sample.EventId, sample.MeasuredAtUtc, sample) };
                if (previous is not null)
                {
                    foreach (var week in new[] { true, false })
                    {
                        var reset = previous.Reset(week);
                        var expected = reset is not null && reset <= sample.Time && reset > previous.Time && sample.Reset(week) > reset;
                        if (expected || sample.Remaining(week) > previous.Remaining(week))
                            cells.Add(GiftCell(settings, expected ? "NORMAL_RESET" : "UNEXPECTED_QUOTA_INCREASE",
                                sample.MeasuredAtUtc, expected ? Wire.Iso(reset!.Value) : null, null, week ? "weekly" : "five_hour",
                                previous.Remaining(week), sample.Remaining(week), null, expected ? "confirmed" : "unknown", "existing_quota_reader"));
                    }
                    if (sample.ManualResetsRemaining is > 0 && sample.ManualResetsRemaining > (previous.ManualResetsRemaining ?? 0))
                        cells.Add(GiftCell(settings, "GIFT_AVAILABLE", sample.MeasuredAtUtc, null, null, "unknown",
                            null, null, sample.ManualResetsRemaining, "confirmed", "existing_quota_reader"));
                }
                store.Commit(cells);
                if (settings.Alerts) Notify(previous, sample, settings);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ObjectDisposedException) { }
        });
    }

    private void Notify(Observation? prev, Observation current, Preferences settings)
    {
        foreach (var threshold in new[] { 30, 20, 10 })
            if (prev?.WeeklyRemainingPercent >= threshold && current.WeeklyRemainingPercent < threshold)
                Once($"weekly/{current.WeeklyResetsAtUtc}/{threshold}", $"Heti kvóta {threshold}% alatt");
        var reserve = settings.FiveHourReservePercent;
        if (prev?.FiveHourRemainingPercent >= reserve && current.FiveHourRemainingPercent < reserve)
            Once($"five/{current.FiveHourResetsAtUtc}/{reserve}", "Az 5 órás kvóta átlépte a tartalékhatárt");
        if (current.ManualResetsRemaining > (prev?.ManualResetsRemaining ?? 0))
            Once("gift/" + Wire.Id(current.ManualResetsRemaining, current.ManualResetCredits), "Ajándék reset áll rendelkezésre");
        foreach (var weekly in new[] { true, false })
        {
            if (current.Remaining(weekly) is not int remaining || current.Reset(weekly) is not { } reset || reset <= current.Time) continue;
            var history = Analytics.MergeQuota(store.Read<Observation>("quota_snapshots", Wire.Iso(current.Time.AddHours(-24))),
                settings.QuotaScopeId);
            var observed = Analytics.ObservedRate(history, weekly, current.Time);
            if (observed.Rate is > 0 && remaining / observed.Rate.Value < (reset-current.Time).TotalHours)
                Once($"forecast/{weekly}/{reset:O}", "A mért ütemmel a kvóta a következő reset előtt elfogyhat.");
        }
        foreach (var notice in DeadlineNotices(current, prev, DateTimeOffset.UtcNow))
            Once(notice.Key, notice.Message);
    }

    internal static IEnumerable<(string Key, string Message)> DeadlineNotices(Observation current, Observation? previous, DateTimeOffset now)
    {
        if (current.Status != "fresh" || current.Time < now.AddMinutes(-5)) yield break;
        if (current.Reset(true) is { } reset && reset > now && reset <= now.AddHours(1))
            yield return ($"weekly-reset/{current.QuotaScopeId}/{Wire.Iso(reset)}",
                $"Heti kvótareset egy órán belül · {Wire.Local(reset):HH:mm}");
        if (current.ManualResetsRemaining is not > 0) yield break;
        var expiries = (current.ManualResetCredits ?? []).Where(item => item.ExpiryStatus == "known")
            .Select(item => Wire.Utc(item.ExpiresAtUtc)).OfType<DateTimeOffset>().Where(expiry => expiry > now);
        foreach (var group in expiries.GroupBy(expiry => expiry))
        {
            var expiry = group.Key;
            var hour = new[] { 1, 2, 24, 48 }.FirstOrDefault(limit => expiry <= now.AddHours(limit));
            if (hour == 0 || hour > 1 && previous is not null && expiry <= previous.Time.AddHours(hour)) continue;
            var key = hour == 1 ? $"expiry/{current.QuotaScopeId}/{Wire.Iso(expiry)}/1" : $"expiry/{Wire.Iso(expiry)}/{hour}";
            yield return (key, $"{group.Count()} ajándék {hour} órán belül lejár · {Wire.Local(expiry):HH:mm}");
        }
    }

    private void Once(string key, string message)
    {
        var preference = Settings;
        if (!preference.Alerts || (preference.DisabledAlerts ?? []).Contains(key.Split('/')[0])) return;
        var id = "notice/" + key;
        lock (noticeGate)
        {
            if (store.Get<Diagnostic>("settings", id) is not null) return;
            store.Commit(Cell.Of("settings", id, Now(), new Diagnostic("Alert", "sent", message, Now())));
        }
        Alert?.Invoke("Codex Observatory", message);
    }

    private static Cell GiftCell(Preferences settings, string type, string observed, string? scheduled, string? expiry,
        string window, double? before, double? after, long? credits, string status, string source,
        string? planId = null, string? previous = null)
    {
        var id = Wire.Id(settings.QuotaScopeId, settings.Node.NodeId, type, scheduled ?? observed, window, planId, previous, status, observed);
        return Cell.Of("gift_events", id, observed, new GiftEvent(id, settings.QuotaScopeId, type, settings.Node.NodeId,
            observed, scheduled, expiry, window, before, after, credits, status, source, planId, previous));
    }

    public void PlanGift(DateTimeOffset when, bool weekly, double? assumed, bool arrival, string? plan = null, string? previous = null, bool cancel = false)
    {
        if (assumed is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(assumed));
        var settings = Settings;
        store.Commit(GiftCell(settings, arrival ? "GIFT_EXPECTED" : "GIFT_PLANNED", Now(), Wire.Iso(when), null,
            weekly ? "weekly" : "five_hour", null, assumed, null, cancel ? "cancelled" : "planned", "user",
            plan ?? Guid.NewGuid().ToString("D"), previous));
    }

    private async Task Loop(Func<Task> operation, Func<int> seconds)
    {
        try
        {
            await Task.Delay(1500, stop.Token);
            while (!stop.IsCancellationRequested)
            {
                await operation();
                await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(seconds(), 15, 3600)), stop.Token);
            }
        }
        catch (OperationCanceledException) { }
    }

    public async Task ImportLocalAsync(bool historical)
    {
        if (!Settings.LocalSessionReaderEnabled || disposed || !await localGate.WaitAsync(0)) return;
        try
        {
            var count = await Task.Run(() => sessions.Import(Settings, historical, stop.Token));
            SetStatus("session", "Helyi JSONL", "SUPPORTED", $"Feldolgozott használati esemény: {count}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException or ObjectDisposedException)
        {
            if (!disposed)
            {
                SetStatus("session", "Helyi JSONL", "PARTIAL", "Az import nem fejeződött be.");
                if (store.Get<Diagnostic>("diagnostics", "session")?.Consecutive >= 3)
                    Once("collector/" + DateTimeOffset.UtcNow.ToString("yyyy-MM-dd"), "A helyi gyűjtés többször meghiúsult.");
            }
        }
        finally { localGate.Release(); }
    }

    public async Task CollectNativeAsync(bool historical)
    {
        if (disposed || !await nativeGate.WaitAsync(0)) return;
        try
        {
            await Task.Run(() => native.CollectAsync(Settings, historical, stop.Token));
            if (!disposed && store.Get<Diagnostic>("diagnostics", "native")?.Status == "AUTH_REQUIRED")
                Once("native/" + (Settings.AccountBinding ?? "unknown"), "A Codex bejelentkezése szükséges.");
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException or System.ComponentModel.Win32Exception)
        { if (!disposed) SetStatus("native", "Codex App Server", "UNAVAILABLE", "A natív szolgáltató nem elérhető."); }
        finally { nativeGate.Release(); }
    }

    public async Task SyncAsync()
    {
        if (disposed || !await syncGate.WaitAsync(0)) return;
        try
        {
            await Task.Run(async () =>
            {
                var settings = Settings;
                await drive.RunAsync(settings, native.Version, stop.Token);
                if (store.Get<Diagnostic>("diagnostics", "drive") is { Consecutive: >= 3, Status: "TRANSIENT_ERROR" or "AUTH_REQUIRED" })
                    Once("drive/" + DateTimeOffset.UtcNow.ToString("yyyy-MM-dd"), "A közös mappa többször nem volt elérhető.");
            });
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException or System.Text.Json.JsonException)
        { if (!disposed) SetStatus("drive", "Dots Bridge", "PARTIAL", "A helyi adatok megmaradtak."); }
        finally { syncGate.Release(); }
    }

    public DashboardData Read()
    {
        var preferences = Settings;
        var scope = preferences.QuotaScopeId;
        var titles = store.Read<NativeThread>("native_thread_metadata").Where(x => x.QuotaScopeId == scope && x.Title is not null)
            .ToDictionary(x => x.ThreadId, x => x.Title!, StringComparer.Ordinal);
        foreach (var pair in sessions.ThreadTitles(preferences)) titles[pair.Key] = pair.Value;
        return new DashboardData(preferences,
            Analytics.MergeQuota(store.Read<Observation>("quota_snapshots"), scope),
            Analytics.LatestThreads(store.Read<NativeUsage>("native_usage_snapshots").Where(x => x.QuotaScopeId == scope)),
            Analytics.MergeEvents(store.Read<UsageEvent>("local_usage_events").Where(x => x.QuotaScopeId == scope)
                .OrderByDescending(x => x.ObserverNodeId == preferences.Node.NodeId)),
            store.Read<DailyUsage>("native_account_daily").Where(x => x.QuotaScopeId == scope)
                .GroupBy(x => x.StartDate).Select(g => g.MaxBy(x => x.ObservedAtUtc)!).ToArray(),
            store.Read<Project>("project_registry"), store.Read<LatestDocument>("machine_registry").Where(x => x.QuotaScopeId == scope).ToArray(),
            store.Read<GiftEvent>("gift_events").Where(x => x.QuotaScopeId == scope).ToArray(), store.Read<Diagnostic>("diagnostics"),
            store.Read<UploadJob>("sync_outbox").Length, store.Get<AccountSummary>("settings", "account-summary/" + scope),
            titles);
    }

    private void SetStatus(string key, string provider, string status, string message)
    {
        var old = store.Get<Diagnostic>("diagnostics", key);
        store.Commit(Cell.Of("diagnostics", key, Now(), new Diagnostic(provider, status, message, Now(),
            old?.Status == status ? Math.Min(1000, old.Consecutive + 1) : 1), true));
    }

    private static string Now() => Wire.Iso(DateTimeOffset.UtcNow);
    public void Dispose()
    {
        disposed = true;
        stop.Cancel();
        client.FreshMeasurement -= OnMeasurement;
        window?.Dispose();
        store.Dispose();
    }
}

public sealed record DashboardData(Preferences Settings, Observation[] Quota, NativeUsage[] Native,
    UsageEvent[] Local, DailyUsage[] Daily, Project[] Projects, LatestDocument[] Nodes, GiftEvent[] Gifts,
    Diagnostic[] Diagnostics, int Pending, AccountSummary? Account = null, IReadOnlyDictionary<string, string>? Titles = null)
{
    public Observation? Current => Quota.LastOrDefault();
    public GiftEvent[] Plans => Gifts.Where(g => g.PlanId is not null)
        .GroupBy(g => g.PlanId).SelectMany(g => g.Where(candidate => g.All(other => other.PreviousRevision != candidate.EventId)))
        .Where(g => g.Status != "cancelled").ToArray();
    public string ProjectName(string? id) => Projects.FirstOrDefault(x => x.ProjectId == id)?.ProjectName ?? id ?? "Nincs hozzárendelve";
}
