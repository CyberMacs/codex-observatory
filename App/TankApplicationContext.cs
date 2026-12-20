using OpenAIWorkTank.Bridge;
using OpenAIWorkTank.Codex;
using OpenAIWorkTank.Services;
using OpenAIWorkTank.Tray;
using OpenAIWorkTank.Observatory;

namespace OpenAIWorkTank.App;

public sealed class TankApplicationContext : ApplicationContext
{
    private readonly LogService _log = new();
    private readonly TrayController _tray;
    private readonly CodexAppServerClient _client;
    private readonly System.Windows.Forms.Timer _refreshTimer = new() { Interval = 60_000 };
    private readonly SynchronizationContext _ui;
    private readonly LocalBridge _bridge = LocalBridge.Current;
    private readonly ObservatoryService? _observatory;
    private readonly CancellationTokenSource _shutdown = new();
    private int _retrySeconds = 2;
    private bool _closing;
    private bool _reconnectScheduled;

    public TankApplicationContext()
    {
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _log.Info($"{ReleaseInfo.DisplayName} starting.");
        _tray = new TrayController();
        _client = new CodexAppServerClient(_log, configuredExecutable: ObservatoryService.ConfiguredExecutable(AppPaths.Root));
        _tray.RefreshRequested += () => _client.RefreshAsync();
        _tray.ExitRequested += Exit;
        _tray.SharingRequested += () => _observatory?.Open("Beállítások");
        try
        {
            _observatory = new ObservatoryService(AppPaths.Root, _bridge, _client);
            _tray.ObservatoryRequested += _observatory.Open;
            _tray.SyncRequested += _observatory.SyncAsync;
            _observatory.Alert += (title, body) => _ui.Post(_ => { if (!_closing) _tray.Notify(title, body); }, null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or DllNotFoundException or
            System.Text.Json.JsonException or EntryPointNotFoundException)
        {
            _log.Info("Observatory local storage unavailable.");
        }
        _client.QuotasUpdated += selection => _ui.Post(_ =>
        {
            if (_closing) return;
            _retrySeconds = 2;
            _tray.Update(selection);
        }, null);
        _client.StateChanged += state => _ui.Post(_ => OnStateChanged(state), null);
        _refreshTimer.Tick += async (_, _) => await _client.RefreshAsync();
        _refreshTimer.Start();
        _ = _client.StartAsync();
    }

    private void OnStateChanged(string state)
    {
        if (_closing) return;
        _tray.SetState(state);
        if (!_client.IsConnected && !_reconnectScheduled)
        {
            _reconnectScheduled = true;
            var wait = _retrySeconds;
            _retrySeconds = _retrySeconds switch { 2 => 5, 5 => 15, 15 => 30, _ => 60 };
            var timer = new System.Windows.Forms.Timer { Interval = wait * 1000 };
            timer.Tick += async (_, _) =>
            {
                timer.Stop();
                timer.Dispose();
                _reconnectScheduled = false;
                if (!_closing) await _client.StartAsync();
            };
            timer.Start();
        }
    }

    private void Exit()
    {
        _closing = true;
        _shutdown.Cancel();
        _refreshTimer.Dispose();
        _observatory?.Dispose();
        _client.Dispose();
        _tray.Dispose();
        ExitThread();
    }
}

