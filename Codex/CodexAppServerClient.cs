using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using OpenAIWorkTank.Services;
using OpenAIWorkTank.Bridge;
using OpenAIWorkTank.App;
using System.Text;

namespace OpenAIWorkTank.Codex;

public sealed class CodexAppServerClient : IDisposable
{
    private readonly LogService _log;
    private readonly bool _monitor;
    private readonly string? _configuredExecutable;
    private string? _activeExecutable;
    private readonly LocalBridge _bridge = LocalBridge.Current;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly object _stateGate = new();
    private Process? _process;
    private long _nextId;
    private bool _disposed;
    private bool _starting;
    public event Action<QuotaSelection>? QuotasUpdated;
    public event Action<QuotaSnapshot, string?>? FreshMeasurement;
    public event Action<string>? StateChanged;
    public bool IsConnected { get; private set; }

    public CodexAppServerClient(LogService log, bool monitor = true, string? configuredExecutable = null)
    {
        _log = log;
        _monitor = monitor;
        _configuredExecutable = configuredExecutable;
    }

    public async Task StartAsync(bool refreshOnConnect = true)
    {
        Process? previous;
        lock (_stateGate)
        {
            if (_disposed || _starting || (IsConnected && IsProcessRunning(_process))) return;
            _starting = true;
            previous = _process;
            _process = null;
        }
        try { if (IsProcessRunning(previous)) previous!.Kill(true); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
        previous?.Dispose();
        StateChanged?.Invoke("Connecting to Codex App Server…");
        try
        {
            var process = StartCodexProcess();
            lock (_stateGate)
            {
                if (_disposed) { process.Kill(true); process.Dispose(); return; }
                _process = process;
            }
            _log.Info("Codex App Server started.");
            _ = Task.Run(() => ReadOutputAsync(process, _stop.Token));
            _ = Task.Run(() => ReadErrorsAsync(process, _stop.Token));
            await RequestAsync("initialize", new { clientInfo = new { name = "pi_codex_observatory", title = "Codex Observatory", version = ReleaseInfo.Version } }, _stop.Token);
            await NotifyAsync("initialized", new { });
            IsConnected = true; StateChanged?.Invoke("Connected");
            if (_monitor && refreshOnConnect) await RefreshAsync();
        }
        catch (Exception ex) { HandleDisconnected(null, DescribeError(ex)); }
        finally { lock (_stateGate) _starting = false; }
    }

    public async Task<QuotaSnapshot?> RefreshAsync()
    {
        if (!IsConnected) return null;
        var token = _stop.Token;
        QuotaSelection selection;
        QuotaSnapshot snapshot;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            using var lease = await _bridge.LockAsync("measurement", deadline.Token);
            if (!IsConnected) return null;
            var result = await RequestAsync("account/rateLimits/read", null, deadline.Token);
            var (resetCount, resetCredits) = RateLimitParser.ReadManualResets(result);
            selection = WeeklyQuotaSelector.Select(RateLimitParser.Parse(result)) with
            {
                ManualResetCount = resetCount,
                ManualResetCredits = resetCredits
            };
            snapshot = QuotaSnapshot.From(selection, DateTimeOffset.UtcNow);
            var account = result.TryGetProperty("accountId", out var accountField) && accountField.ValueKind == JsonValueKind.String
                ? accountField.GetString() : null;
            if (snapshot.Status == "fresh") FreshMeasurement?.Invoke(snapshot, account);
            try { _bridge.SaveMeasurement(snapshot); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.Info("Quota measured, but local cache could not be saved.");
            }
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception ex)
        {
            HandleDisconnected(null, DescribeError(ex));
            return null;
        }
        _log.Info("Rate limits received.");
        QuotasUpdated?.Invoke(selection);
        return snapshot.Status == "fresh" ? snapshot : null;
    }

    internal Task<JsonElement> ReadUsageAsync(string method, object? parameters, CancellationToken token)
    {
        if (method is not ("thread/list" or "thread/read" or "account/usage/read"))
            throw new ArgumentException("Read-only method required.", nameof(method));
        return RequestAsync(method, parameters, token, method == "account/usage/read" ? 75 : 15);
    }

    private async Task<JsonElement> RequestAsync(string method, object? parameters, CancellationToken cancellationToken, int seconds = 20)
    {
        var id = Interlocked.Increment(ref _nextId); var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pending.TryAdd(id, tcs)) throw new InvalidOperationException("Duplicate request ID.");
        try { await SendAsync(new { method, id, @params = parameters }, cancellationToken); return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(seconds), cancellationToken); }
        finally { _pending.TryRemove(id, out _); }
    }
    private Task NotifyAsync(string method, object parameters) => SendAsync(new { method, @params = parameters }, _stop.Token);
    private async Task SendAsync(object payload, CancellationToken token)
    {
        Process process;
        lock (_stateGate) process = _process ?? throw new InvalidOperationException("App Server is not running.");
        await _writeLock.WaitAsync(token);
        try { await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(payload).AsMemory(), token); await process.StandardInput.FlushAsync(token); }
        finally { _writeLock.Release(); }
    }
    private async Task ReadOutputAsync(Process process, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested && await process.StandardOutput.ReadLineAsync(token) is { } line)
            {
                try
                {
                    using var doc = JsonDocument.Parse(line); var root = doc.RootElement;
                    if (root.TryGetProperty("id", out var idValue) && idValue.TryGetInt64(out var id) && _pending.TryGetValue(id, out var tcs))
                    {
                        if (root.TryGetProperty("result", out var result)) tcs.TrySetResult(result.Clone());
                        else
                        {
                            long code = 0;
                            if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object &&
                                error.TryGetProperty("code", out var rpcCode) && rpcCode.ValueKind == JsonValueKind.Number)
                                rpcCode.TryGetInt64(out code);
                            tcs.TrySetException(new CodexRpcException(code));
                        }
                    }
                    else if (_monitor && root.TryGetProperty("method", out var method) && method.GetString() == "account/rateLimits/updated")
                    {
                        _log.Info("Rate-limit update received; requesting a full snapshot."); _ = RefreshAsync();
                    }
                }
                catch (JsonException) { _log.Info("Ignoring malformed App Server JSON."); }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { HandleDisconnected(process, DescribeError(ex)); }
    }
    private async Task ReadErrorsAsync(Process process, CancellationToken token)
    {
        try { await process.StandardError.BaseStream.CopyToAsync(Stream.Null, token); }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
    }
    private void HandleDisconnected(Process? source, string message)
    {
        lock (_stateGate)
        {
            if (_disposed || (source is not null && !ReferenceEquals(source, _process))) return;
            IsConnected = false;
        }
        _log.Info(message); StateChanged?.Invoke(message);
    }
    private static bool IsProcessRunning(Process? process)
    {
        if (process is null) return false;
        try { return !process.HasExited; }
        catch (InvalidOperationException) { return false; }
    }
    internal string ResolveCodexExecutable()
    {
        if (_activeExecutable is { } active && File.Exists(active)) return active;
        return ExecutableCandidates().FirstOrDefault() ?? throw new FileNotFoundException("No Codex executable found.");
    }

    private IReadOnlyList<string> ExecutableCandidates() => FindExecutables(
        _configuredExecutable,
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Environment.GetEnvironmentVariable("PATH"));

    internal static IReadOnlyList<string> FindExecutables(string? configured, string localAppData, string? path)
    {
        var candidates = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return;
            try
            {
                candidate = Environment.ExpandEnvironmentVariables(candidate.Trim().Trim('"'));
                if (!Path.IsPathFullyQualified(candidate)) return;
                candidate = Path.GetFullPath(candidate);
                if (File.Exists(candidate) && string.Equals(Path.GetExtension(candidate), ".exe", StringComparison.OrdinalIgnoreCase) &&
                    seen.Add(candidate)) candidates.Add(candidate);
            }
            catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { }
        }

        if (!string.IsNullOrWhiteSpace(configured))
        {
            var setting = Environment.ExpandEnvironmentVariables(configured.Trim().Trim('"'));
            Add(setting);
            if (Directory.Exists(setting))
                foreach (var suffix in new[] { "codex.exe", @"bin\codex.exe", @"resources\codex.exe", @"app\resources\codex.exe" })
                    Add(Path.Combine(setting, suffix));
        }
        // Stable per-user installation paths survive versioned WindowsApps package updates.
        Add(Path.Combine(localAppData, "Programs", "OpenAI", "Codex", "bin", "codex.exe"));
        foreach (var directory in (path ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var expanded = Environment.ExpandEnvironmentVariables(directory.Trim().Trim('"'));
            if (Path.IsPathFullyQualified(expanded)) Add(Path.Combine(expanded, "codex.exe"));
        }
        var legacyBin = Path.Combine(localAppData, "OpenAI", "Codex", "bin");
        Add(Path.Combine(legacyBin, "codex.exe"));
        try
        {
            if (Directory.Exists(legacyBin))
                foreach (var file in Directory.EnumerateFiles(legacyBin, "codex.exe", SearchOption.AllDirectories)
                    .OrderByDescending(File.GetLastWriteTimeUtc)) Add(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return candidates;
    }

    private Process StartCodexProcess()
    {
        var candidates = ExecutableCandidates();
        if (candidates.Count == 0) throw new FileNotFoundException("No Codex executable found.");
        System.ComponentModel.Win32Exception? lastError = null;
        _activeExecutable = null;
        foreach (var executable in candidates)
        {
            _log.Info("Using Codex executable: " + executable);
            var psi = new ProcessStartInfo(executable)
            {
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
                RedirectStandardError = true, CreateNoWindow = true, StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
            };
            psi.ArgumentList.Add("app-server");
            psi.ArgumentList.Add("--stdio");
            var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
            process.Exited += (_, _) => HandleDisconnected(process, "Codex App Server stopped.");
            try
            {
                if (!process.Start()) throw new InvalidOperationException("Codex App Server could not be started.");
                _activeExecutable = executable;
                return process;
            }
            catch (System.ComponentModel.Win32Exception error)
            {
                lastError = error;
                _log.Info($"Codex executable could not start (Windows error {error.NativeErrorCode}). Trying next location.");
                process.Dispose();
            }
        }
        throw lastError ?? new System.ComponentModel.Win32Exception(2);
    }

    private static string DescribeError(Exception ex) => ex switch
    {
        FileNotFoundException => "Codex CLI nem található. Ellenőrizd az EXE helyét a Beállításokban.",
        System.ComponentModel.Win32Exception error => $"A Codex CLI nem indítható (Windows-hiba {error.NativeErrorCode}).",
        CodexRpcException error => $"App Server kérés sikertelen (RPC {error.Code}).",
        _ => "App Server unavailable: " + ex.GetType().Name
    };
    public void Dispose()
    {
        Process? process;
        lock (_stateGate) { _disposed = true; process = _process; _process = null; }
        _stop.Cancel();
        try { if (IsProcessRunning(process)) process!.Kill(true); } catch { }
        process?.Dispose();
    }
}

internal sealed class CodexRpcException(long code) : Exception("Codex RPC failed.")
{
    public long Code { get; } = code;
}

