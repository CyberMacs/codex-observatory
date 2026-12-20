using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OpenAIWorkTank.Bridge;

namespace OpenAIWorkTank.Observatory;

public static class Wire
{
    public static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    public static string Encode<T>(T value) => JsonSerializer.Serialize(value, Json);
    public static string Id(params object?[] values) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(values)));
    public static DateTimeOffset? Utc(string? value) => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
        DateTimeStyles.AssumeUniversal, out var time) ? time.ToUniversalTime() : null;
    public static string Iso(DateTimeOffset time) => QuotaSnapshot.Utc(time);
    public static readonly TimeZoneInfo LocalZone = TimeZoneInfo.Local;
    public static DateTimeOffset Local(DateTimeOffset utc) => TimeZoneInfo.ConvertTime(utc, LocalZone);
    public static readonly CultureInfo Hungarian = CultureInfo.GetCultureInfo("hu-HU");
    public static string Number(double? value, string digits = "0.#") => value?.ToString(digits, Hungarian) ?? "—";
    public static JsonElement Field(this JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field) ? field : default;
    public static string? Str(this JsonElement value, string name) =>
        value.Field(name) is { ValueKind: JsonValueKind.String } f ? f.GetString() : null;
    public static long? Int(this JsonElement value, string name) =>
        value.Field(name) is { ValueKind: JsonValueKind.Number } f && f.TryGetInt64(out long n) ? n : null;
    public static IEnumerable<JsonElement> Rows(this JsonElement value, string name) =>
        value.Field(name) is { ValueKind: JsonValueKind.Array } f ? f.EnumerateArray() : [];
}

public sealed record Node(string NodeId, string NodeName, string NodeLabel);
public sealed record Observation(string EventId, string ObserverNodeId, string QuotaScopeId, string MeasuredAtUtc,
    string Source, string Status, int? FiveHourRemainingPercent, string? FiveHourResetsAtUtc,
    int? WeeklyRemainingPercent, string? WeeklyResetsAtUtc, long? ManualResetsRemaining,
    IReadOnlyList<OpenAIWorkTank.Codex.ManualResetCredit>? ManualResetCredits)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public DateTimeOffset Time => Wire.Utc(MeasuredAtUtc) ?? DateTimeOffset.MinValue;
    public int? Remaining(bool week) => week ? WeeklyRemainingPercent : FiveHourRemainingPercent;
    public DateTimeOffset? Reset(bool week) => Wire.Utc(week ? WeeklyResetsAtUtc : FiveHourResetsAtUtc);
    public static Observation From(QuotaSnapshot sample, Node node, string scope, string source = "existing_quota_reader") =>
        new(Wire.Id(scope, node.NodeId, sample.MeasuredAtUtc), node.NodeId, scope, sample.MeasuredAtUtc!, source,
            sample.Status, sample.FiveHour.RemainingPercent, sample.FiveHour.ResetsAtUtc, sample.Weekly.RemainingPercent,
            sample.Weekly.ResetsAtUtc, sample.ManualResets?.RemainingCount, sample.ManualResets?.Credits);
}

public sealed record UsageGroup(string ModelId, string ReasoningEffort, string Speed, long? EstimatedCreditsMicros,
    long? InputTokens, long? CachedInputTokens, long? NetNewInputTokens, long? OutputTokens, long? TotalTokens);
public sealed record NativeThread(string ThreadId, string UpdatedAtUtc, string? ProjectId, string? ComponentId = null,
    string? QuotaScopeId = null, string? Title = null);
public sealed record NativeUsage(string SnapshotId, string ObserverNodeId, string QuotaScopeId, string ThreadId,
    string ObservedAtUtc, string? ThreadUpdatedAtUtc, string? ProjectId, string? ComponentId, string Source,
    string MeasurementType, string Quality, long? EstimatedCreditsMicros, long? EstimatedUsdMicros,
    long? NativeUsdMicros, double? FiveHourEquivalentPercent, double? WeeklyEquivalentPercent,
    long? ActualCreditsUsed, IReadOnlyList<UsageGroup> Groups);
public sealed record DailyUsage(string StartDate, long Tokens, string ObservedAtUtc, string? ObserverNodeId = null,
    string? QuotaScopeId = null);
public sealed record AccountSummary(long? LifetimeTokens, long? PeakDailyTokens, long? LongestRunningTurnSec,
    long? CurrentStreakDays, long? LongestStreakDays, string ObservedAtUtc);
public sealed record UsageEvent(string EventId, string QuotaScopeId, string ObserverNodeId, string? OriginNodeId,
    string SessionId, string? ThreadId, string? TurnId, string? ResponseId, string TimestampUtc,
    string? ProjectId, string? ComponentId, string? ModelId, string? ReasoningEffort, string? Speed,
    long? InputTokens, long? CachedInputTokens, long? OutputTokens, long? ReasoningOutputTokens,
    long? TotalTokens, string Quality = "measured", string Source = "local_session");
public sealed record Project(string ProjectId, string ProjectName, string? ComponentId = null, string? ComponentName = null);
public sealed record GiftEvent(string EventId, string QuotaScopeId, string EventType, string ObserverNodeId,
    string ObservedAtUtc, string? ScheduledAtUtc, string? ExpiresAtUtc, string AffectedWindow,
    double? RemainingBeforePercent, double? RemainingAfterPercent, long? CreditCount, string Status, string Source,
    string? PlanId = null, string? PreviousRevision = null);
public sealed record Diagnostic(string Provider, string Status, string Detail, string ObservedAtUtc, int Consecutive = 1);
public sealed record Checkpoint(long ByteOffset, string? SessionId, string? Model, string? Effort, string? Speed,
    string? ProjectId, string? ComponentId, long? Input, long? Cached, long? Output, long? Reasoning, long? Total,
    string? SeriesContext = null, int ParserVersion = 1, long LastKnownSize = 0, string? LastModifiedAtUtc = null,
    string? MappingRevision = null);
public sealed record Preferences(Node Node, string QuotaScopeId = "CODEX-SHARED", 
    bool NativeUsageEnabled = true, bool LocalSessionReaderEnabled = true, string? CodexHome = null,
    string? CodexExecutable = null, string? ProjectRoot = null, string ProjectRootId = "PROJECTS",
    int WeeklyReservePercent = 20, int FiveHourReservePercent = 20, bool Alerts = true, bool TelemetrySyncEnabled = false,
    string? AccountBinding = null, bool ScopePaused = false, int SessionPollSeconds = 30, int SharedSyncSeconds = 300,
    string[]? DisabledAlerts = null, string? SharedFolder = null, bool ShareUsageDetails = false);

public sealed record Cell(string Table, string Id, string At, string Payload, bool Replace = false)
{
    public static Cell Of<T>(string table, string id, string at, T payload, bool replace = false) =>
        new(table, id, at, Wire.Encode(payload), replace);
}

public sealed class TelemetryRepository : IDisposable
{
    private static readonly string[] Tables = ["quota_snapshots", "native_thread_metadata", "native_usage_snapshots",
        "native_usage_groups", "native_account_daily", "local_usage_events", "project_registry", "project_aliases",
        "machine_registry", "gift_events", "file_checkpoints", "sync_state", "sync_outbox", "settings", "diagnostics"];
    private readonly object gate = new();
    private IntPtr db;

    public TelemetryRepository(string filename)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(filename))!);
        if (File.Exists(filename))
        {
            using var old = File.OpenRead(filename);
            if (old.Length == 0) throw new IOException("Empty Observatory database.");
        }
        var result = Sqlite.Open(filename, out db, 6 | 0x10000, IntPtr.Zero);
        try
        {
            Check(result);
            Sqlite.Busy(db, 5000);
            Execute("PRAGMA journal_mode=WAL");
            var version = Query("PRAGMA user_version")[0];
            if (version == "0")
            {
                // Schema 1 is the initial Observatory schema. Do not migrate unknown future databases.
                Execute("BEGIN IMMEDIATE");
                try
                {
                    foreach (var name in Tables)
                    {
                        Execute($"CREATE TABLE IF NOT EXISTS {name}(id TEXT PRIMARY KEY, at TEXT NOT NULL, payload TEXT NOT NULL)");
                        Execute($"CREATE INDEX IF NOT EXISTS {name}_at ON {name}(at)");
                    }
                    Execute("PRAGMA user_version=1");
                    Execute("COMMIT");
                }
                catch { Execute("ROLLBACK"); throw; }
            }
            else if (version != "1") throw new IOException("Unsupported Observatory database schema.");
        }
        catch { Dispose(); throw; }
    }

    public void Commit(params Cell[] cells) => Commit((IEnumerable<Cell>)cells);
    public void Commit(IEnumerable<Cell> cells)
    {
        lock (gate)
        {
            Execute("BEGIN IMMEDIATE");
            try
            {
                foreach (var entry in cells)
                {
                    var table = Table(entry.Table);
                    if (entry.Replace)
                        Execute($"INSERT INTO {table}(id,at,payload) VALUES(?,?,?) ON CONFLICT(id) DO UPDATE SET at=excluded.at,payload=excluded.payload",
                            entry.Id, entry.At, entry.Payload);
                    else Execute($"INSERT OR IGNORE INTO {table}(id,at,payload) VALUES(?,?,?)", entry.Id, entry.At, entry.Payload);
                }
                Execute("COMMIT");
            }
            catch { Execute("ROLLBACK"); throw; }
        }
    }

    public T? Get<T>(string table, string id) where T : class
    {
        lock (gate)
        {
            var row = Query($"SELECT payload FROM {Table(table)} WHERE id=?", id).FirstOrDefault();
            return row is null ? null : JsonSerializer.Deserialize<T>(row, Wire.Json);
        }
    }

    public T[] Read<T>(string table, string from = "", string to = "Z")
    {
        lock (gate) return Query($"SELECT payload FROM {Table(table)} WHERE at>=? AND at<? ORDER BY at,id", from, to)
            .Select(row => JsonSerializer.Deserialize<T>(row, Wire.Json)!).ToArray();
    }

    public void Remove(string table, string id)
    {
        lock (gate) Execute($"DELETE FROM {Table(table)} WHERE id=?", id);
    }

    private static string Table(string name) => Tables.Contains(name, StringComparer.Ordinal) ? name :
        throw new ArgumentOutOfRangeException(nameof(name));
    private void Execute(string sql, params string[] values) => Query(sql, values);
    private List<string> Query(string sql, params string[] values)
    {
        if (db == IntPtr.Zero) throw new ObjectDisposedException(nameof(TelemetryRepository));
        var code = Sqlite.Prepare(db, sql, -1, out var statement, IntPtr.Zero);
        try
        {
            Check(code);
            for (var i = 0; i < values.Length; i++) Check(Sqlite.Bind(statement, i + 1, values[i], -1, new IntPtr(-1)));
            var result = new List<string>();
            while ((code = Sqlite.Step(statement)) == 100)
                result.Add(Marshal.PtrToStringUTF8(Sqlite.Text(statement, 0)) ?? "");
            if (code != 101) Check(code);
            return result;
        }
        finally { if (statement != IntPtr.Zero) Sqlite.Finalize(statement); }
    }
    private static void Check(int code) { if (code != 0) throw new IOException($"SQLite status {code}."); }

    public void Dispose()
    {
        lock (gate)
        {
            if (db != IntPtr.Zero) Sqlite.Close(db);
            db = IntPtr.Zero;
        }
    }

    private static class Sqlite
    {
        private const string Library = "winsqlite3.dll";
        [DllImport(Library, EntryPoint="sqlite3_open_v2", CallingConvention=CallingConvention.Cdecl)]
        internal static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, out IntPtr db, int flags, IntPtr vfs);
        [DllImport(Library, EntryPoint="sqlite3_busy_timeout", CallingConvention=CallingConvention.Cdecl)]
        internal static extern int Busy(IntPtr db, int milliseconds);
        [DllImport(Library, EntryPoint="sqlite3_prepare_v2", CallingConvention=CallingConvention.Cdecl)]
        internal static extern int Prepare(IntPtr db, [MarshalAs(UnmanagedType.LPUTF8Str)] string sql, int length, out IntPtr statement, IntPtr tail);
        [DllImport(Library, EntryPoint="sqlite3_bind_text", CallingConvention=CallingConvention.Cdecl)]
        internal static extern int Bind(IntPtr statement, int index, [MarshalAs(UnmanagedType.LPUTF8Str)] string value, int length, IntPtr destroy);
        [DllImport(Library, EntryPoint="sqlite3_step", CallingConvention=CallingConvention.Cdecl)] internal static extern int Step(IntPtr statement);
        [DllImport(Library, EntryPoint="sqlite3_column_text", CallingConvention=CallingConvention.Cdecl)] internal static extern IntPtr Text(IntPtr statement, int column);
        [DllImport(Library, EntryPoint="sqlite3_finalize", CallingConvention=CallingConvention.Cdecl)] internal static extern int Finalize(IntPtr statement);
        [DllImport(Library, EntryPoint="sqlite3_close_v2", CallingConvention=CallingConvention.Cdecl)] internal static extern int Close(IntPtr db);
    }
}
