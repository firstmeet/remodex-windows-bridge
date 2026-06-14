using System.Text.Json;

namespace RemodexWindows.BridgeRuntime;

public sealed class NativeAccountLoginState(Func<DateTimeOffset>? now = null)
{
    private readonly object _gate = new();
    private readonly Func<DateTimeOffset> _now = now ?? (() => DateTimeOffset.Now);
    private PendingAccountLogin? _pending;

    public bool LoginInFlight
    {
        get
        {
            lock (_gate)
            {
                return _pending is not null;
            }
        }
    }

    public string? AuthUrl
    {
        get
        {
            lock (_gate)
            {
                return _pending?.AuthUrl;
            }
        }
    }

    public void RememberLoginStart(JsonElement result, string? requestId = null)
    {
        var loginId = ReadString(result, "loginId") ?? ReadString(result, "login_id");
        var authUrl = ReadString(result, "authUrl") ?? ReadString(result, "auth_url");
        if (string.IsNullOrWhiteSpace(loginId) || string.IsNullOrWhiteSpace(authUrl))
        {
            Clear();
            return;
        }

        lock (_gate)
        {
            _pending = new PendingAccountLogin(loginId, authUrl, requestId, _now());
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _pending = null;
        }
    }

    public void ObserveCodexMessage(string payloadText)
    {
        try
        {
            using var document = JsonDocument.Parse(payloadText);
            var root = document.RootElement;
            if (!root.TryGetProperty("method", out var methodElement) ||
                methodElement.ValueKind != JsonValueKind.String)
            {
                return;
            }

            var method = methodElement.GetString()?.Trim();
            if (method is "account/login/completed" or "account/updated")
            {
                Clear();
            }
        }
        catch (JsonException)
        {
        }
    }

    private static string? ReadString(JsonElement element, string propertyName)
    {
        return element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(propertyName, out var child) &&
            child.ValueKind == JsonValueKind.String
            ? child.GetString()?.Trim()
            : null;
    }

    private sealed record PendingAccountLogin(string LoginId, string AuthUrl, string? RequestId, DateTimeOffset StartedAt);
}
