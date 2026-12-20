using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using OpenAIWorkTank.Codex;

namespace OpenAIWorkTank.Observatory;

public sealed record NativeCapability(string CodexVersion, string Status, bool ThreadList, bool AccountUsage,
    bool ThreadUsage, string ObservedAtUtc);

public sealed class NativeUsageProvider(TelemetryRepository store, CodexAppServerClient client, SessionReader sessions)
{
    private string? version;
    private DateTimeOffset lastRequest = DateTimeOffset.MinValue;
    private DateTimeOffset nextDiscovery = DateTimeOffset.MinValue;
    private DateTimeOffset nextAccount = DateTimeOffset.MinValue;
    private readonly Dictionary<string, NativeThread> threads = new(StringComparer.Ordinal);
    private string? currentKey;
    public string? Version => version;

    public async Task CollectAsync(Preferences settings, bool historical, CancellationToken token)
    {
        if (!settings.NativeUsageEnabled || settings.ScopePaused) return;
        if (!client.IsConnected) { Report("UNAVAILABLE", "A Codex App Server jelenleg nem kapcsolódik."); return; }
        version ??= await ReadVersionAsync(token);
        var key = Wire.Id(version, settings.AccountBinding, settings.QuotaScopeId);
        if (key != currentKey)
        {
            currentKey = key;
            threads.Clear();
            nextDiscovery = nextAccount = DateTimeOffset.MinValue;
            foreach (var thread in store.Read<NativeThread>("native_thread_metadata").Where(x => x.QuotaScopeId == settings.QuotaScopeId))
                threads[thread.ThreadId] = thread;
        }

        var capability = store.Get<NativeCapability>("settings", "native-" + key);
        if (capability?.Status == "AUTH_REQUIRED" && !historical &&
            Wire.Utc(capability.ObservedAtUtc) > DateTimeOffset.UtcNow.AddMinutes(-5)) return;
        var haveList = capability?.ThreadList ?? true;
        var haveAccount = capability?.AccountUsage ?? true;
        var haveUsage = capability?.ThreadUsage ?? true;
        var haveThreadData = false;
        try
        {
            if (haveList && (historical || nextDiscovery <= DateTimeOffset.UtcNow))
            {
                try { await DiscoverAsync(settings, historical, token); }
                catch (CodexRpcException error) when (error.Code == -32601) { haveList = false; }
                nextDiscovery = DateTimeOffset.UtcNow.AddMinutes(5);
            }
            if (haveAccount && nextAccount <= DateTimeOffset.UtcNow)
            {
                try
                {
                    var reply = await Read("account/usage/read", null, token);
                    var now = Wire.Iso(DateTimeOffset.UtcNow);
                    var summary = reply.Field("summary");
                    if (summary.ValueKind == JsonValueKind.Object)
                        store.Commit(Cell.Of("settings", "account-summary/" + settings.QuotaScopeId, now,
                            new AccountSummary(summary.Int("lifetimeTokens"), summary.Int("peakDailyTokens"),
                                summary.Int("longestRunningTurnSec"), summary.Int("currentStreakDays"),
                                summary.Int("longestStreakDays"), now), true));
                    store.Commit(reply.Rows("dailyUsageBuckets").Select(x => (Date: x.Str("startDate"), Tokens: x.Int("tokens")))
                        .Where(x => x.Tokens is >= 0 && x.Date is not null)
                        .Select(x => Cell.Of("native_account_daily", Wire.Id(settings.QuotaScopeId, x.Date, now), now,
                            new DailyUsage(x.Date!, x.Tokens!.Value, now, settings.Node.NodeId, settings.QuotaScopeId))));
                }
                catch (CodexRpcException error) when (error.Code == -32601) { haveAccount = false; }
                nextAccount = DateTimeOffset.UtcNow.AddHours(1);
            }
            if (haveUsage)
            {
                var latest = Analytics.LatestThreads(store.Read<NativeUsage>("native_usage_snapshots")
                    .Where(x => x.QuotaScopeId == settings.QuotaScopeId)).ToDictionary(x => x.ThreadId);
                haveThreadData = latest.Count > 0;
                var due = threads.Values.OrderByDescending(x => x.UpdatedAtUtc).Where(thread =>
                {
                    var observed = latest.GetValueOrDefault(thread.ThreadId);
                    var active = Wire.Utc(thread.UpdatedAtUtc) > DateTimeOffset.UtcNow.AddDays(-1);
                    return observed is null || observed.ThreadUpdatedAtUtc != thread.UpdatedAtUtc ||
                        Wire.Utc(observed.ObservedAtUtc) < DateTimeOffset.UtcNow.AddMinutes(active ? -5 : -1440);
                }).Where(x => store.Get<Diagnostic>("sync_state", Wire.Id("thread", key, x.ThreadId, x.UpdatedAtUtc)) is null);
                foreach (var thread in due.Take(historical ? 100 : 2))
                {
                    try
                    {
                        var reply = await Read("account/usage/read", new { threadId = thread.ThreadId }, token);
                        var observed = Wire.Iso(DateTimeOffset.UtcNow);
                        if (Parse(reply, thread, settings, observed) is { } usage)
                        {
                            haveThreadData = true;
                            var records = usage.Groups.Select(group => Cell.Of("native_usage_groups",
                                    Wire.Id(usage.SnapshotId, group.ModelId, group.ReasoningEffort, group.Speed), observed, group))
                                .Prepend(Cell.Of("native_usage_snapshots", usage.SnapshotId, observed, usage));
                            store.Commit(records);
                        }
                        else
                        {
                            store.Commit(Cell.Of("sync_state", Wire.Id("thread", key, thread.ThreadId, thread.UpdatedAtUtc), observed,
                                new Diagnostic("Native thread", "UNAVAILABLE", "A szolgáltató nem adott felhasználási adatot.", observed)));
                        }
                    }
                    catch (CodexRpcException error) when (error.Code == -32601) { haveUsage = false; break; }
                    catch (CodexRpcException error) when (error.Code == -32602 || error.Code == 404)
                    {
                        var now = Wire.Iso(DateTimeOffset.UtcNow);
                        store.Commit(Cell.Of("sync_state", Wire.Id("thread", key, thread.ThreadId, thread.UpdatedAtUtc), now,
                            new Diagnostic("Native thread", "UNAVAILABLE", "A beszélgetéshez nincs elérhető használat.", now)));
                    }
                }
            }
            SaveCapability(key, haveList && haveAccount && haveUsage && haveThreadData ? "SUPPORTED" :
                haveList || haveAccount || haveUsage ? "PARTIAL" : "UNAVAILABLE", haveList, haveAccount, haveUsage);
        }
        catch (CodexRpcException error) when (error.Code is 401 or 403 or -32001)
        {
            SaveCapability(key, "AUTH_REQUIRED", haveList, haveAccount, haveUsage);
        }
        catch (Exception error) when (error is IOException or TimeoutException or CodexRpcException)
        {
            Report("TRANSIENT_ERROR", "A Codex olvasás ebben a ciklusban nem sikerült.");
        }
    }

    private async Task DiscoverAsync(Preferences settings, bool historical, CancellationToken token)
    {
        var cap = historical ? 1000 : 100;
        var found = 0;
        string? cursor = null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        do
        {
            var result = await Read("thread/list", cursor is null ? new { limit = 50 } :
                (object)new { limit = 50, cursor }, token);
            foreach (var row in result.Rows("data"))
            {
                if (row.Str("id") is not { } id) continue;
                var date = row.Int("updatedAt");
                var updated = date is >= 0 and <= 253402300799 ? DateTimeOffset.FromUnixTimeSeconds(date.Value) : DateTimeOffset.MinValue;
                if (!historical && updated < DateTimeOffset.UtcNow.AddDays(-30)) continue;
                var project = row.Str("cwd") is { } cwd ? sessions.Resolve(cwd, settings) : null;
                var title = ReadThreadTitle(row);
                var metadata = new NativeThread(id, Wire.Iso(updated), project?.ProjectId, project?.ComponentId, settings.QuotaScopeId, title);
                threads[id] = metadata;
                var cells = new List<Cell> { Cell.Of("native_thread_metadata", Wire.Id(settings.QuotaScopeId, id),
                    metadata.UpdatedAtUtc, metadata, true) };
                if (project is not null) cells.Add(Cell.Of("project_registry", project.ProjectId + "/" + project.ComponentId, "0", project, true));
                store.Commit(cells);
                if (++found >= cap) break;
            }
            cursor = result.Str("nextCursor");
            if (seen.Count >= (historical ? 20 : 4)) break;
        } while (found < cap && !string.IsNullOrEmpty(cursor) && seen.Add(cursor));
    }

    internal static string? ReadThreadTitle(JsonElement row)
    {
        var name = row.Str("name");
        if (string.IsNullOrWhiteSpace(name)) return null;
        var title = string.Join(" ", name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return title.Length <= 240 ? title : title[..(char.IsHighSurrogate(title[239]) ? 239 : 240)] + "…";
    }

    public static NativeUsage? Parse(JsonElement reply, NativeThread thread, Preferences settings, string now)
    {
        var detail = reply.Field("threadUsage");
        if (detail.ValueKind != JsonValueKind.Object || detail.Str("threadId") != thread.ThreadId) return null;
        static string Category(string? value) => string.IsNullOrWhiteSpace(value) ? "UNKNOWN" : value;
        var groups = detail.Rows("groups").Where(x => x.ValueKind == JsonValueKind.Object).Select(x => new UsageGroup(
            Category(x.Str("model")), Category(x.Str("reasoningEffort")), Category(x.Str("speed")),
            x.Int("estimatedUsageCreditsMicros"), x.Int("inputTokens"), x.Int("cachedInputTokens"),
            x.Int("netNewInputTokens"), x.Int("outputTokens"), x.Int("totalTokens"))).ToArray();
        static double? Decimal(JsonElement item, string name) =>
            item.Field(name) is { ValueKind: JsonValueKind.Number } n && n.TryGetDouble(out var value) && value >= 0 && double.IsFinite(value) ? value : null;
        return new NativeUsage(Wire.Id(settings.QuotaScopeId, settings.Node.NodeId, thread.ThreadId, now),
            settings.Node.NodeId, settings.QuotaScopeId, thread.ThreadId, now, thread.UpdatedAtUtc,
            thread.ProjectId, thread.ComponentId, "native_app_server", "lifetime", "provider_reported",
            detail.Int("estimatedUsageCreditsMicros"), detail.Int("estimatedUsageUsdMicros"), detail.Int("nativeUsageUsdMicros"),
            Decimal(detail, "fiveHourEquivalentPercent"), Decimal(detail, "weeklyEquivalentPercent"),
            detail.Int("actualCreditsUsed"), groups);
    }

    private async Task<JsonElement> Read(string method, object? args, CancellationToken token)
    {
        var wait = lastRequest.AddMilliseconds(10_100) - DateTimeOffset.UtcNow;
        if (wait > TimeSpan.Zero) await Task.Delay(wait, token);
        lastRequest = DateTimeOffset.UtcNow;
        return await client.ReadUsageAsync(method, args, token);
    }

    private async Task<string> ReadVersionAsync(CancellationToken token)
    {
        var start = new ProcessStartInfo(client.ResolveCodexExecutable())
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
        };
        start.ArgumentList.Add("--version");
        using var process = Process.Start(start) ?? throw new IOException("Cannot read Codex version.");
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var line = await process.StandardOutput.ReadLineAsync(timeout.Token);
            return line?.Trim() ?? "unknown";
        }
        finally { if (!process.HasExited) process.Kill(); }
    }

    private void SaveCapability(string key, string status, bool list, bool account, bool usage)
    {
        var now = Wire.Iso(DateTimeOffset.UtcNow);
        store.Commit(Cell.Of("settings", "native-" + key, now,
            new NativeCapability(version ?? "unknown", status, list, account, usage, now), true));
        Report(status, $"Lista: {list} · fiók: {account} · beszélgetés: {usage}");
    }

    private void Report(string status, string message)
    {
        var now = Wire.Iso(DateTimeOffset.UtcNow);
        store.Commit(Cell.Of("diagnostics", "native", now, new Diagnostic("Codex App Server", status, message, now), true));
    }
}
