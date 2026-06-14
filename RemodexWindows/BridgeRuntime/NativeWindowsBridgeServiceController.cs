using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using RemodexWindows.Services;

namespace RemodexWindows.BridgeRuntime;

public sealed class NativeWindowsBridgeServiceController(
    IBridgeRuntimeStateStore stateStore,
    IRelayClientFactory? relayClientFactory = null,
    Func<DateTimeOffset>? now = null,
    TimeSpan? runtimeRestartDelay = null,
    ILocalSystemService? localSystemService = null)
    : IWindowsBridgeServiceController
{
    private const int PairingCodeLength = 10;
    private static readonly TimeSpan PairingLifetime = TimeSpan.FromMinutes(5);
    private readonly Func<DateTimeOffset> _now = now ?? (() => DateTimeOffset.Now);
    private readonly IRelayClientFactory _relayClientFactory = relayClientFactory ?? new WebSocketRelayClientFactory();
    private readonly TimeSpan _runtimeRestartDelay = runtimeRestartDelay ?? TimeSpan.FromSeconds(2);
    private readonly ILocalSystemService _localSystemService = localSystemService ?? new LocalSystemService();
    private CancellationTokenSource? _runtimeCts;
    private Task? _runtimeTask;
    private bool _keepAwakeApplied;

    public async Task ConfigureAndStartAsync(WindowsBridgeConfig config, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await StopRuntimeHostAsync(cancellationToken);
        ApplyKeepAwake(config.KeepAwakeEnabled);
        stateStore.SaveConfig(config);
        stateStore.SaveRuntimeStatus(new WindowsBridgeRuntimeStatus(
            WindowsBridgeConnectionState.Starting,
            ProcessId: Environment.ProcessId,
            UpdatedAt: _now()));

        var pairing = CreatePairingPayload(config);
        stateStore.SavePairingPayload(pairing);
        stateStore.SaveRuntimeStatus(new WindowsBridgeRuntimeStatus(
            WindowsBridgeConnectionState.Running,
            ProcessId: Environment.ProcessId,
            LastError: string.IsNullOrWhiteSpace(config.RelayUrl) ? "Relay is not configured yet." : null,
            SessionId: pairing.SessionId,
            UpdatedAt: _now()));
        stateStore.AppendLog("Native Windows bridge runtime started.");
        StartRuntimeHost(config, pairing);
    }

    public async Task RestartAsync(CancellationToken cancellationToken = default)
    {
        var config = stateStore.LoadConfig() ?? throw new InvalidOperationException("Bridge is not configured yet.");
        await StopAsync(cancellationToken);
        await ConfigureAndStartAsync(config, cancellationToken);
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await StopRuntimeHostAsync(cancellationToken);
        ClearKeepAwakeIfNeeded();
        stateStore.ClearTransientRuntimeState();
        stateStore.SaveRuntimeStatus(new WindowsBridgeRuntimeStatus(
            WindowsBridgeConnectionState.Stopped,
            UpdatedAt: _now()));
        stateStore.AppendLog("Native Windows bridge runtime stopped.");
    }

    public async Task ResetPairingAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await StopRuntimeHostAsync(cancellationToken);
        ClearKeepAwakeIfNeeded();
        stateStore.RevokeTrust();
        stateStore.SaveRuntimeStatus(new WindowsBridgeRuntimeStatus(
            WindowsBridgeConnectionState.Stopped,
            UpdatedAt: _now()));
    }

    public Task<WindowsBridgeServiceStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var runtimeStatus = stateStore.LoadRuntimeStatus();
        return Task.FromResult(new WindowsBridgeServiceStatus(
            RuntimeRunning: (_runtimeTask is { IsCompleted: false } && runtimeStatus?.State != WindowsBridgeConnectionState.Stopped) ||
                runtimeStatus?.State is WindowsBridgeConnectionState.Running or WindowsBridgeConnectionState.Connected,
            RuntimeStatus: runtimeStatus,
            Config: stateStore.LoadConfig(),
            PairingPayload: stateStore.LoadPairingPayload()));
    }

    private void ApplyKeepAwake(bool enabled)
    {
        if (enabled)
        {
            _localSystemService.KeepDisplayAwake();
            _keepAwakeApplied = true;
            return;
        }

        ClearKeepAwakeIfNeeded();
    }

    private void ClearKeepAwakeIfNeeded()
    {
        if (!_keepAwakeApplied)
        {
            return;
        }

        _localSystemService.ClearKeepAwake();
        _keepAwakeApplied = false;
    }

    private WindowsBridgePairingPayload CreatePairingPayload(WindowsBridgeConfig config)
    {
        var createdAt = _now();
        var sessionId = CreateToken(24);
        var expiresAt = createdAt.Add(PairingLifetime);
        var payload = new Dictionary<string, object?>
        {
            ["v"] = NativeSecureTransport.PairingQrVersion,
            ["platform"] = "windows",
            ["sessionId"] = sessionId,
            ["relay"] = string.IsNullOrWhiteSpace(config.RelayUrl) ? null : config.RelayUrl,
            ["pushService"] = string.IsNullOrWhiteSpace(config.PushServiceUrl) ? null : config.PushServiceUrl,
            ["expiresAt"] = expiresAt.ToUnixTimeMilliseconds(),
            ["displayName"] = Environment.MachineName,
        };
        var identity = stateStore.LoadOrCreateDeviceIdentity();
        payload["macDeviceId"] = identity.DeviceId;
        payload["macIdentityPublicKey"] = identity.IdentityPublicKey;
        var pairingUrl = $"remodex://pair?payload={Uri.EscapeDataString(JsonSerializer.Serialize(payload))}";
        return new WindowsBridgePairingPayload(
            SessionId: sessionId,
            PairingUrl: pairingUrl,
            CreatedAt: createdAt,
            ExpiresAt: expiresAt,
            PairingCode: CreatePairingCode(),
            Payload: payload);
    }

    private static string CreateToken(int byteCount)
    {
        return Convert.ToBase64String(RandomNumberGenerator.GetBytes(byteCount))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    private static string CreatePairingCode()
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
        Span<byte> bytes = stackalloc byte[PairingCodeLength];
        RandomNumberGenerator.Fill(bytes);
        return string.Concat(bytes.ToArray().Select(static value => alphabet[value % alphabet.Length]));
    }

    private void StartRuntimeHost(WindowsBridgeConfig config, WindowsBridgePairingPayload pairing)
    {
        if (string.IsNullOrWhiteSpace(config.RelayUrl))
        {
            return;
        }

        _runtimeCts = new CancellationTokenSource();
        _runtimeTask = Task.Run(
            () => RunSupervisedRuntimeHostAsync(config, pairing, _runtimeCts.Token),
            CancellationToken.None);
    }

    private async Task StopRuntimeHostAsync(CancellationToken cancellationToken)
    {
        var runtimeCts = _runtimeCts;
        var runtimeTask = _runtimeTask;
        _runtimeCts = null;
        _runtimeTask = null;
        if (runtimeCts is null)
        {
            return;
        }

        await runtimeCts.CancelAsync();
        if (runtimeTask is not null)
        {
            try
            {
                await runtimeTask.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
            }
        }

        runtimeCts.Dispose();
    }

    private async Task RunSupervisedRuntimeHostAsync(
        WindowsBridgeConfig config,
        WindowsBridgePairingPayload pairing,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var host = new NativeBridgeRuntimeHost(stateStore, _relayClientFactory, now: _now);
                await host.RunAsync(config, pairing, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                stateStore.SaveRuntimeStatus(new WindowsBridgeRuntimeStatus(
                    WindowsBridgeConnectionState.Error,
                    ProcessId: Environment.ProcessId,
                    LastError: ex.Message,
                    SessionId: pairing.SessionId,
                    UpdatedAt: _now()));
                stateStore.AppendLog($"Native bridge runtime supervisor error: {ex.Message}");
            }

            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            stateStore.AppendLog("Native Windows bridge runtime ended; reconnecting shortly.");
            try
            {
                await Task.Delay(_runtimeRestartDelay, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
        }
    }
}
