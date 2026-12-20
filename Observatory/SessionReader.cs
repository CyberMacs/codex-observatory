using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace OpenAIWorkTank.Observatory;

public sealed class SessionReader(TelemetryRepository database)
{
    public static string Home(Preferences settings) => settings.CodexHome ??
        Environment.GetEnvironmentVariable("CODEX_HOME") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");

    public int Import(Preferences settings, bool historical, CancellationToken token)
    {
        var total = 0;
        var mappingRevision = MappingRevision(settings);
        foreach (var leaf in new[] { "sessions", "archived_sessions" })
        {
            var path = Path.Combine(Home(settings), leaf);
            if (!Directory.Exists(path)) continue;
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint };
            var files = Directory.EnumerateFiles(path, "*.jsonl", options).Select(filename => new FileInfo(filename));
            if (!historical)
                files = files.Where(f => f.LastWriteTimeUtc >= DateTime.UtcNow.AddDays(-30))
                    .OrderByDescending(f => f.LastWriteTimeUtc);
            foreach (var file in historical ? files : files.Take(100))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var limit = file.Length;
                    bool more;
                    do { total += ImportFile(file, settings, token, limit, mappingRevision, out more); }
                    while (historical && more);
                }
                catch (IOException) { /* A writer can rename or remove a file between discovery and opening. */ }
                catch (UnauthorizedAccessException) { }
            }
        }
        return total;
    }

    public int ImportFile(FileInfo file, Preferences settings, CancellationToken token) =>
        ImportFile(file, settings, token, file.Length, MappingRevision(settings), out _);

    private string? MappingRevision(Preferences settings)
    {
        var aliases = database.Read<ProjectAlias>("project_aliases").OrderBy(alias => alias.LocalPath, StringComparer.OrdinalIgnoreCase).ToArray();
        return settings.ProjectRoot is null && aliases.Length == 0 ? null : Wire.Id(settings.ProjectRoot, settings.ProjectRootId, aliases);
    }

    private int ImportFile(FileInfo file, Preferences settings, CancellationToken token, long limit, string? mappingRevision, out bool more)
    {
        more = false;
        using var input = new FileStream(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var checkpointId = Wire.Id(settings.QuotaScopeId, file.FullName.ToUpperInvariant(), file.CreationTimeUtc);
        var empty = new Checkpoint(0, null, null, null, null, null, null, null, null, null, null, null);
        var cp = database.Get<Checkpoint>("file_checkpoints", checkpointId) ?? empty;
        if (cp.ByteOffset > input.Length || cp.ParserVersion != 1 || cp.MappingRevision != mappingRevision) cp = empty;
        if (cp.ByteOffset == input.Length) return 0;

        input.Position = cp.ByteOffset;
        var start = cp.ByteOffset;
        using var line = new MemoryStream();
        var pending = new List<Cell>();
        var imported = 0;
        var tooLong = false;
        var malformed = 0;
        while (input.Position < limit)
        {
            token.ThrowIfCancellationRequested();
            var byteValue = input.ReadByte();
            if (byteValue < 0) break;
            if (byteValue != '\n')
            {
                if (line.Length < 1024 * 1024) line.WriteByte((byte)byteValue);
                else tooLong = true;
                continue;
            }
            if (!tooLong && line.Length != 0)
            {
                try
                {
                    var bytes = line.GetBuffer().AsMemory(0, (int)line.Length);
                    if (cp.ByteOffset == 0 && bytes.Span.StartsWith(new byte[] { 0xef, 0xbb, 0xbf }))
                        bytes = bytes[3..];
                    using var doc = JsonDocument.Parse(bytes);
                    if (Apply(doc.RootElement, settings, ref cp, pending)) imported++;
                }
                catch (JsonException) { malformed++; }
            }
            else if (tooLong) malformed++;
            cp = cp with { ByteOffset = input.Position };
            line.SetLength(0);
            tooLong = false;
            if (pending.Count >= 200 || input.Position - start >= 2 * 1024 * 1024)
            {
                more = input.Position < limit;
                break;
            }
        }
        if (cp.ByteOffset == 0) return imported;
        var now = Wire.Iso(DateTimeOffset.UtcNow);
        cp = cp with { LastKnownSize = input.Length, LastModifiedAtUtc = Wire.Iso(file.LastWriteTimeUtc), MappingRevision = mappingRevision };
        pending.Add(Cell.Of("file_checkpoints", checkpointId, now, cp, true));
        if (malformed != 0)
            pending.Add(Cell.Of("diagnostics", "session_lines", now, new Diagnostic("JSONL", "PARTIAL",
                $"Kihagyott hibás sorok ebben a kötegben: {malformed}", now), true));
        database.Commit(pending);
        return imported;
    }

    private bool Apply(JsonElement row, Preferences settings, ref Checkpoint cp, List<Cell> output)
    {
        var payload = row.Field("payload");
        var type = row.Str("type");
        if (type is "session_meta" or "turn_context")
        {
            var project = payload.Str("cwd") is { } cwd ? Resolve(cwd, settings) : null;
            if (project is not null) output.Add(Cell.Of("project_registry", project.ProjectId + "/" + project.ComponentId,
                "0", project, true));
            cp = cp with
            {
                SessionId = type == "session_meta" ? payload.Str("id") ?? cp.SessionId : cp.SessionId,
                Model = payload.Str("model") ?? (type == "turn_context" ? null : cp.Model),
                Effort = payload.Str("effort") ?? payload.Str("reasoning_effort"),
                Speed = payload.Str("speed"),
                ProjectId = payload.Str("cwd") is null ? cp.ProjectId : project?.ProjectId,
                ComponentId = payload.Str("cwd") is null ? cp.ComponentId : project?.ComponentId
            };
            return false;
        }
        if (type != "event_msg" || payload.Str("type") != "token_count" || cp.SessionId is not { } session ||
            Wire.Utc(row.Str("timestamp")) is not { } timestamp)
            return false;

        var usage = payload.Field("info").Field("total_token_usage");
        var total = usage.Int("total_tokens");
        if (total is null || total < 0) return false;
        var context = Wire.Id(cp.Model, cp.Effort, cp.Speed, cp.ProjectId, cp.ComponentId);
        var previous = cp;
        cp = cp with { Input = usage.Int("input_tokens"), Cached = usage.Int("cached_input_tokens"),
            Output = usage.Int("output_tokens"), Reasoning = usage.Int("reasoning_output_tokens"), Total = total,
            SeriesContext = context };
        if (previous.Total is null || total <= previous.Total) return false;

        var stableTime = Wire.Iso(timestamp);
        var eventId = Wire.Id(settings.QuotaScopeId, session, stableTime, "token_count", cp.Input, cp.Cached,
            cp.Output, cp.Reasoning, total);
        var comparable = previous.SeriesContext == context;
        static long? Change(long? a, long? b) => a is >= 0 && b >= a ? b - a : null;
        var usageEvent = new UsageEvent(eventId, settings.QuotaScopeId, settings.Node.NodeId, null,
            session, session, null, null, stableTime, comparable ? cp.ProjectId : null, comparable ? cp.ComponentId : null,
            comparable ? cp.Model : null, comparable ? cp.Effort : null, comparable ? cp.Speed : null,
            Change(previous.Input, cp.Input), Change(previous.Cached, cp.Cached), Change(previous.Output, cp.Output),
            Change(previous.Reasoning, cp.Reasoning), total - previous.Total);
        output.Add(Cell.Of("local_usage_events", eventId, stableTime, usageEvent, replace: true));
        return true;
    }

    public sealed record ProjectAlias(string LocalPath, Project Project);

    private readonly object titleGate = new();
    private (string Path, long Length, DateTime Modified)? titleStamp;
    private IReadOnlyDictionary<string, string> titleCache = new Dictionary<string, string>();

    internal IReadOnlyDictionary<string, string> ThreadTitles(Preferences settings)
    {
        lock (titleGate)
        {
            var file = new FileInfo(Path.Combine(Home(settings), "session_index.jsonl"));
            if (!file.Exists) return new Dictionary<string, string>();
            var stamp = (file.FullName, file.Length, file.LastWriteTimeUtc);
            if (stamp != titleStamp)
            {
                titleCache = ReadThreadTitles(file.FullName);
                titleStamp = stamp;
            }
            return titleCache;
        }
    }

    private static Dictionary<string, string> ReadThreadTitles(string path)
    {
        var titles = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            const int maxBytes = 16 * 1024 * 1024;
            if (input.Length > maxBytes) input.Position = input.Length - maxBytes;
            using var reader = new StreamReader(input);
            if (input.Position != 0) reader.ReadLine();
            while (reader.ReadLine() is { } line)
            {
                if (line.Length > 64_000) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    if (doc.RootElement.Str("id") is { } id && Guid.TryParse(id, out _) &&
                        doc.RootElement.Str("thread_name") is { } name && !string.IsNullOrWhiteSpace(name))
                    {
                        var display = string.Join(" ", name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
                        titles[id] = display.Length <= 240 ? display : display[..(char.IsHighSurrogate(display[239]) ? 239 : 240)] + "…";
                    }
                }
                catch (JsonException) { }
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return titles;
    }
    public Project? Resolve(string path, Preferences settings)
    {
        if (!Path.IsPathFullyQualified(path)) return null;
        try
        {
            var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            var alias = database.Read<ProjectAlias>("project_aliases").Where(a => Within(normalized, a.LocalPath))
                .OrderByDescending(a => a.LocalPath.Length).FirstOrDefault();
            if (alias is not null) return alias.Project;
            var directory = new DirectoryInfo(normalized);
            string? gitIdentity = null;
            for (var depth = 0; directory is not null && depth < 12; depth++, directory = directory.Parent)
            {
                var marker = Path.Combine(directory.FullName, ".observatory-project.json");
                if (File.Exists(marker) && new FileInfo(marker).Length <= 16_384)
                {
                    using var doc = JsonDocument.Parse(File.ReadAllBytes(marker));
                    var root = doc.RootElement;
                    if (root.Int("schema_version") == 1 && root.Str("project_id") is { Length: > 0 and <= 128 } id &&
                        root.Str("project_name") is { Length: > 0 and <= 200 } name)
                        return new Project(id, name, root.Str("component_id"), root.Str("component_name"));
                }
                if (gitIdentity is null && Directory.Exists(Path.Combine(directory.FullName, ".git")))
                {
                    var config = Path.Combine(directory.FullName, ".git", "config");
                    if (File.Exists(config) && new FileInfo(config).Length <= 65_536)
                        gitIdentity = CanonicalRemote(File.ReadLines(config));
                }
            }
            if (gitIdentity is not null)
                return new Project("git-" + Wire.Id(gitIdentity), gitIdentity[(gitIdentity.LastIndexOf('/') + 1)..]);
            if (settings.ProjectRoot is { } rootPath && Within(normalized, rootPath))
            {
                var relative = Path.GetRelativePath(rootPath, normalized);
                if (relative == ".") return null;
                var project = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
                return new Project("root-" + Wire.Id(settings.ProjectRootId, project.ToLowerInvariant()), project);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { }
        return null;
    }

    private static bool Within(string path, string root)
    {
        var relative = Path.GetRelativePath(root, path);
        return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) &&
            !Path.IsPathRooted(relative);
    }

    private static string? CanonicalRemote(IEnumerable<string> lines)
    {
        var origin = false;
        foreach (var line in lines)
        {
            var text = line.Trim();
            if (text.StartsWith('[')) origin = text.Equals("[remote \"origin\"]", StringComparison.OrdinalIgnoreCase);
            if (!origin || !text.StartsWith("url", StringComparison.Ordinal) || text.IndexOf('=') is < 0) continue;
            var value = text[(text.IndexOf('=') + 1)..].Trim();
            if (!value.Contains("://") && value.Contains('@') && value.Contains(':'))
                value = "ssh://" + value.Replace(':', '/');
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host) ||
                uri.Scheme is not ("https" or "http" or "ssh" or "git")) return null;
            var path = uri.AbsolutePath.Trim('/');
            if (path.EndsWith(".git", StringComparison.Ordinal)) path = path[..^4];
            if (string.IsNullOrWhiteSpace(path)) return null;
            return uri.IdnHost.ToLowerInvariant() + (uri.IsDefaultPort ? "" : ":" + uri.Port) + "/" + path;
        }
        return null;
    }
}
