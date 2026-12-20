using System.Globalization;
using System.Text.Json;
using OpenAIWorkTank.Codex;

namespace OpenAIWorkTank.Bridge;

public sealed record QuotaWindow(int? RemainingPercent, string? ResetsAtUtc);

public sealed record ManualResetQuota(long? RemainingCount, string Status, IReadOnlyList<ManualResetCredit>? Credits = null)
{
    public static ManualResetQuota Unavailable { get; } = new(null, "unavailable");

    public static ManualResetQuota FromCount(long? count, IReadOnlyList<ManualResetCredit>? credits = null) =>
        count is >= 0 ? new(count, "available", credits) : Unavailable;

    public bool IsValid() => Status switch
    {
        "available" => RemainingCount is >= 0 && (Credits is null ||
            Credits.Count <= RemainingCount && Credits.All(IsValidCredit)),
        "unavailable" => RemainingCount is null && Credits is null,
        _ => false
    };

    private static bool IsValidCredit(ManualResetCredit? credit) => credit?.ExpiryStatus switch
    {
        "known" => QuotaSnapshot.ParseUtc(credit.ExpiresAtUtc) is not null,
        "no_expiry" or "unavailable" => credit.ExpiresAtUtc is null,
        _ => false
    };
}

public sealed record QuotaSnapshot(string SchemaVersion, string? MeasuredAtUtc, string Status,
    QuotaWindow FiveHour, QuotaWindow Weekly, string? NextResetAtUtc, ManualResetQuota? ManualResets = null)
{
    public const string Version = "1.2.0";
    public const string CountVersion = "1.1.0";
    public const string LegacyVersion = "1.0.0";
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    public static QuotaSnapshot Unavailable { get; } = new(Version, null, "unavailable",
        new(null, null), new(null, null), null, ManualResetQuota.Unavailable);

    public static QuotaSnapshot From(QuotaSelection selection, DateTimeOffset measured)
    {
        var manual = ManualResetQuota.FromCount(selection.ManualResetCount, selection.ManualResetCredits);
        if (selection.Weekly is null && selection.FiveHours is null && manual.RemainingCount is null) return Unavailable;
        var weekly = Window(selection.WeeklyRemaining, selection.Weekly?.ResetsAt);
        var five = Window(selection.FiveHoursRemaining, selection.FiveHours?.ResetsAt);
        return new(Version, Utc(measured), "fresh", five, weekly, NextReset(five, weekly, measured), manual);
    }

    public bool Complete => FiveHour.RemainingPercent.HasValue && Weekly.RemainingPercent.HasValue &&
        FiveHour.ResetsAtUtc is not null && Weekly.ResetsAtUtc is not null;

    public static string Utc(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);

    public static DateTimeOffset? ParseUtc(string? value) =>
        value is not null && DateTimeOffset.TryParseExact(value,
            ["yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"], CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var result) ? result : null;

    public static string? NextReset(QuotaWindow five, QuotaWindow weekly, DateTimeOffset measured)
    {
        var next = new[] { ParseUtc(five.ResetsAtUtc), ParseUtc(weekly.ResetsAtUtc) }
            .Where(reset => reset >= measured).Min();
        return next is { } found ? Utc(found) : null;
    }

    private static QuotaWindow Window(int? remaining, long? unix)
    {
        string? reset = null;
        if (unix is >= -62135596800 and <= 253402300799)
            reset = Utc(DateTimeOffset.FromUnixTimeSeconds(unix.Value));
        return new(remaining, reset);
    }

    public bool IsValidMeasurement() =>
        HasValidManualResets() &&
        ParseUtc(MeasuredAtUtc) is { } measured &&
        (Status is "fresh" or "cached") && ValidWindow(FiveHour) && ValidWindow(Weekly) &&
        (FiveHour.RemainingPercent.HasValue || Weekly.RemainingPercent.HasValue ||
            ManualResets?.RemainingCount.HasValue == true) &&
        (NextResetAtUtc is null || ParseUtc(NextResetAtUtc).HasValue) &&
        ParseUtc(NextResetAtUtc) == ParseUtc(NextReset(FiveHour, Weekly, measured));

    private bool HasValidManualResets() => SchemaVersion switch
    {
        LegacyVersion => ManualResets is null,
        CountVersion => ManualResets is { Credits: null } && ManualResets.IsValid(),
        Version => ManualResets?.IsValid() == true,
        _ => false
    };

    private static bool ValidWindow(QuotaWindow? window) => window is not null &&
        (window.RemainingPercent is null or >= 0 and <= 100) &&
        (window.ResetsAtUtc is null || ParseUtc(window.ResetsAtUtc).HasValue);

    public string Serialize() => JsonSerializer.Serialize(new
    {
        SchemaVersion = Version, MeasuredAtUtc, Status, FiveHour, Weekly, NextResetAtUtc,
        ManualResets = ManualResets ?? ManualResetQuota.Unavailable
    }, Json);
}
