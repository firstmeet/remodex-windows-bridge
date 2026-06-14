using System.Text.Json;
using System.Reflection;
using RemodexWindows.BridgeRuntime;
using RemodexWindows.Models;

namespace RemodexWindows.Services;

public sealed class NativeBridgeControlService : IBridgeControlService
{
    private readonly AppSettingsStore _settingsStore;
    private AppSettings _settings;
    private LocalCodexThreadStore _threadStore;
    private LocalDiagnosticLogStore _logStore;
    private PairingPayloadStore _pairingStore;
    private TrustedDeviceStore _trustedDeviceStore;
    private readonly CodexRuntimeInspector _codexRuntimeInspector;
    private LocalCodexThreadActivationService _threadActivationService;
    private IWindowsBridgeServiceController _bridgeController;
    private readonly IRelayConnectivityProbe _relayProbe;
    private readonly Func<AppSettings, IWindowsBridgeServiceController> _controllerFactory;

    public NativeBridgeControlService(
        AppSettingsStore? settingsStore = null,
        IWindowsBridgeServiceController? bridgeController = null,
        LocalCodexThreadStore? threadStore = null,
        LocalDiagnosticLogStore? logStore = null,
        LocalCodexThreadActivationService? threadActivationService = null,
        IRelayConnectivityProbe? relayProbe = null,
        CodexRuntimeInspector? codexRuntimeInspector = null,
        Func<AppSettings, IWindowsBridgeServiceController>? controllerFactory = null)
    {
        _settingsStore = settingsStore ?? new AppSettingsStore();
        _settings = _settingsStore.Load();
        _controllerFactory = controllerFactory ?? CreateController;
        _bridgeController = bridgeController ?? _controllerFactory(_settings);
        _threadStore = threadStore ?? new LocalCodexThreadStore(_settings.SessionsDirectory);
        _logStore = logStore ?? new LocalDiagnosticLogStore(_settings.StateDirectory);
        _pairingStore = new PairingPayloadStore(_settings.StateDirectory);
        _trustedDeviceStore = new TrustedDeviceStore(_settings.StateDirectory);
        _threadActivationService = threadActivationService ?? new LocalCodexThreadActivationService(_settings.StateDirectory);
        _relayProbe = relayProbe ?? new RelayConnectivityProbe();
        _codexRuntimeInspector = codexRuntimeInspector ?? new CodexRuntimeInspector();
    }

    public async Task<BridgeStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        var status = await _bridgeController.GetStatusAsync(cancellationToken);
        var runtimeStatus = status.RuntimeStatus;
        var state = runtimeStatus?.State ?? WindowsBridgeConnectionState.Stopped;
        return new BridgeStatus(
            ConnectionStatus: state switch
            {
                WindowsBridgeConnectionState.Connected => "connected",
                WindowsBridgeConnectionState.Running => "running",
                WindowsBridgeConnectionState.Starting => "connecting",
                WindowsBridgeConnectionState.Error => "error",
                _ => "disconnected",
            },
            PairingState: status.PairingPayload is null ? "not paired" : "ready",
            CodexRuntimeState: state.ToString().ToLowerInvariant(),
            LastError: runtimeStatus?.LastError ?? "",
            RelayConfigured: !string.IsNullOrWhiteSpace(status.Config?.RelayUrl),
            PushServiceConfigured: !string.IsNullOrWhiteSpace(status.Config?.PushServiceUrl),
            CurrentVersion: CurrentVersion(),
            LastUpdatedAt: runtimeStatus?.UpdatedAt ?? DateTimeOffset.Now);
    }

    public async Task<BridgeCommandResult> StartBridgeAsync(CancellationToken cancellationToken = default)
    {
        await _bridgeController.ConfigureAndStartAsync(CreateBridgeConfig(_settings), cancellationToken);
        return new BridgeCommandResult(true, "Native Windows bridge started.", "");
    }

    public async Task<BridgeCommandResult> StopBridgeAsync(CancellationToken cancellationToken = default)
    {
        await _bridgeController.StopAsync(cancellationToken);
        return new BridgeCommandResult(true, "Native Windows bridge stopped.", "");
    }

    public async Task<BridgeCommandResult> RestartBridgeAsync(CancellationToken cancellationToken = default)
    {
        await _bridgeController.RestartAsync(cancellationToken);
        return new BridgeCommandResult(true, "Native Windows bridge restarted.", "");
    }

    public async Task<BridgeCommandResult> RefreshPairingAsync(CancellationToken cancellationToken = default)
    {
        await _bridgeController.ConfigureAndStartAsync(CreateBridgeConfig(_settings), cancellationToken);
        return new BridgeCommandResult(true, "Pairing QR is ready.", "");
    }

    public async Task<BridgeCommandResult> ResetPairingAsync(CancellationToken cancellationToken = default)
    {
        await _bridgeController.ResetPairingAsync(cancellationToken);
        return new BridgeCommandResult(true, "Saved pairing state was reset.", "");
    }

    public Task<BridgeCommandResult> ResumeLastThreadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_threadActivationService.OpenLastActiveThread());
    }

    public Task<BridgeCommandResult> ResumeThreadAsync(ThreadSummary thread, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(_threadActivationService.OpenThread(thread));
    }

    public Task<IReadOnlyList<ThreadSummary>> GetRecentThreadsAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult(_threadStore.ReadRecentThreads());
    }

    public async Task<IReadOnlyList<DiagnosticEntry>> GetDiagnosticsAsync(CancellationToken cancellationToken = default)
    {
        var status = await _bridgeController.GetStatusAsync(cancellationToken);
        var diagnostics = new List<DiagnosticEntry>
        {
            new("Bridge runtime", "Native", "Windows bridge runs inside Remodex; Node.js is not required."),
            new("Codex app-server", string.IsNullOrWhiteSpace(status.Config?.CodexEndpoint) ? "Local PATH" : "Configured endpoint", string.IsNullOrWhiteSpace(status.Config?.CodexEndpoint) ? "Remodex will start `codex app-server` from PATH. If your Codex install uses an npm shim, that dependency belongs to the Codex install, not the Windows bridge." : "Remodex connects to the configured Codex WebSocket endpoint instead of spawning a local process."),
            new("Connection", status.RuntimeStatus?.State.ToString().ToLowerInvariant() ?? "stopped", status.RuntimeStatus?.LastError ?? "No current error reported."),
            new("Remodex Windows", CurrentVersion(), "Native Windows companion build version."),
            new("Relay config", string.IsNullOrWhiteSpace(status.Config?.RelayUrl) ? "Not configured" : "Configured", string.IsNullOrWhiteSpace(status.Config?.RelayUrl) ? "Set a local relay URL in Settings before pairing from another device." : "Relay URL is configured locally; live session identifiers are not shown."),
            new("Push service", string.IsNullOrWhiteSpace(status.Config?.PushServiceUrl) ? "Not configured" : "Configured", string.IsNullOrWhiteSpace(status.Config?.PushServiceUrl) ? "Optional push service URL is empty." : "Push service URL is configured locally."),
            new("Pairing", status.PairingPayload is null ? "Missing" : "Ready", status.PairingPayload is null ? "Refresh pairing to create a QR payload." : $"Pairing code {status.PairingPayload.PairingCode} expires {status.PairingPayload.ExpiresAt.LocalDateTime:g}."),
            new("Startup diagnostics", File.Exists(StartupDiagnostics.LogPath) ? "Available" : "Empty", StartupDiagnostics.LogPath),
        };
        diagnostics.AddRange(_logStore.ReadLogDiagnostics());
        return diagnostics;
    }

    public async Task<IReadOnlyList<DiagnosticEntry>> RunDiagnosticsAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        var diagnostics = new List<DiagnosticEntry>(await GetDiagnosticsAsync(cancellationToken));
        diagnostics.RemoveAll(static diagnostic => diagnostic.Name == "Relay connectivity");

        var relayUrl = FirstNonEmpty(Environment.GetEnvironmentVariable("REMODEX_RELAY"), settings.RelayUrl);
        if (string.IsNullOrWhiteSpace(relayUrl))
        {
            diagnostics.Add(new DiagnosticEntry(
                "Relay connectivity",
                "Not configured",
                "Set a relay URL in Settings before running an end-to-end relay check."));
            return diagnostics;
        }

        var result = await _relayProbe.TestAsync(relayUrl, cancellationToken);
        diagnostics.Add(new DiagnosticEntry(
            "Relay connectivity",
            result.Ok ? "Reachable" : "Failed",
            result.Message));
        return diagnostics;
    }

    public PairingDisplay ReadPairingDisplay(string terminalOutput = "", string message = "")
    {
        var pairing = _pairingStore.ReadLatest(terminalOutput, message);
        return pairing.State == "Ready" ? pairing : pairing with
        {
            Message = string.IsNullOrWhiteSpace(message) ? "Refresh pairing to create a native Windows QR." : message,
        };
    }

    public TrustedDeviceSummary ReadTrustedDeviceSummary()
    {
        return _trustedDeviceStore.ReadSummary();
    }

    public CodexRuntimeSummary ReadCodexRuntimeSummary(AppSettings settings)
    {
        return _codexRuntimeInspector.Inspect(settings);
    }

    public AppSettings LoadSettings()
    {
        return _settings;
    }

    public async Task SaveSettingsAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var wasRunning = (await _bridgeController.GetStatusAsync(cancellationToken)).RuntimeRunning;
        if (wasRunning)
        {
            await _bridgeController.StopAsync(cancellationToken);
        }

        _settings = settings;
        _settingsStore.Save(settings);
        _bridgeController = _controllerFactory(settings);
        _threadStore = new LocalCodexThreadStore(settings.SessionsDirectory);
        _logStore = new LocalDiagnosticLogStore(settings.StateDirectory);
        _pairingStore = new PairingPayloadStore(settings.StateDirectory);
        _trustedDeviceStore = new TrustedDeviceStore(settings.StateDirectory);
        _threadActivationService = new LocalCodexThreadActivationService(settings.StateDirectory);
        if (wasRunning)
        {
            await _bridgeController.ConfigureAndStartAsync(CreateBridgeConfig(_settings), cancellationToken);
        }
    }

    public Task<RelayProbeResult> TestRelayAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _relayProbe.TestAsync(FirstNonEmpty(Environment.GetEnvironmentVariable("REMODEX_RELAY"), settings.RelayUrl), cancellationToken);
    }

    private static WindowsBridgeConfig CreateBridgeConfig(AppSettings settings)
    {
        return new WindowsBridgeConfig(
            StateDirectory: settings.StateDirectory,
            RelayUrl: FirstNonEmpty(Environment.GetEnvironmentVariable("REMODEX_RELAY"), settings.RelayUrl),
            PushServiceUrl: FirstNonEmpty(Environment.GetEnvironmentVariable("REMODEX_PUSH_SERVICE"), settings.PushServiceUrl),
            CodexEndpoint: FirstNonEmpty(Environment.GetEnvironmentVariable("REMODEX_CODEX_ENDPOINT"), settings.CodexEndpoint),
            KeepAwakeEnabled: settings.KeepAwakeEnabled);
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value))?.Trim() ?? "";
    }

    private static string CurrentVersion()
    {
        var assembly = typeof(NativeBridgeControlService).Assembly;
        return FirstNonEmpty(
            assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            assembly.GetName().Version?.ToString(),
            "dev");
    }

    private static IWindowsBridgeServiceController CreateController(AppSettings settings)
    {
        return new NativeWindowsBridgeServiceController(new FileBridgeRuntimeStateStore(settings.StateDirectory));
    }
}
