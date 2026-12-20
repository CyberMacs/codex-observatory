namespace OpenAIWorkTank.Observatory;

public sealed record Consumption(DateTimeOffset Start, DateTimeOffset End, double Points);
public sealed record Forecast(double Budget, double? Hourly, double? Daily, double? Remaining,
    double? Margin, double? UntilReserve, double? UntilEmpty);

public static class Analytics
{
    public static Observation[] MergeQuota(IEnumerable<Observation> samples, string scope) =>
        samples.Where(x => x.QuotaScopeId == scope && x.Time != DateTimeOffset.MinValue &&
            (x.WeeklyRemainingPercent is >= 0 and <= 100 || x.FiveHourRemainingPercent is >= 0 and <= 100)).OrderBy(x => x.Time)
        .GroupBy(x => (x.Time, x.WeeklyRemainingPercent, x.FiveHourRemainingPercent, WeeklyReset: x.Reset(true), FiveReset: x.Reset(false)))
        .Select(x => x.OrderByDescending(y => y.Status == "fresh").First()).ToArray();

    public static NativeUsage[] LatestThreads(IEnumerable<NativeUsage> rows) =>
        rows.GroupBy(x => (x.QuotaScopeId, x.ThreadId)).Select(g => g.MaxBy(x => x.ObservedAtUtc)!).ToArray();

    public static UsageEvent[] MergeEvents(IEnumerable<UsageEvent> rows) => rows.GroupBy(x => x.EventId).Select(group =>
    {
        var first = group.First();
        var origins = group.Select(x => x.OriginNodeId).Where(x => x is not null).Distinct().ToArray();
        return first with { OriginNodeId = origins.Length == 1 ? origins[0] : null };
    }).ToArray();

    public static bool Comparable(Observation previous, Observation next, bool weekly, TimeSpan maxGap)
    {
        var reset = previous.Reset(weekly);
        return previous.Status == "fresh" && next.Status == "fresh" && previous.QuotaScopeId == next.QuotaScopeId &&
            reset is not null && reset == next.Reset(weekly) && next.Time <= reset &&
            next.Time > previous.Time && next.Time - previous.Time <= maxGap &&
            previous.Remaining(weekly) is int a && next.Remaining(weekly) is int b && b <= a;
    }

    public static Consumption[] Differences(IReadOnlyList<Observation> rows, bool weekly, TimeSpan maxGap) =>
        rows.Zip(rows.Skip(1)).Where(pair => Comparable(pair.First, pair.Second, weekly, maxGap))
            .Select(pair => new Consumption(pair.First.Time, pair.Second.Time,
                pair.First.Remaining(weekly)!.Value - pair.Second.Remaining(weekly)!.Value)).ToArray();

    public static (double? Rate, double Coverage, int Samples) ObservedRate(IReadOnlyList<Observation> rows,
        bool weekly, DateTimeOffset now)
    {
        var span = weekly ? TimeSpan.FromHours(24) : TimeSpan.FromHours(1);
        var from = now - span;
        var total = 0d;
        var hours = 0d;
        var samples = new HashSet<DateTimeOffset>();
        foreach (var step in Differences(rows, weekly, TimeSpan.FromMinutes(5)))
        {
            var a = step.Start < from ? from : step.Start;
            var b = step.End > now ? now : step.End;
            var duration = (b - a).TotalHours;
            if (duration <= 0) continue;
            hours += duration;
            total += step.Points * duration / (step.End - step.Start).TotalHours;
            samples.Add(step.Start);
            samples.Add(step.End);
        }
        var coverage = hours / span.TotalHours;
        return (coverage >= .5 && samples.Count >= 3 ? total / hours : null, coverage, samples.Count);
    }

    public static Forecast Predict(double remaining, double reserve, double hours, double? hourlyRate)
    {
        var budget = Math.Max(0, remaining - reserve);
        double? predicted = hours > 0 && hourlyRate is >= 0 ? Math.Max(0, remaining - hourlyRate.Value * hours) : null;
        return new(budget, hours > 0 ? budget / hours : null, hours > 0 ? budget * 24 / hours : null,
            predicted, predicted - reserve, hourlyRate is > 0 ? budget / hourlyRate.Value : null,
            hourlyRate is > 0 ? remaining / hourlyRate.Value : null);
    }

    public static (long? Delta, string Quality) Delta(long? previous, long? current) =>
        previous is null || current is null ? (null, "baseline") :
        current < previous ? (null, "provider_correction") : (current - previous, "observed_interval");

    public static double?[] Bucket(IEnumerable<Consumption> steps, DateTimeOffset start, TimeSpan width, int count)
    {
        var buckets = new double?[count];
        foreach (var step in steps)
        {
            var a = Math.Max(0, (int)Math.Floor((step.Start - start) / width));
            var b = Math.Min(count - 1, (int)Math.Floor((step.End - start) / width));
            for (var i = a; i <= b; i++)
            {
                var lo = start + width * i;
                var hi = lo + width;
                var overlap = (step.End < hi ? step.End : hi) - (step.Start > lo ? step.Start : lo);
                if (overlap > TimeSpan.Zero)
                    buckets[i] = (buckets[i] ?? 0) + step.Points * (overlap / (step.End - step.Start));
            }
        }
        return buckets;
    }
}
