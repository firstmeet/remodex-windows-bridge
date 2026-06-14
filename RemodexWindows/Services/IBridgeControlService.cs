using RemodexWindows.Models;

namespace RemodexWindows.Services;

public interface IBridgeControlService
{
    Task<BridgeStatus> GetStatusAsync(CancellationToken cancellationToken = default);

    Task<BridgeCommandResult> StartBridgeAsync(CancellationToken cancellationToken = default);

    Task<BridgeCommandResult> StopBridgeAsync(CancellationToken cancellationToken = default);

    Task<BridgeCommandResult> RestartBridgeAsync(CancellationToken cancellationToken = default);

    Task<BridgeCommandResult> RefreshPairingAsync(CancellationToken cancellationToken = default);

    Task<BridgeCommandResult> ResetPairingAsync(CancellationToken cancellationToken = default);

    Task<BridgeCommandResult> ResumeLastThreadAsync(CancellationToken cancellationToken = default);

    Task<BridgeCommandResult> ResumeThreadAsync(ThreadSummary thread, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ThreadSummary>> GetRecentThreadsAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DiagnosticEntry>> GetDiagnosticsAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DiagnosticEntry>> RunDiagnosticsAsync(AppSettings settings, CancellationToken cancellationToken = default);

    PairingDisplay ReadPairingDisplay(string terminalOutput = "", string message = "");

    TrustedDeviceSummary ReadTrustedDeviceSummary();

    CodexRuntimeSummary ReadCodexRuntimeSummary(AppSettings settings);

    AppSettings LoadSettings();

    Task SaveSettingsAsync(AppSettings settings, CancellationToken cancellationToken = default);

    Task<RelayProbeResult> TestRelayAsync(AppSettings settings, CancellationToken cancellationToken = default);
}
