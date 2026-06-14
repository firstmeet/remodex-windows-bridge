using System.Text.Json;
using System.Text;
using RemodexWindows.Services;

namespace RemodexWindows.BridgeRuntime;

public sealed class NativeDesktopService(
    ILocalSystemService? localSystemService = null,
    IBridgeRuntimeStateStore? stateStore = null,
    Func<string?>? sessionsRootProvider = null,
    Action? requestBridgeRestart = null)
{
    private readonly ILocalSystemService _localSystemService = localSystemService ?? new LocalSystemService();
    private readonly IBridgeRuntimeStateStore? _stateStore = stateStore;
    private readonly Func<string?> _sessionsRootProvider = sessionsRootProvider ?? ResolveDefaultSessionsRoot;
    private readonly Action? _requestBridgeRestart = requestBridgeRestart;

    public Task<DesktopContinueResult> ContinueOnDesktopAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var threadId = FirstString(parameters, "threadId", "thread_id", "conversationId", "conversation_id");
        if (string.IsNullOrWhiteSpace(threadId))
        {
            throw new NativeDesktopException("missing_thread_id", "A thread id is required to continue on desktop.");
        }

        if (!IsValidThreadId(threadId))
        {
            throw new NativeDesktopException("invalid_thread_id", "The requested desktop thread id is not valid.");
        }

        var desktopKnown = IsThreadLikelyKnownOnDesktop(threadId);
        var targetUri = new Uri($"codex://threads/{Uri.EscapeDataString(threadId)}");
        if (!desktopKnown)
        {
            _localSystemService.OpenUri(new Uri("codex://settings"));
        }

        _localSystemService.OpenUri(targetUri);
        return Task.FromResult(new DesktopContinueResult(
            Success: true,
            Relaunched: false,
            TargetUrl: targetUri.AbsoluteUri,
            ThreadId: threadId,
            DesktopKnown: desktopKnown,
            Platform: "windows"));
    }

    public Task<DesktopCommandResult> WakeDisplayAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _localSystemService.WakeDisplay();
        return Task.FromResult(new DesktopCommandResult(
            Success: true,
            Message: "Display wake request sent.",
            Platform: "windows"));
    }

    public Task<DesktopPreferencesResult> ReadPreferencesAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var config = _stateStore?.LoadConfig();
        var keepAwake = config?.KeepAwakeEnabled ?? false;
        return Task.FromResult(new DesktopPreferencesResult(
            Success: true,
            Preferences: new DesktopPreferences(KeepMacAwake: keepAwake, KeepDisplayAwake: keepAwake),
            Platform: "windows"));
    }

    public Task<DesktopPreferencesResult> UpdatePreferencesAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (parameters.ValueKind != JsonValueKind.Object)
        {
            throw new NativeDesktopException("invalid_bridge_preferences", "Desktop preferences must be an object.");
        }

        var keepAwake = Bool(parameters, "keepMacAwake") ??
            Bool(parameters, "keepDisplayAwake") ??
            _stateStore?.LoadConfig()?.KeepAwakeEnabled ??
            false;
        var config = _stateStore?.LoadConfig();
        if (config is not null)
        {
            _stateStore?.SaveConfig(config with { KeepAwakeEnabled = keepAwake });
        }

        return Task.FromResult(new DesktopPreferencesResult(
            Success: true,
            Preferences: new DesktopPreferences(
                KeepMacAwake: keepAwake,
                KeepDisplayAwake: keepAwake),
            Platform: "windows"));
    }

    public Task<DesktopBridgeUpdateResult> UpdateAndRestartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _requestBridgeRestart?.Invoke();
        return Task.FromResult(new DesktopBridgeUpdateResult(
            Ok: true,
            Skipped: false,
            Supported: true,
            RestartScheduled: _requestBridgeRestart is not null,
            Platform: "windows",
            Message: "Windows native bridge restart requested. Updates are managed by the Remodex Windows app installer."));
    }

    private static bool IsValidThreadId(string threadId)
    {
        return threadId.Length <= 256 &&
            char.IsLetterOrDigit(threadId[0]) &&
            threadId.All(static ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.');
    }

    private bool IsThreadLikelyKnownOnDesktop(string threadId)
    {
        var sessionsRoot = _sessionsRootProvider()?.Trim();
        if (string.IsNullOrWhiteSpace(sessionsRoot) || !Directory.Exists(sessionsRoot))
        {
            return false;
        }

        try
        {
            foreach (var path in Directory.EnumerateFiles(sessionsRoot, "*.jsonl", SearchOption.AllDirectories))
            {
                var fileName = Path.GetFileNameWithoutExtension(path);
                if (fileName.Equals(threadId, StringComparison.OrdinalIgnoreCase) ||
                    fileName.Contains(threadId, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }

                foreach (var line in File.ReadLines(path, Encoding.UTF8).Take(80))
                {
                    if (line.Contains($"\"id\":\"{threadId}\"", StringComparison.Ordinal) ||
                        line.Contains($"\"thread_id\":\"{threadId}\"", StringComparison.Ordinal) ||
                        line.Contains($"\"threadId\":\"{threadId}\"", StringComparison.Ordinal) ||
                        line.Contains($"\"conversation_id\":\"{threadId}\"", StringComparison.Ordinal) ||
                        line.Contains($"\"conversationId\":\"{threadId}\"", StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return false;
    }

    private static string? ResolveDefaultSessionsRoot()
    {
        var codexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (!string.IsNullOrWhiteSpace(codexHome))
        {
            return Path.Combine(codexHome, "sessions");
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrWhiteSpace(home) ? null : Path.Combine(home, ".codex", "sessions");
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

    private static bool? Bool(JsonElement parameters, string name)
    {
        return parameters.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : null;
    }
}

public sealed class NativeDesktopException(string errorCode, string message) : Exception(message)
{
    public string ErrorCode { get; } = errorCode;
}

public sealed record DesktopContinueResult(
    bool Success,
    bool Relaunched,
    string TargetUrl,
    string ThreadId,
    bool? DesktopKnown,
    string Platform);

public sealed record DesktopCommandResult(bool Success, string Message, string Platform);

public sealed record DesktopPreferences(bool KeepMacAwake, bool KeepDisplayAwake);

public sealed record DesktopPreferencesResult(bool Success, DesktopPreferences Preferences, string Platform);

public sealed record DesktopBridgeUpdateResult(bool Ok, bool Skipped, bool Supported, bool RestartScheduled, string Platform, string Message);
