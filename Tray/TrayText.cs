namespace OpenAIWorkTank.Tray;

public static class TrayText
{
    public static string QuotaTooltip(int? weekly, int? five, DateTimeOffset? weeklyReset, DateTimeOffset? fiveReset, bool stale, string state)
    {
        if (weekly is null && five is null && weeklyReset is null && fiveReset is null)
            return Limit(state);

        static string Percent(int? value) => value is int percent ? $"{percent}%" : "—";
        static string Reset(DateTimeOffset? time) => time?.ToString("MM.dd HH:mm", System.Globalization.CultureInfo.InvariantCulture) ?? "—";
        var freshness = stale ? " régi" : "";
        return Limit($"Heti {Percent(weekly)}{freshness}\nReset {Reset(weeklyReset)}\n\n5 órás {Percent(five)}\nReset {Reset(fiveReset)}");
    }

    // Keep the conservative 63 UTF-16-unit limit supported by older shells too.
    public static string Limit(string? text)
    {
        text = (text ?? "").Replace('\0', ' ');
        if (text.Length <= 63) return text;
        var length = 62;
        if (char.IsHighSurrogate(text[length - 1])) length--;
        return text[..length] + "…";
    }
}
