using RemodexWindows.Models;
using RemodexWindows.BridgeRuntime;

namespace RemodexWindows.Services;

public sealed class CodexRuntimeInspector
{
    private readonly CodexAppServerCommandResolver _commandResolver;

    public CodexRuntimeInspector(
        Func<string?>? pathProvider = null,
        Func<string, bool>? fileExists = null,
        Func<string, IEnumerable<string>>? enumerateDirectories = null,
        Func<string, string, IEnumerable<string>>? enumerateFiles = null,
        Func<string, string?>? environmentProvider = null,
        Func<CodexAppServerCommand, CodexCommandProbeResult>? probeCommand = null)
    {
        _commandResolver = new CodexAppServerCommandResolver(
            pathProvider,
            fileExists,
            enumerateDirectories,
            enumerateFiles,
            environmentProvider,
            probeCommand);
    }

    public CodexRuntimeSummary Inspect(AppSettings settings)
    {
        var endpoint = FirstNonEmpty(Environment.GetEnvironmentVariable("REMODEX_CODEX_ENDPOINT"), settings.CodexEndpoint);
        if (!string.IsNullOrWhiteSpace(endpoint))
        {
            return new CodexRuntimeSummary(
                State: "Configured endpoint",
                Source: endpoint,
                Detail: "Remodex will connect to this Codex app-server WebSocket endpoint instead of launching a local process.",
                ActionHint: "Use Settings to change or clear the endpoint.");
        }

        var resolvedCommand = _commandResolver.Resolve();
        if (resolvedCommand.Command is not null)
        {
            return new CodexRuntimeSummary(
                State: "Launchable",
                Source: resolvedCommand.Command.DisplayName,
                Detail: resolvedCommand.Command.IsStandaloneAppServer
                    ? $"Remodex verified this standalone app-server can run. Source: {resolvedCommand.Command.Source}."
                    : $"Remodex verified this command can run `codex app-server`. Source: {resolvedCommand.Command.Source}.",
                ActionHint: "Start or restart the bridge to use the local Codex runtime.");
        }

        var lastError = resolvedCommand.LastError;
        return new CodexRuntimeSummary(
            State: "Unavailable",
            Source: "Local Codex command",
            Detail: string.IsNullOrWhiteSpace(lastError)
                ? "No launchable Codex app-server command was found."
                : $"No launchable Codex app-server command was found. {lastError}",
            ActionHint: "Install a build that includes the bundled app-server, set REMODEX_CODEX_APP_SERVER_COMMAND, or configure a Codex app-server endpoint in Settings.");
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value))?.Trim() ?? "";
    }
}
