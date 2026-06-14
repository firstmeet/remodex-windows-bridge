using System.Text.Json;
using RemodexWindows.Services;

namespace RemodexWindows.BridgeRuntime;

public sealed class NativeAccountService(
    ILocalSystemService? localSystemService = null,
    NativeAccountLoginState? loginState = null)
{
    private readonly ILocalSystemService _localSystemService = localSystemService ?? new LocalSystemService();
    private readonly NativeAccountLoginState _loginState = loginState ?? new NativeAccountLoginState();

    public async Task<AccountStatusResult> ReadStatusAsync(CodexRequestClient? codexClient, CancellationToken cancellationToken)
    {
        var client = codexClient ?? throw new NativeAccountException("bridge_not_ready", "Codex app-server is not available yet.");
        var accountReadTask = ReadOptionalAsync(client, "account/read", new { refreshToken = false }, cancellationToken);
        var authStatusTask = ReadOptionalAsync(client, "getAuthStatus", new { includeToken = true, refreshToken = true }, cancellationToken);
        await Task.WhenAll(accountReadTask, authStatusTask);
        var accountRead = await accountReadTask;
        var authStatus = await authStatusTask;
        if (accountRead is null && authStatus is null)
        {
            throw new NativeAccountException("auth_status_unavailable", "Unable to read ChatGPT account status from the bridge.");
        }

        return ComposeStatus(accountRead, authStatus, _loginState.LoginInFlight);
    }

    public async Task<object> ReadRateLimitsAsync(JsonElement parameters, CodexRequestClient? codexClient, CancellationToken cancellationToken)
    {
        if (codexClient is null)
        {
            return AccountRateLimitsResult.CreateUnavailable("Codex app-server is not available yet.");
        }

        try
        {
            return await codexClient.SendRequestAsync("account/rateLimits/read", parameters.ValueKind == JsonValueKind.Undefined ? null : parameters, cancellationToken);
        }
        catch (Exception ex) when (ex is CodexRequestException or TaskCanceledException)
        {
            return AccountRateLimitsResult.CreateUnavailable(ex.Message);
        }
    }

    public async Task<AccountOpenLoginResult> OpenLoginOnWindowsAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var authUrl = FirstString(parameters, "authUrl", "auth_url", "url");
        if (string.IsNullOrWhiteSpace(authUrl))
        {
            authUrl = _loginState.AuthUrl ?? "";
        }

        if (string.IsNullOrWhiteSpace(authUrl))
        {
            throw new NativeAccountException("missing_auth_url", "No pending ChatGPT sign-in URL is available on this bridge.");
        }

        if (!Uri.TryCreate(authUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            throw new NativeAccountException("invalid_auth_url", "The ChatGPT sign-in URL is not valid.");
        }

        _localSystemService.OpenUri(uri);
        return await Task.FromResult(new AccountOpenLoginResult(Success: true, OpenedOnMac: false, OpenedOnWindows: true));
    }

    public async Task<JsonElement> StartLoginAsync(JsonElement parameters, CodexRequestClient? codexClient, CancellationToken cancellationToken)
    {
        var client = codexClient ?? throw new NativeAccountException("bridge_not_ready", "Codex app-server is not available yet.");
        var result = await ForwardAccountRequestAsync(client, "account/login/start", parameters, cancellationToken);
        _loginState.RememberLoginStart(result);
        var authUrl = ReadString(result, "authUrl") ?? ReadString(result, "auth_url");
        if (Uri.TryCreate(authUrl, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
        {
            _localSystemService.OpenUri(uri);
        }

        return result;
    }

    public async Task<JsonElement> CancelLoginAsync(JsonElement parameters, CodexRequestClient? codexClient, CancellationToken cancellationToken)
    {
        var client = codexClient ?? throw new NativeAccountException("bridge_not_ready", "Codex app-server is not available yet.");
        var result = await ForwardAccountRequestAsync(client, "account/login/cancel", parameters, cancellationToken);
        _loginState.Clear();
        return result;
    }

    public async Task<JsonElement> CompleteLoginAsync(JsonElement parameters, CodexRequestClient? codexClient, CancellationToken cancellationToken)
    {
        var client = codexClient ?? throw new NativeAccountException("bridge_not_ready", "Codex app-server is not available yet.");
        var result = await ForwardAccountRequestAsync(client, "account/login/complete", parameters, cancellationToken);
        _loginState.Clear();
        return result;
    }

    public async Task<JsonElement> LogoutAsync(JsonElement parameters, CodexRequestClient? codexClient, CancellationToken cancellationToken)
    {
        var client = codexClient ?? throw new NativeAccountException("bridge_not_ready", "Codex app-server is not available yet.");
        var result = await ForwardAccountRequestAsync(client, "account/logout", parameters, cancellationToken);
        _loginState.Clear();
        return result;
    }

    public async Task<VoiceAuthResult> ResolveVoiceAuthAsync(CodexRequestClient? codexClient, CancellationToken cancellationToken)
    {
        var client = codexClient ?? throw new NativeAccountException("bridge_not_ready", "Voice transcription is not available right now.");
        JsonElement authStatus;
        try
        {
            authStatus = await client.SendRequestAsync("getAuthStatus", new { includeToken = true, refreshToken = true }, cancellationToken);
        }
        catch (Exception ex) when (ex is CodexRequestException or TaskCanceledException)
        {
            throw new NativeAccountException("auth_unavailable", "Could not read OpenAI auth from the Windows runtime.");
        }

        var authMethod = ReadString(authStatus, "authMethod") ?? "";
        var token = NormalizeBearerToken(ReadString(authStatus, "authToken"));
        if (!IsChatGptAuthMethod(authMethod))
        {
            throw new NativeAccountException(string.IsNullOrWhiteSpace(token) ? "token_missing" : "not_chatgpt", "Voice transcription requires a ChatGPT account.");
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            throw new NativeAccountException("token_missing", "No ChatGPT session token available. Sign in to ChatGPT on Windows.");
        }

        return new VoiceAuthResult(token);
    }

    private static async Task<JsonElement?> ReadOptionalAsync(CodexRequestClient client, string method, object parameters, CancellationToken cancellationToken)
    {
        try
        {
            return await client.SendRequestAsync(method, parameters, cancellationToken);
        }
        catch (Exception ex) when (ex is CodexRequestException or TaskCanceledException)
        {
            return null;
        }
    }

    private static async Task<JsonElement> ForwardAccountRequestAsync(CodexRequestClient client, string method, JsonElement parameters, CancellationToken cancellationToken)
    {
        try
        {
            return await client.SendRequestAsync(method, parameters, cancellationToken);
        }
        catch (Exception ex) when (ex is CodexRequestException or TaskCanceledException)
        {
            throw new NativeAccountException("account_request_failed", ex.Message);
        }
    }

    private static AccountStatusResult ComposeStatus(JsonElement? accountRead, JsonElement? authStatus, bool loginInFlight)
    {
        var account = ReadObject(accountRead, "account");
        var authMethod = FirstNonEmpty(ReadString(authStatus, "authMethod"), ReadString(account, "type"));
        var tokenReady = !string.IsNullOrWhiteSpace(ReadString(authStatus, "authToken"));
        var requiresOpenaiAuth = ReadBool(accountRead, "requiresOpenaiAuth") || ReadBool(authStatus, "requiresOpenaiAuth");
        var hasAccountLogin = HasExplicitAccountLogin(account);
        var hasPriorLoginContext = hasAccountLogin || !string.IsNullOrWhiteSpace(authMethod);
        var hasUsableChatGptToken = tokenReady && IsChatGptAuthMethod(authMethod);
        var needsReauth = !loginInFlight && requiresOpenaiAuth && hasPriorLoginContext && !hasUsableChatGptToken;
        var isAuthenticated = !needsReauth && (tokenReady || hasAccountLogin);
        var status = isAuthenticated ? "authenticated" : loginInFlight ? "pending_login" : needsReauth ? "expired" : "not_logged_in";
        return new AccountStatusResult(
            Status: status,
            AuthMethod: string.IsNullOrWhiteSpace(authMethod) ? null : authMethod,
            Email: FirstNonEmpty(ReadString(account, "email")),
            PlanType: FirstNonEmpty(ReadString(account, "planType")),
            LoginInFlight: loginInFlight,
            NeedsReauth: needsReauth,
            TokenReady: tokenReady,
            ExpiresAt: null,
            BridgeVersion: null,
            BridgeLatestVersion: null,
            CodexTransportMode: "native-windows",
            HostPlatform: "windows",
            HostCapabilities: new AccountHostCapabilities(
                DesktopHandoff: true,
                DisplayWake: true,
                KeepAwake: false,
                HostBrowserLogin: true,
                BridgeUpdate: false));
    }

    private static JsonElement? ReadObject(JsonElement? element, string propertyName)
    {
        return element is { ValueKind: JsonValueKind.Object } value &&
            value.TryGetProperty(propertyName, out var child) &&
            child.ValueKind == JsonValueKind.Object
            ? child.Clone()
            : null;
    }

    private static string? ReadString(JsonElement? element, string propertyName)
    {
        return element is { ValueKind: JsonValueKind.Object } value &&
            value.TryGetProperty(propertyName, out var child) &&
            child.ValueKind == JsonValueKind.String
            ? child.GetString()?.Trim()
            : null;
    }

    private static bool ReadBool(JsonElement? element, string propertyName)
    {
        return element is { ValueKind: JsonValueKind.Object } value &&
            value.TryGetProperty(propertyName, out var child) &&
            child.ValueKind is JsonValueKind.True or JsonValueKind.False &&
            child.GetBoolean();
    }

    private static bool HasExplicitAccountLogin(JsonElement? account)
    {
        return ReadBool(account, "loggedIn") ||
            ReadBool(account, "logged_in") ||
            ReadBool(account, "isLoggedIn") ||
            !string.IsNullOrWhiteSpace(ReadString(account, "email"));
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value));
    }

    private static string NormalizeBearerToken(string? value)
    {
        var token = value?.Trim() ?? "";
        return token.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? token["Bearer ".Length..].Trim() : token;
    }

    private static bool IsChatGptAuthMethod(string? authMethod)
    {
        return string.Equals(authMethod, "chatgpt", StringComparison.Ordinal) ||
            string.Equals(authMethod, "chatgptAuthTokens", StringComparison.Ordinal);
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
}

public sealed class NativeAccountException(string errorCode, string message) : Exception(message)
{
    public string ErrorCode { get; } = errorCode;
}

public sealed record AccountHostCapabilities(
    bool DesktopHandoff,
    bool DisplayWake,
    bool KeepAwake,
    bool HostBrowserLogin,
    bool BridgeUpdate);

public sealed record AccountStatusResult(
    string Status,
    string? AuthMethod,
    string? Email,
    string? PlanType,
    bool LoginInFlight,
    bool NeedsReauth,
    bool TokenReady,
    string? ExpiresAt,
    string? BridgeVersion,
    string? BridgeLatestVersion,
    string? CodexTransportMode,
    string HostPlatform,
    AccountHostCapabilities HostCapabilities);

public sealed record AccountOpenLoginResult(bool Success, bool OpenedOnMac, bool OpenedOnWindows);

public sealed record VoiceAuthResult(string Token);

public sealed record AccountRateLimitsResult(
    bool Ok,
    bool Unavailable,
    IReadOnlyDictionary<string, object?> RateLimitsByLimitId,
    string? Message)
{
    public static AccountRateLimitsResult CreateUnavailable(string? message)
    {
        return new AccountRateLimitsResult(
            Ok: true,
            Unavailable: true,
            RateLimitsByLimitId: new Dictionary<string, object?>(),
            Message: string.IsNullOrWhiteSpace(message) ? null : message);
    }
}
