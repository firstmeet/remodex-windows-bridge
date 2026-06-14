using System.Collections.Concurrent;
using System.Text.Json;

namespace RemodexWindows.BridgeRuntime;

public sealed class CodexRequestClient(ICodexTransport transport)
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pendingRequests = new(StringComparer.Ordinal);
    private long _nextId;

    public async Task<JsonElement> SendRequestAsync(string method, object? parameters, CancellationToken cancellationToken)
    {
        var id = $"remodex-native-{Interlocked.Increment(ref _nextId)}";
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pendingRequests.TryAdd(id, tcs))
        {
            throw new InvalidOperationException("Could not track Codex app-server request.");
        }

        try
        {
            var payload = new Dictionary<string, object?>
            {
                ["id"] = id,
                ["method"] = method,
            };
            if (parameters is not null)
            {
                payload["params"] = parameters;
            }

            await transport.SendAsync(JsonSerializer.Serialize(payload), cancellationToken);
            using var timeoutCts = new CancellationTokenSource(RequestTimeout);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
            using var registration = linkedCts.Token.UnsafeRegister(static state =>
            {
                ((TaskCompletionSource<JsonElement>)state!).TrySetCanceled();
            }, tcs);
            return await tcs.Task;
        }
        finally
        {
            _pendingRequests.TryRemove(id, out _);
        }
    }

    public bool TryHandleMessage(string payloadText)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadText);
            var root = document.RootElement;
            var id = ReadId(root);
            if (string.IsNullOrWhiteSpace(id) || !_pendingRequests.TryRemove(id, out var tcs))
            {
                return false;
            }

            if (root.TryGetProperty("error", out var errorElement) && errorElement.ValueKind is JsonValueKind.Object)
            {
                tcs.TrySetException(new CodexRequestException(ReadString(errorElement, "message") ?? "Codex app-server request failed.", ReadErrorCode(errorElement)));
                return true;
            }

            if (root.TryGetProperty("result", out var resultElement))
            {
                tcs.TrySetResult(resultElement.Clone());
                return true;
            }

            tcs.TrySetException(new CodexRequestException("Codex app-server response was missing a result.", "invalid_response"));
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string ReadId(JsonElement root)
    {
        if (!root.TryGetProperty("id", out var idElement))
        {
            return "";
        }

        return idElement.ValueKind switch
        {
            JsonValueKind.String => idElement.GetString() ?? "",
            JsonValueKind.Number => idElement.GetRawText(),
            _ => "",
        };
    }

    private static string? ReadErrorCode(JsonElement errorElement)
    {
        return errorElement.TryGetProperty("data", out var dataElement) &&
            dataElement.ValueKind == JsonValueKind.Object &&
            dataElement.TryGetProperty("errorCode", out var codeElement) &&
            codeElement.ValueKind == JsonValueKind.String
            ? codeElement.GetString()
            : null;
    }

    private static string? ReadString(JsonElement element, string propertyName)
    {
        return element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }
}

public sealed class CodexRequestException(string message, string? errorCode = null) : Exception(message)
{
    public string ErrorCode { get; } = string.IsNullOrWhiteSpace(errorCode) ? "codex_request_failed" : errorCode;
}
