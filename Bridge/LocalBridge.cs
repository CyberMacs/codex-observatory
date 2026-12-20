using System.Text.Json;
using OpenAIWorkTank.Services;

namespace OpenAIWorkTank.Bridge;

public sealed class LocalBridge(string root)
{
    public static LocalBridge Current => new(Path.Combine(AppPaths.Root, "bridge"));

    public async Task<FileStream> LockAsync(string name, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, name + ".lock");
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33)
            {
                await Task.Delay(75, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public QuotaSnapshot Fallback() => ReadMeasurement() is { } cached
        && (cached.Weekly.RemainingPercent.HasValue || cached.FiveHour.RemainingPercent.HasValue)
        ? cached with
        {
            SchemaVersion = QuotaSnapshot.Version,
            Status = "cached",
            ManualResets = ManualResetQuota.Unavailable
        }
        : QuotaSnapshot.Unavailable;

    public QuotaSnapshot? ReadMeasurement()
    {
        try
        {
            using var stream = new FileStream(Path.Combine(root, "last-measurement.json"), FileMode.Open,
                FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var snapshot = JsonSerializer.Deserialize<QuotaSnapshot>(stream, QuotaSnapshot.Json);
            return snapshot is not null && snapshot.IsValidMeasurement() ? snapshot : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    // The caller holds the measurement lock while obtaining and storing the result.
    public void SaveMeasurement(QuotaSnapshot snapshot)
    {
        if (!snapshot.IsValidMeasurement()) return;
        var previous = ReadMeasurement();
        if (previous is not null && QuotaSnapshot.ParseUtc(previous.MeasuredAtUtc) >= QuotaSnapshot.ParseUtc(snapshot.MeasuredAtUtc)) return;
        WriteAtomic("last-measurement.json", snapshot.Serialize());
    }

    private void WriteAtomic(string name, string text)
    {
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, name);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, text);
            File.Move(temporary, path, true);
        }
        finally { File.Delete(temporary); }
    }
}

