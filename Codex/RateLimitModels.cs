using System.Text.Json;
using System.Globalization;

namespace OpenAIWorkTank.Codex;

public sealed record RateLimitWindow(int UsedPercent, long? WindowDurationMins, long? ResetsAt);
public sealed record RateLimitBucket(string? LimitId, string? LimitName, RateLimitWindow? Primary, RateLimitWindow? Secondary);
public sealed record ManualResetCredit(string? ExpiresAtUtc, string ExpiryStatus);
public sealed record QuotaSelection(RateLimitWindow? Weekly, RateLimitWindow? FiveHours, string Diagnostic,
    long? ManualResetCount = null, IReadOnlyList<ManualResetCredit>? ManualResetCredits = null)
{
    public int? WeeklyRemaining => Weekly is null ? null : Math.Clamp(100 - Weekly.UsedPercent, 0, 100);
    public int? FiveHoursRemaining => FiveHours is null ? null : Math.Clamp(100 - FiveHours.UsedPercent, 0, 100);
}

public static class RateLimitParser
{
    public static (long? Count, IReadOnlyList<ManualResetCredit>? Credits) ReadManualResets(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object ||
            !result.TryGetProperty("rateLimitResetCredits", out var summary) || summary.ValueKind != JsonValueKind.Object ||
            !summary.TryGetProperty("availableCount", out var value) || value.ValueKind != JsonValueKind.Number ||
            !value.TryGetInt64(out var count) || count < 0)
            return (null, null);
        if (!summary.TryGetProperty("credits", out var credits) || credits.ValueKind != JsonValueKind.Array)
            return (count, null);

        var available = new List<ManualResetCredit>();
        foreach (var credit in credits.EnumerateArray())
        {
            if (credit.ValueKind != JsonValueKind.Object || !credit.TryGetProperty("status", out var status) ||
                status.ValueKind != JsonValueKind.String || status.GetString() != "available")
                continue;
            available.Add(ReadCreditExpiry(credit));
            if (available.Count > count) return (count, null);
        }
        return (count, available);
    }

    private static ManualResetCredit ReadCreditExpiry(JsonElement credit)
    {
        if (!credit.TryGetProperty("expiresAt", out var expiry)) return new(null, "unavailable");
        if (expiry.ValueKind == JsonValueKind.Null) return new(null, "no_expiry");
        if (expiry.ValueKind != JsonValueKind.Number || !expiry.TryGetInt64(out var unix) ||
            unix is < -62135596800 or > 253402300799)
            return new(null, "unavailable");
        var utc = DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        return new(utc, "known");
    }

    public static IReadOnlyList<RateLimitBucket> Parse(JsonElement result)
    {
        var buckets = new List<RateLimitBucket>();
        if (result.ValueKind != JsonValueKind.Object) return buckets;
        if (result.TryGetProperty("rateLimitsByLimitId", out var byId) && byId.ValueKind == JsonValueKind.Object)
            foreach (var property in byId.EnumerateObject())
                if (property.Value.ValueKind == JsonValueKind.Object)
                    buckets.Add(ParseBucket(property.Value, property.Name));
        if (buckets.Count == 0 && result.TryGetProperty("rateLimits", out var legacy) && legacy.ValueKind == JsonValueKind.Object)
            buckets.Add(ParseBucket(legacy, null));
        return buckets;
    }

    private static RateLimitBucket ParseBucket(JsonElement item, string? fallbackId)
    {
        string? String(string name) => item.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        return new RateLimitBucket(String("limitId") ?? fallbackId, String("limitName"), Window("primary"), Window("secondary"));
        RateLimitWindow? Window(string name)
        {
            if (!item.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.Object ||
                !value.TryGetProperty("usedPercent", out var used) || used.ValueKind != JsonValueKind.Number ||
                !used.TryGetInt32(out var usedValue)) return null;
            long? Number(string key) => value.TryGetProperty(key, out var n) &&
                n.ValueKind == JsonValueKind.Number && n.TryGetInt64(out var x) ? x : null;
            return new RateLimitWindow(usedValue, Number("windowDurationMins"), Number("resetsAt"));
        }
    }
}

public static class WeeklyQuotaSelector
{
    public const long WeeklyMinutes = 7 * 24 * 60;
    public const long FiveHourMinutes = 5 * 60;

    public static QuotaSelection Select(IEnumerable<RateLimitBucket> buckets)
    {
        var all = buckets.ToList();
        var windows = all.SelectMany(bucket => new[] { (bucket, window: bucket.Primary, slot: "primary"), (bucket, window: bucket.Secondary, slot: "secondary") })
            .Where(x => x.window is not null).Select(x => (x.bucket, window: x.window!, x.slot)).ToList();
        var weekly = windows.Where(x => x.window.WindowDurationMins == WeeklyMinutes)
            .OrderByDescending(x => CodexScore(x.bucket)).ThenBy(x => x.bucket.LimitId, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
        var fiveHours = windows.Where(x => x.window.WindowDurationMins == FiveHourMinutes)
            .OrderByDescending(x => CodexScore(x.bucket)).FirstOrDefault();
        var diagnostic = string.Join("; ", windows.Select(x => $"{x.bucket.LimitId ?? "legacy"}/{x.slot}={x.window.WindowDurationMins?.ToString() ?? "unknown"}m"));
        return new QuotaSelection(weekly.window, fiveHours.window, diagnostic.Length == 0 ? "No usable rate-limit windows received." : diagnostic);
    }

    private static int CodexScore(RateLimitBucket bucket)
    {
        var text = $"{bucket.LimitId} {bucket.LimitName}";
        return text.Contains("codex", StringComparison.OrdinalIgnoreCase) ? 10 : 0;
    }
}
