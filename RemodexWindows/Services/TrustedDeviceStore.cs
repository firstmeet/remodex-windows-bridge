using System.Text;
using System.Text.Json;
using RemodexWindows.Models;

namespace RemodexWindows.Services;

public sealed class TrustedDeviceStore
{
    private readonly string _stateRoot;

    public TrustedDeviceStore(string stateRoot)
    {
        _stateRoot = stateRoot;
    }

    public TrustedDeviceSummary ReadSummary()
    {
        var path = Path.Combine(_stateRoot, "windows-device-identity.json");
        if (!File.Exists(path))
        {
            return TrustedDeviceSummary.Empty;
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            if (!document.RootElement.TryGetProperty("TrustedPhones", out var trustedPhones) &&
                !document.RootElement.TryGetProperty("trustedPhones", out trustedPhones))
            {
                return TrustedDeviceSummary.Empty;
            }

            if (trustedPhones.ValueKind != JsonValueKind.Object)
            {
                return TrustedDeviceSummary.Empty;
            }

            var labels = trustedPhones.EnumerateObject()
                .Select(static phone => SafeDeviceLabel(phone.Name))
                .Where(static label => !string.IsNullOrWhiteSpace(label))
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            return labels.Length == 0
                ? TrustedDeviceSummary.Empty
                : new TrustedDeviceSummary(
                    State: labels.Length == 1 ? "1 trusted device" : $"{labels.Length} trusted devices",
                    DeviceCount: labels.Length,
                    DeviceLabels: labels,
                    Detail: "Trusted devices can reconnect without scanning a fresh QR while local trust is preserved.");
        }
        catch (Exception ex)
        {
            return new TrustedDeviceSummary(
                State: "Trust state unreadable",
                DeviceCount: 0,
                DeviceLabels: [],
                Detail: $"Could not read trusted device state: {ex.Message}");
        }
    }

    private static string SafeDeviceLabel(string deviceId)
    {
        var trimmed = deviceId.Trim();
        if (trimmed.Length <= 14)
        {
            return trimmed;
        }

        return $"{trimmed[..8]}...{trimmed[^4..]}";
    }
}
