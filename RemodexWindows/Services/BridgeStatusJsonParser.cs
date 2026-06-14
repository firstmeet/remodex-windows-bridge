using System.Text.Json;
using RemodexWindows.Models;

namespace RemodexWindows.Services;

public static class BridgeStatusJsonParser
{
    public static BridgeStatus Parse(string rawJson, DateTimeOffset observedAt)
    {
        using var document = JsonDocument.Parse(rawJson);
        var root = document.RootElement;
        var daemonConfig = TryGetObject(root, "daemonConfig");
        var pairing = TryGetObject(root, "pairingSession");
        var bridgeStatus = TryGetObject(root, "bridgeStatus");
        var statusSource = bridgeStatus.ValueKind == JsonValueKind.Object ? bridgeStatus : root;

        return new BridgeStatus(
            ConnectionStatus: ReadString(statusSource, "connectionStatus", "unknown"),
            PairingState: pairing.ValueKind == JsonValueKind.Object ? "ready" : "not paired",
            CodexRuntimeState: ReadString(statusSource, "codexLaunchState", "unknown"),
            LastError: ReadString(statusSource, "lastError", ""),
            RelayConfigured: ReadBool(daemonConfig, "relayConfigured"),
            PushServiceConfigured: ReadBool(daemonConfig, "pushServiceConfigured"),
            CurrentVersion: ReadString(root, "currentVersion", ""),
            LastUpdatedAt: observedAt);
    }

    private static JsonElement TryGetObject(JsonElement element, string propertyName)
    {
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(propertyName, out var value)
            ? value
            : default;
    }

    private static string ReadString(JsonElement element, string propertyName, string fallback)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(propertyName, out var value))
        {
            return fallback;
        }

        return value.ValueKind == JsonValueKind.String ? value.GetString() ?? fallback : fallback;
    }

    private static bool ReadBool(JsonElement element, string propertyName)
    {
        return element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(propertyName, out var value) &&
            value.ValueKind == JsonValueKind.True;
    }
}
