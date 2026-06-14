using System.Text;
using RemodexWindows.Models;

namespace RemodexWindows.Services;

public static class DiagnosticBundleBuilder
{
    public static string Build(
        BridgeStatus status,
        AppSettings settings,
        PairingDisplay pairing,
        TrustedDeviceSummary trustedDevices,
        CodexRuntimeSummary codexRuntime,
        IReadOnlyList<DiagnosticEntry> diagnostics)
    {
        var builder = new StringBuilder();
        AppendLine(builder, "Remodex Windows diagnostic bundle");
        AppendLine(builder, $"Generated: {DateTimeOffset.Now:O}");
        AppendLine(builder, "");
        AppendLine(builder, "[Status]");
        AppendLine(builder, $"Connection: {status.ConnectionStatus}");
        AppendLine(builder, $"Pairing: {status.PairingState}");
        AppendLine(builder, $"Runtime: {status.CodexRuntimeState}");
        AppendLine(builder, $"Version: {status.CurrentVersion}");
        AppendLine(builder, $"Last updated: {status.LastUpdatedAt:O}");
        AppendLine(builder, $"Last error: {status.LastError}");
        AppendLine(builder, "");
        AppendLine(builder, "[Configuration]");
        AppendLine(builder, $"Relay configured: {status.RelayConfigured}");
        AppendLine(builder, $"Push configured: {status.PushServiceConfigured}");
        AppendLine(builder, $"Codex endpoint configured: {!string.IsNullOrWhiteSpace(settings.CodexEndpoint)}");
        AppendLine(builder, $"Keep awake enabled: {settings.KeepAwakeEnabled}");
        AppendLine(builder, $"Auto refresh enabled: {settings.AutoRefreshEnabled}");
        AppendLine(builder, $"Auto refresh interval: {settings.AutoRefreshIntervalSeconds}s");
        AppendLine(builder, "");
        AppendLine(builder, "[Pairing]");
        AppendLine(builder, $"QR state: {pairing.State}");
        AppendLine(builder, $"Pairing code available: {!string.IsNullOrWhiteSpace(pairing.PairingCode)}");
        AppendLine(builder, $"Expires: {pairing.ExpiresAt:O}");
        AppendLine(builder, $"Trusted devices: {trustedDevices.State}");
        foreach (var label in trustedDevices.DeviceLabels)
        {
            AppendLine(builder, $"- {label}");
        }

        AppendLine(builder, "");
        AppendLine(builder, "[Codex runtime]");
        AppendLine(builder, $"State: {codexRuntime.State}");
        AppendLine(builder, $"Source: {codexRuntime.Source}");
        AppendLine(builder, $"Detail: {codexRuntime.Detail}");
        AppendLine(builder, $"Action: {codexRuntime.ActionHint}");
        AppendLine(builder, "");
        AppendLine(builder, "[Diagnostics]");
        foreach (var diagnostic in diagnostics)
        {
            AppendLine(builder, $"## {diagnostic.Name} [{diagnostic.State}]");
            AppendLine(builder, diagnostic.Detail);
            AppendLine(builder, "");
        }

        return LocalDiagnosticLogStore.RedactSensitiveIdentifiers(builder.ToString());
    }

    private static void AppendLine(StringBuilder builder, string value)
    {
        builder.AppendLine(value);
    }
}
