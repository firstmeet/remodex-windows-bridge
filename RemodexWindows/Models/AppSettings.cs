namespace RemodexWindows.Models;

public sealed record AppSettings(
    string RepoRoot,
    string StateDirectory,
    string SessionsDirectory,
    string RelayUrl,
    string PushServiceUrl,
    string CodexEndpoint,
    string Theme,
    bool StartBridgeInForeground,
    bool KeepAwakeEnabled,
    bool AutoRefreshEnabled,
    int AutoRefreshIntervalSeconds)
{
    public const int MinAutoRefreshIntervalSeconds = 5;
    public const int MaxAutoRefreshIntervalSeconds = 300;
    public const int DefaultAutoRefreshIntervalSeconds = 15;

    public static AppSettings CreateDefault()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var repoRoot = FindRepoRoot(AppContext.BaseDirectory)
            ?? Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        return new AppSettings(
            RepoRoot: repoRoot,
            StateDirectory: Environment.GetEnvironmentVariable("REMODEX_DEVICE_STATE_DIR") ?? Path.Combine(home, ".remodex"),
            SessionsDirectory: Path.Combine(Environment.GetEnvironmentVariable("CODEX_HOME") ?? Path.Combine(home, ".codex"), "sessions"),
            RelayUrl: Environment.GetEnvironmentVariable("REMODEX_RELAY") ?? "",
            PushServiceUrl: Environment.GetEnvironmentVariable("REMODEX_PUSH_SERVICE") ?? "",
            CodexEndpoint: Environment.GetEnvironmentVariable("REMODEX_CODEX_ENDPOINT") ?? "",
            Theme: "Default",
            StartBridgeInForeground: true,
            KeepAwakeEnabled: false,
            AutoRefreshEnabled: true,
            AutoRefreshIntervalSeconds: DefaultAutoRefreshIntervalSeconds);
    }

    public AppSettings Normalized()
    {
        return this with
        {
            AutoRefreshIntervalSeconds = Math.Clamp(
                AutoRefreshIntervalSeconds <= 0 ? DefaultAutoRefreshIntervalSeconds : AutoRefreshIntervalSeconds,
                MinAutoRefreshIntervalSeconds,
                MaxAutoRefreshIntervalSeconds),
        };
    }

    private static string? FindRepoRoot(string startPath)
    {
        var directory = new DirectoryInfo(startPath);
        while (directory is not null)
        {
            if (Directory.Exists(Path.Combine(directory.FullName, ".git")) &&
                Directory.Exists(Path.Combine(directory.FullName, "RemodexWindows")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        return null;
    }
}
