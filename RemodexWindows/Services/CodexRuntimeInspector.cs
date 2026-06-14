using RemodexWindows.Models;

namespace RemodexWindows.Services;

public sealed class CodexRuntimeInspector
{
    private readonly Func<string?> _pathProvider;
    private readonly Func<string, bool> _fileExists;

    public CodexRuntimeInspector(
        Func<string?>? pathProvider = null,
        Func<string, bool>? fileExists = null)
    {
        _pathProvider = pathProvider ?? (() => Environment.GetEnvironmentVariable("PATH"));
        _fileExists = fileExists ?? File.Exists;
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

        var executable = FindOnPath("codex");
        if (!string.IsNullOrWhiteSpace(executable))
        {
            return new CodexRuntimeSummary(
                State: "Found on PATH",
                Source: executable,
                Detail: "Remodex can launch `codex app-server` from PATH when the bridge starts.",
                ActionHint: "Start or restart the bridge to use the local Codex runtime.");
        }

        return new CodexRuntimeSummary(
            State: "Not found",
            Source: "PATH",
            Detail: "No codex executable was found on PATH and no endpoint is configured.",
            ActionHint: "Install Codex on this Windows user account or configure a Codex app-server endpoint in Settings.");
    }

    private string FindOnPath(string commandName)
    {
        var path = _pathProvider();
        if (string.IsNullOrWhiteSpace(path))
        {
            return "";
        }

        var extensions = OperatingSystem.IsWindows()
            ? new[] { ".exe", ".cmd", ".bat", "" }
            : new[] { "" };
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            foreach (var extension in extensions)
            {
                var candidate = Path.Combine(directory, commandName + extension);
                if (_fileExists(candidate))
                {
                    return candidate;
                }
            }
        }

        return "";
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value))?.Trim() ?? "";
    }
}
