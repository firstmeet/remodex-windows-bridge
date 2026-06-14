namespace RemodexWindows.BridgeRuntime;

public enum WindowsBridgeConnectionState
{
    Stopped,
    Starting,
    Running,
    Connected,
    Disconnected,
    Error,
}

public sealed record WindowsBridgeConfig(
    string StateDirectory,
    string RelayUrl,
    string? PushServiceUrl,
    string? CodexEndpoint,
    bool KeepAwakeEnabled);

public sealed record WindowsBridgeRuntimeStatus(
    WindowsBridgeConnectionState State,
    int? ProcessId = null,
    string? LastError = null,
    string? SessionId = null,
    DateTimeOffset? UpdatedAt = null);

public sealed record WindowsBridgePairingPayload(
    string SessionId,
    string PairingUrl,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    string PairingCode,
    IReadOnlyDictionary<string, object?> Payload);

public sealed record WindowsBridgeDeviceIdentity(
    string DeviceId,
    string IdentityPublicKey,
    string IdentityPrivateKey,
    IReadOnlyDictionary<string, string>? TrustedPhones = null);

public sealed record WindowsBridgeServiceStatus(
    bool RuntimeRunning,
    WindowsBridgeRuntimeStatus? RuntimeStatus,
    WindowsBridgeConfig? Config,
    WindowsBridgePairingPayload? PairingPayload)
{
    public object ToSafeOutput() => new
    {
        runtimeRunning = RuntimeRunning,
        runtimeStatus = RuntimeStatus is null
            ? null
            : new
            {
                state = RuntimeStatus.State.ToString(),
                processId = RuntimeStatus.ProcessId,
                lastError = RuntimeStatus.LastError,
                updatedAt = RuntimeStatus.UpdatedAt,
            },
        config = Config is null
            ? null
            : new
            {
                stateDirectory = Config.StateDirectory,
                relayConfigured = !string.IsNullOrWhiteSpace(Config.RelayUrl),
                pushServiceConfigured = !string.IsNullOrWhiteSpace(Config.PushServiceUrl),
                codexEndpointConfigured = !string.IsNullOrWhiteSpace(Config.CodexEndpoint),
                keepAwakeEnabled = Config.KeepAwakeEnabled,
            },
        pairing = PairingPayload is null
            ? null
            : new
            {
                available = true,
                createdAt = PairingPayload.CreatedAt,
                expiresAt = PairingPayload.ExpiresAt,
                pairingCode = PairingPayload.PairingCode,
            },
    };
}

public interface IWindowsBridgeServiceController
{
    Task ConfigureAndStartAsync(WindowsBridgeConfig config, CancellationToken cancellationToken = default);

    Task RestartAsync(CancellationToken cancellationToken = default);

    Task StopAsync(CancellationToken cancellationToken = default);

    Task ResetPairingAsync(CancellationToken cancellationToken = default);

    Task<WindowsBridgeServiceStatus> GetStatusAsync(CancellationToken cancellationToken = default);
}

public interface IBridgeRuntimeStateStore
{
    WindowsBridgeConfig? LoadConfig();

    void SaveConfig(WindowsBridgeConfig config);

    WindowsBridgeRuntimeStatus? LoadRuntimeStatus();

    void SaveRuntimeStatus(WindowsBridgeRuntimeStatus status);

    WindowsBridgePairingPayload? LoadPairingPayload();

    void SavePairingPayload(WindowsBridgePairingPayload payload);

    WindowsBridgeDeviceIdentity LoadOrCreateDeviceIdentity();

    void SaveDeviceIdentity(WindowsBridgeDeviceIdentity identity);

    IReadOnlyList<string> ReadLogTail();

    void AppendLog(string message);

    void ClearTransientRuntimeState();

    void RevokeTrust();
}

public interface IRelayClient : IAsyncDisposable
{
    Task ConnectAsync(Uri uri, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken);

    Task<string?> ReceiveTextAsync(CancellationToken cancellationToken);

    Task SendTextAsync(string message, CancellationToken cancellationToken);
}

public interface IRelayClientFactory
{
    IRelayClient CreateClient();
}

public interface ICodexTransport : IAsyncDisposable
{
    Task StartAsync(CancellationToken cancellationToken);

    Task SendAsync(string message, CancellationToken cancellationToken);

    event EventHandler<string>? MessageReceived;

    event EventHandler<string>? TransportError;

    event EventHandler? Closed;
}

public interface ICodexTransportFactory
{
    ICodexTransport CreateTransport();
}
