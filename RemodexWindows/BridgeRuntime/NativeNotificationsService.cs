using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace RemodexWindows.BridgeRuntime;

public sealed class NativeNotificationsService(
    Func<WindowsBridgeConfig?>? configProvider = null,
    Func<WindowsBridgePairingPayload?>? pairingProvider = null,
    HttpClient? httpClient = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private readonly Func<WindowsBridgeConfig?> _configProvider = configProvider ?? (() => null);
    private readonly Func<WindowsBridgePairingPayload?> _pairingProvider = pairingProvider ?? (() => null);
    private readonly HttpClient _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
    private readonly Dictionary<string, DateTimeOffset> _completionDedupe = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _threadTitleById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _threadIdByTurnId = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PushTurnState> _turnStateByKey = new(StringComparer.Ordinal);

    public async Task<PushRegistrationResult> RegisterPushAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var config = _configProvider();
        var baseUrl = config?.PushServiceUrl?.Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return new PushRegistrationResult(Ok: false, Skipped: true, AlertsEnabled: null, ApnsEnvironment: null);
        }

        var deviceToken = FirstString(parameters, "deviceToken", "device_token");
        if (string.IsNullOrWhiteSpace(deviceToken))
        {
            throw new NativeNotificationsException("missing_device_token", "notifications/push/register requires a deviceToken.");
        }

        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri) || baseUri.Scheme is not ("http" or "https"))
        {
            throw new NativeNotificationsException("push_service_unavailable", "The configured push service URL is not valid.");
        }

        var alertsEnabled = Bool(parameters, "alertsEnabled");
        var apnsEnvironment = FirstString(parameters, "appEnvironment") == "development" ? "development" : "production";
        var pairing = _pairingProvider();
        var payload = new Dictionary<string, object?>
        {
            ["sessionId"] = pairing?.SessionId,
            ["deviceToken"] = deviceToken,
            ["alertsEnabled"] = alertsEnabled,
            ["apnsEnvironment"] = apnsEnvironment,
        };
        var notificationSecret = ReadPairingString(pairing, "notificationSecret");
        if (!string.IsNullOrWhiteSpace(notificationSecret))
        {
            payload["notificationSecret"] = notificationSecret;
        }
        var requestUri = new Uri(baseUri, "/v1/push/session/register-device");
        using var content = new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json");
        try
        {
            using var response = await _httpClient.PostAsync(requestUri, content, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new NativeNotificationsException("push_registration_failed", $"Push registration failed with HTTP {(int)response.StatusCode}.");
            }
        }
        catch (NativeNotificationsException)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new NativeNotificationsException("push_registration_failed", ex.Message);
        }

        return new PushRegistrationResult(Ok: true, Skipped: false, AlertsEnabled: alertsEnabled, ApnsEnvironment: apnsEnvironment);
    }

    public async Task<PushCompletionResult> NotifyCompletionAsync(PushCompletionRequest request, CancellationToken cancellationToken)
    {
        var config = _configProvider();
        var baseUrl = config?.PushServiceUrl?.Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return new PushCompletionResult(Ok: false, Skipped: true);
        }

        if (string.IsNullOrWhiteSpace(request.ThreadId))
        {
            return new PushCompletionResult(Ok: false, Skipped: true);
        }

        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri) || baseUri.Scheme is not ("http" or "https"))
        {
            throw new NativeNotificationsException("push_service_unavailable", "The configured push service URL is not valid.");
        }

        var pairing = _pairingProvider();
        var result = string.IsNullOrWhiteSpace(request.Result) ? "completed" : request.Result;
        var dedupeKey = CompletionDedupeKey(pairing?.SessionId, request.ThreadId, request.TurnId, result);
        if (ShouldSuppressCompletion(dedupeKey))
        {
            return new PushCompletionResult(Ok: false, Skipped: true);
        }

        var payload = new Dictionary<string, object?>
        {
            ["sessionId"] = pairing?.SessionId,
            ["threadId"] = request.ThreadId,
            ["turnId"] = request.TurnId,
            ["result"] = result,
            ["title"] = string.IsNullOrWhiteSpace(request.Title) ? "New Thread" : request.Title,
            ["body"] = string.IsNullOrWhiteSpace(request.Body) ? (result == "failed" ? "Run failed" : "Response ready") : request.Body,
            ["dedupeKey"] = dedupeKey,
        };
        var notificationSecret = ReadPairingString(pairing, "notificationSecret");
        if (!string.IsNullOrWhiteSpace(notificationSecret))
        {
            payload["notificationSecret"] = notificationSecret;
        }

        var requestUri = new Uri(baseUri, "/v1/push/session/notify-completion");
        using var content = new StringContent(JsonSerializer.Serialize(payload, JsonOptions), Encoding.UTF8, "application/json");
        try
        {
            using var response = await _httpClient.PostAsync(requestUri, content, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                throw new NativeNotificationsException("push_completion_failed", $"Push completion failed with HTTP {(int)response.StatusCode}.");
            }
        }
        catch (NativeNotificationsException)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new NativeNotificationsException("push_completion_failed", ex.Message);
        }

        RememberCompletionDedupe(dedupeKey);
        return new PushCompletionResult(Ok: true, Skipped: false);
    }

    public async Task<PushCompletionResult> TrackOutboundAsync(string payloadText, CancellationToken cancellationToken)
    {
        if (!TryReadCompletion(payloadText, out var request))
        {
            return new PushCompletionResult(Ok: false, Skipped: true);
        }

        return await NotifyCompletionAsync(request, cancellationToken);
    }

    private static string FirstString(JsonElement parameters, params string[] names)
    {
        if (parameters.ValueKind != JsonValueKind.Object)
        {
            return "";
        }

        foreach (var name in names)
        {
            if (parameters.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
            {
                var text = value.GetString()?.Trim() ?? "";
                if (!string.IsNullOrWhiteSpace(text))
                {
                    return text;
                }
            }
        }

        return "";
    }

    private static bool Bool(JsonElement parameters, string name)
    {
        return parameters.ValueKind == JsonValueKind.Object &&
            parameters.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.True;
    }

    private static bool ReadBool(JsonElement? parameters, string name)
    {
        return parameters is { ValueKind: JsonValueKind.Object } value &&
            value.TryGetProperty(name, out var child) &&
            child.ValueKind == JsonValueKind.True;
    }

    private bool TryReadCompletion(string payloadText, out PushCompletionRequest request)
    {
        request = new PushCompletionRequest("", null, null, null, null);
        try
        {
            using var document = JsonDocument.Parse(payloadText);
            var root = document.RootElement;
            var method = ReadString(root, "method");
            if (string.IsNullOrWhiteSpace(method))
            {
                return false;
            }

            var parameters = root.TryGetProperty("params", out var paramsElement) && paramsElement.ValueKind == JsonValueKind.Object
                ? paramsElement
                : default;
            var eventObject = ReadObject(parameters, "event") ?? ReadObject(parameters, "msg");
            var threadId = FirstNonEmpty(
                ReadString(parameters, "threadId"),
                ReadString(parameters, "thread_id"),
                ReadString(parameters, "conversationId"),
                ReadString(parameters, "conversation_id"),
                ReadNestedString(parameters, "thread", "id"),
                ReadNestedString(parameters, "thread", "threadId"),
                ReadNestedString(parameters, "thread", "thread_id"),
                ReadNestedString(parameters, "turn", "threadId"),
                ReadNestedString(parameters, "turn", "thread_id"),
                ReadString(eventObject, "threadId"),
                ReadString(eventObject, "thread_id"),
                ReadString(eventObject, "conversationId"),
                ReadString(eventObject, "conversation_id"));
            var turnId = FirstNonEmpty(
                ReadString(parameters, "turnId"),
                ReadString(parameters, "turn_id"),
                ReadString(parameters, "id"),
                ReadNestedString(parameters, "turn", "id"),
                ReadNestedString(parameters, "turn", "turnId"),
                ReadNestedString(parameters, "turn", "turn_id"),
                ReadString(eventObject, "id"),
                ReadString(eventObject, "turnId"),
                ReadString(eventObject, "turn_id"),
                ReadNestedString(parameters, "item", "turnId"),
                ReadNestedString(parameters, "item", "turn_id"),
                ReadNestedString(eventObject, "item", "turnId"),
                ReadNestedString(eventObject, "item", "turn_id"));
            if (string.IsNullOrWhiteSpace(threadId) && !string.IsNullOrWhiteSpace(turnId))
            {
                threadId = _threadIdByTurnId.GetValueOrDefault(turnId) ?? "";
            }

            var title = FirstNonEmpty(
                ReadNestedString(parameters, "thread", "title"),
                ReadNestedString(parameters, "thread", "name"),
                ReadString(parameters, "title"),
                ReadString(parameters, "name"),
                ReadString(parameters, "threadTitle"),
                ReadString(parameters, "threadName"),
                ReadString(parameters, "thread_name"),
                ReadString(eventObject, "title"),
                ReadString(eventObject, "name"),
                ReadString(eventObject, "threadTitle"),
                ReadString(eventObject, "threadName"),
                ReadString(eventObject, "thread_name"));

            RememberCompletionContext(threadId, turnId, title);
            if (IsAssistantDeltaMethod(method))
            {
                RecordAssistantDelta(threadId, turnId, parameters, eventObject);
                return false;
            }

            if (IsAssistantCompletedMethod(method, parameters, eventObject))
            {
                RecordAssistantCompletion(threadId, turnId, parameters, eventObject);
                return false;
            }

            if (IsActiveThreadStatus(method, parameters, eventObject) && !string.IsNullOrWhiteSpace(threadId))
            {
                ClearCompletionDedupeForThread(threadId);
            }

            if (method == "turn/completed")
            {
                var result = ResolveCompletionResult(parameters, eventObject);
                if (result is null)
                {
                    CleanupTurnState(threadId, turnId);
                    return false;
                }

                request = new PushCompletionRequest(threadId, turnId, result, CompletionTitle(threadId, title), CompletionBody(result, threadId, turnId, parameters, eventObject));
                return !string.IsNullOrWhiteSpace(threadId);
            }

            if (method == "turn/failed" || IsFailureEnvelope(method, eventObject))
            {
                if (Bool(parameters, "willRetry") ||
                    Bool(parameters, "will_retry") ||
                    ReadBool(eventObject, "willRetry") ||
                    ReadBool(eventObject, "will_retry"))
                {
                    return false;
                }

                RecordFailure(threadId, turnId, parameters, eventObject);
                request = new PushCompletionRequest(threadId, turnId, "failed", CompletionTitle(threadId, title), CompletionBody("failed", threadId, turnId, parameters, eventObject));
                return !string.IsNullOrWhiteSpace(threadId);
            }

            if (method == "thread/status/changed" ||
                method == "codex/event/thread_status_changed" ||
                method.EndsWith("thread/status", StringComparison.OrdinalIgnoreCase) ||
                method == "thread/status" ||
                method == "thread/updated")
            {
                var result = ResolveThreadStatusResult(parameters, eventObject);
                if (result is null)
                {
                    return false;
                }

                request = new PushCompletionRequest(threadId, turnId, result, CompletionTitle(threadId, title), CompletionBody(result, threadId, turnId, parameters, eventObject));
                return !string.IsNullOrWhiteSpace(threadId);
            }
        }
        catch (JsonException)
        {
        }

        return false;
    }

    private bool ShouldSuppressCompletion(string dedupeKey)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var stale in _completionDedupe.Where(pair => now - pair.Value > TimeSpan.FromHours(6)).Select(static pair => pair.Key).ToArray())
        {
            _completionDedupe.Remove(stale);
        }

        return _completionDedupe.ContainsKey(dedupeKey);
    }

    private void RememberCompletionDedupe(string dedupeKey)
    {
        _completionDedupe[dedupeKey] = DateTimeOffset.UtcNow;
        if (_completionDedupe.Count <= 500)
        {
            return;
        }

        foreach (var key in _completionDedupe.OrderBy(static pair => pair.Value).Take(_completionDedupe.Count - 500).Select(static pair => pair.Key).ToArray())
        {
            _completionDedupe.Remove(key);
        }
    }

    private static string CompletionDedupeKey(string? sessionId, string threadId, string? turnId, string result)
    {
        return string.Join("|", sessionId ?? "", threadId, string.IsNullOrWhiteSpace(turnId) ? "no-turn" : turnId, result);
    }

    private string CompletionTitle(string threadId, string? title)
    {
        return FirstNonEmpty(NormalizePreviewText(title), !string.IsNullOrWhiteSpace(threadId) ? _threadTitleById.GetValueOrDefault(threadId) : null, "New Thread");
    }

    private string CompletionBody(string result, string threadId, string? turnId, JsonElement parameters, JsonElement? eventObject)
    {
        if (result == "failed")
        {
            var state = GetTurnState(threadId, turnId);
            return FirstNonEmpty(state?.LatestFailurePreview, ExtractFailureMessage(parameters, eventObject), "Run failed");
        }

        return "Response ready";
    }

    private void RememberCompletionContext(string threadId, string? turnId, string? title)
    {
        if (!string.IsNullOrWhiteSpace(threadId) && !string.IsNullOrWhiteSpace(turnId))
        {
            TrimToLimit(_threadIdByTurnId, 500);
            _threadIdByTurnId.TryAdd(turnId, threadId);
            EnsureTurnState(threadId, turnId);
        }

        var normalizedTitle = NormalizePreviewText(title);
        if (!string.IsNullOrWhiteSpace(threadId) && !string.IsNullOrWhiteSpace(normalizedTitle))
        {
            TrimToLimit(_threadTitleById, 200);
            _threadTitleById[threadId] = normalizedTitle;
        }
    }

    private void RecordAssistantDelta(string threadId, string? turnId, JsonElement parameters, JsonElement? eventObject)
    {
        if (string.IsNullOrWhiteSpace(threadId) || string.IsNullOrWhiteSpace(turnId))
        {
            return;
        }

        var delta = ExtractAssistantDeltaText(parameters, eventObject);
        if (string.IsNullOrWhiteSpace(delta))
        {
            return;
        }

        var state = EnsureTurnState(threadId, turnId);
        state.LatestAssistantPreview = TruncatePreview($"{state.LatestAssistantPreview}{delta}", 160);
    }

    private void RecordAssistantCompletion(string threadId, string? turnId, JsonElement parameters, JsonElement? eventObject)
    {
        if (string.IsNullOrWhiteSpace(threadId) || string.IsNullOrWhiteSpace(turnId))
        {
            return;
        }

        var text = ExtractAssistantCompletedText(parameters, eventObject);
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        EnsureTurnState(threadId, turnId).LatestAssistantPreview = TruncatePreview(text, 160);
    }

    private void RecordFailure(string threadId, string? turnId, JsonElement parameters, JsonElement? eventObject)
    {
        if (string.IsNullOrWhiteSpace(threadId) || string.IsNullOrWhiteSpace(turnId))
        {
            return;
        }

        var message = ExtractFailureMessage(parameters, eventObject);
        if (!string.IsNullOrWhiteSpace(message))
        {
            EnsureTurnState(threadId, turnId).LatestFailurePreview = TruncatePreview(message, 160);
        }
    }

    private PushTurnState EnsureTurnState(string threadId, string? turnId)
    {
        var key = TurnStateKey(threadId, turnId);
        if (!_turnStateByKey.TryGetValue(key, out var state))
        {
            TrimToLimit(_turnStateByKey, 500);
            state = new PushTurnState();
            _turnStateByKey[key] = state;
        }

        return state;
    }

    private PushTurnState? GetTurnState(string threadId, string? turnId)
    {
        return _turnStateByKey.GetValueOrDefault(TurnStateKey(threadId, turnId));
    }

    private void CleanupTurnState(string threadId, string? turnId)
    {
        if (string.IsNullOrWhiteSpace(threadId))
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(turnId))
        {
            _threadIdByTurnId.Remove(turnId);
        }

        _turnStateByKey.Remove(TurnStateKey(threadId, turnId));
    }

    private void ClearCompletionDedupeForThread(string threadId)
    {
        foreach (var key in _completionDedupe.Keys.Where(key => key.Contains($"|{threadId}|", StringComparison.Ordinal)).ToArray())
        {
            _completionDedupe.Remove(key);
        }
    }

    private static void TrimToLimit<T>(Dictionary<string, T> dictionary, int limit)
    {
        if (dictionary.Count < limit)
        {
            return;
        }

        dictionary.Remove(dictionary.Keys.First());
    }

    private static bool IsAssistantDeltaMethod(string method)
    {
        return method is "item/agentMessage/delta" or "codex/event/agent_message_content_delta" or "codex/event/agent_message_delta";
    }

    private static bool IsAssistantCompletedMethod(string method, JsonElement parameters, JsonElement? eventObject)
    {
        if (method == "codex/event/agent_message")
        {
            return true;
        }

        return (method is "item/completed" or "codex/event/item_completed") &&
            IsAssistantMessageItem(IncomingItemObject(parameters, eventObject));
    }

    private static bool IsFailureEnvelope(string method, JsonElement? eventObject)
    {
        return method is "error" or "codex/event/error" || ReadString(eventObject, "type") == "error";
    }

    private static bool IsActiveThreadStatus(string method, JsonElement parameters, JsonElement? eventObject)
    {
        if (method is not ("thread/status/changed" or "thread/status" or "codex/event/thread_status_changed"))
        {
            return false;
        }

        var status = NormalizeStatusToken(ReadStatusString(parameters, eventObject));
        return status is "active" or "running" or "processing" or "inprogress" or "started" or "pending";
    }

    private static string? ResolveCompletionResult(JsonElement parameters, JsonElement? eventObject)
    {
        var status = NormalizeStatusToken(FirstNonEmpty(
            ReadNestedString(parameters, "turn", "status"),
            ReadString(parameters, "status"),
            ReadNestedString(eventObject, "turn", "status"),
            ReadString(eventObject, "status"),
            "completed"));
        if (status.Contains("fail", StringComparison.Ordinal) || status.Contains("error", StringComparison.Ordinal))
        {
            return "failed";
        }

        if (status.Contains("interrupt", StringComparison.Ordinal) || status.Contains("stop", StringComparison.Ordinal))
        {
            return null;
        }

        return "completed";
    }

    private static string? ResolveThreadStatusResult(JsonElement parameters, JsonElement? eventObject)
    {
        var status = NormalizeStatusToken(ReadStatusString(parameters, eventObject));
        if (string.IsNullOrWhiteSpace(status) ||
            status.Contains("cancel", StringComparison.Ordinal) ||
            status.Contains("abort", StringComparison.Ordinal) ||
            status.Contains("interrupt", StringComparison.Ordinal) ||
            status.Contains("stopped", StringComparison.Ordinal))
        {
            return null;
        }

        if (status.Contains("fail", StringComparison.Ordinal) || status.Contains("error", StringComparison.Ordinal))
        {
            return "failed";
        }

        return status is "idle" or "notloaded" or "completed" or "complete" or "done" or "finished" or "ready"
            ? "completed"
            : null;
    }

    private static string ReadStatusString(JsonElement parameters, JsonElement? eventObject)
    {
        var statusObject = ReadObject(parameters, "status") ?? ReadObject(eventObject, "status") ?? ReadNestedObject(parameters, "event", "status");
        return FirstNonEmpty(
            ReadString(statusObject, "type"),
            ReadString(statusObject, "statusType"),
            ReadString(statusObject, "status_type"),
            ReadString(parameters, "status"),
            ReadString(eventObject, "status"),
            ReadNestedString(parameters, "event", "status"));
    }

    private static string ExtractAssistantDeltaText(JsonElement parameters, JsonElement? eventObject)
    {
        return FirstNonEmpty(
            ReadString(parameters, "delta"),
            ReadString(parameters, "textDelta"),
            ReadString(parameters, "text_delta"),
            ReadString(eventObject, "delta"),
            ReadString(eventObject, "text"),
            ReadNestedString(parameters, "event", "delta"),
            ReadNestedString(parameters, "event", "text"));
    }

    private static string ExtractAssistantCompletedText(JsonElement parameters, JsonElement? eventObject)
    {
        var item = IncomingItemObject(parameters, eventObject);
        return FirstNonEmpty(
            ReadString(item, "message"),
            ReadString(item, "text"),
            ReadString(item, "summary"),
            ReadString(parameters, "message"),
            ReadString(eventObject, "message"),
            ReadString(eventObject, "text"));
    }

    private static string ExtractFailureMessage(JsonElement parameters, JsonElement? eventObject)
    {
        return FirstNonEmpty(
            ReadString(parameters, "message"),
            ReadNestedString(parameters, "error", "message"),
            ReadNestedString(parameters, "turn", "error"),
            ReadNestedString(parameters, "turn", "message"),
            ReadString(eventObject, "message"),
            ReadNestedString(eventObject, "error", "message"),
            ReadNestedString(eventObject, "turn", "error"),
            ReadNestedString(eventObject, "turn", "message"));
    }

    private static JsonElement? IncomingItemObject(JsonElement parameters, JsonElement? eventObject)
    {
        return ReadObject(parameters, "item") ?? ReadObject(eventObject, "item") ?? eventObject;
    }

    private static bool IsAssistantMessageItem(JsonElement? item)
    {
        var type = NormalizeStatusToken(ReadString(item, "type"));
        var role = NormalizeStatusToken(ReadString(item, "role"));
        return type is "agentmessage" or "assistantmessage" || role == "assistant";
    }

    private static string NormalizeStatusToken(string? value)
    {
        return string.IsNullOrWhiteSpace(value)
            ? ""
            : new string(value.ToLowerInvariant().Where(static ch => ch is not ('_' or '-' or ' ')).ToArray());
    }

    private static string NormalizePreviewText(string? value)
    {
        return string.IsNullOrWhiteSpace(value)
            ? ""
            : string.Join(" ", value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }

    private static string TruncatePreview(string value, int limit)
    {
        var normalized = NormalizePreviewText(value);
        return normalized.Length <= limit ? normalized : normalized[..Math.Max(0, limit - 1)].TrimEnd() + "...";
    }

    private static string TurnStateKey(string threadId, string? turnId)
    {
        return $"{threadId}|{(string.IsNullOrWhiteSpace(turnId) ? "no-turn" : turnId)}";
    }

    private static JsonElement? ReadObject(JsonElement? element, string name)
    {
        return element is { ValueKind: JsonValueKind.Object } value &&
            value.TryGetProperty(name, out var child) &&
            child.ValueKind == JsonValueKind.Object
            ? child
            : null;
    }

    private static JsonElement? ReadNestedObject(JsonElement? element, string objectName, string propertyName)
    {
        return ReadObject(ReadObject(element, objectName), propertyName);
    }

    private static string? ReadString(JsonElement? element, string name)
    {
        return element is { ValueKind: JsonValueKind.Object } parent &&
            parent.TryGetProperty(name, out var child) &&
            child.ValueKind == JsonValueKind.String
            ? child.GetString()?.Trim()
            : null;
    }

    private static string? ReadNestedString(JsonElement? element, string objectName, string propertyName)
    {
        return ReadString(ReadObject(element, objectName), propertyName);
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value)) ?? "";
    }

    private static string? ReadPairingString(WindowsBridgePairingPayload? pairing, string name)
    {
        if (pairing is null || !pairing.Payload.TryGetValue(name, out var value) || value is null)
        {
            return null;
        }

        return value switch
        {
            string text => text.Trim(),
            JsonElement element when element.ValueKind == JsonValueKind.String => element.GetString()?.Trim(),
            _ => null,
        };
    }
}

public sealed class NativeNotificationsException(string errorCode, string message) : Exception(message)
{
    public string ErrorCode { get; } = errorCode;
}

public sealed record PushRegistrationResult(bool Ok, bool Skipped, bool? AlertsEnabled, string? ApnsEnvironment);

public sealed record PushCompletionRequest(string ThreadId, string? TurnId, string? Result, string? Title, string? Body);

public sealed record PushCompletionResult(bool Ok, bool Skipped);

internal sealed class PushTurnState
{
    public string LatestAssistantPreview { get; set; } = "";

    public string LatestFailurePreview { get; set; } = "";
}
