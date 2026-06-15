using System.Text.Json;

namespace RemodexWindows.BridgeRuntime;

public sealed class NativeBridgeRuntimeHost
{
    private readonly IBridgeRuntimeStateStore _stateStore;
    private readonly IRelayClientFactory _relayClientFactory;
    private readonly Func<DateTimeOffset> _now;
    private readonly ICodexTransportFactory? _codexTransportFactory;
    private readonly NativeNotificationsService _notificationsService;
    private readonly LocalJsonRpcHandler _localJsonRpcHandler;
    private readonly NativeAccountLoginState _accountLoginState;
    private readonly HashSet<string> _forwardedInitializeRequestIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _relaySanitizedRequestMethodsById = new(StringComparer.Ordinal);
    private bool _codexHandshakeWarm;
    private bool _restartRequested;

    public NativeBridgeRuntimeHost(
        IBridgeRuntimeStateStore stateStore,
        IRelayClientFactory relayClientFactory,
        ICodexTransportFactory? codexTransportFactory = null,
        LocalJsonRpcHandler? localJsonRpcHandler = null,
        NativeNotificationsService? notificationsService = null,
        NativeAccountLoginState? accountLoginState = null,
        Func<DateTimeOffset>? now = null)
    {
        _stateStore = stateStore;
        _relayClientFactory = relayClientFactory;
        _now = now ?? (() => DateTimeOffset.Now);
        _codexTransportFactory = codexTransportFactory;
        _notificationsService = notificationsService ?? new NativeNotificationsService(stateStore.LoadConfig, stateStore.LoadPairingPayload);
        _accountLoginState = accountLoginState ?? new NativeAccountLoginState(_now);
        _localJsonRpcHandler = localJsonRpcHandler ?? new LocalJsonRpcHandler(
            desktopService: new NativeDesktopService(
                stateStore: stateStore,
                requestBridgeRestart: () => _restartRequested = true),
            accountService: new NativeAccountService(loginState: _accountLoginState),
            notificationsService: _notificationsService);
    }

    public async Task RunAsync(
        WindowsBridgeConfig config,
        WindowsBridgePairingPayload pairing,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(config.RelayUrl))
        {
            _stateStore.SaveRuntimeStatus(new WindowsBridgeRuntimeStatus(
                WindowsBridgeConnectionState.Running,
                ProcessId: Environment.ProcessId,
                LastError: "Relay is not configured yet.",
                SessionId: pairing.SessionId,
                UpdatedAt: _now()));
            _stateStore.AppendLog("Native bridge runtime is waiting for local relay configuration.");
            return;
        }

        await using var relay = _relayClientFactory.CreateClient();
        await using var codex = (_codexTransportFactory ?? new CodexAppServerTransportFactory(config.CodexEndpoint)).CreateTransport();
        var codexRequestClient = new CodexRequestClient(codex);
        var relayUri = BuildRelaySessionUri(config.RelayUrl, pairing.SessionId);
        try
        {
            var secureTransport = new NativeSecureTransport(
                pairing.SessionId,
                _stateStore.LoadOrCreateDeviceIdentity(),
                pairing,
                _now,
                _stateStore.SaveDeviceIdentity);
            _stateStore.SaveRuntimeStatus(new WindowsBridgeRuntimeStatus(
                WindowsBridgeConnectionState.Starting,
                ProcessId: Environment.ProcessId,
                SessionId: pairing.SessionId,
                UpdatedAt: _now()));
            secureTransport.BindLiveSendWireMessage(message => SendRelayTextAsync(relay, message, cancellationToken));
            codex.MessageReceived += async (_, payloadText) =>
            {
                try
                {
                    if (codexRequestClient.TryHandleMessage(payloadText))
                    {
                        await Task.CompletedTask;
                        return;
                    }

                    TrackCodexHandshakeResponse(payloadText);
                    _accountLoginState.ObserveCodexMessage(payloadText);
                    payloadText = SanitizeRelayBoundCodexMessage(payloadText);
                    await TrackPushCompletionAsync(payloadText, cancellationToken);
                    secureTransport.QueueOutboundApplicationMessage(
                        payloadText,
                        message => SendRelayTextAsync(relay, message, cancellationToken),
                        cancellationToken);
                    await Task.CompletedTask;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                }
                catch (Exception ex)
                {
                    _stateStore.AppendLog($"Ignored Codex outbound bridge message after disconnect: {ex.Message}");
                }
            };
            codex.TransportError += (_, error) =>
            {
                var level = ClassifyCodexTransportLogLevel(error);
                _stateStore.AppendLog($"Codex app-server {level}: {error}");
            };
            await relay.ConnectAsync(relayUri, BuildRelayHeaders(pairing), cancellationToken);
            await codex.StartAsync(cancellationToken);
            _stateStore.SaveRuntimeStatus(new WindowsBridgeRuntimeStatus(
                WindowsBridgeConnectionState.Connected,
                ProcessId: Environment.ProcessId,
                SessionId: pairing.SessionId,
                UpdatedAt: _now()));
            _stateStore.AppendLog($"Connected native Windows bridge relay at {RedactRelayUri(relayUri)}.");

            while (!cancellationToken.IsCancellationRequested)
            {
                var message = await relay.ReceiveTextAsync(cancellationToken);
                if (message is null)
                {
                    break;
                }

                await HandleRelayMessageAsync(relay, codex, codexRequestClient, secureTransport, message, cancellationToken);
                if (_restartRequested)
                {
                    break;
                }
            }

            _stateStore.SaveRuntimeStatus(new WindowsBridgeRuntimeStatus(
                WindowsBridgeConnectionState.Disconnected,
                ProcessId: Environment.ProcessId,
                SessionId: pairing.SessionId,
                UpdatedAt: _now()));
            _stateStore.AppendLog("Native Windows bridge relay disconnected.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _stateStore.SaveRuntimeStatus(new WindowsBridgeRuntimeStatus(
                WindowsBridgeConnectionState.Stopped,
                UpdatedAt: _now()));
        }
        catch (Exception ex)
        {
            _stateStore.SaveRuntimeStatus(new WindowsBridgeRuntimeStatus(
                WindowsBridgeConnectionState.Error,
                ProcessId: Environment.ProcessId,
                LastError: ex.Message,
                SessionId: pairing.SessionId,
                UpdatedAt: _now()));
            _stateStore.AppendLog($"Native bridge relay error: {ex.Message}");
        }
    }

    public static Uri BuildRelaySessionUri(string relayUrl, string sessionId)
    {
        var trimmedRelay = relayUrl.TrimEnd('/');
        return new Uri($"{trimmedRelay}/{Uri.EscapeDataString(sessionId)}");
    }

    private static string ClassifyCodexTransportLogLevel(string message)
    {
        if (message.StartsWith("INFO:", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("\"level\":\"INFO\"", StringComparison.OrdinalIgnoreCase))
        {
            return "info";
        }

        if (message.StartsWith("WARNING:", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("\"level\":\"WARN\"", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("\"level\":\"WARNING\"", StringComparison.OrdinalIgnoreCase))
        {
            return "warning";
        }

        return "error";
    }

    private static IReadOnlyDictionary<string, string> BuildRelayHeaders(WindowsBridgePairingPayload pairing)
    {
        return new Dictionary<string, string>
        {
            ["x-role"] = "mac",
            ["x-pairing-code"] = pairing.PairingCode,
            ["x-pairing-version"] = ReadPayloadValue(pairing, "v"),
            ["x-pairing-expires-at"] = ReadPayloadValue(pairing, "expiresAt"),
        };
    }

    private async Task HandleRelayMessageAsync(
        IRelayClient relay,
        ICodexTransport codex,
        CodexRequestClient codexRequestClient,
        NativeSecureTransport secureTransport,
        string message,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        using var document = JsonDocument.Parse(message);
        var root = document.RootElement;
        if (root.TryGetProperty("kind", out var kindElement) &&
            kindElement.ValueKind == JsonValueKind.String &&
            kindElement.GetString() == "ping")
        {
            await relay.SendTextAsync("""{"kind":"pong"}""", cancellationToken);
            return;
        }

        secureTransport.HandleIncomingWireMessage(
            message,
            controlMessage => SendRelayTextAsync(relay, JsonSerializer.Serialize(controlMessage), cancellationToken),
            payloadText => SafeHandleApplicationMessageAsync(payloadText, codex, codexRequestClient, secureTransport, relay, cancellationToken),
            cancellationToken);
    }

    private async Task SafeHandleApplicationMessageAsync(
        string payloadText,
        ICodexTransport codex,
        CodexRequestClient codexRequestClient,
        NativeSecureTransport secureTransport,
        IRelayClient relay,
        CancellationToken cancellationToken)
    {
        try
        {
            await HandleApplicationMessageAsync(payloadText, codex, codexRequestClient, secureTransport, relay, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _stateStore.AppendLog($"Ignored relay application message after disconnect: {ex.Message}");
        }
    }

    private async Task HandleApplicationMessageAsync(
        string payloadText,
        ICodexTransport codex,
        CodexRequestClient codexRequestClient,
        NativeSecureTransport secureTransport,
        IRelayClient relay,
        CancellationToken cancellationToken)
    {
        var handshakeResponse = HandleBridgeManagedHandshakeMessage(payloadText);
        if (!string.IsNullOrWhiteSpace(handshakeResponse))
        {
            secureTransport.QueueOutboundApplicationMessage(
                handshakeResponse,
                message => SendRelayTextAsync(relay, message, cancellationToken),
                cancellationToken);
            return;
        }

        if (IsBridgeManagedHandshakeNotification(payloadText))
        {
            return;
        }

        if (_localJsonRpcHandler.CanHandle(payloadText))
        {
            var response = await _localJsonRpcHandler.HandleAsync(payloadText, codexRequestClient, cancellationToken);
            if (!string.IsNullOrWhiteSpace(response))
            {
                secureTransport.QueueOutboundApplicationMessage(
                    response,
                    message => SendRelayTextAsync(relay, message, cancellationToken),
                    cancellationToken);
            }

            return;
        }

        TrackRelaySanitizedRequest(payloadText);
        await codex.SendAsync(payloadText, cancellationToken);
    }

    private async Task SendRelayTextAsync(IRelayClient relay, string message, CancellationToken cancellationToken)
    {
        try
        {
            await relay.SendTextAsync(message, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _stateStore.AppendLog($"Skipped relay send after disconnect: {ex.Message}");
        }
    }

    private string? HandleBridgeManagedHandshakeMessage(string payloadText)
    {
        if (!TryReadJsonRpcMethodAndId(payloadText, out var method, out var id) ||
            method != "initialize" ||
            id is null)
        {
            return null;
        }

        if (!_codexHandshakeWarm)
        {
            _forwardedInitializeRequestIds.Add(id);
            return null;
        }

        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["id"] = id,
            ["result"] = new { bridgeManaged = true },
        });
    }

    private bool IsBridgeManagedHandshakeNotification(string payloadText)
    {
        return TryReadJsonRpcMethodAndId(payloadText, out var method, out _) &&
            method == "initialized" &&
            _codexHandshakeWarm;
    }

    private void TrackCodexHandshakeResponse(string payloadText)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadText);
            var root = document.RootElement;
            var id = ReadJsonRpcId(root);
            if (string.IsNullOrWhiteSpace(id) || !_forwardedInitializeRequestIds.Remove(id))
            {
                return;
            }

            if (root.TryGetProperty("result", out var resultElement) && resultElement.ValueKind != JsonValueKind.Undefined)
            {
                _codexHandshakeWarm = true;
                return;
            }

            if (root.TryGetProperty("error", out var errorElement) &&
                errorElement.ValueKind == JsonValueKind.Object &&
                errorElement.TryGetProperty("message", out var messageElement) &&
                messageElement.ValueKind == JsonValueKind.String &&
                (messageElement.GetString() ?? "").Contains("already initialized", StringComparison.OrdinalIgnoreCase))
            {
                _codexHandshakeWarm = true;
            }
        }
        catch (JsonException)
        {
        }
    }

    private static bool TryReadJsonRpcMethodAndId(string payloadText, out string method, out string? id)
    {
        method = "";
        id = null;
        try
        {
            using var document = JsonDocument.Parse(payloadText);
            var root = document.RootElement;
            if (!root.TryGetProperty("method", out var methodElement) ||
                methodElement.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            method = methodElement.GetString()?.Trim() ?? "";
            id = ReadJsonRpcId(root);
            return !string.IsNullOrWhiteSpace(method);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? ReadJsonRpcId(JsonElement root)
    {
        if (!root.TryGetProperty("id", out var idElement))
        {
            return null;
        }

        return idElement.ValueKind switch
        {
            JsonValueKind.String => idElement.GetString(),
            JsonValueKind.Number => idElement.GetRawText(),
            _ => null,
        };
    }

    private void TrackRelaySanitizedRequest(string payloadText)
    {
        if (!TryReadJsonRpcMethodAndId(payloadText, out var method, out var id) ||
            id is null ||
            method is not ("thread/list" or "thread/read" or "thread/resume" or "thread/turns/list"))
        {
            return;
        }

        _relaySanitizedRequestMethodsById[id] = method;
    }

    private string SanitizeRelayBoundCodexMessage(string payloadText)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadText);
            var id = ReadJsonRpcId(document.RootElement);
            if (string.IsNullOrWhiteSpace(id))
            {
                return RelayHistorySanitizer.SanitizeNotificationForRelay(payloadText);
            }

            if (!_relaySanitizedRequestMethodsById.Remove(id, out var requestMethod))
            {
                return payloadText;
            }

            return RelayHistorySanitizer.SanitizeForRelay(payloadText, requestMethod);
        }
        catch (JsonException)
        {
            return payloadText;
        }
    }

    private async Task TrackPushCompletionAsync(string payloadText, CancellationToken cancellationToken)
    {
        try
        {
            await _notificationsService.TrackOutboundAsync(payloadText, cancellationToken);
        }
        catch (Exception ex) when (ex is NativeNotificationsException or HttpRequestException or TaskCanceledException)
        {
            _stateStore.AppendLog($"Push completion notification skipped: {ex.Message}");
        }
    }

    private static string ReadPayloadValue(WindowsBridgePairingPayload pairing, string key)
    {
        if (!pairing.Payload.TryGetValue(key, out var value) || value is null)
        {
            return "";
        }

        return value switch
        {
            JsonElement element when element.ValueKind == JsonValueKind.String => element.GetString() ?? "",
            JsonElement element => element.ToString(),
            _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "",
        };
    }

    private static string RedactRelayUri(Uri uri)
    {
        var baseUri = uri.GetLeftPart(UriPartial.Authority);
        return $"{baseUri}/[session]";
    }
}
