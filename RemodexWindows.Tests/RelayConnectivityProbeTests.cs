using System.Net;
using System.Net.WebSockets;
using RemodexWindows.Services;
using Xunit;

namespace RemodexWindows.Tests;

public sealed class RelayConnectivityProbeTests
{
    [Fact]
    public async Task RelayProbeConnectsAsMacRoleUnderRelaySessionPath()
    {
        await using var server = await LocalWebSocketProbeServer.StartAsync();
        var result = await new RelayConnectivityProbe().TestAsync(server.RelayUrl);

        Assert.True(result.Ok, result.Message);
        Assert.StartsWith("/relay/", server.RequestPath, StringComparison.Ordinal);
        Assert.NotEqual("/relay/", server.RequestPath);
        Assert.Equal("mac", server.RoleHeader);
        Assert.False(string.IsNullOrWhiteSpace(server.PairingVersionHeader));
    }

    [Fact]
    public async Task RelayProbeReportsInvalidRelayUrlWithoutConnecting()
    {
        var result = await new RelayConnectivityProbe().TestAsync("https://relay.local/relay");

        Assert.False(result.Ok);
        Assert.Equal("Relay URL must start with ws:// or wss://.", result.Message);
    }

    private sealed class LocalWebSocketProbeServer : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _serverTask;

        private LocalWebSocketProbeServer(string prefix, int port)
        {
            RelayUrl = $"ws://127.0.0.1:{port}/relay";
            _listener.Prefixes.Add(prefix);
            _listener.Start();
            _serverTask = Task.Run(AcceptOneAsync);
        }

        public string RelayUrl { get; }

        public string RequestPath { get; private set; } = "";

        public string? RoleHeader { get; private set; }

        public string? PairingVersionHeader { get; private set; }

        public static async Task<LocalWebSocketProbeServer> StartAsync()
        {
            for (var attempt = 0; attempt < 20; attempt++)
            {
                var port = Random.Shared.Next(20000, 50000);
                var prefix = $"http://127.0.0.1:{port}/";
                try
                {
                    var server = new LocalWebSocketProbeServer(prefix, port);
                    await Task.Delay(20);
                    return server;
                }
                catch (HttpListenerException)
                {
                }
            }

            throw new InvalidOperationException("Could not start a local WebSocket probe server.");
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            if (_listener.IsListening)
            {
                _listener.Stop();
            }

            try
            {
                await _serverTask.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch
            {
                // The listener is intentionally interrupted during disposal.
            }

            _listener.Close();
            _cts.Dispose();
        }

        private async Task AcceptOneAsync()
        {
            try
            {
                var context = await _listener.GetContextAsync();
                RequestPath = context.Request.Url?.AbsolutePath ?? "";
                RoleHeader = context.Request.Headers["x-role"];
                PairingVersionHeader = context.Request.Headers["x-pairing-version"];

                if (!context.Request.IsWebSocketRequest)
                {
                    context.Response.StatusCode = 400;
                    context.Response.Close();
                    return;
                }

                var webSocketContext = await context.AcceptWebSocketAsync(subProtocol: null);
                using var socket = webSocketContext.WebSocket;
                await socket.CloseAsync(
                    WebSocketCloseStatus.NormalClosure,
                    "probe accepted",
                    _cts.Token);
            }
            catch (Exception) when (_cts.IsCancellationRequested)
            {
            }
            finally
            {
                if (_listener.IsListening)
                {
                    _listener.Stop();
                }
            }
        }
    }
}
