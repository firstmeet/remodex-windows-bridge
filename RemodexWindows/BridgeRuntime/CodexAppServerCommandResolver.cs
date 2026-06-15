using System.ComponentModel;
using System.Diagnostics;

namespace RemodexWindows.BridgeRuntime;

public sealed record CodexAppServerCommand(
    string Command,
    bool UseCommandShell,
    string Source,
    bool IsStandaloneAppServer = false)
{
    public string DisplayName => IsStandaloneAppServer ? Command : $"{Command} app-server";

    public ProcessStartInfo CreateStartInfo(params string[] codexArguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = UseCommandShell ? Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe" : Command,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        if (UseCommandShell)
        {
            startInfo.ArgumentList.Add("/d");
            startInfo.ArgumentList.Add("/c");
            startInfo.ArgumentList.Add(BuildShellCommand(codexArguments));
        }
        else
        {
            foreach (var argument in codexArguments)
            {
                startInfo.ArgumentList.Add(argument);
            }
        }

        return startInfo;
    }

    private string BuildShellCommand(IEnumerable<string> codexArguments)
    {
        return string.Join(" ", new[] { QuoteCommand(Command) }.Concat(codexArguments.Select(QuoteShellArgument)));
    }

    private static string QuoteCommand(string command)
    {
        if (!command.Contains('\\') && !command.Contains('/') && !command.Contains(' '))
        {
            return command;
        }

        return QuoteShellArgument(command);
    }

    private static string QuoteShellArgument(string argument)
    {
        return "\"" + argument.Replace("\"", "\\\"") + "\"";
    }
}

public sealed record CodexAppServerResolveResult(
    CodexAppServerCommand? Command,
    IReadOnlyList<string> ProbeErrors)
{
    public bool IsAvailable => Command is not null;

    public string LastError => ProbeErrors.LastOrDefault() ?? "";
}

public sealed class CodexAppServerCommandResolver
{
    private const int DefaultProbeTimeoutMs = 1500;
    private const int DefaultMaxProbeCandidates = 32;

    private readonly Func<string?> _pathProvider;
    private readonly Func<string, bool> _fileExists;
    private readonly Func<string, IEnumerable<string>> _enumerateDirectories;
    private readonly Func<string, string, IEnumerable<string>> _enumerateFiles;
    private readonly Func<string, string?> _environmentProvider;
    private readonly Func<CodexAppServerCommand, CodexCommandProbeResult> _probeCommand;
    private readonly int _maxProbeCandidates;

    public CodexAppServerCommandResolver(
        Func<string?>? pathProvider = null,
        Func<string, bool>? fileExists = null,
        Func<string, IEnumerable<string>>? enumerateDirectories = null,
        Func<string, string, IEnumerable<string>>? enumerateFiles = null,
        Func<string, string?>? environmentProvider = null,
        Func<CodexAppServerCommand, CodexCommandProbeResult>? probeCommand = null,
        int maxProbeCandidates = DefaultMaxProbeCandidates)
    {
        _pathProvider = pathProvider ?? (() => Environment.GetEnvironmentVariable("PATH"));
        _fileExists = fileExists ?? File.Exists;
        _enumerateDirectories = enumerateDirectories ?? SafeEnumerateDirectories;
        _enumerateFiles = enumerateFiles ?? SafeEnumerateFiles;
        _environmentProvider = environmentProvider ?? Environment.GetEnvironmentVariable;
        _probeCommand = probeCommand ?? (command => ProbeCommand(command, DefaultProbeTimeoutMs));
        _maxProbeCandidates = maxProbeCandidates;
    }

    public CodexAppServerResolveResult Resolve()
    {
        var errors = new List<string>();
        foreach (var command in BuildCandidates().Take(_maxProbeCandidates))
        {
            var probe = _probeCommand(command);
            if (probe.Available)
            {
                return new CodexAppServerResolveResult(command, errors);
            }

            if (!string.IsNullOrWhiteSpace(probe.Error))
            {
                errors.Add($"{command.DisplayName}: {probe.Error}");
            }
        }

        return new CodexAppServerResolveResult(null, errors);
    }

    public IReadOnlyList<CodexAppServerCommand> BuildCandidates()
    {
        var candidates = new List<CodexAppServerCommand>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        AddCommandCandidate(
            candidates,
            seen,
            _environmentProvider("REMODEX_CODEX_COMMAND"),
            "REMODEX_CODEX_COMMAND");
        AddCommandCandidate(
            candidates,
            seen,
            _environmentProvider("REMODEX_CODEX_APP_SERVER_COMMAND"),
            "REMODEX_CODEX_APP_SERVER_COMMAND",
            isStandaloneAppServer: true);
        AddCommandCandidate(
            candidates,
            seen,
            Path.Combine(AppContext.BaseDirectory, "runtimes", "codex-app-server.exe"),
            "Bundled app-server",
            isStandaloneAppServer: true);
        AddPathCandidates(candidates, seen);
        AddKnownCodexInstallCandidates(candidates, seen);

        return candidates;
    }

    private void AddPathCandidates(List<CodexAppServerCommand> candidates, HashSet<string> seen)
    {
        var path = _pathProvider();
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            AddCodexFilesInDirectory(candidates, seen, directory, "PATH");
        }
    }

    private void AddKnownCodexInstallCandidates(List<CodexAppServerCommand> candidates, HashSet<string> seen)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        AddCodexFilesUnder(candidates, seen, Path.Combine(localAppData, "Programs", "OpenAI", "Codex", "bin"), "Codex CLI install");
        AddCodexFilesUnder(candidates, seen, Path.Combine(localAppData, "OpenAI", "Codex", "bin"), "Codex app install");

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var windowsApps = Path.Combine(programFiles, "WindowsApps");
        foreach (var packageDirectory in _enumerateDirectories(windowsApps)
            .Where(static directory => Path.GetFileName(directory).StartsWith("OpenAI.Codex_", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase))
        {
            AddCommandCandidate(candidates, seen, Path.Combine(packageDirectory, "app", "resources", "codex.exe"), "Codex App package");
            AddCommandCandidate(candidates, seen, Path.Combine(packageDirectory, "app", "Codex.exe"), "Codex App package");
        }
    }

    private void AddCodexFilesUnder(List<CodexAppServerCommand> candidates, HashSet<string> seen, string root, string source)
    {
        foreach (var file in _enumerateFiles(root, "codex.exe"))
        {
            AddCommandCandidate(candidates, seen, file, source);
        }

        foreach (var file in _enumerateFiles(root, "codex.cmd"))
        {
            AddCommandCandidate(candidates, seen, file, source);
        }
    }

    private void AddCodexFilesInDirectory(List<CodexAppServerCommand> candidates, HashSet<string> seen, string directory, string source)
    {
        foreach (var fileName in OperatingSystem.IsWindows()
            ? new[] { "codex.exe", "codex.cmd", "codex.bat", "codex" }
            : new[] { "codex" })
        {
            AddCommandCandidate(candidates, seen, Path.Combine(directory, fileName), source);
        }
    }

    private void AddCommandCandidate(
        List<CodexAppServerCommand> candidates,
        HashSet<string> seen,
        string? command,
        string source,
        bool isStandaloneAppServer = false)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return;
        }

        var normalized = command.Trim();
        if (LooksLikePath(normalized) && !_fileExists(normalized))
        {
            return;
        }

        var useCommandShell = OperatingSystem.IsWindows() &&
            (!LooksLikePath(normalized) ||
             normalized.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
             normalized.EndsWith(".bat", StringComparison.OrdinalIgnoreCase));
        var key = $"{useCommandShell}:{normalized}";
        if (!seen.Add(key))
        {
            return;
        }

        candidates.Add(new CodexAppServerCommand(normalized, useCommandShell, source, isStandaloneAppServer));
    }

    private static bool LooksLikePath(string value)
    {
        return value.Contains('\\') ||
            value.Contains('/') ||
            Path.IsPathRooted(value);
    }

    private static IEnumerable<string> SafeEnumerateDirectories(string directory)
    {
        try
        {
            return Directory.Exists(directory) ? Directory.EnumerateDirectories(directory).ToArray() : [];
        }
        catch (UnauthorizedAccessException)
        {
            return [];
        }
        catch (IOException)
        {
            return [];
        }
    }

    private static IEnumerable<string> SafeEnumerateFiles(string directory, string pattern)
    {
        try
        {
            return Directory.Exists(directory)
                ? Directory.EnumerateFiles(directory, pattern, SearchOption.AllDirectories).ToArray()
                : [];
        }
        catch (UnauthorizedAccessException)
        {
            return [];
        }
        catch (IOException)
        {
            return [];
        }
    }

    private static CodexCommandProbeResult ProbeCommand(CodexAppServerCommand command, int timeoutMs)
    {
        using var process = new Process();
        process.StartInfo = command.IsStandaloneAppServer
            ? command.CreateStartInfo("--help")
            : command.CreateStartInfo("app-server", "--help");
        process.StartInfo.RedirectStandardOutput = true;
        process.StartInfo.RedirectStandardError = true;

        try
        {
            if (!process.Start())
            {
                return CodexCommandProbeResult.Unavailable("process did not start");
            }

            if (!process.WaitForExit(timeoutMs))
            {
                TryKill(process);
                return CodexCommandProbeResult.Unavailable($"probe timed out after {timeoutMs} ms");
            }

            var output = ReadAvailable(process.StandardOutput);
            var error = ReadAvailable(process.StandardError);
            if (process.ExitCode == 0)
            {
                return CodexCommandProbeResult.Success();
            }

            return CodexCommandProbeResult.Unavailable(
                FirstNonEmpty(error, output, $"probe exited with code {process.ExitCode}"));
        }
        catch (Win32Exception ex)
        {
            return CodexCommandProbeResult.Unavailable(ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return CodexCommandProbeResult.Unavailable(ex.Message);
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Best effort cleanup for probes that opened a GUI or hung.
        }
    }

    private static string ReadAvailable(StreamReader reader)
    {
        try
        {
            return reader.ReadToEnd().Trim();
        }
        catch
        {
            return "";
        }
    }

    private static string FirstNonEmpty(params string[] values)
    {
        return values.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value)) ?? "";
    }
}

public sealed record CodexCommandProbeResult(bool Available, string Error)
{
    public static CodexCommandProbeResult Success() => new(true, "");

    public static CodexCommandProbeResult Unavailable(string error) => new(false, error);
}
