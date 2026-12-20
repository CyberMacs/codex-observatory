using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace OpenAIWorkTank.Observatory;

public sealed record MonthDocument(string SchemaVersion, string DocumentType, string NodeId, string NodeName,
    string QuotaScopeId, string PeriodUtc, int Revision, string GeneratedAtUtc, Observation[] QuotaSamples,
    NativeUsage[] NativeUsageSnapshots, DailyUsage[] NativeAccountDaily, UsageEvent[] LocalUsageEvents,
    GiftEvent[] GiftEvents, Project[] Projects, string? AccountBinding = null);
public sealed record LatestDocument(string SchemaVersion, string DocumentType, string NodeId, string NodeName,
    string QuotaScopeId, string GeneratedAtUtc, string? LastMeasurementAtUtc, string? LastNativeUsageReadAtUtc,
    string? LastSuccessfulSyncAtUtc, string CollectorVersion, string? CodexVersion, Observation? QuotaSnapshot,
    Diagnostic[] NativeCapabilities, GiftEvent[] GiftEvents, Project[] Projects, int PendingUploadCount,
    Dictionary<string, string> DataQuality, string? AccountBinding = null);
public sealed record RemoteFile(string Id, string Name, string? Checksum);
public sealed record UploadJob(string Name, string Payload, string Fingerprint, int Failures = 0, string? RetryAtUtc = null);
public sealed record SyncCheckpoint(string Id, string? Checksum, string? Fingerprint, int Revision = 0);

public sealed class FolderSync(TelemetryRepository store)
{
    private static readonly JsonSerializerOptions StrictJson = new(Wire.Json)
        { UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow };
    private static readonly Regex Names = new(@"\ACodex-Observatory-([0-9a-fA-F-]{36})-(Latest|[0-9]{4}-(0[1-9]|1[0-2]))\.json\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex Month = new(@"\A[0-9]{4}-(0[1-9]|1[0-2])\z", RegexOptions.CultureInvariant);
    private const int MaxBytes = 32 * 1024 * 1024;

    public Task RunAsync(Preferences settings, string? codexVersion, CancellationToken token)
    {
        if (!settings.TelemetrySyncEnabled)
        {
            Status("DISABLED", "A megosztás kikapcsolva.");
            return Task.CompletedTask;
        }
        if (settings.ScopePaused || settings.AccountBinding is not { Length: 64 } binding ||
            !binding.All(Uri.IsHexDigit) || !Guid.TryParseExact(settings.Node.NodeId, "D", out _) ||
            string.IsNullOrWhiteSpace(settings.SharedFolder) || !Path.IsPathFullyQualified(settings.SharedFolder))
        {
            Status("PARTIAL", "Közös mappa és ellenőrzött Codex-fiók szükséges.");
            return Task.CompletedTask;
        }

        try
        {
            if (!Directory.Exists(settings.SharedFolder)) throw new DirectoryNotFoundException();
            var folder = Path.Combine(settings.SharedFolder, "CodexObservatory", binding);
            Directory.CreateDirectory(folder);
            var prefix = $"Codex-Observatory-{settings.Node.NodeId}-";
            var blocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in Directory.EnumerateFiles(folder, "Codex-Observatory-*.json").Take(2000))
            {
                token.ThrowIfCancellationRequested();
                var name = Path.GetFileName(path);
                if (!Names.IsMatch(name)) continue;
                try
                {
                    var data = ReadBounded(path);
                    var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data));
                    var old = store.Get<SyncCheckpoint>("sync_state", CheckpointKey(settings, name));
                    if (old?.Checksum == hash) continue;
                    var revision = Import(new RemoteFile(name, name, hash), data, settings);
                    store.Commit(Cell.Of("sync_state", CheckpointKey(settings, name), Now(),
                        new SyncCheckpoint(name, hash, null, revision), true));
                }
                catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException)
                { blocked.Add(name); }
            }
            Queue(settings, codexVersion);
            foreach (var job in store.Read<UploadJob>("sync_outbox"))
            {
                token.ThrowIfCancellationRequested();
                if (!job.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || blocked.Contains(job.Name)) continue;
                using (var document = JsonDocument.Parse(job.Payload))
                {
                    if (document.RootElement.Str("account_binding") != settings.AccountBinding ||
                        document.RootElement.Str("quota_scope_id") != settings.QuotaScopeId ||
                        document.RootElement.Str("node_id") != settings.Node.NodeId)
                    { store.Remove("sync_outbox", job.Name); continue; }
                    if (!settings.ShareUsageDetails && (document.RootElement.Rows("native_usage_snapshots").Any() ||
                        document.RootElement.Rows("native_account_daily").Any() || document.RootElement.Rows("local_usage_events").Any()))
                    { store.Remove("sync_outbox", job.Name); continue; }
                }
                var path = Path.Combine(folder, job.Name);
                if (File.Exists(path))
                {
                    var existing = ReadBounded(path);
                    var expected = store.Get<SyncCheckpoint>("sync_state", CheckpointKey(settings, job.Name));
                    var actualHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(existing));
                    if (expected?.Checksum != actualHash)
                    { blocked.Add(job.Name); continue; }
                    Import(new RemoteFile(job.Name, job.Name, actualHash), existing, settings);
                }
                var bytes = Encoding.UTF8.GetBytes(job.Payload);
                if (bytes.Length > MaxBytes) { blocked.Add(job.Name); continue; }
                var temporary = Path.Combine(folder, "." + Guid.NewGuid().ToString("N") + ".tmp");
                try
                {
                    File.WriteAllBytes(temporary, bytes);
                    File.Move(temporary, path, true);
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
                if (!ReadBounded(path).AsSpan().SequenceEqual(bytes)) throw new IOException("Readback failed.");
                var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
                store.Commit(Cell.Of("sync_state", CheckpointKey(settings, job.Name), Now(), new SyncCheckpoint(job.Name, hash,
                    job.Fingerprint, job.Name.EndsWith("-Latest.json", StringComparison.Ordinal) ? 0 : Decode<MonthDocument>(bytes).Revision), true));
                store.Remove("sync_outbox", job.Name);
            }
            Status(blocked.Count == 0 ? "SUPPORTED" : "PARTIAL", blocked.Count == 0 ?
                "A helyi szinkronmappába írt adatok visszaolvasva." : $"Hibás vagy ütköző fájlok: {blocked.Count}.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        { Status("TRANSIENT_ERROR", "A közös mappa nem elérhető; a helyi adatok megmaradtak."); }
        return Task.CompletedTask;
    }

    private static byte[] ReadBounded(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (stream.Length > MaxBytes) throw new InvalidDataException("Shared file too large.");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    public void Queue(Preferences settings, string? codexVersion)
    {
        var own = settings.Node.NodeId;
        var scope = settings.QuotaScopeId;
        var quota = store.Read<Observation>("quota_snapshots").Where(x => x.ObserverNodeId == own && x.QuotaScopeId == scope &&
            x.Source == "existing_quota_reader").ToArray();
        var usage = (settings.ShareUsageDetails ? store.Read<NativeUsage>("native_usage_snapshots").Where(x => x.ObserverNodeId == own && x.QuotaScopeId == scope).ToArray() : []);
        var daily = (settings.ShareUsageDetails ? store.Read<DailyUsage>("native_account_daily").Where(x => x.ObserverNodeId == own && x.QuotaScopeId == scope).ToArray() : []);
        var local = settings.ShareUsageDetails ? Analytics.MergeEvents(store.Read<UsageEvent>("local_usage_events").Where(x => x.ObserverNodeId == own && x.QuotaScopeId == scope)) : [];
        var gifts = store.Read<GiftEvent>("gift_events").Where(x => x.ObserverNodeId == own && x.QuotaScopeId == scope).ToArray();
        var projects = store.Read<Project>("project_registry");
        var day = DateTimeOffset.UtcNow.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture);
        var months = quota.Select(x => x.MeasuredAtUtc).Concat(usage.Select(x => x.ObservedAtUtc))
            .Concat(local.Select(x => x.TimestampUtc)).Concat(gifts.Select(x => x.ObservedAtUtc))
            .Concat(daily.Select(x => x.StartDate)).Where(x => x.Length >= 7).Select(x => x[..7]).Distinct().Order()
            .Where(x => Month.IsMatch(x));
        foreach (var period in months)
        {
            var name = $"Codex-Observatory-{settings.Node.NodeId}-{period}.json";
            var checkpoint = store.Get<SyncCheckpoint>("sync_state", CheckpointKey(settings, name));
            var monthQuota = quota.Where(x => InMonth(x.MeasuredAtUtc, period)).ToArray();
            var monthUsage = usage.Where(x => InMonth(x.ObservedAtUtc, period)).ToArray();
            var monthDaily = daily.Where(x => InMonth(x.StartDate, period)).ToArray();
            var monthLocal = local.Where(x => InMonth(x.TimestampUtc, period)).ToArray();
            var monthGifts = gifts.Where(x => InMonth(x.ObservedAtUtc, period)).ToArray();
            var ids = monthUsage.Select(x => x.ProjectId).Concat(monthLocal.Select(x => x.ProjectId)).ToHashSet();
            var usedProjects = projects.Where(x => ids.Contains(x.ProjectId)).ToArray();
            var document = new MonthDocument("2.0.0", "codex_observatory_month", own, settings.Node.NodeName,
                scope, period, (checkpoint?.Revision ?? 0) + 1, Now(), monthQuota, monthUsage,
                monthDaily, monthLocal, monthGifts, usedProjects, settings.AccountBinding);
            Enqueue(settings, name, Wire.Encode(document), Wire.Id(document with { GeneratedAtUtc = "", Revision = 0 }));
        }
        var latest = quota.LastOrDefault();
        var lastUsage = usage.LastOrDefault()?.ObservedAtUtc;
        var status = store.Read<Diagnostic>("diagnostics").Where(x => x.Provider == "Codex App Server").ToArray();
        var heartbeat = new LatestDocument("2.0.0", "codex_observatory_latest", own, settings.Node.NodeName, scope,
            Now(), latest?.MeasuredAtUtc, lastUsage, store.Get<Diagnostic>("diagnostics", "drive") is { Status: "SUPPORTED" } lastSync
                ? lastSync.ObservedAtUtc : null,
            OpenAIWorkTank.App.ReleaseInfo.Version, codexVersion, latest, status, gifts.TakeLast(100).ToArray(), [],
            store.Read<UploadJob>("sync_outbox").Length, new Dictionary<string, string> { ["origin"] = "verified_when_present" }, settings.AccountBinding);
        Enqueue(settings, $"Codex-Observatory-{settings.Node.NodeId}-Latest.json", Wire.Encode(heartbeat), Wire.Id(day, heartbeat));
    }

    private void Enqueue(Preferences settings, string name, string body, string fingerprint)
    {
        if (store.Get<SyncCheckpoint>("sync_state", CheckpointKey(settings, name))?.Fingerprint == fingerprint) return;
        var previous = store.Get<UploadJob>("sync_outbox", name);
        if (previous?.Fingerprint == fingerprint) return;
        store.Commit(Cell.Of("sync_outbox", name, Now(), new UploadJob(name, body, fingerprint,
            previous?.Failures ?? 0, previous?.RetryAtUtc), true));
    }

    public int Import(RemoteFile file, byte[] bytes, Preferences settings)
    {
        var match = Names.Match(file.Name);
        if (!match.Success) throw new InvalidDataException();
        var machine = match.Groups[1].Value;
        var period = match.Groups[2].Value;
        if (period == "Latest")
        {
            var latest = Decode<LatestDocument>(bytes);
            Verify(latest.SchemaVersion, latest.NodeName, latest.NodeId, latest.QuotaScopeId, machine, settings, latest.AccountBinding);
            if (latest.DocumentType != "codex_observatory_latest" || Wire.Utc(latest.GeneratedAtUtc) is null)
                throw new InvalidDataException();
            var current = store.Get<LatestDocument>("machine_registry", latest.NodeId);
            if (current is null || Wire.Utc(latest.GeneratedAtUtc) > Wire.Utc(current.GeneratedAtUtc))
                store.Commit(Cell.Of("machine_registry", latest.NodeId, latest.GeneratedAtUtc, latest, true));
            return 0;
        }
        var month = Decode<MonthDocument>(bytes);
        Verify(month.SchemaVersion, month.NodeName, month.NodeId, month.QuotaScopeId, machine, settings, month.AccountBinding);
        if (month.DocumentType != "codex_observatory_month" || month.PeriodUtc != period || month.Revision < 1 ||
            Wire.Utc(month.GeneratedAtUtc) is null ||
            month.QuotaSamples is null || month.NativeUsageSnapshots is null || month.NativeAccountDaily is null ||
            month.LocalUsageEvents is null || month.GiftEvents is null || month.Projects is null)
            throw new InvalidDataException();
        if (month.QuotaSamples.Any(x => x is null || x.ObserverNodeId != month.NodeId || x.QuotaScopeId != month.QuotaScopeId ||
                !InMonth(x.MeasuredAtUtc, period) || Wire.Utc(x.MeasuredAtUtc) is null || x.Status != "fresh" ||
                x.FiveHourRemainingPercent is < 0 or > 100 || x.WeeklyRemainingPercent is < 0 or > 100) ||
            month.NativeUsageSnapshots.Any(x => x is null || x.ObserverNodeId != month.NodeId || x.QuotaScopeId != month.QuotaScopeId ||
                !InMonth(x.ObservedAtUtc, period) || Wire.Utc(x.ObservedAtUtc) is null || x.Groups is null || x.Groups.Any(g => g is null)) ||
            month.LocalUsageEvents.Any(x => x is null || x.ObserverNodeId != month.NodeId || x.QuotaScopeId != month.QuotaScopeId ||
                !InMonth(x.TimestampUtc, period) || Wire.Utc(x.TimestampUtc) is null) ||
            month.GiftEvents.Any(x => x is null || x.ObserverNodeId != month.NodeId || x.QuotaScopeId != month.QuotaScopeId ||
                !InMonth(x.ObservedAtUtc, period) || Wire.Utc(x.ObservedAtUtc) is null) ||
            month.NativeAccountDaily.Any(x => x is null || !InMonth(x.StartDate, period) || x.Tokens < 0) ||
            month.Projects.Any(x => x is null || x.ProjectId is not { Length: > 0 and <= 128 }))
            throw new InvalidDataException();
        var rows = month.QuotaSamples.Select(x => Cell.Of("quota_snapshots", x.EventId, x.MeasuredAtUtc, x))
            .Concat(month.NativeUsageSnapshots.Select(x => Cell.Of("native_usage_snapshots", x.SnapshotId, x.ObservedAtUtc, x)))
            .Concat(month.LocalUsageEvents.Select(x => Cell.Of("local_usage_events",
                Wire.Id(x.EventId, x.ObserverNodeId), x.TimestampUtc, x)))
            .Concat(month.GiftEvents.Select(x => Cell.Of("gift_events", x.EventId, x.ObservedAtUtc, x)))
            .Concat(month.NativeAccountDaily.Select(x => Cell.Of("native_account_daily", Wire.Id(month.QuotaScopeId, x.StartDate, x.ObservedAtUtc), x.ObservedAtUtc,
                x with { ObserverNodeId = month.NodeId, QuotaScopeId = month.QuotaScopeId })))
            .Concat(month.Projects.Select(x => Cell.Of("project_registry", x.ProjectId + "/" + x.ComponentId, "0", x)));
        store.Commit(rows);
        return month.Revision;
    }

    private static void Verify(string version, string nodeName, string nodeId, string scope, string expectedId,
        Preferences local, string? accountBinding)
    {
        if (version != "2.0.0" || nodeName is not { Length: > 0 and <= 64 } ||
            !Guid.TryParseExact(nodeId, "D", out _) || !string.Equals(nodeId, expectedId, StringComparison.OrdinalIgnoreCase) ||
            scope != local.QuotaScopeId || accountBinding != local.AccountBinding)
            throw new InvalidDataException("Document identity or account scope mismatch.");
    }

    private static string CheckpointKey(Preferences settings, string name) =>
        "folder/" + Wire.Id(settings.SharedFolder, settings.AccountBinding, settings.QuotaScopeId, name);
    private static T Decode<T>(byte[] bytes) => JsonSerializer.Deserialize<T>(bytes, StrictJson) ?? throw new InvalidDataException();
    private static bool InMonth(string? date, string month) => date?.StartsWith(month, StringComparison.Ordinal) == true;
    private static string Now() => Wire.Iso(DateTimeOffset.UtcNow);
    private void Status(string status, string message)
    {
        var previous = store.Get<Diagnostic>("diagnostics", "drive");
        store.Commit(Cell.Of("diagnostics", "drive", Now(),
            new Diagnostic("Dots Bridge", status, message, Now(), previous?.Status == status
                ? Math.Min(1000, previous.Consecutive + 1) : 1), true));
    }
}
