namespace RemodexWindows.Models;

public sealed record BridgeStatus(
    string ConnectionStatus,
    string PairingState,
    string CodexRuntimeState,
    string LastError,
    bool RelayConfigured,
    bool PushServiceConfigured,
    string CurrentVersion,
    DateTimeOffset? LastUpdatedAt);

public sealed record BridgeCommandResult(
    bool Ok,
    string Message,
    string RawOutput);

public sealed record RelayProbeResult(
    bool Ok,
    string Message,
    string RelayUrl,
    DateTimeOffset CheckedAt);

public sealed record ThreadSummary(
    string Title,
    string ThreadId,
    string Cwd,
    string State,
    DateTimeOffset LastActivityAt);

public sealed record DiagnosticEntry(
    string Name,
    string State,
    string Detail);
