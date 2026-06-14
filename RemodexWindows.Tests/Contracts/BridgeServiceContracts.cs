namespace RemodexWindows.Tests.Contracts;

public sealed record WindowsTaskDefinition(
    string TaskName,
    string ExecutablePath,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    IReadOnlyDictionary<string, string> Environment,
    bool RunOnlyWhenUserIsLoggedOn);

public interface IWindowsTaskSchedulerGateway
{
    Task RegisterOrUpdateAsync(WindowsTaskDefinition definition, CancellationToken cancellationToken = default);

    Task StartAsync(string taskName, CancellationToken cancellationToken = default);

    Task StopAsync(string taskName, CancellationToken cancellationToken = default);

    Task<bool> IsInstalledAsync(string taskName, CancellationToken cancellationToken = default);

    Task<bool> IsRunningAsync(string taskName, CancellationToken cancellationToken = default);
}
