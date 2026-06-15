using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;

namespace RemodexWindows.BridgeRuntime;

public sealed class CodexAppServerTransportFactory(string? endpoint = null) : ICodexTransportFactory
{
    public ICodexTransport CreateTransport()
    {
        if (!string.IsNullOrWhiteSpace(endpoint))
        {
            return new WebSocketCodexTransport(new Uri(endpoint));
        }

        return new CodexAppServerTransport();
    }
}

public sealed class CodexAppServerTransport(CodexAppServerCommandResolver? commandResolver = null) : ICodexTransport
{
    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private readonly CodexAppServerCommandResolver _commandResolver = commandResolver ?? new CodexAppServerCommandResolver();
    private Process? _process;
    private CancellationTokenSource? _readerCts;

    public event EventHandler<string>? MessageReceived;
    public event EventHandler<string>? TransportError;
    public event EventHandler? Closed;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (_process is not null)
        {
            return Task.CompletedTask;
        }

        var resolvedCommand = _commandResolver.Resolve();
        if (resolvedCommand.Command is null)
        {
            var suffix = string.IsNullOrWhiteSpace(resolvedCommand.LastError)
                ? ""
                : $" Last probe error: {resolvedCommand.LastError}";
            throw new InvalidOperationException($"Could not find a launchable Codex app-server command.{suffix}");
        }

        var startInfo = resolvedCommand.Command.IsStandaloneAppServer
            ? resolvedCommand.Command.CreateStartInfo()
            : resolvedCommand.Command.CreateStartInfo("app-server");
        startInfo.RedirectStandardInput = true;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
        startInfo.StandardInputEncoding = Utf8NoBom;
        startInfo.StandardOutputEncoding = Utf8NoBom;
        startInfo.StandardErrorEncoding = Utf8NoBom;
        startInfo.CreateNoWindow = true;

        TransportError?.Invoke(this, $"INFO: launching {resolvedCommand.Command.DisplayName} ({resolvedCommand.Command.Source})");
        _process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start Codex app-server.");
        _readerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _ = Task.Run(() => ReadStdoutAsync(_readerCts.Token), CancellationToken.None);
        _ = Task.Run(() => ReadStderrAsync(_readerCts.Token), CancellationToken.None);
        _ = Task.Run(() => WaitForExitAsync(_readerCts.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task SendAsync(string message, CancellationToken cancellationToken)
    {
        if (_process?.HasExited != false || _process.StandardInput.BaseStream is null)
        {
            return;
        }

        var bytes = Utf8NoBom.GetBytes(message + "\n");
        await _process.StandardInput.BaseStream.WriteAsync(bytes.AsMemory(), cancellationToken);
        await _process.StandardInput.BaseStream.FlushAsync(cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        _readerCts?.Cancel();
        _readerCts?.Dispose();
        if (_process is { HasExited: false })
        {
            try
            {
                _process.Kill(entireProcessTree: true);
                await _process.WaitForExitAsync();
            }
            catch
            {
                // Best effort shutdown.
            }
        }

        _process?.Dispose();
    }

    private async Task ReadStdoutAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (_process is not null && !cancellationToken.IsCancellationRequested)
            {
                var line = await _process.StandardOutput.ReadLineAsync(cancellationToken);
                if (line is null)
                {
                    return;
                }

                if (!string.IsNullOrWhiteSpace(line))
                {
                    MessageReceived?.Invoke(this, line);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            TransportError?.Invoke(this, ex.Message);
        }
    }

    private async Task ReadStderrAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (_process is not null && !cancellationToken.IsCancellationRequested)
            {
                var line = await _process.StandardError.ReadLineAsync(cancellationToken);
                if (line is null)
                {
                    return;
                }

                if (!string.IsNullOrWhiteSpace(line))
                {
                    TransportError?.Invoke(this, line);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            TransportError?.Invoke(this, ex.Message);
        }
    }

    private async Task WaitForExitAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (_process is not null)
            {
                await _process.WaitForExitAsync(cancellationToken);
                Closed?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}

public sealed class WebSocketCodexTransport(Uri endpoint) : ICodexTransport
{
    private readonly ClientWebSocket _socket = new();
    private CancellationTokenSource? _readerCts;

    public event EventHandler<string>? MessageReceived;
    public event EventHandler<string>? TransportError;
    public event EventHandler? Closed;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await _socket.ConnectAsync(endpoint, cancellationToken);
        _readerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _ = Task.Run(() => ReadMessagesAsync(_readerCts.Token), CancellationToken.None);
    }

    public Task SendAsync(string message, CancellationToken cancellationToken)
    {
        var bytes = Encoding.UTF8.GetBytes(message);
        return _socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        _readerCts?.Cancel();
        _readerCts?.Dispose();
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
            // Socket close is best effort; reconnect and shutdown races are expected.
        }
        finally
        {
            _socket.Dispose();
        }
    }

    private async Task ReadMessagesAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];
        var message = new MemoryStream();
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var result = await _socket.ReceiveAsync(buffer, cancellationToken);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    Closed?.Invoke(this, EventArgs.Empty);
                    return;
                }

                message.Write(buffer, 0, result.Count);
                if (!result.EndOfMessage)
                {
                    continue;
                }

                var payload = Encoding.UTF8.GetString(message.ToArray());
                message.SetLength(0);
                if (!string.IsNullOrWhiteSpace(payload))
                {
                    MessageReceived?.Invoke(this, payload);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            TransportError?.Invoke(this, ex.Message);
        }
        finally
        {
            message.Dispose();
        }
    }
}
