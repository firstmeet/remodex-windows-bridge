using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using RemodexWindows.BridgeRuntime;
using Xunit;

namespace RemodexWindows.Tests;

public sealed class PublicRelayIntegrationTests
{
    [Fact]
    public async Task ConfiguredPublicRelayAcceptsWindowsBridgeWebSocket()
    {
        var relayUrl = Environment.GetEnvironmentVariable("REMODEX_PUBLIC_RELAY_URL");
        if (string.IsNullOrWhiteSpace(relayUrl))
        {
            return;
        }

        var stateRoot = Path.Combine(Path.GetTempPath(), $"remodex-public-relay-{Guid.NewGuid():N}");
        try
        {
            var store = new FileBridgeRuntimeStateStore(stateRoot);
            var controller = new NativeWindowsBridgeServiceController(
                store,
                relayClientFactory: new ProbeRelayClientFactory(),
                now: () => DateTimeOffset.Parse("2026-06-14T12:00:00Z"),
                runtimeRestartDelay: TimeSpan.FromMilliseconds(50));

            await controller.ConfigureAndStartAsync(new WindowsBridgeConfig(
                stateRoot,
                relayUrl.Trim(),
                null,
                null,
                KeepAwakeEnabled: false));

            var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
            WindowsBridgeRuntimeStatus? runtimeStatus = null;
            while (DateTimeOffset.UtcNow < deadline)
            {
                runtimeStatus = (await controller.GetStatusAsync()).RuntimeStatus;
                if (runtimeStatus?.State == WindowsBridgeConnectionState.Connected)
                {
                    break;
                }

                await Task.Delay(100);
            }

            await controller.StopAsync();

            Assert.Equal(WindowsBridgeConnectionState.Connected, runtimeStatus?.State);
            Assert.Null(runtimeStatus?.LastError);
        }
        finally
        {
            if (Directory.Exists(stateRoot))
            {
                Directory.Delete(stateRoot, recursive: true);
            }
        }
    }

    private sealed class ProbeRelayClientFactory : IRelayClientFactory
    {
        public IRelayClient CreateClient()
        {
            return new ProbeRelayClient();
        }
    }

    private sealed class ProbeRelayClient : IRelayClient
    {
        private readonly ClientWebSocket _socket = new();
        private bool _sentPing;

        public async Task ConnectAsync(Uri uri, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken)
        {
            foreach (var (name, value) in headers)
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    _socket.Options.SetRequestHeader(name, value);
                }
            }

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(8));
            await _socket.ConnectAsync(uri, cts.Token);
        }

        public async Task<string?> ReceiveTextAsync(CancellationToken cancellationToken)
        {
            if (!_sentPing)
            {
                _sentPing = true;
                await SendTextAsync("""{"kind":"ping"}""", cancellationToken);
            }

            var buffer = new byte[8192];
            using var stream = new MemoryStream();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                while (true)
                {
                    var result = await _socket.ReceiveAsync(buffer, cts.Token);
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
            catch (OperationCanceledException)
            {
                return null;
            }
        }

        public Task SendTextAsync(string message, CancellationToken cancellationToken)
        {
            using var _ = JsonDocument.Parse(message);
            var bytes = Encoding.UTF8.GetBytes(message);
            return _socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, cancellationToken);
        }

        public async ValueTask DisposeAsync()
        {
            if (_socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await _socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Remodex test stopping", cts.Token);
            }

            _socket.Dispose();
        }
    }
}
