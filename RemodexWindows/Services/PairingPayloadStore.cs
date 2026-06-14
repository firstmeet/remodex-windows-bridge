using System.Text;
using System.Text.Json;
using QRCoder;
using RemodexWindows.Models;

namespace RemodexWindows.Services;

public sealed class PairingPayloadStore
{
    private readonly string _stateRoot;

    public PairingPayloadStore(string stateRoot)
    {
        _stateRoot = stateRoot;
    }

    public PairingDisplay ReadLatest(string terminalOutput = "", string message = "")
    {
        var path = Path.Combine(_stateRoot, "pairing-session.json");
        if (!File.Exists(path))
        {
            return PairingDisplay.Empty with
            {
                TerminalOutput = terminalOutput,
                Message = string.IsNullOrWhiteSpace(message) ? PairingDisplay.Empty.Message : message,
            };
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            var root = document.RootElement;
            var payload = root.TryGetProperty("pairingPayload", out var payloadElement)
                ? payloadElement
                : root;
            var payloadJson = JsonSerializer.Serialize(payload);
            var png = GenerateQrPng(payloadJson);
            return new PairingDisplay(
                State: "Ready",
                PairingCode: ReadString(root, "pairingCode"),
                QrPayload: payloadJson,
                QrPng: png,
                ExpiresAt: ReadExpiresAt(payload),
                TerminalOutput: terminalOutput,
                Message: string.IsNullOrWhiteSpace(message) ? "Pairing QR is ready." : message);
        }
        catch (Exception ex)
        {
            return PairingDisplay.Empty with
            {
                State = "Unreadable",
                TerminalOutput = terminalOutput,
                Message = $"Could not read local pairing payload: {ex.Message}",
            };
        }
    }

    private static byte[] GenerateQrPng(string payloadJson)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(payloadJson, QRCodeGenerator.ECCLevel.Q);
        var qr = new PngByteQRCode(data);
        return qr.GetGraphic(12);
    }

    private static DateTimeOffset? ReadExpiresAt(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object ||
            !payload.TryGetProperty("expiresAt", out var value))
        {
            return null;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var epochMilliseconds))
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(epochMilliseconds);
        }

        if (value.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(value.GetString(), out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private static string ReadString(JsonElement element, string propertyName)
    {
        return element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(propertyName, out var value) &&
            value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";
    }
}
