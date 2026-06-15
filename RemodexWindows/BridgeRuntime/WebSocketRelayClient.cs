using System.Net.WebSockets;
using System.Text;

namespace RemodexWindows.BridgeRuntime;

public sealed class WebSocketRelayClientFactory : IRelayClientFactory
{
    public IRelayClient CreateClient()
    {
        return new WebSocketRelayClient();
    }
}

public sealed class WebSocketRelayClient : IRelayClient
{
    private readonly ClientWebSocket _socket = new();

    public async Task ConnectAsync(Uri uri, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken)
    {
        foreach (var (name, value) in headers)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                _socket.Options.SetRequestHeader(name, value);
            }
        }

        await _socket.ConnectAsync(uri, cancellationToken);
    }

    public async Task<string?> ReceiveTextAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        using var stream = new MemoryStream();
        while (true)
        {
            var result = await _socket.ReceiveAsync(buffer, cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return null;
            }

            stream.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
            {
                return Encoding.UTF8.GetString(stream.ToArray());
            }
        }
    }

    public Task SendTextAsync(string message, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(message);
        return _socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Remodex bridge stopping", cts.Token);
            }
        }
        catch
        {
            // Socket close is best effort; disconnects are expected during reconnects.
        }
        finally
        {
            _socket.Dispose();
        }
    }
}
