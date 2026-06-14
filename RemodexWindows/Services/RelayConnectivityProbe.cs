using System.Net.WebSockets;
using System.Security.Cryptography;
using RemodexWindows.Models;

namespace RemodexWindows.Services;

public sealed class RelayConnectivityProbe : IRelayConnectivityProbe
{
    public async Task<RelayProbeResult> TestAsync(string relayUrl, CancellationToken cancellationToken = default)
    {
        var trimmed = relayUrl.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return Failure(trimmed, "Relay URL is empty.");
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var baseUri) ||
            baseUri.Scheme is not "ws" and not "wss")
        {
            return Failure(trimmed, "Relay URL must start with ws:// or wss://.");
        }

        var probeUri = BuildProbeUri(baseUri);
        try
        {
            using var socket = new ClientWebSocket();
            socket.Options.SetRequestHeader("x-role", "mac");
            socket.Options.SetRequestHeader("x-pairing-code", "PROBE");
            socket.Options.SetRequestHeader("x-pairing-version", "probe");
            socket.Options.SetRequestHeader("x-pairing-expires-at", DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds().ToString());
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            await socket.ConnectAsync(probeUri, timeout.Token);
            return new RelayProbeResult(
                Ok: true,
                Message: $"Relay responded at {baseUri.Host}.",
                RelayUrl: trimmed,
                CheckedAt: DateTimeOffset.Now);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Failure(trimmed, "Relay connection timed out.");
        }
        catch (Exception ex)
        {
            return Failure(trimmed, $"Relay connection failed: {ex.Message}");
        }
    }

    private static Uri BuildProbeUri(Uri baseUri)
    {
        var baseText = baseUri.AbsoluteUri.TrimEnd('/');
        var probeSession = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
        return new Uri($"{baseText}/{probeSession}");
    }

    private static RelayProbeResult Failure(string relayUrl, string message)
    {
        return new RelayProbeResult(
            Ok: false,
            Message: message,
            RelayUrl: relayUrl,
            CheckedAt: DateTimeOffset.Now);
    }
}
