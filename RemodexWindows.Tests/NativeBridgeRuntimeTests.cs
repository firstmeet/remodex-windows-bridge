using System.Buffers.Binary;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Drawing;
using System.Drawing.Imaging;
using Org.BouncyCastle.Crypto.Agreement;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;
using RemodexWindows.BridgeRuntime;
using RemodexWindows.Models;
using RemodexWindows.Services;
using Xunit;

namespace RemodexWindows.Tests;

public sealed class NativeBridgeRuntimeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"remodex-native-bridge-{Guid.NewGuid():N}");

    [Fact]
    public async Task NativeControllerStartsWithoutNodeAndPublishesPairingPayload()
    {
        var stateRoot = Path.Combine(_root, ".remodex");
        var store = new FileBridgeRuntimeStateStore(stateRoot);
        var controller = new NativeWindowsBridgeServiceController(
            store,
            now: () => DateTimeOffset.Parse("2026-06-14T12:00:00Z"));

        await controller.ConfigureAndStartAsync(new WindowsBridgeConfig(
            stateRoot,
            "ws://127.0.0.1:9000/relay",
            null,
            null,
            KeepAwakeEnabled: false));

        var status = await controller.GetStatusAsync();

        Assert.True(status.RuntimeRunning);
        Assert.Equal(WindowsBridgeConnectionState.Running, status.RuntimeStatus?.State);
        Assert.NotNull(status.PairingPayload);
        Assert.Equal("windows", ((JsonElement)status.PairingPayload.Payload["platform"]!).GetString());
        Assert.True(File.Exists(Path.Combine(stateRoot, "pairing-session.json")));
        Assert.True(File.Exists(Path.Combine(stateRoot, "windows-bridge-status.json")));
    }

    [Fact]
    public async Task NativeControllerKeepsDisplayAwakeOnlyWhileBridgeRuns()
    {
        var stateRoot = Path.Combine(_root, ".remodex-keep-awake");
        var store = new FileBridgeRuntimeStateStore(stateRoot);
        var system = new RecordingLocalSystemService();
        var controller = new NativeWindowsBridgeServiceController(
            store,
            now: () => DateTimeOffset.Parse("2026-06-14T12:00:00Z"),
            localSystemService: system);

        await controller.ConfigureAndStartAsync(new WindowsBridgeConfig(
            stateRoot,
            "",
            null,
            null,
            KeepAwakeEnabled: true));

        Assert.Equal(1, system.KeepDisplayAwakeCalls);
        Assert.Equal(0, system.ClearKeepAwakeCalls);

        await controller.StopAsync();

        Assert.Equal(1, system.KeepDisplayAwakeCalls);
        Assert.Equal(1, system.ClearKeepAwakeCalls);
    }

    [Fact]
    public async Task NativeControllerClearsKeepAwakeWhenRestartedWithSettingDisabled()
    {
        var stateRoot = Path.Combine(_root, ".remodex-keep-awake-toggle");
        var store = new FileBridgeRuntimeStateStore(stateRoot);
        var system = new RecordingLocalSystemService();
        var controller = new NativeWindowsBridgeServiceController(
            store,
            now: () => DateTimeOffset.Parse("2026-06-14T12:00:00Z"),
            localSystemService: system);

        await controller.ConfigureAndStartAsync(new WindowsBridgeConfig(
            stateRoot,
            "",
            null,
            null,
            KeepAwakeEnabled: true));
        await controller.ConfigureAndStartAsync(new WindowsBridgeConfig(
            stateRoot,
            "",
            null,
            null,
            KeepAwakeEnabled: false));

        Assert.Equal(1, system.KeepDisplayAwakeCalls);
        Assert.Equal(1, system.ClearKeepAwakeCalls);
    }

    [Fact]
    public async Task NativeControllerKeepsRuntimeSupervisedAfterRelayFailure()
    {
        var stateRoot = Path.Combine(_root, ".remodex-supervised");
        var store = new FileBridgeRuntimeStateStore(stateRoot);
        var relayFactory = new CountingRelayClientFactory(
            () => new FailingRelayClient(new InvalidOperationException("relay offline")));
        var controller = new NativeWindowsBridgeServiceController(
            store,
            relayFactory,
            now: () => DateTimeOffset.Parse("2026-06-14T12:00:00Z"),
            runtimeRestartDelay: TimeSpan.FromMilliseconds(10));

        await controller.ConfigureAndStartAsync(new WindowsBridgeConfig(
            stateRoot,
            "ws://127.0.0.1:9000/relay",
            null,
            null,
            KeepAwakeEnabled: false));

        WindowsBridgeServiceStatus? status = null;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(2);
        while (DateTimeOffset.UtcNow < deadline)
        {
            status = await controller.GetStatusAsync();
            if (relayFactory.CreateCount >= 2 &&
                status.RuntimeStatus?.State == WindowsBridgeConnectionState.Error)
            {
                break;
            }

            await Task.Delay(20);
        }

        status ??= await controller.GetStatusAsync();
        await controller.StopAsync();

        Assert.True(relayFactory.CreateCount >= 2);
        Assert.True(status.RuntimeRunning);
        Assert.Equal(WindowsBridgeConnectionState.Error, status.RuntimeStatus?.State);
        Assert.Equal("relay offline", status.RuntimeStatus?.LastError);
    }

    [Fact]
    public async Task NativeRuntimeLogsCodexWarningsWithoutErrorLabel()
    {
        var stateRoot = Path.Combine(_root, ".remodex-codex-warning");
        var store = new FileBridgeRuntimeStateStore(stateRoot);
        var relay = new FakeRelayClient([""]);
        var codex = new FakeCodexTransport();
        var host = new NativeBridgeRuntimeHost(
            store,
            new FakeRelayClientFactory(relay),
            new FakeCodexTransportFactory(codex));
        var config = new WindowsBridgeConfig(
            stateRoot,
            "ws://127.0.0.1:9000/relay",
            null,
            null,
            KeepAwakeEnabled: false);
        var pairing = CreatePairingPayload("session-warning");

        var runTask = host.RunAsync(config, pairing, CancellationToken.None);
        await Task.Delay(20);

        codex.EmitTransportError("WARNING: proceeding, even though we could not create PATH aliases: operation would block");
        codex.EmitTransportError("INFO: launching C:\\Program Files\\Remodex\\runtimes\\codex-app-server.exe (Bundled app-server)");
        codex.EmitTransportError("fatal app-server failure");
        await runTask;

        var logs = store.ReadLogTail();
        Assert.Contains(logs, static line => line.Contains("Codex app-server warning: WARNING: proceeding", StringComparison.Ordinal));
        Assert.Contains(logs, static line => line.Contains("Codex app-server info: INFO: launching", StringComparison.Ordinal));
        Assert.Contains(logs, static line => line.Contains("Codex app-server error: fatal app-server failure", StringComparison.Ordinal));
        Assert.DoesNotContain(logs, static line => line.Contains("Codex app-server error: WARNING:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task CodexAppServerTransportWritesUtf8ToStandardInput()
    {
        var scriptRoot = Path.Combine(_root, "stdio-utf8-probe");
        Directory.CreateDirectory(scriptRoot);
        var scriptPath = Path.Combine(scriptRoot, "read-stdin.ps1");
        var commandPath = Path.Combine(scriptRoot, "read-stdin.cmd");
        var outputPath = Path.Combine(scriptRoot, "stdin.bin");
        await File.WriteAllTextAsync(scriptPath, """
        $stream = [Console]::OpenStandardInput()
        $bytes = New-Object System.Collections.Generic.List[byte]
        while ($true) {
            $value = $stream.ReadByte()
            if ($value -lt 0) {
                break
            }

            [void]$bytes.Add([byte]$value)
            if ($value -eq 10) {
                break
            }
        }

        [IO.File]::WriteAllBytes((Join-Path $PSScriptRoot 'stdin.bin'), $bytes.ToArray())
        """, Encoding.UTF8);
        await File.WriteAllTextAsync(commandPath, """
        @echo off
        powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0read-stdin.ps1"
        """, Encoding.ASCII);
        var resolver = new CodexAppServerCommandResolver(
            pathProvider: () => "",
            fileExists: path => string.Equals(path, commandPath, StringComparison.OrdinalIgnoreCase),
            enumerateDirectories: _ => [],
            enumerateFiles: (_, _) => [],
            environmentProvider: name => name == "REMODEX_CODEX_APP_SERVER_COMMAND" ? commandPath : null,
            probeCommand: _ => CodexCommandProbeResult.Success());
        await using var transport = new CodexAppServerTransport(resolver);
        var message = """{"id":"utf8","method":"thread/start","params":{"prompt":"你好🙂"}}""";

        await transport.StartAsync(CancellationToken.None);
        await transport.SendAsync(message, CancellationToken.None);

        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (!File.Exists(outputPath) && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.True(File.Exists(outputPath));
        Assert.Equal(Encoding.UTF8.GetBytes(message + "\n"), await File.ReadAllBytesAsync(outputPath));
    }

    [Fact]
    public async Task NativeBridgeControlServiceUsesNativeBridgeWithoutNodeSettings()
    {
        var settingsPath = Path.Combine(_root, "settings.json");
        var stateRoot = Path.Combine(_root, ".remodex");
        var sessionsRoot = Path.Combine(_root, "sessions");
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(sessionsRoot);
        var settings = AppSettings.CreateDefault() with
        {
            RepoRoot = _root,
            StateDirectory = stateRoot,
            SessionsDirectory = sessionsRoot,
            RelayUrl = "ws://127.0.0.1:9000/relay",
            PushServiceUrl = "http://127.0.0.1:9100/push",
        };
        new AppSettingsStore(settingsPath).Save(settings);
        var service = new NativeBridgeControlService(settingsStore: new AppSettingsStore(settingsPath));

        var start = await service.StartBridgeAsync();
        var status = await service.GetStatusAsync();
        var pairing = service.ReadPairingDisplay();

        Assert.True(start.Ok);
        Assert.Equal("running", status.ConnectionStatus);
        Assert.Equal("ready", status.PairingState);
        Assert.True(status.RelayConfigured);
        Assert.True(status.PushServiceConfigured);
        Assert.Equal("Ready", pairing.State);
        Assert.NotNull(pairing.QrPng);
    }

    [Fact]
    public async Task NativeBridgeControlServiceOpensSelectedAndRememberedThreads()
    {
        var settingsPath = Path.Combine(_root, "settings.json");
        var stateRoot = Path.Combine(_root, ".remodex");
        var sessionsRoot = Path.Combine(_root, "sessions");
        Directory.CreateDirectory(stateRoot);
        Directory.CreateDirectory(sessionsRoot);
        File.WriteAllText(Path.Combine(stateRoot, "last-thread.json"), """
        {
          "threadId": "remembered-thread",
          "source": "phone",
          "updatedAt": "2026-06-14T12:00:00Z"
        }
        """);
        var settings = AppSettings.CreateDefault() with
        {
            RepoRoot = _root,
            StateDirectory = stateRoot,
            SessionsDirectory = sessionsRoot,
        };
        new AppSettingsStore(settingsPath).Save(settings);
        var system = new RecordingLocalSystemService();
        var service = new NativeBridgeControlService(
            settingsStore: new AppSettingsStore(settingsPath),
            threadActivationService: new LocalCodexThreadActivationService(stateRoot, system));

        var selected = await service.ResumeThreadAsync(new ThreadSummary(
            "Selected",
            "selected-thread",
            _root,
            "saved",
            DateTimeOffset.Parse("2026-06-14T12:00:00Z")));
        var remembered = await service.ResumeLastThreadAsync();

        Assert.True(selected.Ok);
        Assert.True(remembered.Ok);
        Assert.Equal(
            ["codex://threads/selected-thread", "codex://threads/remembered-thread"],
            system.OpenedUris.Select(static uri => uri.AbsoluteUri).ToArray());
    }

    [Fact]
    public void SafeStatusOutputRedactsNativePairingIdentifiers()
    {
        var status = new WindowsBridgeServiceStatus(
            RuntimeRunning: true,
            RuntimeStatus: new WindowsBridgeRuntimeStatus(
                WindowsBridgeConnectionState.Running,
                ProcessId: 42,
                SessionId: "live-session"),
            Config: new WindowsBridgeConfig(
                @"C:\Users\tester\.remodex",
                "ws://127.0.0.1:9000/relay",
                "http://127.0.0.1:9100/push",
                null,
                KeepAwakeEnabled: false),
            PairingPayload: new WindowsBridgePairingPayload(
                "live-session",
                "remodex://pair?sessionId=live-session",
                DateTimeOffset.Parse("2026-06-14T12:00:00Z"),
                DateTimeOffset.Parse("2026-06-14T12:05:00Z"),
                "ABCDEFGHJK",
                new Dictionary<string, object?>()));

        var serialized = JsonSerializer.Serialize(status.ToSafeOutput());

        Assert.DoesNotContain("live-session", serialized);
        Assert.DoesNotContain("sessionId", serialized);
        Assert.DoesNotContain("ws://127.0.0.1:9000/relay", serialized);
        Assert.Contains("relayConfigured", serialized);
    }

    [Fact]
    public async Task RuntimeHostConnectsToRelaySessionAndRespondsToPing()
    {
        var stateRoot = Path.Combine(_root, ".remodex");
        var store = new FileBridgeRuntimeStateStore(stateRoot);
        var relay = new FakeRelayClient(["""{"kind":"ping"}""", null]);
        var codex = new FakeCodexTransport();
        var host = new NativeBridgeRuntimeHost(
            store,
            new FakeRelayClientFactory(relay),
            new FakeCodexTransportFactory(codex),
            now: () => DateTimeOffset.Parse("2026-06-14T12:00:00Z"));
        var pairing = CreatePairingPayload();

        await host.RunAsync(
            new WindowsBridgeConfig(stateRoot, "ws://127.0.0.1:9000/relay", null, null, false),
            pairing,
            CancellationToken.None);

        var status = store.LoadRuntimeStatus();
        Assert.Equal(new Uri("ws://127.0.0.1:9000/relay/live-session"), relay.ConnectedUri);
        Assert.Equal("mac", relay.Headers["x-role"]);
        Assert.Equal("ABCDEFGHJK", relay.Headers["x-pairing-code"]);
        Assert.Contains("""{"kind":"pong"}""", relay.SentMessages);
        Assert.Equal(WindowsBridgeConnectionState.Disconnected, status?.State);
    }

    [Fact]
    public void RuntimeStatusWritesAreBestEffortWhenStatusFileIsLocked()
    {
        var stateRoot = Path.Combine(_root, ".remodex-status-lock");
        var store = new FileBridgeRuntimeStateStore(stateRoot);
        store.SaveRuntimeStatus(new WindowsBridgeRuntimeStatus(
            WindowsBridgeConnectionState.Running,
            ProcessId: 1,
            UpdatedAt: DateTimeOffset.Parse("2026-06-14T12:00:00Z")));
        using var locked = File.Open(
            Path.Combine(stateRoot, "windows-bridge-status.json"),
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.None);

        var exception = Record.Exception(() => store.SaveRuntimeStatus(new WindowsBridgeRuntimeStatus(
            WindowsBridgeConnectionState.Error,
            LastError: "relay disconnected",
            UpdatedAt: DateTimeOffset.Parse("2026-06-14T12:01:00Z"))));

        Assert.Null(exception);
    }

    [Fact]
    public void RuntimeLogWritesAreBestEffortWhenLogFileIsLocked()
    {
        var stateRoot = Path.Combine(_root, ".remodex-log-lock");
        var logPath = Path.Combine(stateRoot, "logs", "windows-bridge.log");
        Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
        File.WriteAllText(logPath, "locked");
        var store = new FileBridgeRuntimeStateStore(stateRoot);
        using var locked = File.Open(logPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var exception = Record.Exception(() => store.AppendLog("relay disconnected"));

        Assert.Null(exception);
    }

    [Fact]
    public async Task RuntimeHostForwardsApplicationMessagesBetweenRelayAndCodex()
    {
        var stateRoot = Path.Combine(_root, ".remodex");
        var store = new FileBridgeRuntimeStateStore(stateRoot);
        var identity = store.LoadOrCreateDeviceIdentity();
        var phoneIdentity = CreateEd25519KeyPair();
        store.SaveDeviceIdentity(identity with
        {
            TrustedPhones = new Dictionary<string, string> { ["phone-1"] = phoneIdentity.PublicKey },
        });
        var pairing = CreatePairingPayload(
            identity.DeviceId,
            identity.IdentityPublicKey,
            expiresAt: 1781438700000);
        var relay = new SecureHandshakeRelayClient(
            pairing.SessionId,
            identity,
            phoneIdentity,
            """{"id":"1","method":"thread/list"}""");
        var codex = new FakeCodexTransport
        {
            ResponseFactory = request =>
            {
                using var document = JsonDocument.Parse(request);
                var id = document.RootElement.GetProperty("id").GetString();
                return JsonSerializer.Serialize(new { id, result = new { ok = true } });
            },
        };
        var host = new NativeBridgeRuntimeHost(
            store,
            new FakeRelayClientFactory(relay),
            new FakeCodexTransportFactory(codex));

        await host.RunAsync(
            new WindowsBridgeConfig(stateRoot, "ws://127.0.0.1:9000/relay", null, null, false),
            pairing,
            CancellationToken.None);

        Assert.Contains(codex.SentMessages, static message => message.Contains("\"method\":\"thread/list\"", StringComparison.Ordinal));
        var response = relay.DecryptMacEnvelope(relay.SentMessages.Last(message =>
            JsonDocument.Parse(message).RootElement.GetProperty("kind").GetString() == "encryptedEnvelope"));
        Assert.Equal(1, response.GetProperty("bridgeOutboundSeq").GetInt32());
        Assert.Equal("""{"id":"1","result":{"ok":true}}""", response.GetProperty("payloadText").GetString());
    }

    [Fact]
    public async Task RuntimeHostDoesNotCrashWhenRelaySendFailsAfterReconnect()
    {
        var stateRoot = Path.Combine(_root, ".remodex-relay-send-failure");
        var store = new FileBridgeRuntimeStateStore(stateRoot);
        var identity = store.LoadOrCreateDeviceIdentity();
        var phoneIdentity = CreateEd25519KeyPair();
        store.SaveDeviceIdentity(identity with
        {
            TrustedPhones = new Dictionary<string, string> { ["phone-1"] = phoneIdentity.PublicKey },
        });
        var pairing = CreatePairingPayload(
            identity.DeviceId,
            identity.IdentityPublicKey,
            expiresAt: 1781438700000);
        var relay = new SecureHandshakeRelayClient(
            pairing.SessionId,
            identity,
            phoneIdentity,
            """{"id":"send-fail","method":"thread/list"}""",
            throwOnMacEncryptedEnvelope: true);
        var codex = new FakeCodexTransport
        {
            ResponseFactory = request =>
            {
                using var document = JsonDocument.Parse(request);
                var id = document.RootElement.GetProperty("id").GetString();
                return JsonSerializer.Serialize(new { id, result = new { ok = true } });
            },
        };
        var host = new NativeBridgeRuntimeHost(
            store,
            new FakeRelayClientFactory(relay),
            new FakeCodexTransportFactory(codex));

        await host.RunAsync(
            new WindowsBridgeConfig(stateRoot, "ws://127.0.0.1:9000/relay", null, null, false),
            pairing,
            CancellationToken.None);

        Assert.Equal(WindowsBridgeConnectionState.Disconnected, store.LoadRuntimeStatus()?.State);
        Assert.Contains(
            store.ReadLogTail(),
            static line => line.Contains("Skipped relay send after disconnect", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RuntimeHostSanitizesThreadReadHistoryImagesBeforeRelay()
    {
        var stateRoot = Path.Combine(_root, ".remodex");
        var store = new FileBridgeRuntimeStateStore(stateRoot);
        var identity = store.LoadOrCreateDeviceIdentity();
        var phoneIdentity = CreateEd25519KeyPair();
        store.SaveDeviceIdentity(identity with
        {
            TrustedPhones = new Dictionary<string, string> { ["phone-1"] = phoneIdentity.PublicKey },
        });
        var pairing = CreatePairingPayload(
            identity.DeviceId,
            identity.IdentityPublicKey,
            expiresAt: 1781438700000);
        var relay = new SecureHandshakeRelayClient(
            pairing.SessionId,
            identity,
            phoneIdentity,
            """{"id":"thread-read","method":"thread/read","params":{"threadId":"thread-images"}}""");
        var codex = new FakeCodexTransport
        {
            ResponseFactory = request =>
            {
                using var document = JsonDocument.Parse(request);
                var id = document.RootElement.GetProperty("id").GetString();
                return JsonSerializer.Serialize(new
                {
                    id,
                    result = new
                    {
                        thread = new
                        {
                            id = "thread-images",
                            turns = new[]
                            {
                                new
                                {
                                    id = "turn-images",
                                    items = new object[]
                                    {
                                        new
                                        {
                                            type = "message",
                                            role = "user",
                                            content = new[]
                                            {
                                                new
                                                {
                                                    type = "input_image",
                                                    image_url = "data:image/png;base64,abcdef",
                                                    path = "data:image/png;base64,abcdef",
                                                },
                                            },
                                        },
                                        new
                                        {
                                            type = "image_generation_end",
                                            result = "data:image/png;base64,large",
                                        },
                                        new
                                        {
                                            type = "context_compaction",
                                            replacement_history = new[] { new { text = "large transcript" } },
                                        },
                                    },
                                },
                            },
                        },
                    },
                });
            },
        };
        var host = new NativeBridgeRuntimeHost(
            store,
            new FakeRelayClientFactory(relay),
            new FakeCodexTransportFactory(codex));

        await host.RunAsync(
            new WindowsBridgeConfig(stateRoot, "ws://127.0.0.1:9000/relay", null, null, false),
            pairing,
            CancellationToken.None);

        Assert.Contains(codex.SentMessages, static message => message.Contains("\"method\":\"thread/read\"", StringComparison.Ordinal));
        var response = relay.DecryptMacEnvelope(relay.SentMessages.Last(message =>
            JsonDocument.Parse(message).RootElement.GetProperty("kind").GetString() == "encryptedEnvelope"));
        var payloadText = response.GetProperty("payloadText").GetString()!;
        Assert.DoesNotContain("data:image/png;base64", payloadText);
        Assert.DoesNotContain("replacement_history", payloadText);

        using var payload = JsonDocument.Parse(payloadText);
        var items = payload.RootElement
            .GetProperty("result")
            .GetProperty("thread")
            .GetProperty("turns")[0]
            .GetProperty("items");
        var content = items[0].GetProperty("content")[0];
        Assert.Equal(RelayHistorySanitizer.ImageReferenceUrl, content.GetProperty("url").GetString());
        Assert.True(items[1].GetProperty("result_elided_for_relay").GetBoolean());
    }

    [Fact]
    public async Task RuntimeHostSanitizesLiveGeneratedImageEventsBeforeRelay()
    {
        var stateRoot = Path.Combine(_root, ".remodex");
        var codexHome = Path.Combine(_root, "codex-home-live-images");
        var oldCodexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        Environment.SetEnvironmentVariable("CODEX_HOME", codexHome);
        try
        {
            var store = new FileBridgeRuntimeStateStore(stateRoot);
            var identity = store.LoadOrCreateDeviceIdentity();
            var phoneIdentity = CreateEd25519KeyPair();
            store.SaveDeviceIdentity(identity with
            {
                TrustedPhones = new Dictionary<string, string> { ["phone-1"] = phoneIdentity.PublicKey },
            });
            var pairing = CreatePairingPayload(
                identity.DeviceId,
                identity.IdentityPublicKey,
                expiresAt: 1781438700000);
            var relay = new SecureHandshakeRelayClient(
                pairing.SessionId,
                identity,
                phoneIdentity,
                """{"id":"list","method":"thread/list"}""");
            var codex = new FakeCodexTransport
            {
                ResponseOnSend = JsonSerializer.Serialize(new
                {
                    method = "codex/event/image_generation_end",
                    @params = new
                    {
                        threadId = "thread-image-live",
                        @event = new
                        {
                            type = "image_generation_end",
                            call_id = "image-call-1",
                            result = "data:image/png;base64,large",
                        },
                    },
                }),
            };
            var host = new NativeBridgeRuntimeHost(
                store,
                new FakeRelayClientFactory(relay),
                new FakeCodexTransportFactory(codex));

            await host.RunAsync(
                new WindowsBridgeConfig(stateRoot, "ws://127.0.0.1:9000/relay", null, null, false),
                pairing,
                CancellationToken.None);

            var payloadText = relay.SentMessages
                .Where(message => JsonDocument.Parse(message).RootElement.GetProperty("kind").GetString() == "encryptedEnvelope")
                .Select(message => relay.DecryptMacEnvelope(message).GetProperty("payloadText").GetString()!)
                .Single(payload => payload.Contains("image_generation_end", StringComparison.Ordinal));
            Assert.DoesNotContain("data:image/png;base64", payloadText);
            using var payload = JsonDocument.Parse(payloadText);
            var eventObject = payload.RootElement.GetProperty("params").GetProperty("event");
            Assert.Equal(
                Path.Combine(codexHome, "generated_images", "thread-image-live", "image-call-1.png"),
                eventObject.GetProperty("saved_path").GetString());
            Assert.True(eventObject.GetProperty("result_elided_for_relay").GetBoolean());
            Assert.False(eventObject.TryGetProperty("result", out _));
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEX_HOME", oldCodexHome);
        }
    }

    [Fact]
    public async Task RuntimeHostManagesWarmInitializeHandshake()
    {
        var stateRoot = Path.Combine(_root, ".remodex");
        var store = new FileBridgeRuntimeStateStore(stateRoot);
        var identity = store.LoadOrCreateDeviceIdentity();
        var phoneIdentity = CreateEd25519KeyPair();
        store.SaveDeviceIdentity(identity with
        {
            TrustedPhones = new Dictionary<string, string> { ["phone-1"] = phoneIdentity.PublicKey },
        });
        var pairing = CreatePairingPayload(
            identity.DeviceId,
            identity.IdentityPublicKey,
            expiresAt: 1781438700000);
        var relay = new SecureHandshakeRelayClient(
            pairing.SessionId,
            identity,
            phoneIdentity,
            [
                """{"id":"init-1","method":"initialize","params":{"clientInfo":{"name":"codexmobile_ios"}}}""",
                """{"method":"initialized"}""",
                """{"id":"init-2","method":"initialize","params":{"clientInfo":{"name":"codexmobile_ios"}}}""",
                """{"method":"initialized"}""",
            ]);
        var codex = new FakeCodexTransport
        {
            ResponseFactory = request =>
            {
                using var document = JsonDocument.Parse(request);
                var id = document.RootElement.GetProperty("id").GetString();
                return JsonSerializer.Serialize(new
                {
                    id,
                    result = new
                    {
                        serverInfo = new { name = "codex" },
                    },
                });
            },
        };
        var host = new NativeBridgeRuntimeHost(
            store,
            new FakeRelayClientFactory(relay),
            new FakeCodexTransportFactory(codex));

        await host.RunAsync(
            new WindowsBridgeConfig(stateRoot, "ws://127.0.0.1:9000/relay", null, null, false),
            pairing,
            CancellationToken.None);

        Assert.Single(codex.SentMessages, message => message.Contains("\"method\":\"initialize\"", StringComparison.Ordinal));
        Assert.DoesNotContain(codex.SentMessages, message => message.Contains("\"method\":\"initialized\"", StringComparison.Ordinal));
        var responses = relay.SentMessages
            .Where(message =>
            {
                using var document = JsonDocument.Parse(message);
                return document.RootElement.TryGetProperty("kind", out var kindElement) &&
                    kindElement.GetString() == "encryptedEnvelope";
            })
            .Select(message => relay.DecryptMacEnvelope(message).GetProperty("payloadText").GetString())
            .Where(payload => payload?.Contains("\"id\":\"init-", StringComparison.Ordinal) == true)
            .ToArray();
        Assert.Contains(responses, payload => payload == """{"id":"init-1","result":{"serverInfo":{"name":"codex"}}}""");
        Assert.Contains(responses, payload => payload?.Contains("\"id\":\"init-2\"", StringComparison.Ordinal) == true &&
            payload.Contains("\"bridgeManaged\":true", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RuntimeHostSendsPushCompletionForTerminalOutboundMessages()
    {
        var stateRoot = Path.Combine(_root, ".remodex");
        var store = new FileBridgeRuntimeStateStore(stateRoot);
        var identity = store.LoadOrCreateDeviceIdentity();
        var phoneIdentity = CreateEd25519KeyPair();
        store.SaveDeviceIdentity(identity with
        {
            TrustedPhones = new Dictionary<string, string> { ["phone-1"] = phoneIdentity.PublicKey },
        });
        var pairing = CreatePairingPayload(
            identity.DeviceId,
            identity.IdentityPublicKey,
            expiresAt: 1781438700000);
        store.SaveConfig(new WindowsBridgeConfig(stateRoot, "ws://127.0.0.1:9000/relay", "http://127.0.0.1:9100/push", null, false));
        store.SavePairingPayload(pairing);
        var relay = new SecureHandshakeRelayClient(
            pairing.SessionId,
            identity,
            phoneIdentity,
            """{"id":"1","method":"thread/list"}""");
        var codex = new FakeCodexTransport
        {
            ResponseOnSend = """{"method":"turn/completed","params":{"threadId":"thread-push","turnId":"turn-push","thread":{"title":"Push Thread"}}}""",
        };
        var httpHandler = new RecordingHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"ok":true}""", Encoding.UTF8, "application/json"),
        });
        var notifications = new NativeNotificationsService(
            store.LoadConfig,
            store.LoadPairingPayload,
            new HttpClient(httpHandler));
        var host = new NativeBridgeRuntimeHost(
            store,
            new FakeRelayClientFactory(relay),
            new FakeCodexTransportFactory(codex),
            notificationsService: notifications);

        await host.RunAsync(
            new WindowsBridgeConfig(stateRoot, "ws://127.0.0.1:9000/relay", "http://127.0.0.1:9100/push", null, false),
            pairing,
            CancellationToken.None);

        Assert.Single(httpHandler.RequestBodies);
        using var document = JsonDocument.Parse(httpHandler.RequestBodies[0]);
        Assert.Equal(pairing.SessionId, document.RootElement.GetProperty("sessionId").GetString());
        Assert.Equal("thread-push", document.RootElement.GetProperty("threadId").GetString());
        Assert.Equal("turn-push", document.RootElement.GetProperty("turnId").GetString());
        Assert.Equal("completed", document.RootElement.GetProperty("result").GetString());
        Assert.Equal("Push Thread", document.RootElement.GetProperty("title").GetString());
        Assert.Equal("Response ready", document.RootElement.GetProperty("body").GetString());
    }

    [Fact]
    public async Task NativeNotificationsTrackThreadStatusCompletionWithRememberedContext()
    {
        var config = new WindowsBridgeConfig(_root, "", "http://127.0.0.1:9100/push", null, false);
        var pairing = CreatePairingPayload();
        var httpHandler = new RecordingHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"ok":true}""", Encoding.UTF8, "application/json"),
        });
        var notifications = new NativeNotificationsService(
            () => config,
            () => pairing,
            new HttpClient(httpHandler));

        await notifications.TrackOutboundAsync(
            """{"method":"turn/started","params":{"threadId":"thread-context","turnId":"turn-context","thread":{"title":"Remembered Title"}}}""",
            CancellationToken.None);
        await notifications.TrackOutboundAsync(
            """{"method":"codex/event/thread_status_changed","params":{"event":{"turnId":"turn-context","status":{"type":"completed"}}}}""",
            CancellationToken.None);

        Assert.Single(httpHandler.RequestBodies);
        using var document = JsonDocument.Parse(httpHandler.RequestBodies[0]);
        Assert.Equal(pairing.SessionId, document.RootElement.GetProperty("sessionId").GetString());
        Assert.Equal("thread-context", document.RootElement.GetProperty("threadId").GetString());
        Assert.Equal("turn-context", document.RootElement.GetProperty("turnId").GetString());
        Assert.Equal("completed", document.RootElement.GetProperty("result").GetString());
        Assert.Equal("Remembered Title", document.RootElement.GetProperty("title").GetString());
        Assert.Equal("Response ready", document.RootElement.GetProperty("body").GetString());
    }

    [Fact]
    public async Task LocalJsonRpcHandlerHandlesReadOnlyGitRequests()
    {
        var repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(repo);
        await RunProcessAsync(repo, "git", "init", "-b", "main");
        await RunProcessAsync(repo, "git", "config", "user.email", "tester@example.com");
        await RunProcessAsync(repo, "git", "config", "user.name", "Tester");
        await File.WriteAllTextAsync(Path.Combine(repo, "README.md"), "hello");
        await RunProcessAsync(repo, "git", "add", "README.md");
        await RunProcessAsync(repo, "git", "commit", "-m", "initial commit");
        await File.WriteAllTextAsync(Path.Combine(repo, "notes.txt"), "dirty");

        var handler = new LocalJsonRpcHandler();
        var responseText = await handler.HandleAsync(
            JsonSerializer.Serialize(new
            {
                id = "git-1",
                method = "git/status",
                @params = new { cwd = repo },
            }),
            CancellationToken.None);

        using var response = JsonDocument.Parse(responseText!);
        var result = response.RootElement.GetProperty("result");
        Assert.Equal("git-1", response.RootElement.GetProperty("id").GetString());
        Assert.True(result.GetProperty("isRepo").GetBoolean());
        Assert.Equal("main", result.GetProperty("branch").GetString());
        Assert.True(result.GetProperty("dirty").GetBoolean());
        Assert.Equal("not_initialized", (await ReadGitStatusForMissingRepo(handler)).GetProperty("state").GetString());
    }

    [Fact]
    public async Task LocalJsonRpcHandlerHandlesCommonGitWriteRequests()
    {
        var repo = Path.Combine(_root, "write-repo");
        Directory.CreateDirectory(repo);
        var handler = new LocalJsonRpcHandler();

        var init = await SendLocalRequestAsync(handler, "git/init", repo);
        Assert.True(init.GetProperty("status").GetProperty("isRepo").GetBoolean());
        Assert.Equal("main", init.GetProperty("status").GetProperty("branch").GetString());

        await File.WriteAllTextAsync(Path.Combine(repo, "README.md"), "hello");
        var diff = await SendLocalRequestAsync(handler, "git/diff", repo);
        Assert.Contains("README.md", diff.GetProperty("patch").GetString());

        await RunProcessAsync(repo, "git", "config", "user.email", "tester@example.com");
        await RunProcessAsync(repo, "git", "config", "user.name", "Tester");
        var commit = await SendLocalRequestAsync(handler, "git/commit", repo, new Dictionary<string, object?>
        {
            ["message"] = "initial commit",
        });
        Assert.Equal("main", commit.GetProperty("branch").GetString());
        Assert.False(string.IsNullOrWhiteSpace(commit.GetProperty("hash").GetString()));

        var branch = await SendLocalRequestAsync(handler, "git/createBranch", repo, new Dictionary<string, object?>
        {
            ["name"] = "feature/native-git",
        });
        Assert.Equal("feature/native-git", branch.GetProperty("branch").GetString());
        Assert.Equal("feature/native-git", branch.GetProperty("status").GetProperty("branch").GetString());

        var checkout = await SendLocalRequestAsync(handler, "git/checkout", repo, new Dictionary<string, object?>
        {
            ["branch"] = "main",
        });
        Assert.Equal("main", checkout.GetProperty("current").GetString());

        await File.WriteAllTextAsync(Path.Combine(repo, "scratch.txt"), "temporary");
        var stash = await SendLocalRequestAsync(handler, "git/stash", repo);
        Assert.True(stash.GetProperty("success").GetBoolean());
        Assert.False(stash.GetProperty("status").GetProperty("dirty").GetBoolean());

        var stashPop = await SendLocalRequestAsync(handler, "git/stashPop", repo);
        Assert.True(stashPop.GetProperty("success").GetBoolean());
        Assert.True(File.Exists(Path.Combine(repo, "scratch.txt")));
    }

    [Fact]
    public async Task LocalJsonRpcHandlerHandlesGitRemoteSyncRequests()
    {
        var remote = Path.Combine(_root, "remote.git");
        var repo = Path.Combine(_root, "sync-repo");
        var peer = Path.Combine(_root, "peer-repo");
        Directory.CreateDirectory(remote);
        Directory.CreateDirectory(repo);
        await RunProcessAsync(remote, "git", "init", "--bare");
        await RunProcessAsync(repo, "git", "init", "-b", "main");
        await ConfigureGitIdentityAsync(repo);
        await File.WriteAllTextAsync(Path.Combine(repo, "README.md"), "hello");
        await RunProcessAsync(repo, "git", "add", "README.md");
        await RunProcessAsync(repo, "git", "commit", "-m", "initial commit");
        await RunProcessAsync(repo, "git", "remote", "add", "origin", remote);

        var handler = new LocalJsonRpcHandler();
        var push = await SendLocalRequestAsync(handler, "git/push", repo);
        Assert.Equal("main", push.GetProperty("branch").GetString());
        Assert.Equal("origin", push.GetProperty("remote").GetString());
        Assert.False(push.GetProperty("status").GetProperty("dirty").GetBoolean());

        await RunProcessAsync(_root, "git", "clone", remote, peer);
        await ConfigureGitIdentityAsync(peer);
        await RunProcessAsync(peer, "git", "switch", "main");
        await File.WriteAllTextAsync(Path.Combine(peer, "remote.txt"), "from remote");
        await RunProcessAsync(peer, "git", "add", "remote.txt");
        await RunProcessAsync(peer, "git", "commit", "-m", "remote commit");
        await RunProcessAsync(peer, "git", "push");

        var pull = await SendLocalRequestAsync(handler, "git/pull", repo);
        Assert.True(pull.GetProperty("success").GetBoolean());
        Assert.True(File.Exists(Path.Combine(repo, "remote.txt")));

        await File.WriteAllTextAsync(Path.Combine(repo, "README.md"), "local dirty");
        await File.WriteAllTextAsync(Path.Combine(repo, "scratch.txt"), "delete me");
        var reset = await SendLocalRequestAsync(handler, "git/resetToRemote", repo, new Dictionary<string, object?>
        {
            ["confirm"] = "discard_runtime_changes",
        });
        Assert.True(reset.GetProperty("success").GetBoolean());
        Assert.False(reset.GetProperty("status").GetProperty("dirty").GetBoolean());
        Assert.False(File.Exists(Path.Combine(repo, "scratch.txt")));
        Assert.Equal("hello", await File.ReadAllTextAsync(Path.Combine(repo, "README.md")));
    }

    [Fact]
    public async Task LocalJsonRpcHandlerHandlesManagedGitWorktrees()
    {
        var repo = Path.Combine(_root, "worktree-repo");
        var codexHome = Path.Combine(_root, ".codex-home");
        Directory.CreateDirectory(repo);
        await RunProcessAsync(repo, "git", "init", "-b", "main");
        await ConfigureGitIdentityAsync(repo);
        await File.WriteAllTextAsync(Path.Combine(repo, "README.md"), "hello\n", Utf8NoBom);
        await RunProcessAsync(repo, "git", "add", "README.md");
        await RunProcessAsync(repo, "git", "commit", "-m", "initial commit");

        var oldCodexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        Environment.SetEnvironmentVariable("CODEX_HOME", codexHome);
        try
        {
            var handler = new LocalJsonRpcHandler();
            var worktree = await SendLocalRequestAsync(handler, "git/createWorktree", repo, new Dictionary<string, object?>
            {
                ["name"] = "native worktree",
                ["baseBranch"] = "main",
                ["changeTransfer"] = "none",
            });
            Assert.Equal("remodex/native-worktree", worktree.GetProperty("branch").GetString());
            var worktreePath = worktree.GetProperty("worktreePath").GetString()!;
            Assert.True(Directory.Exists(worktreePath));
            Assert.StartsWith(Path.Combine(codexHome, "worktrees"), worktreePath, StringComparison.OrdinalIgnoreCase);

            var branches = await SendLocalRequestAsync(handler, "git/branchesWithStatus", repo);
            Assert.Contains("remodex/native-worktree", branches.GetProperty("branches").EnumerateArray().Select(static value => value.GetString()));
            Assert.Equal(worktreePath, branches.GetProperty("worktreePathByBranch").GetProperty("remodex/native-worktree").GetString());
            Assert.Equal("main", branches.GetProperty("status").GetProperty("branch").GetString());

            var managed = await SendLocalRequestAsync(handler, "git/createManagedWorktree", repo, new Dictionary<string, object?>
            {
                ["baseBranch"] = "main",
                ["changeTransfer"] = "none",
            });
            Assert.Equal("detached", managed.GetProperty("headMode").GetString());
            Assert.False(managed.GetProperty("transferredChanges").GetBoolean());
            var managedPath = managed.GetProperty("worktreePath").GetString()!;
            Assert.True(Directory.Exists(managedPath));

            await File.WriteAllTextAsync(Path.Combine(repo, "handoff.txt"), "move me\n", Utf8NoBom);
            var transfer = await SendLocalRequestAsync(handler, "git/transferManagedHandoff", repo, new Dictionary<string, object?>
            {
                ["targetPath"] = managedPath,
            });
            Assert.True(transfer.GetProperty("success").GetBoolean());
            Assert.True(transfer.GetProperty("transferredChanges").GetBoolean());
            Assert.Equal(managedPath, transfer.GetProperty("targetPath").GetString());
            Assert.False(File.Exists(Path.Combine(repo, "handoff.txt")));
            Assert.Equal("move me\n", await File.ReadAllTextAsync(Path.Combine(managedPath, "handoff.txt")));

            var remove = await SendLocalRequestAsync(handler, "git/removeWorktree", managedPath);
            Assert.True(remove.GetProperty("success").GetBoolean());
            Assert.False(Directory.Exists(managedPath));
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEX_HOME", oldCodexHome);
        }
    }

    [Fact]
    public async Task LocalJsonRpcHandlerHandlesStackedCommitPushAction()
    {
        var remote = Path.Combine(_root, "stacked-remote.git");
        var repo = Path.Combine(_root, "stacked-repo");
        Directory.CreateDirectory(remote);
        Directory.CreateDirectory(repo);
        await RunProcessAsync(remote, "git", "init", "--bare");
        await RunProcessAsync(repo, "git", "init", "-b", "main");
        await ConfigureGitIdentityAsync(repo);
        await File.WriteAllTextAsync(Path.Combine(repo, "README.md"), "hello\n", Utf8NoBom);
        await RunProcessAsync(repo, "git", "add", "README.md");
        await RunProcessAsync(repo, "git", "commit", "-m", "initial commit");
        await RunProcessAsync(repo, "git", "remote", "add", "origin", remote);
        await RunProcessAsync(repo, "git", "push", "--set-upstream", "origin", "main");
        await File.WriteAllTextAsync(Path.Combine(repo, "README.md"), "hello\nstacked\n", Utf8NoBom);

        var handler = new LocalJsonRpcHandler();
        var result = await SendLocalRequestAsync(handler, "git/runStackedAction", repo, new Dictionary<string, object?>
        {
            ["action"] = "commit_push",
            ["commitMessage"] = "stacked update",
        });

        Assert.Equal("commit_push", result.GetProperty("action").GetString());
        Assert.Equal("created", result.GetProperty("commit").GetProperty("status").GetString());
        Assert.Equal("pushed", result.GetProperty("push").GetProperty("state").GetString());
        Assert.Equal("main", result.GetProperty("push").GetProperty("branch").GetString());
        Assert.Equal("skipped_not_requested", result.GetProperty("pr").GetProperty("status").GetString());
        Assert.False(result.GetProperty("status").GetProperty("dirty").GetBoolean());
        Assert.Equal("stacked update", (await RunProcessCaptureAsync(repo, "git", "log", "-1", "--format=%s")).Trim());
        Assert.Equal("stacked update", (await RunProcessCaptureAsync(remote, "git", "log", "-1", "--format=%s", "refs/heads/main")).Trim());
    }

    [Fact]
    public async Task LocalJsonRpcHandlerGeneratesCommitMessageDraft()
    {
        var repo = Path.Combine(_root, "commit-draft-repo");
        Directory.CreateDirectory(repo);
        await RunProcessAsync(repo, "git", "init", "-b", "main");
        await ConfigureGitIdentityAsync(repo);
        await File.WriteAllTextAsync(Path.Combine(repo, "README.md"), "hello\n", Utf8NoBom);
        await RunProcessAsync(repo, "git", "add", "README.md");
        await RunProcessAsync(repo, "git", "commit", "-m", "initial commit");
        await File.WriteAllTextAsync(Path.Combine(repo, "README.md"), "hello\nnative draft\n", Utf8NoBom);
        await File.WriteAllTextAsync(Path.Combine(repo, "notes.txt"), "new\n", Utf8NoBom);

        var handler = new LocalJsonRpcHandler();
        var result = await SendLocalRequestAsync(handler, "git/generateCommitMessage", repo);

        Assert.StartsWith("Update", result.GetProperty("subject").GetString());
        Assert.Contains("README.md", result.GetProperty("body").GetString());
        Assert.Contains(result.GetProperty("subject").GetString()!, result.GetProperty("fullMessage").GetString());
    }

    [Fact]
    public async Task LocalJsonRpcHandlerGeneratesPullRequestDraft()
    {
        var repo = Path.Combine(_root, "pr-draft-repo");
        Directory.CreateDirectory(repo);
        await RunProcessAsync(repo, "git", "init", "-b", "main");
        await ConfigureGitIdentityAsync(repo);
        await File.WriteAllTextAsync(Path.Combine(repo, "README.md"), "hello\n", Utf8NoBom);
        await RunProcessAsync(repo, "git", "add", "README.md");
        await RunProcessAsync(repo, "git", "commit", "-m", "initial commit");
        await RunProcessAsync(repo, "git", "checkout", "-b", "feature/native-pr");
        await File.WriteAllTextAsync(Path.Combine(repo, "README.md"), "hello\npull request\n", Utf8NoBom);
        await RunProcessAsync(repo, "git", "add", "README.md");
        await RunProcessAsync(repo, "git", "commit", "-m", "prepare native pr draft");

        var handler = new LocalJsonRpcHandler();
        var result = await SendLocalRequestAsync(handler, "git/generatePullRequestDraft", repo, new Dictionary<string, object?>
        {
            ["baseBranch"] = "main",
        });

        Assert.Equal("prepare native pr draft", result.GetProperty("title").GetString());
        var body = result.GetProperty("body").GetString();
        Assert.Contains("## Summary", body);
        Assert.Contains("## Testing", body);
        Assert.Contains("## Notes", body);
        Assert.Contains("feature/native-pr", body);
    }

    [Fact]
    public async Task LocalJsonRpcHandlerRejectsPullRequestFromBaseBranch()
    {
        var repo = Path.Combine(_root, "pr-same-branch-repo");
        Directory.CreateDirectory(repo);
        await RunProcessAsync(repo, "git", "init", "-b", "main");
        await ConfigureGitIdentityAsync(repo);
        await File.WriteAllTextAsync(Path.Combine(repo, "README.md"), "hello\n", Utf8NoBom);
        await RunProcessAsync(repo, "git", "add", "README.md");
        await RunProcessAsync(repo, "git", "commit", "-m", "initial commit");

        var handler = new LocalJsonRpcHandler();
        var result = await SendLocalRequestRawAsync(handler, "git/createPullRequest", repo, new Dictionary<string, object?>
        {
            ["baseBranch"] = "main",
            ["pushBeforeCreate"] = false,
        });

        Assert.Equal("pull_request_same_branch", result.GetProperty("error").GetProperty("data").GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task LocalJsonRpcHandlerSkipsPushRegistrationWhenUnconfigured()
    {
        var handler = new LocalJsonRpcHandler(notificationsService: new NativeNotificationsService());
        var result = await SendLocalRequestAsync(handler, "notifications/push/register", _root, new Dictionary<string, object?>
        {
            ["deviceToken"] = "device-token",
            ["alertsEnabled"] = true,
            ["appEnvironment"] = "development",
        });

        Assert.False(result.GetProperty("ok").GetBoolean());
        Assert.True(result.GetProperty("skipped").GetBoolean());
    }

    [Fact]
    public async Task LocalJsonRpcHandlerValidatesPushRegistrationTokenWhenConfigured()
    {
        var config = new WindowsBridgeConfig(_root, "ws://127.0.0.1:9000/relay", "http://127.0.0.1:9100/push", null, false);
        var handler = new LocalJsonRpcHandler(notificationsService: new NativeNotificationsService(() => config));
        var result = await SendLocalRequestRawAsync(handler, "notifications/push/register", _root, new Dictionary<string, object?>
        {
            ["alertsEnabled"] = true,
        });

        Assert.Equal("missing_device_token", result.GetProperty("error").GetProperty("data").GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task LocalJsonRpcHandlerForwardsPushRegistrationPayload()
    {
        var config = new WindowsBridgeConfig(_root, "ws://127.0.0.1:9000/relay", "http://127.0.0.1:9100/push", null, false);
        var pairing = CreatePairingPayload();
        var httpHandler = new RecordingHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"ok":true}""", Encoding.UTF8, "application/json"),
        });
        var handler = new LocalJsonRpcHandler(notificationsService: new NativeNotificationsService(
            () => config,
            () => pairing,
            new HttpClient(httpHandler)));

        var result = await SendLocalRequestAsync(handler, "notifications/push/register", _root, new Dictionary<string, object?>
        {
            ["deviceToken"] = "aabbcc",
            ["alertsEnabled"] = true,
            ["appEnvironment"] = "development",
        });

        Assert.True(result.GetProperty("ok").GetBoolean());
        Assert.False(result.GetProperty("skipped").GetBoolean());
        Assert.Single(httpHandler.Requests);
        var body = httpHandler.RequestBodies.Single();
        using var document = JsonDocument.Parse(body);
        Assert.Equal(pairing.SessionId, document.RootElement.GetProperty("sessionId").GetString());
        Assert.Equal("aabbcc", document.RootElement.GetProperty("deviceToken").GetString());
        Assert.Equal("development", document.RootElement.GetProperty("apnsEnvironment").GetString());
        Assert.True(document.RootElement.GetProperty("alertsEnabled").GetBoolean());
    }

    [Fact]
    public async Task LocalJsonRpcHandlerReportsWindowsBridgeUpdateAndRestartSupported()
    {
        var restartRequested = false;
        var handler = new LocalJsonRpcHandler(desktopService: new NativeDesktopService(
            requestBridgeRestart: () => restartRequested = true));
        var result = await SendLocalRequestAsync(handler, "desktop/bridge/updateAndRestart", _root);

        Assert.True(result.GetProperty("ok").GetBoolean());
        Assert.False(result.GetProperty("skipped").GetBoolean());
        Assert.True(result.GetProperty("supported").GetBoolean());
        Assert.True(result.GetProperty("restartScheduled").GetBoolean());
        Assert.Equal("windows", result.GetProperty("platform").GetString());
        Assert.True(restartRequested);
    }

    [Fact]
    public async Task LocalJsonRpcHandlerHandlesProjectDirectoryBrowsing()
    {
        var home = Path.Combine(_root, "home");
        var projects = Path.Combine(home, "Projects");
        var alpha = Path.Combine(projects, "Alpha App");
        var nested = Path.Combine(alpha, "Nested Tools");
        Directory.CreateDirectory(nested);
        Directory.CreateDirectory(Path.Combine(projects, ".hidden"));
        await File.WriteAllTextAsync(Path.Combine(projects, "file.txt"), "not a folder");
        var handler = new LocalJsonRpcHandler(projectService: new NativeProjectService(() => home));

        var listing = await SendLocalRequestAsync(handler, "project/listDirectory", home, new Dictionary<string, object?>
        {
            ["path"] = projects,
        });
        var entries = listing.GetProperty("entries").EnumerateArray().Select(static entry => entry.GetProperty("name").GetString()).ToArray();
        Assert.Contains("Alpha App", entries);
        Assert.DoesNotContain(".hidden", entries);
        Assert.DoesNotContain("file.txt", entries);

        var search = await SendLocalRequestAsync(handler, "project/searchDirectories", home, new Dictionary<string, object?>
        {
            ["path"] = projects,
            ["query"] = "nested",
        });
        Assert.Equal(nested, search.GetProperty("entries").EnumerateArray().Single().GetProperty("path").GetString());

        var created = await SendLocalRequestAsync(handler, "project/createDirectory", home, new Dictionary<string, object?>
        {
            ["parentPath"] = projects,
            ["name"] = "Created",
        });
        Assert.True(Directory.Exists(Path.Combine(projects, "Created")));
        Assert.Equal("Created", created.GetProperty("name").GetString());

        var duplicate = await SendLocalRequestRawAsync(handler, "project/createDirectory", home, new Dictionary<string, object?>
        {
            ["parentPath"] = projects,
            ["name"] = "Created",
        });
        Assert.Equal("directory_exists", duplicate.GetProperty("error").GetProperty("data").GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task LocalJsonRpcHandlerHandlesProjectlessRootsAndRootlessChatCreation()
    {
        var home = Path.Combine(_root, "chat-home");
        var codexHome = Path.Combine(home, ".codex-custom");
        Directory.CreateDirectory(home);
        var handler = new LocalJsonRpcHandler(projectService: new NativeProjectService(() => home, () => codexHome));

        var roots = await SendLocalRequestAsync(handler, "project/projectlessRoots", home);
        Assert.Equal(codexHome, roots.GetProperty("codexHome").GetString());
        Assert.Contains(Path.Combine(home, "Documents", "Codex"), roots.GetProperty("roots").EnumerateArray().Select(static value => value.GetString()));

        var created = await SendLocalRequestAsync(handler, "project/createRootlessChatRoot", home, new Dictionary<string, object?>
        {
            ["dateFolder"] = "2026-06-14",
            ["promptHint"] = "Build the Windows bridge!",
        });
        Assert.True(Directory.Exists(created.GetProperty("path").GetString()!));
        Assert.Equal("build-the-windows-bridge", created.GetProperty("slug").GetString());

        var second = await SendLocalRequestAsync(handler, "project/createRootlessChatRoot", home, new Dictionary<string, object?>
        {
            ["dateFolder"] = "2026-06-14",
            ["promptHint"] = "Build the Windows bridge!",
        });
        Assert.EndsWith("build-the-windows-bridge-2", second.GetProperty("path").GetString());
    }

    [Fact]
    public async Task LocalJsonRpcHandlerHandlesPetListAndRead()
    {
        var codexHome = Path.Combine(_root, "codex-home");
        var petRoot = Path.Combine(codexHome, "pets", "pixel-pal");
        Directory.CreateDirectory(petRoot);
        await File.WriteAllTextAsync(Path.Combine(petRoot, "pet.json"), """
        {
          "displayName": "Pixel Pal",
          "description": "A tiny test pet.",
          "spritesheetPath": "spritesheet.png"
        }
        """, Utf8NoBom);
        await File.WriteAllBytesAsync(Path.Combine(petRoot, "spritesheet.png"), MakePngHeader(1536, 1872));
        var handler = new LocalJsonRpcHandler(petService: new NativePetService(() => codexHome));

        var list = await SendLocalRequestAsync(handler, "pet/list", _root, new Dictionary<string, object?>
        {
            ["metadataOnly"] = true,
        });
        var pet = list.GetProperty("avatars").EnumerateArray().Single();
        Assert.Equal("custom:pixel-pal", pet.GetProperty("id").GetString());
        Assert.Equal("Pixel Pal", pet.GetProperty("displayName").GetString());
        Assert.False(pet.TryGetProperty("spritesheetDataUrl", out var metadataDataUrl) && metadataDataUrl.ValueKind != JsonValueKind.Null);

        var read = await SendLocalRequestAsync(handler, "pet/read", _root, new Dictionary<string, object?>
        {
            ["id"] = "custom:pixel-pal",
        });
        Assert.StartsWith("data:image/png;base64,", read.GetProperty("spritesheetDataUrl").GetString());
    }

    [Fact]
    public async Task LocalJsonRpcHandlerGeneratesThreadTitleFallback()
    {
        var handler = new LocalJsonRpcHandler();
        var result = await SendLocalRequestAsync(handler, "thread/generateTitle", _root, new Dictionary<string, object?>
        {
            ["message"] = "fix windows bridge project picker please",
        });

        Assert.Equal("Fix windows bridge project", result.GetProperty("title").GetString());
    }

    [Fact]
    public async Task LocalJsonRpcHandlerReadsThreadContextWindowUsage()
    {
        var codexHome = Path.Combine(_root, "context-codex");
        var sessionDir = Path.Combine(codexHome, "sessions", "2026", "06", "14");
        Directory.CreateDirectory(sessionDir);
        var rolloutPath = Path.Combine(sessionDir, "rollout-thread-ctx.jsonl");
        await File.WriteAllTextAsync(rolloutPath, """
        {"type":"event_msg","payload":{"type":"token_count","thread_id":"thread-ctx","info":{"model_context_window":258400,"last_token_usage":{"input_tokens":170000,"output_tokens":3033}}}}
        """, Utf8NoBom);
        var handler = new LocalJsonRpcHandler(threadContextService: new NativeThreadContextService(() => codexHome));

        var result = await SendLocalRequestAsync(handler, "thread/contextWindow/read", _root, new Dictionary<string, object?>
        {
            ["threadId"] = "thread-ctx",
        });

        Assert.Equal("thread-ctx", result.GetProperty("threadId").GetString());
        Assert.Equal(173033, result.GetProperty("usage").GetProperty("tokensUsed").GetInt32());
        Assert.Equal(258400, result.GetProperty("usage").GetProperty("tokenLimit").GetInt32());
        Assert.Equal(rolloutPath, result.GetProperty("rolloutPath").GetString());
    }

    [Fact]
    public async Task LocalJsonRpcHandlerHandlesWorkspaceReadsAndRejectsEscapes()
    {
        var repo = Path.Combine(_root, "workspace-repo");
        Directory.CreateDirectory(repo);
        await RunProcessAsync(repo, "git", "init", "-b", "main");
        await File.WriteAllTextAsync(Path.Combine(repo, "note.txt"), "hello\nworld\n", Utf8NoBom);
        var pngBytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");
        await File.WriteAllBytesAsync(Path.Combine(repo, "pixel.png"), pngBytes);
        var outside = Path.Combine(_root, "outside.txt");
        await File.WriteAllTextAsync(outside, "nope");

        var handler = new LocalJsonRpcHandler();
        var file = await SendLocalRequestAsync(handler, "workspace/readFile", repo, new Dictionary<string, object?>
        {
            ["path"] = "note.txt",
            ["includeContent"] = true,
        });
        Assert.Equal("note.txt", file.GetProperty("fileName").GetString());
        Assert.Equal("hello\nworld\n", file.GetProperty("content").GetString());
        Assert.Equal(2, file.GetProperty("lineCount").GetInt32());

        var image = await SendLocalRequestAsync(handler, "workspace/readImage", repo, new Dictionary<string, object?>
        {
            ["path"] = "pixel.png",
            ["includeData"] = true,
        });
        Assert.Equal("image/png", image.GetProperty("mimeType").GetString());
        Assert.Equal(Convert.ToBase64String(pngBytes), image.GetProperty("dataBase64").GetString());

        var escape = await SendLocalRequestRawAsync(handler, "workspace/readFile", repo, new Dictionary<string, object?>
        {
            ["path"] = outside,
        });
        Assert.Equal("file_path_not_allowed", escape.GetProperty("error").GetProperty("data").GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task LocalJsonRpcHandlerReadsUniqueWorkspaceBasename()
    {
        var repo = Path.Combine(_root, "workspace-basename-repo");
        var docs = Path.Combine(repo, "docs");
        Directory.CreateDirectory(docs);
        await RunProcessAsync(repo, "git", "init", "-b", "main");
        await File.WriteAllTextAsync(Path.Combine(docs, "guide.txt"), "nested guide", Utf8NoBom);

        var handler = new LocalJsonRpcHandler();
        var file = await SendLocalRequestAsync(handler, "workspace/readFile", repo, new Dictionary<string, object?>
        {
            ["path"] = "guide.txt",
            ["includeContent"] = true,
        });

        Assert.Equal("guide.txt", file.GetProperty("fileName").GetString());
        Assert.Equal("nested guide", file.GetProperty("content").GetString());
        Assert.Equal(Path.Combine(docs, "guide.txt"), file.GetProperty("path").GetString());
    }

    [Fact]
    public async Task LocalJsonRpcHandlerRejectsAmbiguousWorkspaceBasename()
    {
        var repo = Path.Combine(_root, "workspace-basename-ambiguous-repo");
        Directory.CreateDirectory(Path.Combine(repo, "a"));
        Directory.CreateDirectory(Path.Combine(repo, "b"));
        await RunProcessAsync(repo, "git", "init", "-b", "main");
        await File.WriteAllTextAsync(Path.Combine(repo, "a", "shared.txt"), "one", Utf8NoBom);
        await File.WriteAllTextAsync(Path.Combine(repo, "b", "shared.txt"), "two", Utf8NoBom);

        var handler = new LocalJsonRpcHandler();
        var response = await SendLocalRequestRawAsync(handler, "workspace/readFile", repo, new Dictionary<string, object?>
        {
            ["path"] = "shared.txt",
            ["includeContent"] = true,
        });

        Assert.Equal(
            "file_path_ambiguous",
            response.GetProperty("error").GetProperty("data").GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task LocalJsonRpcHandlerReadsGeneratedImageWithoutWorkspaceCwd()
    {
        var codexHome = Path.Combine(_root, "codex-home-generated-read");
        var generatedImage = Path.Combine(codexHome, "generated_images", "thread-image", "call-1.png");
        Directory.CreateDirectory(Path.GetDirectoryName(generatedImage)!);
        var pngBytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");
        await File.WriteAllBytesAsync(generatedImage, pngBytes);
        var oldCodexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        try
        {
            Environment.SetEnvironmentVariable("CODEX_HOME", codexHome);
            var handler = new LocalJsonRpcHandler();
            var responseText = await handler.HandleAsync(
                JsonSerializer.Serialize(new
                {
                    id = "generated-image",
                    method = "workspace/readImage",
                    @params = new
                    {
                        path = generatedImage,
                        includeData = true,
                    },
                }),
                CancellationToken.None);

            using var response = JsonDocument.Parse(responseText!);
            var result = response.RootElement.GetProperty("result");
            Assert.Equal("image/png", result.GetProperty("mimeType").GetString());
            Assert.Equal(generatedImage, result.GetProperty("path").GetString());
            Assert.Equal(Convert.ToBase64String(pngBytes), result.GetProperty("dataBase64").GetString());
        }
        finally
        {
            Environment.SetEnvironmentVariable("CODEX_HOME", oldCodexHome);
        }
    }

    [Fact]
    public async Task LocalJsonRpcHandlerSniffsExtensionlessWorkspaceImage()
    {
        var repo = Path.Combine(_root, "workspace-image-sniff-repo");
        Directory.CreateDirectory(repo);
        await RunProcessAsync(repo, "git", "init", "-b", "main");
        var imagePath = Path.Combine(repo, "image-preview");
        var pngBytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");
        await File.WriteAllBytesAsync(imagePath, pngBytes);

        var handler = new LocalJsonRpcHandler();
        var image = await SendLocalRequestAsync(handler, "workspace/readImage", repo, new Dictionary<string, object?>
        {
            ["path"] = "image-preview",
            ["includeData"] = false,
        });

        Assert.Equal("image/png", image.GetProperty("mimeType").GetString());
        Assert.Equal("image-preview", image.GetProperty("fileName").GetString());
    }

    [Fact]
    public async Task LocalJsonRpcHandlerImageCacheRequiresMatchingPreviewDimension()
    {
        var repo = Path.Combine(_root, "workspace-image-cache-repo");
        Directory.CreateDirectory(repo);
        await RunProcessAsync(repo, "git", "init", "-b", "main");
        var pngBytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");
        var imagePath = Path.Combine(repo, "pixel.png");
        await File.WriteAllBytesAsync(imagePath, pngBytes);
        var info = new FileInfo(imagePath);
        var mtimeMs = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds();
        var handler = new LocalJsonRpcHandler();

        var unchangedPreview = await SendLocalRequestAsync(handler, "workspace/readImage", repo, new Dictionary<string, object?>
        {
            ["path"] = "pixel.png",
            ["includeData"] = true,
            ["previewMaxPixelDimension"] = 512,
            ["ifByteLength"] = info.Length,
            ["ifMtimeMs"] = mtimeMs,
            ["ifPreviewMaxPixelDimension"] = 512,
        });
        var changedDimension = await SendLocalRequestAsync(handler, "workspace/readImage", repo, new Dictionary<string, object?>
        {
            ["path"] = "pixel.png",
            ["includeData"] = true,
            ["previewMaxPixelDimension"] = 1024,
            ["ifByteLength"] = info.Length,
            ["ifMtimeMs"] = mtimeMs,
            ["ifPreviewMaxPixelDimension"] = 512,
        });
        var fullImageAfterPreview = await SendLocalRequestAsync(handler, "workspace/readImage", repo, new Dictionary<string, object?>
        {
            ["path"] = "pixel.png",
            ["includeData"] = true,
            ["ifByteLength"] = info.Length,
            ["ifMtimeMs"] = mtimeMs,
            ["ifPreviewMaxPixelDimension"] = 512,
        });

        Assert.True(unchangedPreview.GetProperty("notModified").GetBoolean());
        Assert.False(IsNotModified(changedDimension));
        Assert.Equal(1024, changedDimension.GetProperty("previewMaxPixelDimension").GetInt32());
        Assert.NotEmpty(changedDimension.GetProperty("dataBase64").GetString()!);
        Assert.False(IsNotModified(fullImageAfterPreview));
        Assert.NotEmpty(fullImageAfterPreview.GetProperty("dataBase64").GetString()!);
    }

    [Fact]
    public async Task LocalJsonRpcHandlerNormalizesPreviewDimensionForImageCache()
    {
        var repo = Path.Combine(_root, "workspace-image-normalized-cache-repo");
        Directory.CreateDirectory(repo);
        await RunProcessAsync(repo, "git", "init", "-b", "main");
        var pngBytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");
        var imagePath = Path.Combine(repo, "pixel.png");
        await File.WriteAllBytesAsync(imagePath, pngBytes);
        var info = new FileInfo(imagePath);
        var mtimeMs = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds();
        var handler = new LocalJsonRpcHandler();

        var preview = await SendLocalRequestAsync(handler, "workspace/readImage", repo, new Dictionary<string, object?>
        {
            ["path"] = "pixel.png",
            ["includeData"] = true,
            ["previewMaxPixelDimension"] = 1,
        });
        var unchanged = await SendLocalRequestAsync(handler, "workspace/readImage", repo, new Dictionary<string, object?>
        {
            ["path"] = "pixel.png",
            ["includeData"] = true,
            ["previewMaxPixelDimension"] = 1,
            ["ifByteLength"] = info.Length,
            ["ifMtimeMs"] = mtimeMs,
            ["ifPreviewMaxPixelDimension"] = 128,
        });

        Assert.Equal(128, preview.GetProperty("previewMaxPixelDimension").GetInt32());
        Assert.True(IsNotModified(unchanged));
    }

    [Fact]
    public async Task LocalJsonRpcHandlerImageMetadataOnlyIgnoresNotModifiedCache()
    {
        var repo = Path.Combine(_root, "workspace-image-metadata-cache-repo");
        Directory.CreateDirectory(repo);
        await RunProcessAsync(repo, "git", "init", "-b", "main");
        var pngBytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");
        var imagePath = Path.Combine(repo, "pixel.png");
        await File.WriteAllBytesAsync(imagePath, pngBytes);
        var info = new FileInfo(imagePath);
        var mtimeMs = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds();
        var handler = new LocalJsonRpcHandler();

        var metadata = await SendLocalRequestAsync(handler, "workspace/readImage", repo, new Dictionary<string, object?>
        {
            ["path"] = "pixel.png",
            ["metadataOnly"] = true,
            ["ifByteLength"] = info.Length,
            ["ifMtimeMs"] = mtimeMs,
        });

        Assert.Equal("pixel.png", metadata.GetProperty("fileName").GetString());
        Assert.Equal("image/png", metadata.GetProperty("mimeType").GetString());
        Assert.False(IsNotModified(metadata));
        Assert.Equal(JsonValueKind.Null, metadata.GetProperty("dataBase64").ValueKind);
    }

    [Fact]
    public async Task LocalJsonRpcHandlerRecognizesHeicAndHeifImageExtensions()
    {
        var repo = Path.Combine(_root, "workspace-heic-repo");
        Directory.CreateDirectory(repo);
        await RunProcessAsync(repo, "git", "init", "-b", "main");
        await File.WriteAllBytesAsync(Path.Combine(repo, "photo.heic"), [0, 1, 2, 3]);
        await File.WriteAllBytesAsync(Path.Combine(repo, "photo.heif"), [0, 1, 2, 3]);

        var handler = new LocalJsonRpcHandler();
        var heic = await SendLocalRequestAsync(handler, "workspace/readImage", repo, new Dictionary<string, object?>
        {
            ["path"] = "photo.heic",
            ["includeData"] = false,
        });
        var heif = await SendLocalRequestAsync(handler, "workspace/readImage", repo, new Dictionary<string, object?>
        {
            ["path"] = "photo.heif",
            ["includeData"] = false,
        });

        Assert.Equal("image/heic", heic.GetProperty("mimeType").GetString());
        Assert.Equal("image/heif", heif.GetProperty("mimeType").GetString());
    }

    [Fact]
    public async Task LocalJsonRpcHandlerDownsamplesLargeWorkspaceImagePreview()
    {
        var repo = Path.Combine(_root, "workspace-large-image-repo");
        Directory.CreateDirectory(repo);
        await RunProcessAsync(repo, "git", "init", "-b", "main");
        var imagePath = Path.Combine(repo, "large.bmp");
        using (var bitmap = new Bitmap(2200, 2200))
        {
            using var graphics = Graphics.FromImage(bitmap);
            graphics.Clear(Color.SteelBlue);
            using var brush = new SolidBrush(Color.White);
            graphics.FillEllipse(brush, 240, 240, 1720, 1720);
            bitmap.Save(imagePath, ImageFormat.Bmp);
        }

        var originalLength = new FileInfo(imagePath).Length;
        Assert.True(originalLength > 8 * 1024 * 1024);
        var handler = new LocalJsonRpcHandler();
        var image = await SendLocalRequestAsync(handler, "workspace/readImage", repo, new Dictionary<string, object?>
        {
            ["path"] = "large.bmp",
            ["includeData"] = true,
            ["previewMaxPixelDimension"] = 512,
        });

        Assert.Equal("image/jpeg", image.GetProperty("mimeType").GetString());
        Assert.Equal(512, image.GetProperty("previewMaxPixelDimension").GetInt32());
        Assert.True(image.GetProperty("dataByteLength").GetInt32() < 2 * 1024 * 1024);
        Assert.True(image.GetProperty("dataByteLength").GetInt32() < originalLength);
        var previewBytes = Convert.FromBase64String(image.GetProperty("dataBase64").GetString()!);
        Assert.Equal(0xff, previewBytes[0]);
        Assert.Equal(0xd8, previewBytes[1]);
    }

    [Fact]
    public async Task LocalJsonRpcHandlerReturnsSvgPreviewAsVectorData()
    {
        var repo = Path.Combine(_root, "workspace-svg-preview-repo");
        Directory.CreateDirectory(repo);
        await RunProcessAsync(repo, "git", "init", "-b", "main");
        var svg = "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"16\" height=\"16\"><rect width=\"16\" height=\"16\" fill=\"#245fff\"/></svg>";
        await File.WriteAllTextAsync(Path.Combine(repo, "icon.svg"), svg, Utf8NoBom);

        var handler = new LocalJsonRpcHandler();
        var image = await SendLocalRequestAsync(handler, "workspace/readImage", repo, new Dictionary<string, object?>
        {
            ["path"] = "icon.svg",
            ["includeData"] = true,
            ["previewMaxPixelDimension"] = 512,
        });

        Assert.Equal("image/svg+xml", image.GetProperty("mimeType").GetString());
        Assert.Equal(512, image.GetProperty("previewMaxPixelDimension").GetInt32());
        Assert.Equal(svg, Encoding.UTF8.GetString(Convert.FromBase64String(image.GetProperty("dataBase64").GetString()!)));
    }

    [Fact]
    public async Task LocalJsonRpcHandlerRejectsLargeSvgWorkspaceImagePreview()
    {
        var repo = Path.Combine(_root, "workspace-large-svg-preview-repo");
        Directory.CreateDirectory(repo);
        await RunProcessAsync(repo, "git", "init", "-b", "main");
        var imagePath = Path.Combine(repo, "large.svg");
        var payload = new string('a', 2 * 1024 * 1024 + 1);
        await File.WriteAllTextAsync(
            imagePath,
            $"<svg xmlns=\"http://www.w3.org/2000/svg\"><desc>{payload}</desc></svg>",
            Utf8NoBom);

        var handler = new LocalJsonRpcHandler();
        var response = await SendLocalRequestRawAsync(handler, "workspace/readImage", repo, new Dictionary<string, object?>
        {
            ["path"] = "large.svg",
            ["includeData"] = true,
            ["previewMaxPixelDimension"] = 512,
        });

        Assert.Equal(
            "image_too_large",
            response.GetProperty("error").GetProperty("data").GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task LocalJsonRpcHandlerRejectsArbitraryAbsoluteImageWithoutWorkspaceCwd()
    {
        var root = Path.GetPathRoot(_root) ?? "C:\\";
        var outsideImage = Path.Combine(root, "remodex-outside-image.png");
        var handler = new LocalJsonRpcHandler();

        var responseText = await handler.HandleAsync(
            JsonSerializer.Serialize(new
            {
                id = "outside-image",
                method = "workspace/readImage",
                @params = new
                {
                    path = outsideImage,
                    includeData = true,
                },
            }),
            CancellationToken.None);

        using var response = JsonDocument.Parse(responseText!);
        Assert.Equal(
            "image_path_not_allowed",
            response.RootElement.GetProperty("error").GetProperty("data").GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task LocalJsonRpcHandlerHandlesWorkspaceRevertPatchPreviewAndApply()
    {
        var repo = Path.Combine(_root, "patch-repo");
        Directory.CreateDirectory(repo);
        await RunProcessAsync(repo, "git", "init", "-b", "main");
        await ConfigureGitIdentityAsync(repo);
        var filePath = Path.Combine(repo, "story.txt");
        await File.WriteAllTextAsync(filePath, "before\n", Utf8NoBom);
        await RunProcessAsync(repo, "git", "add", "story.txt");
        await RunProcessAsync(repo, "git", "commit", "-m", "initial");
        await File.WriteAllTextAsync(filePath, "after\n", Utf8NoBom);
        var forwardPatch = await RunProcessCaptureAsync(repo, "git", "diff", "--", "story.txt");

        var handler = new LocalJsonRpcHandler();
        var preview = await SendLocalRequestAsync(handler, "workspace/revertPatchPreview", repo, new Dictionary<string, object?>
        {
            ["forwardPatch"] = forwardPatch,
        });
        Assert.True(preview.GetProperty("canApply").GetBoolean());

        var apply = await SendLocalRequestAsync(handler, "workspace/revertPatchApply", repo, new Dictionary<string, object?>
        {
            ["forwardPatch"] = forwardPatch,
        });
        Assert.True(apply.GetProperty("success").GetBoolean());
        Assert.Equal("before\n", await File.ReadAllTextAsync(filePath));
        Assert.False(apply.GetProperty("status").GetProperty("dirty").GetBoolean());
    }

    [Fact]
    public async Task LocalJsonRpcHandlerHandlesWorkspaceRevertPatchBatchPreviewAndApply()
    {
        var repo = Path.Combine(_root, "patch-batch-repo");
        Directory.CreateDirectory(repo);
        await RunProcessAsync(repo, "git", "init", "-b", "main");
        await ConfigureGitIdentityAsync(repo);
        var filePath = Path.Combine(repo, "story.txt");
        await File.WriteAllTextAsync(filePath, "one\n", Utf8NoBom);
        await RunProcessAsync(repo, "git", "add", "story.txt");
        await RunProcessAsync(repo, "git", "commit", "-m", "initial");

        await File.WriteAllTextAsync(filePath, "two\n", Utf8NoBom);
        var patchOne = await RunProcessCaptureAsync(repo, "git", "diff", "--", "story.txt");
        await RunProcessAsync(repo, "git", "add", "story.txt");
        await RunProcessAsync(repo, "git", "commit", "-m", "second");
        await File.WriteAllTextAsync(filePath, "three\n", Utf8NoBom);
        var patchTwo = await RunProcessCaptureAsync(repo, "git", "diff", "--", "story.txt");

        var patches = new object[]
        {
            new Dictionary<string, object?> { ["id"] = "latest", ["forwardPatch"] = patchTwo },
            new Dictionary<string, object?> { ["id"] = "older", ["forwardPatch"] = patchOne },
        };
        var handler = new LocalJsonRpcHandler();
        var preview = await SendLocalRequestAsync(handler, "workspace/revertPatchBatchPreview", repo, new Dictionary<string, object?>
        {
            ["patches"] = patches,
        });
        Assert.True(preview.GetProperty("canRevert").GetBoolean());
        Assert.Equal("story.txt", preview.GetProperty("affectedFiles")[0].GetString());
        Assert.Equal(2, preview.GetProperty("patchResults").GetArrayLength());

        var apply = await SendLocalRequestAsync(handler, "workspace/revertPatchBatchApply", repo, new Dictionary<string, object?>
        {
            ["patches"] = patches,
        });
        Assert.True(apply.GetProperty("success").GetBoolean());
        Assert.Equal("one\n", await File.ReadAllTextAsync(filePath));
        Assert.Contains("story.txt", apply.GetProperty("revertedFiles").EnumerateArray().Select(static value => value.GetString()));
        Assert.All(apply.GetProperty("patchResults").EnumerateArray(), static result => Assert.True(result.GetProperty("applied").GetBoolean()));
    }

    [Fact]
    public async Task LocalJsonRpcHandlerHandlesWorkspaceCheckpointCaptureDiffAndRestore()
    {
        var repo = Path.Combine(_root, "checkpoint-repo");
        Directory.CreateDirectory(repo);
        await RunProcessAsync(repo, "git", "init", "-b", "main");
        await ConfigureGitIdentityAsync(repo);
        var filePath = Path.Combine(repo, "story.txt");
        await File.WriteAllTextAsync(filePath, "start\n", Utf8NoBom);
        await RunProcessAsync(repo, "git", "add", "story.txt");
        await RunProcessAsync(repo, "git", "commit", "-m", "initial");

        var handler = new LocalJsonRpcHandler();
        var turnStart = await SendLocalRequestAsync(handler, "workspace/checkpointCapture", repo, new Dictionary<string, object?>
        {
            ["threadId"] = "thread-1",
            ["turnId"] = "turn-1",
            ["checkpointKind"] = "turnStart",
        });
        Assert.Equal("turnStart", turnStart.GetProperty("checkpointKind").GetString());
        Assert.Contains("/turn-start/", turnStart.GetProperty("checkpointRef").GetString());
        Assert.False(string.IsNullOrWhiteSpace(turnStart.GetProperty("commit").GetString()));

        await File.WriteAllTextAsync(filePath, "changed\n", Utf8NoBom);
        await File.WriteAllTextAsync(Path.Combine(repo, "scratch.txt"), "temporary\n", Utf8NoBom);
        var turnEnd = await SendLocalRequestAsync(handler, "workspace/checkpointCapture", repo, new Dictionary<string, object?>
        {
            ["threadId"] = "thread-1",
            ["turnId"] = "turn-1",
            ["checkpointKind"] = "turnEnd",
        });
        Assert.Equal("turnEnd", turnEnd.GetProperty("checkpointKind").GetString());

        var diff = await SendLocalRequestAsync(handler, "workspace/checkpointDiff", repo, new Dictionary<string, object?>
        {
            ["threadId"] = "thread-1",
            ["fromCheckpointKind"] = "turnStart",
            ["fromTurnId"] = "turn-1",
            ["toCheckpointKind"] = "turnEnd",
            ["toTurnId"] = "turn-1",
        });
        Assert.Contains("+changed", diff.GetProperty("diff").GetString());
        Assert.Contains("scratch.txt", diff.GetProperty("diff").GetString());

        var preview = await SendLocalRequestAsync(handler, "workspace/checkpointRestorePreview", repo, new Dictionary<string, object?>
        {
            ["threadId"] = "thread-1",
            ["targetCheckpointKind"] = "turnStart",
            ["targetTurnId"] = "turn-1",
        });
        Assert.True(preview.GetProperty("canRestore").GetBoolean());
        Assert.Contains("story.txt", preview.GetProperty("affectedFiles").EnumerateArray().Select(static value => value.GetString()));
        Assert.Contains("scratch.txt", preview.GetProperty("untrackedFiles").EnumerateArray().Select(static value => value.GetString()));

        var restore = await SendLocalRequestAsync(handler, "workspace/checkpointRestoreApply", repo, new Dictionary<string, object?>
        {
            ["threadId"] = "thread-1",
            ["targetCheckpointRef"] = preview.GetProperty("checkpointRef").GetString(),
            ["expectedTargetCommit"] = preview.GetProperty("commit").GetString(),
            ["confirmDestructiveRestore"] = true,
        });
        Assert.True(restore.GetProperty("success").GetBoolean());
        Assert.Equal("start\n", await File.ReadAllTextAsync(filePath));
        Assert.False(File.Exists(Path.Combine(repo, "scratch.txt")));
        Assert.False(restore.GetProperty("status").GetProperty("dirty").GetBoolean());
        Assert.Contains("/restore-backup/", restore.GetProperty("backupCheckpointRef").GetString());
    }

    [Fact]
    public async Task LocalJsonRpcHandlerHandlesDesktopContinueOnWindows()
    {
        var sessionsRoot = Path.Combine(_root, "desktop-known-sessions");
        var sessionDir = Path.Combine(sessionsRoot, "2026", "06", "14");
        Directory.CreateDirectory(sessionDir);
        await File.WriteAllTextAsync(
            Path.Combine(sessionDir, "rollout-thread_123.jsonl"),
            """{"id":"thread_123","title":"Known"}""",
            Utf8NoBom);
        var system = new RecordingLocalSystemService();
        var handler = new LocalJsonRpcHandler(desktopService: new NativeDesktopService(system, sessionsRootProvider: () => sessionsRoot));
        var result = await SendLocalRequestAsync(handler, "desktop/continueOnDesktop", _root, new Dictionary<string, object?>
        {
            ["threadId"] = "thread_123",
        });

        Assert.True(result.GetProperty("success").GetBoolean());
        Assert.Equal("thread_123", result.GetProperty("threadId").GetString());
        Assert.Equal("windows", result.GetProperty("platform").GetString());
        Assert.True(result.GetProperty("desktopKnown").GetBoolean());
        Assert.Single(system.OpenedUris);
        Assert.Equal("codex://threads/thread_123", system.OpenedUris[0].AbsoluteUri);
    }

    [Fact]
    public async Task LocalJsonRpcHandlerBouncesWindowsDesktopForUnknownThread()
    {
        var sessionsRoot = Path.Combine(_root, "desktop-empty-sessions");
        Directory.CreateDirectory(sessionsRoot);
        var system = new RecordingLocalSystemService();
        var handler = new LocalJsonRpcHandler(desktopService: new NativeDesktopService(system, sessionsRootProvider: () => sessionsRoot));
        var result = await SendLocalRequestAsync(handler, "desktop/continueOnDesktop", _root, new Dictionary<string, object?>
        {
            ["threadId"] = "new_thread",
        });

        Assert.True(result.GetProperty("success").GetBoolean());
        Assert.False(result.GetProperty("desktopKnown").GetBoolean());
        Assert.Collection(
            system.OpenedUris,
            uri => Assert.Equal("codex://settings/", uri.AbsoluteUri),
            uri => Assert.Equal("codex://threads/new_thread", uri.AbsoluteUri));
    }

    [Fact]
    public async Task LocalJsonRpcHandlerKeepsDesktopContinueOnMacAliasForWindowsCompatibility()
    {
        var system = new RecordingLocalSystemService();
        var handler = new LocalJsonRpcHandler(desktopService: new NativeDesktopService(system));
        var result = await SendLocalRequestAsync(handler, "desktop/continueOnMac", _root, new Dictionary<string, object?>
        {
            ["threadId"] = "thread_alias",
        });

        Assert.True(result.GetProperty("success").GetBoolean());
        Assert.Equal("thread_alias", result.GetProperty("threadId").GetString());
        Assert.Equal("windows", result.GetProperty("platform").GetString());
        Assert.Collection(
            system.OpenedUris,
            uri => Assert.Equal("codex://settings/", uri.AbsoluteUri),
            uri => Assert.Equal("codex://threads/thread_alias", uri.AbsoluteUri));
    }

    [Fact]
    public void LocalJsonRpcHandlerMarksDesktopContinueOnMacAliasAsLocal()
    {
        var isLocalMethod = typeof(LocalJsonRpcHandler)
            .GetMethod("IsLocalMethod", BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException("IsLocalMethod was not found.");

        Assert.True((bool)isLocalMethod.Invoke(null, ["desktop/continueOnMac"])!);
    }

    [Fact]
    public async Task LocalJsonRpcHandlerPersistsDesktopPreferencesAndWakesDisplay()
    {
        var stateRoot = Path.Combine(_root, "desktop-preferences-state");
        var store = new FileBridgeRuntimeStateStore(stateRoot);
        store.SaveConfig(new WindowsBridgeConfig(
            stateRoot,
            "ws://127.0.0.1:9000/relay",
            null,
            null,
            KeepAwakeEnabled: false));
        var system = new RecordingLocalSystemService();
        var handler = new LocalJsonRpcHandler(desktopService: new NativeDesktopService(system, store));

        var updated = await SendLocalRequestAsync(handler, "desktop/preferences/update", _root, new Dictionary<string, object?>
        {
            ["keepDisplayAwake"] = true,
        });
        var read = await SendLocalRequestAsync(handler, "desktop/preferences/read", _root);
        var wake = await SendLocalRequestAsync(handler, "desktop/wakeDisplay", _root);

        Assert.True(updated.GetProperty("preferences").GetProperty("keepDisplayAwake").GetBoolean());
        Assert.True(store.LoadConfig()!.KeepAwakeEnabled);
        Assert.True(read.GetProperty("preferences").GetProperty("keepMacAwake").GetBoolean());
        Assert.True(read.GetProperty("preferences").GetProperty("keepDisplayAwake").GetBoolean());
        Assert.True(wake.GetProperty("success").GetBoolean());
        Assert.Equal(1, system.WakeDisplayCalls);
    }

    [Fact]
    public async Task LocalJsonRpcHandlerRejectsInvalidDesktopThreadId()
    {
        var handler = new LocalJsonRpcHandler(desktopService: new NativeDesktopService(new RecordingLocalSystemService()));
        var result = await SendLocalRequestRawAsync(handler, "desktop/continueOnDesktop", _root, new Dictionary<string, object?>
        {
            ["threadId"] = "../bad",
        });

        Assert.Equal("invalid_thread_id", result.GetProperty("error").GetProperty("data").GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task RuntimeHostHandlesLocalGitRpcBeforeCodexForwarding()
    {
        var repo = Path.Combine(_root, "secure-repo");
        Directory.CreateDirectory(repo);
        await RunProcessAsync(repo, "git", "init", "-b", "main");
        await RunProcessAsync(repo, "git", "config", "user.email", "tester@example.com");
        await RunProcessAsync(repo, "git", "config", "user.name", "Tester");
        await File.WriteAllTextAsync(Path.Combine(repo, "README.md"), "hello");
        await RunProcessAsync(repo, "git", "add", "README.md");
        await RunProcessAsync(repo, "git", "commit", "-m", "initial commit");

        var stateRoot = Path.Combine(_root, ".remodex-local-git");
        var store = new FileBridgeRuntimeStateStore(stateRoot);
        var identity = store.LoadOrCreateDeviceIdentity();
        var phoneIdentity = CreateEd25519KeyPair();
        store.SaveDeviceIdentity(identity with
        {
            TrustedPhones = new Dictionary<string, string> { ["phone-1"] = phoneIdentity.PublicKey },
        });
        var pairing = CreatePairingPayload(identity.DeviceId, identity.IdentityPublicKey, expiresAt: 1781438700000);
        var relay = new SecureHandshakeRelayClient(
            pairing.SessionId,
            identity,
            phoneIdentity,
            JsonSerializer.Serialize(new
            {
                id = "git-local",
                method = "git/status",
                @params = new { cwd = repo },
            }));
        var codex = new FakeCodexTransport();
        var host = new NativeBridgeRuntimeHost(
            store,
            new FakeRelayClientFactory(relay),
            new FakeCodexTransportFactory(codex));

        await host.RunAsync(
            new WindowsBridgeConfig(stateRoot, "ws://127.0.0.1:9000/relay", null, null, false),
            pairing,
            CancellationToken.None);

        Assert.Empty(codex.SentMessages);
        var response = relay.DecryptMacEnvelope(relay.SentMessages.Last(message =>
            JsonDocument.Parse(message).RootElement.GetProperty("kind").GetString() == "encryptedEnvelope"));
        Assert.Equal(1, response.GetProperty("bridgeOutboundSeq").GetInt32());
        using var payload = JsonDocument.Parse(response.GetProperty("payloadText").GetString()!);
        Assert.Equal("git-local", payload.RootElement.GetProperty("id").GetString());
        Assert.True(payload.RootElement.GetProperty("result").GetProperty("isRepo").GetBoolean());
        Assert.Equal("main", payload.RootElement.GetProperty("result").GetProperty("branch").GetString());
    }

    [Fact]
    public async Task RuntimeHostHandlesBridgeUpdateAndRestartLocally()
    {
        var stateRoot = Path.Combine(_root, ".remodex-restart-local");
        var store = new FileBridgeRuntimeStateStore(stateRoot);
        var identity = store.LoadOrCreateDeviceIdentity();
        var phoneIdentity = CreateEd25519KeyPair();
        store.SaveDeviceIdentity(identity with
        {
            TrustedPhones = new Dictionary<string, string> { ["phone-1"] = phoneIdentity.PublicKey },
        });
        var pairing = CreatePairingPayload(identity.DeviceId, identity.IdentityPublicKey, expiresAt: 1781438700000);
        var relay = new SecureHandshakeRelayClient(
            pairing.SessionId,
            identity,
            phoneIdentity,
            """
            {"id":"bridge-update","method":"desktop/bridge/updateAndRestart","params":{}}
            """);
        var codex = new FakeCodexTransport();
        var host = new NativeBridgeRuntimeHost(
            store,
            new FakeRelayClientFactory(relay),
            new FakeCodexTransportFactory(codex));

        await host.RunAsync(
            new WindowsBridgeConfig(stateRoot, "ws://127.0.0.1:9000/relay", null, null, false),
            pairing,
            CancellationToken.None);

        Assert.Empty(codex.SentMessages);
        var response = relay.DecryptMacEnvelope(relay.SentMessages.Last(message =>
            JsonDocument.Parse(message).RootElement.GetProperty("kind").GetString() == "encryptedEnvelope"));
        using var payload = JsonDocument.Parse(response.GetProperty("payloadText").GetString()!);
        var result = payload.RootElement.GetProperty("result");
        Assert.Equal("bridge-update", payload.RootElement.GetProperty("id").GetString());
        Assert.True(result.GetProperty("ok").GetBoolean());
        Assert.True(result.GetProperty("supported").GetBoolean());
        Assert.True(result.GetProperty("restartScheduled").GetBoolean());
        Assert.Equal("windows", result.GetProperty("platform").GetString());
        Assert.Equal(WindowsBridgeConnectionState.Disconnected, store.LoadRuntimeStatus()?.State);
    }

    [Fact]
    public async Task RuntimeHostHandlesAccountStatusThroughNativeBridgeWithoutLeakingToken()
    {
        var stateRoot = Path.Combine(_root, ".remodex-account");
        var store = new FileBridgeRuntimeStateStore(stateRoot);
        var identity = store.LoadOrCreateDeviceIdentity();
        var phoneIdentity = CreateEd25519KeyPair();
        store.SaveDeviceIdentity(identity with
        {
            TrustedPhones = new Dictionary<string, string> { ["phone-1"] = phoneIdentity.PublicKey },
        });
        var pairing = CreatePairingPayload(identity.DeviceId, identity.IdentityPublicKey, expiresAt: 1781438700000);
        var relay = new SecureHandshakeRelayClient(
            pairing.SessionId,
            identity,
            phoneIdentity,
            JsonSerializer.Serialize(new
            {
                id = "account-status",
                method = "account/status/read",
            }));
        var codex = new FakeCodexTransport
        {
            ResponseFactory = request =>
            {
                using var document = JsonDocument.Parse(request);
                var root = document.RootElement;
                var id = root.GetProperty("id").GetString();
                return root.GetProperty("method").GetString() switch
                {
                    "account/read" => JsonSerializer.Serialize(new
                    {
                        id,
                        result = new
                        {
                            account = new { email = "user@example.com", planType = "plus", type = "chatgpt" },
                            requiresOpenaiAuth = false,
                        },
                    }),
                    "getAuthStatus" => JsonSerializer.Serialize(new
                    {
                        id,
                        result = new
                        {
                            authMethod = "chatgpt",
                            authToken = "secret-token",
                            requiresOpenaiAuth = false,
                        },
                    }),
                    _ => JsonSerializer.Serialize(new { id, error = new { message = "unexpected" } }),
                };
            },
        };
        var host = new NativeBridgeRuntimeHost(
            store,
            new FakeRelayClientFactory(relay),
            new FakeCodexTransportFactory(codex));

        await host.RunAsync(
            new WindowsBridgeConfig(stateRoot, "ws://127.0.0.1:9000/relay", null, null, false),
            pairing,
            CancellationToken.None);

        Assert.Contains(codex.SentMessages, message => message.Contains("\"method\":\"account/read\"", StringComparison.Ordinal));
        Assert.Contains(codex.SentMessages, message => message.Contains("\"method\":\"getAuthStatus\"", StringComparison.Ordinal));
        var response = relay.DecryptMacEnvelope(relay.SentMessages.Last(message =>
            JsonDocument.Parse(message).RootElement.GetProperty("kind").GetString() == "encryptedEnvelope"));
        using var payload = JsonDocument.Parse(response.GetProperty("payloadText").GetString()!);
        var result = payload.RootElement.GetProperty("result");
        Assert.Equal("authenticated", result.GetProperty("status").GetString());
        Assert.Equal("windows", result.GetProperty("hostPlatform").GetString());
        Assert.True(result.GetProperty("hostCapabilities").GetProperty("desktopHandoff").GetBoolean());
        Assert.False(response.GetProperty("payloadText").GetString()!.Contains("secret-token", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LocalJsonRpcHandlerResolvesVoiceAuthFromCodexRequestClient()
    {
        var codex = new FakeCodexTransport
        {
            ResponseFactory = request =>
            {
                using var document = JsonDocument.Parse(request);
                var id = document.RootElement.GetProperty("id").GetString();
                return JsonSerializer.Serialize(new
                {
                    id,
                    result = new
                    {
                        authMethod = "chatgpt",
                        authToken = "voice-token",
                    },
                });
            },
        };
        var client = new CodexRequestClient(codex);
        codex.MessageReceived += (_, payload) => client.TryHandleMessage(payload);
        var handler = new LocalJsonRpcHandler();
        var responseText = await handler.HandleAsync(
            JsonSerializer.Serialize(new { id = "voice", method = "voice/resolveAuth" }),
            client,
            CancellationToken.None);

        using var response = JsonDocument.Parse(responseText!);
        Assert.Equal("voice-token", response.RootElement.GetProperty("result").GetProperty("token").GetString());
        Assert.Contains(codex.SentMessages, message => message.Contains("\"includeToken\":true", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RuntimeHostClearsPendingAccountLoginAfterAccountUpdatedNotification()
    {
        var stateRoot = Path.Combine(_root, ".remodex-account-updated");
        var store = new FileBridgeRuntimeStateStore(stateRoot);
        var identity = store.LoadOrCreateDeviceIdentity();
        var phoneIdentity = CreateEd25519KeyPair();
        store.SaveDeviceIdentity(identity with
        {
            TrustedPhones = new Dictionary<string, string> { ["phone-1"] = phoneIdentity.PublicKey },
        });
        var pairing = CreatePairingPayload(identity.DeviceId, identity.IdentityPublicKey, expiresAt: 1781438700000);
        var relay = new SecureHandshakeRelayClient(
            pairing.SessionId,
            identity,
            phoneIdentity,
            [
                JsonSerializer.Serialize(new
                {
                    id = "login",
                    method = "account/login/start",
                    @params = new { type = "chatgpt" },
                }),
                JsonSerializer.Serialize(new
                {
                    id = "forwarded",
                    method = "thread/list",
                }),
                JsonSerializer.Serialize(new
                {
                    id = "status",
                    method = "account/status/read",
                }),
            ]);
        var codex = new FakeCodexTransport
        {
            ResponseFactory = request =>
            {
                using var document = JsonDocument.Parse(request);
                var root = document.RootElement;
                var id = root.GetProperty("id").GetString();
                return root.GetProperty("method").GetString() switch
                {
                    "account/login/start" => JsonSerializer.Serialize(new
                    {
                        id,
                        result = new
                        {
                            loginId = "login-updated",
                            authUrl = "https://chatgpt.com/auth/updated",
                        },
                    }),
                    "thread/list" => JsonSerializer.Serialize(new
                    {
                        method = "account/updated",
                        @params = new { account = new { email = "user@example.com" } },
                    }),
                    "account/read" => JsonSerializer.Serialize(new
                    {
                        id,
                        result = new
                        {
                            account = new { type = "chatgpt" },
                            requiresOpenaiAuth = true,
                        },
                    }),
                    "getAuthStatus" => JsonSerializer.Serialize(new
                    {
                        id,
                        result = new
                        {
                            authMethod = "chatgpt",
                            authToken = "",
                            requiresOpenaiAuth = true,
                        },
                    }),
                    _ => JsonSerializer.Serialize(new { id, error = new { message = "unexpected" } }),
                };
            },
        };
        var host = new NativeBridgeRuntimeHost(
            store,
            new FakeRelayClientFactory(relay),
            new FakeCodexTransportFactory(codex));

        await host.RunAsync(
            new WindowsBridgeConfig(stateRoot, "ws://127.0.0.1:9000/relay", null, null, false),
            pairing,
            CancellationToken.None);

        var payloads = relay.SentMessages
            .Where(message =>
            {
                using var document = JsonDocument.Parse(message);
                return document.RootElement.TryGetProperty("kind", out var kindElement) &&
                    kindElement.GetString() == "encryptedEnvelope";
            })
            .Select(message => relay.DecryptMacEnvelope(message).GetProperty("payloadText").GetString()!)
            .ToArray();
        var statusPayload = payloads.Last(payload => payload.Contains("\"id\":\"status\"", StringComparison.Ordinal));
        using var statusResponse = JsonDocument.Parse(statusPayload);
        var status = statusResponse.RootElement.GetProperty("result");
        Assert.Equal("expired", status.GetProperty("status").GetString());
        Assert.False(status.GetProperty("loginInFlight").GetBoolean());
        Assert.True(status.GetProperty("needsReauth").GetBoolean());
    }

    [Fact]
    public async Task LocalJsonRpcHandlerStartsAccountLoginThroughCodexRequestClient()
    {
        var codex = new FakeCodexTransport
        {
            ResponseFactory = request =>
            {
                using var document = JsonDocument.Parse(request);
                var id = document.RootElement.GetProperty("id").GetString();
                return JsonSerializer.Serialize(new
                {
                    id,
                    result = new
                    {
                        loginId = "login-1",
                        type = "chatgpt",
                        authUrl = "https://chatgpt.com/auth/login-1",
                        expiresAt = "2026-06-14T12:05:00Z",
                    },
                });
            },
        };
        var client = new CodexRequestClient(codex);
        codex.MessageReceived += (_, payload) => client.TryHandleMessage(payload);
        var localSystem = new RecordingLocalSystemService();
        var handler = new LocalJsonRpcHandler(accountService: new NativeAccountService(localSystem));
        var responseText = await handler.HandleAsync(
            JsonSerializer.Serialize(new
            {
                id = "login",
                method = "account/login/start",
                @params = new { type = "chatgpt" },
            }),
            client,
            CancellationToken.None);

        using var response = JsonDocument.Parse(responseText!);
        var result = response.RootElement.GetProperty("result");
        Assert.Equal("login-1", result.GetProperty("loginId").GetString());
        Assert.Single(localSystem.OpenedUris);
        Assert.Equal("https://chatgpt.com/auth/login-1", localSystem.OpenedUris[0].AbsoluteUri);
        Assert.Contains(codex.SentMessages, message => message.Contains("\"method\":\"account/login/start\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LocalJsonRpcHandlerReportsPendingAccountLoginAndReopensRememberedUrl()
    {
        var codex = new FakeCodexTransport
        {
            ResponseFactory = request =>
            {
                using var document = JsonDocument.Parse(request);
                var root = document.RootElement;
                var id = root.GetProperty("id").GetString();
                return root.GetProperty("method").GetString() switch
                {
                    "account/login/start" => JsonSerializer.Serialize(new
                    {
                        id,
                        result = new
                        {
                            loginId = "login-remembered",
                            authUrl = "https://chatgpt.com/auth/remembered",
                        },
                    }),
                    "account/read" => JsonSerializer.Serialize(new
                    {
                        id,
                        result = new
                        {
                            account = new { type = "chatgpt" },
                            requiresOpenaiAuth = true,
                        },
                    }),
                    "getAuthStatus" => JsonSerializer.Serialize(new
                    {
                        id,
                        result = new
                        {
                            authMethod = "chatgpt",
                            authToken = "",
                            requiresOpenaiAuth = true,
                        },
                    }),
                    _ => JsonSerializer.Serialize(new { id, error = new { message = "unexpected" } }),
                };
            },
        };
        var client = new CodexRequestClient(codex);
        codex.MessageReceived += (_, payload) => client.TryHandleMessage(payload);
        var localSystem = new RecordingLocalSystemService();
        var loginState = new NativeAccountLoginState();
        var handler = new LocalJsonRpcHandler(accountService: new NativeAccountService(localSystem, loginState));

        await handler.HandleAsync(
            JsonSerializer.Serialize(new
            {
                id = "login",
                method = "account/login/start",
                @params = new { type = "chatgpt" },
            }),
            client,
            CancellationToken.None);
        var statusText = await handler.HandleAsync(
            JsonSerializer.Serialize(new { id = "status", method = "account/status/read" }),
            client,
            CancellationToken.None);
        var openText = await handler.HandleAsync(
            JsonSerializer.Serialize(new { id = "open", method = "account/login/openOnMac", @params = new { } }),
            client,
            CancellationToken.None);

        using var statusResponse = JsonDocument.Parse(statusText!);
        var status = statusResponse.RootElement.GetProperty("result");
        Assert.Equal("pending_login", status.GetProperty("status").GetString());
        Assert.True(status.GetProperty("loginInFlight").GetBoolean());
        Assert.False(status.GetProperty("needsReauth").GetBoolean());
        using var openResponse = JsonDocument.Parse(openText!);
        Assert.True(openResponse.RootElement.GetProperty("result").GetProperty("openedOnWindows").GetBoolean());
        Assert.Equal(
            ["https://chatgpt.com/auth/remembered", "https://chatgpt.com/auth/remembered"],
            localSystem.OpenedUris.Select(static uri => uri.AbsoluteUri).ToArray());
    }

    [Fact]
    public async Task LocalJsonRpcHandlerClearsPendingAccountLoginAfterCancel()
    {
        var codex = new FakeCodexTransport
        {
            ResponseFactory = request =>
            {
                using var document = JsonDocument.Parse(request);
                var root = document.RootElement;
                var id = root.GetProperty("id").GetString();
                return root.GetProperty("method").GetString() switch
                {
                    "account/login/start" => JsonSerializer.Serialize(new
                    {
                        id,
                        result = new
                        {
                            loginId = "login-cancel",
                            authUrl = "https://chatgpt.com/auth/cancel",
                        },
                    }),
                    "account/login/cancel" => JsonSerializer.Serialize(new
                    {
                        id,
                        result = new { ok = true },
                    }),
                    "account/read" => JsonSerializer.Serialize(new
                    {
                        id,
                        result = new
                        {
                            account = new { type = "chatgpt" },
                            requiresOpenaiAuth = true,
                        },
                    }),
                    "getAuthStatus" => JsonSerializer.Serialize(new
                    {
                        id,
                        result = new
                        {
                            authMethod = "chatgpt",
                            authToken = "",
                            requiresOpenaiAuth = true,
                        },
                    }),
                    _ => JsonSerializer.Serialize(new { id, error = new { message = "unexpected" } }),
                };
            },
        };
        var client = new CodexRequestClient(codex);
        codex.MessageReceived += (_, payload) => client.TryHandleMessage(payload);
        var handler = new LocalJsonRpcHandler(accountService: new NativeAccountService(new RecordingLocalSystemService(), new NativeAccountLoginState()));

        await handler.HandleAsync(
            JsonSerializer.Serialize(new { id = "login", method = "account/login/start", @params = new { type = "chatgpt" } }),
            client,
            CancellationToken.None);
        await handler.HandleAsync(
            JsonSerializer.Serialize(new { id = "cancel", method = "account/login/cancel", @params = new { loginId = "login-cancel" } }),
            client,
            CancellationToken.None);
        var statusText = await handler.HandleAsync(
            JsonSerializer.Serialize(new { id = "status", method = "account/status/read" }),
            client,
            CancellationToken.None);

        using var statusResponse = JsonDocument.Parse(statusText!);
        var status = statusResponse.RootElement.GetProperty("result");
        Assert.Equal("expired", status.GetProperty("status").GetString());
        Assert.False(status.GetProperty("loginInFlight").GetBoolean());
        Assert.True(status.GetProperty("needsReauth").GetBoolean());
    }

    [Fact]
    public async Task LocalJsonRpcHandlerCompletesAccountLoginThroughCodexRequestClient()
    {
        var codex = new FakeCodexTransport
        {
            ResponseFactory = request =>
            {
                using var document = JsonDocument.Parse(request);
                var id = document.RootElement.GetProperty("id").GetString();
                return JsonSerializer.Serialize(new
                {
                    id,
                    result = new
                    {
                        ok = true,
                        loginId = "login-1",
                        success = true,
                    },
                });
            },
        };
        var client = new CodexRequestClient(codex);
        codex.MessageReceived += (_, payload) => client.TryHandleMessage(payload);
        var handler = new LocalJsonRpcHandler(accountService: new NativeAccountService(new RecordingLocalSystemService()));
        var responseText = await handler.HandleAsync(
            JsonSerializer.Serialize(new
            {
                id = "login-complete",
                method = "account/login/complete",
                @params = new
                {
                    loginId = "login-1",
                    callbackUrl = "remodex://auth/gpt/callback?code=abc",
                },
            }),
            client,
            CancellationToken.None);

        using var response = JsonDocument.Parse(responseText!);
        var result = response.RootElement.GetProperty("result");
        Assert.True(result.GetProperty("ok").GetBoolean());
        Assert.Equal("login-1", result.GetProperty("loginId").GetString());
        Assert.Contains(codex.SentMessages, message => message.Contains("\"method\":\"account/login/complete\"", StringComparison.Ordinal));
        Assert.Contains(codex.SentMessages, message => message.Contains("\"callbackUrl\":\"remodex://auth/gpt/callback?code=abc\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LocalJsonRpcHandlerReadsAccountRateLimitsThroughCodexRequestClient()
    {
        var codex = new FakeCodexTransport
        {
            ResponseFactory = request =>
            {
                using var document = JsonDocument.Parse(request);
                var id = document.RootElement.GetProperty("id").GetString();
                return JsonSerializer.Serialize(new
                {
                    id,
                    result = new
                    {
                        rateLimitsByLimitId = new
                        {
                            gpt_5 = new
                            {
                                limitName = "GPT-5",
                                primary = new
                                {
                                    usedPercent = 42,
                                    windowDurationMins = 180,
                                },
                            },
                        },
                    },
                });
            },
        };
        var client = new CodexRequestClient(codex);
        codex.MessageReceived += (_, payload) => client.TryHandleMessage(payload);
        var handler = new LocalJsonRpcHandler();
        var responseText = await handler.HandleAsync(
            JsonSerializer.Serialize(new { id = "rate-limits", method = "account/rateLimits/read" }),
            client,
            CancellationToken.None);

        using var response = JsonDocument.Parse(responseText!);
        var result = response.RootElement.GetProperty("result");
        var bucket = result.GetProperty("rateLimitsByLimitId").GetProperty("gpt_5");
        Assert.Equal("GPT-5", bucket.GetProperty("limitName").GetString());
        Assert.Equal(42, bucket.GetProperty("primary").GetProperty("usedPercent").GetInt32());
        Assert.Contains(codex.SentMessages, message => message.Contains("\"method\":\"account/rateLimits/read\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LocalJsonRpcHandlerReturnsEmptyAccountRateLimitsWhenCodexDoesNotSupportThem()
    {
        var codex = new FakeCodexTransport
        {
            ResponseFactory = request =>
            {
                using var document = JsonDocument.Parse(request);
                var id = document.RootElement.GetProperty("id").GetString();
                return JsonSerializer.Serialize(new
                {
                    id,
                    error = new
                    {
                        message = "Method not found",
                        data = new { errorCode = "method_not_found" },
                    },
                });
            },
        };
        var client = new CodexRequestClient(codex);
        codex.MessageReceived += (_, payload) => client.TryHandleMessage(payload);
        var handler = new LocalJsonRpcHandler();
        var responseText = await handler.HandleAsync(
            JsonSerializer.Serialize(new { id = "rate-limits", method = "account/rateLimits/read" }),
            client,
            CancellationToken.None);

        using var response = JsonDocument.Parse(responseText!);
        Assert.False(response.RootElement.TryGetProperty("error", out _));
        var result = response.RootElement.GetProperty("result");
        Assert.True(result.GetProperty("ok").GetBoolean());
        Assert.True(result.GetProperty("unavailable").GetBoolean());
        Assert.Empty(result.GetProperty("rateLimitsByLimitId").EnumerateObject());
        Assert.Equal("Method not found", result.GetProperty("message").GetString());
    }

    [Fact]
    public async Task LocalJsonRpcHandlerFallsBackToJsonlThreadTurnsListWhenCodexReturnsEmptyPage()
    {
        var codexHome = Path.Combine(_root, "codex-home-history");
        var sessionDir = Path.Combine(codexHome, "sessions", "2026", "06", "14");
        Directory.CreateDirectory(sessionDir);
        await File.WriteAllTextAsync(Path.Combine(sessionDir, "rollout-thread-jsonl.jsonl"), string.Join('\n',
        [
            JsonSerializer.Serialize(new
            {
                timestamp = "2026-06-14T12:00:00Z",
                type = "session_meta",
                payload = new { id = "thread-jsonl", cwd = _root },
            }),
            JsonSerializer.Serialize(new
            {
                timestamp = "2026-06-14T12:00:01Z",
                type = "event_msg",
                payload = new { type = "task_started", turn_id = "turn-jsonl" },
            }),
            JsonSerializer.Serialize(new
            {
                timestamp = "2026-06-14T12:00:02Z",
                type = "event_msg",
                payload = new { type = "user_message", turn_id = "turn-jsonl", message = "please fix this" },
            }),
            JsonSerializer.Serialize(new
            {
                timestamp = "2026-06-14T12:00:03Z",
                type = "response_item",
                payload = new
                {
                    id = "assistant-final",
                    type = "message",
                    role = "assistant",
                    content = new[] { new { type = "output_text", text = "fixed" } },
                },
            }),
            JsonSerializer.Serialize(new
            {
                timestamp = "2026-06-14T12:00:04Z",
                type = "event_msg",
                payload = new { type = "task_complete", turn_id = "turn-jsonl" },
            }),
        ]));
        var codex = new FakeCodexTransport
        {
            ResponseFactory = request =>
            {
                using var document = JsonDocument.Parse(request);
                var id = document.RootElement.GetProperty("id").GetString();
                return JsonSerializer.Serialize(new { id, result = new { data = Array.Empty<object>() } });
            },
        };
        var client = new CodexRequestClient(codex);
        codex.MessageReceived += (_, payload) => client.TryHandleMessage(payload);
        var handler = new LocalJsonRpcHandler(threadHistoryService: new NativeThreadHistoryService(() => codexHome));
        var responseText = await handler.HandleAsync(
            JsonSerializer.Serialize(new
            {
                id = "turns",
                method = "thread/turns/list",
                @params = new { threadId = "thread-jsonl", limit = 5 },
            }),
            client,
            CancellationToken.None);

        using var response = JsonDocument.Parse(responseText!);
        var result = response.RootElement.GetProperty("result");
        Assert.True(result.GetProperty("remodexJsonlFallback").GetBoolean());
        var turn = Assert.Single(result.GetProperty("data").EnumerateArray());
        Assert.Equal("turn-jsonl", turn.GetProperty("id").GetString());
        Assert.Equal("completed", turn.GetProperty("status").GetString());
        var items = turn.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal("user_message", items[0].GetProperty("type").GetString());
        Assert.Equal("please fix this", items[0].GetProperty("text").GetString());
        Assert.Equal("message", items[1].GetProperty("type").GetString());
        Assert.Equal("assistant", items[1].GetProperty("role").GetString());
        Assert.Equal("fixed", items[1].GetProperty("text").GetString());
    }

    [Fact]
    public async Task LocalJsonRpcHandlerKeepsCodexThreadTurnsListWhenCodexReturnsData()
    {
        var codexHome = Path.Combine(_root, "codex-home-history-keep");
        Directory.CreateDirectory(Path.Combine(codexHome, "sessions"));
        var codex = new FakeCodexTransport
        {
            ResponseFactory = request =>
            {
                using var document = JsonDocument.Parse(request);
                var id = document.RootElement.GetProperty("id").GetString();
                return JsonSerializer.Serialize(new
                {
                    id,
                    result = new
                    {
                        data = new[]
                        {
                            new
                            {
                                id = "turn-app-server",
                                items = new[] { new { type = "message", role = "assistant", text = "from app server" } },
                            },
                        },
                    },
                });
            },
        };
        var client = new CodexRequestClient(codex);
        codex.MessageReceived += (_, payload) => client.TryHandleMessage(payload);
        var handler = new LocalJsonRpcHandler(threadHistoryService: new NativeThreadHistoryService(() => codexHome));
        var responseText = await handler.HandleAsync(
            JsonSerializer.Serialize(new
            {
                id = "turns",
                method = "thread/turns/list",
                @params = new { threadId = "thread-jsonl", limit = 5 },
            }),
            client,
            CancellationToken.None);

        using var response = JsonDocument.Parse(responseText!);
        var result = response.RootElement.GetProperty("result");
        Assert.False(result.TryGetProperty("remodexJsonlFallback", out _));
        var turn = Assert.Single(result.GetProperty("data").EnumerateArray());
        Assert.Equal("turn-app-server", turn.GetProperty("id").GetString());
    }

    [Fact]
    public async Task LocalJsonRpcHandlerMergesCurrentJsonlSessionIntoThreadList()
    {
        var codexHome = Path.Combine(_root, "codex-home-thread-list");
        var sessionDir = Path.Combine(codexHome, "sessions", "2026", "06", "15");
        Directory.CreateDirectory(sessionDir);
        var currentSessionPath = Path.Combine(sessionDir, "rollout-2026-06-15T20-00-00-thread-current.jsonl");
        await File.WriteAllTextAsync(currentSessionPath, string.Join('\n',
        [
            JsonSerializer.Serialize(new
            {
                timestamp = "2026-06-15T12:00:00Z",
                type = "session_meta",
                payload = new { id = "thread-current", cwd = @"D:\works\remodex" },
            }),
            JsonSerializer.Serialize(new
            {
                timestamp = "2026-06-15T12:00:01Z",
                type = "event_msg",
                payload = new { type = "user_message", message = "why is the current session missing" },
            }),
        ]));
        File.SetLastWriteTimeUtc(currentSessionPath, DateTime.UtcNow);

        var codex = new FakeCodexTransport
        {
            ResponseFactory = request =>
            {
                using var document = JsonDocument.Parse(request);
                var id = document.RootElement.GetProperty("id").GetString();
                return JsonSerializer.Serialize(new
                {
                    id,
                    result = new
                    {
                        data = new[]
                        {
                            new
                            {
                                id = "thread-old",
                                title = "Older indexed session",
                                cwd = @"D:\works\old",
                            },
                        },
                    },
                });
            },
        };
        var client = new CodexRequestClient(codex);
        codex.MessageReceived += (_, payload) => client.TryHandleMessage(payload);
        var handler = new LocalJsonRpcHandler(threadListService: new NativeThreadListService(() => codexHome));
        var responseText = await handler.HandleAsync(
            JsonSerializer.Serialize(new
            {
                id = "threads",
                method = "thread/list",
                @params = new { limit = 30 },
            }),
            client,
            CancellationToken.None);

        using var response = JsonDocument.Parse(responseText!);
        var result = response.RootElement.GetProperty("result");
        Assert.True(result.GetProperty("remodexJsonlFallback").GetBoolean());
        var threads = result.GetProperty("data").EnumerateArray().ToArray();
        Assert.Contains(threads, thread => thread.GetProperty("id").GetString() == "thread-old");
        var current = Assert.Single(threads, thread => thread.GetProperty("id").GetString() == "thread-current");
        Assert.Equal("why is the current session missing", current.GetProperty("title").GetString());
        Assert.Equal(@"D:\works\remodex", current.GetProperty("cwd").GetString());
        Assert.True(current.GetProperty("remodexJsonlFallback").GetBoolean());
        Assert.Contains(codex.SentMessages, message => message.Contains("\"method\":\"thread/list\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LocalJsonRpcHandlerDoesNotDuplicateJsonlThreadAlreadyReturnedByCodex()
    {
        var codexHome = Path.Combine(_root, "codex-home-thread-list-dedupe");
        var sessionDir = Path.Combine(codexHome, "sessions", "2026", "06", "15");
        Directory.CreateDirectory(sessionDir);
        await File.WriteAllTextAsync(Path.Combine(sessionDir, "rollout-2026-06-15T20-00-00-thread-old.jsonl"), JsonSerializer.Serialize(new
        {
            timestamp = "2026-06-15T12:00:00Z",
            type = "session_meta",
            payload = new { id = "thread-old", cwd = @"D:\works\old" },
        }));
        var codex = new FakeCodexTransport
        {
            ResponseFactory = request =>
            {
                using var document = JsonDocument.Parse(request);
                var id = document.RootElement.GetProperty("id").GetString();
                return JsonSerializer.Serialize(new
                {
                    id,
                    result = new { data = new[] { new { id = "thread-old", title = "Old" } } },
                });
            },
        };
        var client = new CodexRequestClient(codex);
        codex.MessageReceived += (_, payload) => client.TryHandleMessage(payload);
        var handler = new LocalJsonRpcHandler(threadListService: new NativeThreadListService(() => codexHome));

        var responseText = await handler.HandleAsync(
            JsonSerializer.Serialize(new { id = "threads", method = "thread/list" }),
            client,
            CancellationToken.None);

        using var response = JsonDocument.Parse(responseText!);
        var result = response.RootElement.GetProperty("result");
        var thread = Assert.Single(result.GetProperty("data").EnumerateArray());
        Assert.Equal("thread-old", thread.GetProperty("id").GetString());
        Assert.False(result.TryGetProperty("remodexJsonlFallback", out _));
    }

    [Fact]
    public async Task LocalJsonRpcHandlerRestoresCommandExecutionFromJsonlThreadTurnsFallback()
    {
        var codexHome = Path.Combine(_root, "codex-home-history-command");
        var sessionDir = Path.Combine(codexHome, "sessions", "2026", "06", "14");
        Directory.CreateDirectory(sessionDir);
        await File.WriteAllTextAsync(Path.Combine(sessionDir, "rollout-thread-command.jsonl"), string.Join('\n',
        [
            JsonSerializer.Serialize(new
            {
                timestamp = "2026-06-14T12:00:00Z",
                type = "session_meta",
                payload = new { id = "thread-command", cwd = @"D:\works\remodex" },
            }),
            JsonSerializer.Serialize(new
            {
                timestamp = "2026-06-14T12:00:01Z",
                type = "event_msg",
                payload = new { type = "task_started", turn_id = "turn-command" },
            }),
            JsonSerializer.Serialize(new
            {
                timestamp = "2026-06-14T12:00:02Z",
                type = "response_item",
                payload = new
                {
                    type = "function_call",
                    name = "exec_command",
                    call_id = "call-command",
                    arguments = JsonSerializer.Serialize(new
                    {
                        cmd = "git status --short --branch",
                        workdir = @"D:\works\remodex",
                    }),
                },
            }),
        ]));
        var codex = new FakeCodexTransport
        {
            ResponseFactory = request =>
            {
                using var document = JsonDocument.Parse(request);
                var id = document.RootElement.GetProperty("id").GetString();
                return JsonSerializer.Serialize(new { id, result = new { data = Array.Empty<object>() } });
            },
        };
        var client = new CodexRequestClient(codex);
        codex.MessageReceived += (_, payload) => client.TryHandleMessage(payload);
        var handler = new LocalJsonRpcHandler(threadHistoryService: new NativeThreadHistoryService(() => codexHome));
        var responseText = await handler.HandleAsync(
            JsonSerializer.Serialize(new
            {
                id = "turns",
                method = "thread/turns/list",
                @params = new { threadId = "thread-command", limit = 5 },
            }),
            client,
            CancellationToken.None);

        using var response = JsonDocument.Parse(responseText!);
        var turn = Assert.Single(response.RootElement.GetProperty("result").GetProperty("data").EnumerateArray());
        var item = Assert.Single(turn.GetProperty("items").EnumerateArray());
        Assert.Equal("commandExecution", item.GetProperty("type").GetString());
        Assert.Equal("call-command", item.GetProperty("id").GetString());
        Assert.Equal("git status --short --branch", item.GetProperty("command").GetString());
        Assert.Equal(@"D:\works\remodex", item.GetProperty("cwd").GetString());
        Assert.Equal("completed", item.GetProperty("status").GetString());
        Assert.Equal("exec_command", item.GetProperty("toolName").GetString());
    }

    [Fact]
    public async Task LocalJsonRpcHandlerRestoresToolOutputImageAndPatchHistoryFromJsonlThreadTurnsFallback()
    {
        var codexHome = Path.Combine(_root, "codex-home-history-rich-tools");
        var sessionDir = Path.Combine(codexHome, "sessions", "2026", "06", "14");
        Directory.CreateDirectory(sessionDir);
        var patch = string.Join('\n',
        [
            "*** Begin Patch",
            "*** Update File: D:\\works\\remodex\\story.txt",
            "@@",
            "-old",
            "+new",
            "*** End Patch",
        ]);
        await File.WriteAllTextAsync(Path.Combine(sessionDir, "rollout-thread-rich-tools.jsonl"), string.Join('\n',
        [
            JsonSerializer.Serialize(new
            {
                timestamp = "2026-06-14T12:00:00Z",
                type = "session_meta",
                payload = new { id = "thread-rich-tools", cwd = @"D:\works\remodex" },
            }),
            JsonSerializer.Serialize(new
            {
                timestamp = "2026-06-14T12:00:01Z",
                type = "event_msg",
                payload = new { type = "task_started", turn_id = "turn-rich-tools" },
            }),
            JsonSerializer.Serialize(new
            {
                timestamp = "2026-06-14T12:00:02Z",
                type = "response_item",
                payload = new
                {
                    type = "function_call",
                    name = "view_image",
                    call_id = "call-image",
                    arguments = JsonSerializer.Serialize(new { path = @"D:\works\remodex\artifacts\preview.png" }),
                },
            }),
            JsonSerializer.Serialize(new
            {
                timestamp = "2026-06-14T12:00:03Z",
                type = "response_item",
                payload = new
                {
                    type = "function_call_output",
                    call_id = "call-image",
                    output = JsonSerializer.Serialize(new { image = "data:image/png;base64,abc" }),
                },
            }),
            JsonSerializer.Serialize(new
            {
                timestamp = "2026-06-14T12:00:04Z",
                type = "response_item",
                payload = new
                {
                    type = "custom_tool_call",
                    name = "apply_patch",
                    call_id = "call-patch",
                    input = patch,
                },
            }),
            JsonSerializer.Serialize(new
            {
                timestamp = "2026-06-14T12:00:05Z",
                type = "response_item",
                payload = new
                {
                    type = "function_call",
                    name = "read_thread_terminal",
                    call_id = "call-terminal",
                },
            }),
            JsonSerializer.Serialize(new
            {
                timestamp = "2026-06-14T12:00:06Z",
                type = "response_item",
                payload = new
                {
                    type = "function_call_output",
                    call_id = "call-terminal",
                    output = "Read terminal output\nPS D:\\works\\remodex>",
                },
            }),
        ]));
        var codex = new FakeCodexTransport
        {
            ResponseFactory = request =>
            {
                using var document = JsonDocument.Parse(request);
                var id = document.RootElement.GetProperty("id").GetString();
                return JsonSerializer.Serialize(new { id, result = new { data = Array.Empty<object>() } });
            },
        };
        var client = new CodexRequestClient(codex);
        codex.MessageReceived += (_, payload) => client.TryHandleMessage(payload);
        var handler = new LocalJsonRpcHandler(threadHistoryService: new NativeThreadHistoryService(() => codexHome));
        var responseText = await handler.HandleAsync(
            JsonSerializer.Serialize(new
            {
                id = "turns",
                method = "thread/turns/list",
                @params = new { threadId = "thread-rich-tools", limit = 5 },
            }),
            client,
            CancellationToken.None);

        using var response = JsonDocument.Parse(responseText!);
        var items = Assert.Single(response.RootElement.GetProperty("result").GetProperty("data").EnumerateArray())
            .GetProperty("items")
            .EnumerateArray()
            .ToArray();
        var image = Assert.Single(items, static item => item.GetProperty("type").GetString() == "imageView");
        Assert.Equal("call-image-image-view", image.GetProperty("id").GetString());
        Assert.Equal(@"D:\works\remodex\artifacts\preview.png", image.GetProperty("path").GetString());

        var fileChange = Assert.Single(items, static item => item.GetProperty("type").GetString() == "fileChange");
        var change = Assert.Single(fileChange.GetProperty("changes").EnumerateArray());
        Assert.Equal("story.txt", change.GetProperty("path").GetString());
        Assert.Equal("update", change.GetProperty("kind").GetString());
        Assert.Equal(1, change.GetProperty("additions").GetInt32());
        Assert.Equal(1, change.GetProperty("deletions").GetInt32());
        Assert.Contains("+new", change.GetProperty("diff").GetString());

        Assert.Contains(items, static item =>
            item.GetProperty("type").GetString() == "tool_call" &&
            item.GetProperty("text").GetString() == "Read terminal output");
    }

    [Fact]
    public async Task LocalJsonRpcHandlerTranscribesVoiceThroughNativeBridge()
    {
        var oldUrl = Environment.GetEnvironmentVariable("REMODEX_CHATGPT_TRANSCRIPTIONS_URL");
        Environment.SetEnvironmentVariable("REMODEX_CHATGPT_TRANSCRIPTIONS_URL", "http://127.0.0.1/transcribe");
        try
        {
            var codex = new FakeCodexTransport
            {
                ResponseFactory = request =>
                {
                    using var document = JsonDocument.Parse(request);
                    var id = document.RootElement.GetProperty("id").GetString();
                    return JsonSerializer.Serialize(new
                    {
                        id,
                        result = new
                        {
                            authMethod = "chatgpt",
                            authToken = "voice-secret-token",
                        },
                    });
                },
            };
            var client = new CodexRequestClient(codex);
            codex.MessageReceived += (_, payload) => client.TryHandleMessage(payload);
            var httpHandler = new RecordingHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"text":"hello from native windows"}""", Encoding.UTF8, "application/json"),
            });
            var handler = new LocalJsonRpcHandler(voiceService: new NativeVoiceService(new HttpClient(httpHandler)));
            var responseText = await handler.HandleAsync(
                JsonSerializer.Serialize(new
                {
                    id = "voice-transcribe",
                    method = "voice/transcribe",
                    @params = new
                    {
                        mimeType = "audio/wav",
                        audioBase64 = Convert.ToBase64String(MakeTestWav()),
                        sampleRateHz = 24_000,
                        durationMs = 250,
                    },
                }),
                client,
                CancellationToken.None);

            using var response = JsonDocument.Parse(responseText!);
            Assert.Equal("hello from native windows", response.RootElement.GetProperty("result").GetProperty("text").GetString());
            Assert.Equal("Bearer voice-secret-token", httpHandler.Requests.Single().Headers.Authorization?.ToString());
            Assert.DoesNotContain("voice-secret-token", responseText, StringComparison.Ordinal);
            Assert.Contains(codex.SentMessages, message => message.Contains("\"method\":\"getAuthStatus\"", StringComparison.Ordinal));
        }
        finally
        {
            Environment.SetEnvironmentVariable("REMODEX_CHATGPT_TRANSCRIPTIONS_URL", oldUrl);
        }
    }

    [Fact]
    public async Task LocalJsonRpcHandlerRejectsInvalidVoiceAudioBeforeAuth()
    {
        var codex = new FakeCodexTransport();
        var client = new CodexRequestClient(codex);
        codex.MessageReceived += (_, payload) => client.TryHandleMessage(payload);
        var handler = new LocalJsonRpcHandler(voiceService: new NativeVoiceService(new HttpClient(new RecordingHttpMessageHandler(new HttpResponseMessage(HttpStatusCode.OK)))));
        var responseText = await handler.HandleAsync(
            JsonSerializer.Serialize(new
            {
                id = "voice-invalid",
                method = "voice/transcribe",
                @params = new
                {
                    mimeType = "audio/wav",
                    audioBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes("not wav")),
                    sampleRateHz = 24_000,
                    durationMs = 250,
                },
            }),
            client,
            CancellationToken.None);

        using var response = JsonDocument.Parse(responseText!);
        Assert.Equal("invalid_audio", response.RootElement.GetProperty("error").GetProperty("data").GetProperty("errorCode").GetString());
        Assert.Empty(codex.SentMessages);
    }

    [Fact]
    public async Task RuntimeHostRecordsRelayErrors()
    {
        var stateRoot = Path.Combine(_root, ".remodex");
        var store = new FileBridgeRuntimeStateStore(stateRoot);
        var relay = new FakeRelayClient([], connectError: new InvalidOperationException("relay offline"));
        var host = new NativeBridgeRuntimeHost(store, new FakeRelayClientFactory(relay));

        await host.RunAsync(
            new WindowsBridgeConfig(stateRoot, "ws://127.0.0.1:9000/relay", null, null, false),
            CreatePairingPayload(),
            CancellationToken.None);

        var status = store.LoadRuntimeStatus();
        Assert.Equal(WindowsBridgeConnectionState.Error, status?.State);
        Assert.Equal("relay offline", status?.LastError);
    }

    [Fact]
    public void RelaySessionUriAppendsEscapedSessionId()
    {
        var uri = NativeBridgeRuntimeHost.BuildRelaySessionUri(
            "ws://127.0.0.1:9000/relay/",
            "session/with space");

        Assert.Equal("ws://127.0.0.1:9000/relay/session%2Fwith%20space", uri.AbsoluteUri);
    }

    public void Dispose()
    {
        TryDeleteDirectory(_root);
    }

    private static void TryDeleteDirectory(string directory)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                if (Directory.Exists(directory))
                {
                    ClearAttributes(directory);
                    Directory.Delete(directory, recursive: true);
                }

                return;
            }
            catch (IOException) when (attempt < 4)
            {
                Thread.Sleep(100);
            }
            catch (UnauthorizedAccessException) when (attempt < 4)
            {
                Thread.Sleep(100);
            }
        }
    }

    private static void ClearAttributes(string directory)
    {
        foreach (var path in Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.AllDirectories))
        {
            try
            {
                File.SetAttributes(path, FileAttributes.Normal);
            }
            catch
            {
                // Best effort cleanup for temporary git repositories on Windows.
            }
        }

        try
        {
            File.SetAttributes(directory, FileAttributes.Normal);
        }
        catch
        {
        }
    }

    private static WindowsBridgePairingPayload CreatePairingPayload(
        string macDeviceId = "windows-device",
        string macIdentityPublicKey = "mac-public",
        long expiresAt = 1780000000000)
    {
        var payload = new Dictionary<string, object?>
        {
            ["v"] = 2,
            ["relay"] = "ws://127.0.0.1:9000/relay",
            ["sessionId"] = "live-session",
            ["expiresAt"] = expiresAt,
            ["displayName"] = "test",
            ["macDeviceId"] = macDeviceId,
            ["macIdentityPublicKey"] = macIdentityPublicKey,
        };
        return new WindowsBridgePairingPayload(
            "live-session",
            "remodex://pair?sessionId=live-session",
            DateTimeOffset.Parse("2026-06-14T12:00:00Z"),
            DateTimeOffset.Parse("2026-06-14T12:05:00Z"),
            "ABCDEFGHJK",
            payload);
    }

    private static async Task<JsonElement> ReadGitStatusForMissingRepo(LocalJsonRpcHandler handler)
    {
        var missing = Path.Combine(Path.GetTempPath(), $"remodex-missing-{Guid.NewGuid():N}");
        Directory.CreateDirectory(missing);
        try
        {
            var responseText = await handler.HandleAsync(
                JsonSerializer.Serialize(new
                {
                    id = "git-missing",
                    method = "git/status",
                    @params = new { cwd = missing },
                }),
                CancellationToken.None);
            using var document = JsonDocument.Parse(responseText!);
            return document.RootElement.GetProperty("result").Clone();
        }
        finally
        {
            Directory.Delete(missing, recursive: true);
        }
    }

    private static async Task<JsonElement> SendLocalRequestAsync(
        LocalJsonRpcHandler handler,
        string method,
        string cwd,
        Dictionary<string, object?>? extraParams = null)
    {
        var parameters = new Dictionary<string, object?>
        {
            ["cwd"] = cwd,
        };
        if (extraParams is not null)
        {
            foreach (var (key, value) in extraParams)
            {
                parameters[key] = value;
            }
        }

        var responseText = await handler.HandleAsync(
            JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["id"] = method,
                ["method"] = method,
                ["params"] = parameters,
            }),
            CancellationToken.None);
        using var document = JsonDocument.Parse(responseText!);
        if (document.RootElement.TryGetProperty("error", out var error))
        {
            throw new InvalidOperationException(error.GetProperty("message").GetString());
        }

        return document.RootElement.GetProperty("result").Clone();
    }

    private static bool IsNotModified(JsonElement result)
    {
        return result.TryGetProperty("notModified", out var notModified) &&
            notModified.ValueKind == JsonValueKind.True;
    }

    private static async Task<JsonElement> SendLocalRequestRawAsync(
        LocalJsonRpcHandler handler,
        string method,
        string cwd,
        Dictionary<string, object?>? extraParams = null)
    {
        var parameters = new Dictionary<string, object?>
        {
            ["cwd"] = cwd,
        };
        if (extraParams is not null)
        {
            foreach (var (key, value) in extraParams)
            {
                parameters[key] = value;
            }
        }

        var responseText = await handler.HandleAsync(
            JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["id"] = method,
                ["method"] = method,
                ["params"] = parameters,
            }),
            CancellationToken.None);
        using var document = JsonDocument.Parse(responseText!);
        return document.RootElement.Clone();
    }

    private static async Task RunProcessAsync(string workingDirectory, string fileName, params string[] args)
    {
        var startInfo = new System.Diagnostics.ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = System.Diagnostics.Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Could not start {fileName}.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"{fileName} {string.Join(' ', args)} failed: {await stderrTask}{await stdoutTask}");
        }
    }

    private static async Task<string> RunProcessCaptureAsync(string workingDirectory, string fileName, params string[] args)
    {
        var startInfo = new System.Diagnostics.ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = System.Diagnostics.Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Could not start {fileName}.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var stdout = await stdoutTask;
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"{fileName} {string.Join(' ', args)} failed: {await stderrTask}{stdout}");
        }

        return stdout;
    }

    private static async Task ConfigureGitIdentityAsync(string workingDirectory)
    {
        await RunProcessAsync(workingDirectory, "git", "config", "user.email", "tester@example.com");
        await RunProcessAsync(workingDirectory, "git", "config", "user.name", "Tester");
        await RunProcessAsync(workingDirectory, "git", "config", "core.autocrlf", "false");
    }

    private static byte[] MakeTestWav()
    {
        const int sampleRate = 24_000;
        const short channels = 1;
        const short bitsPerSample = 16;
        var samples = new short[sampleRate / 4];
        var dataSize = samples.Length * sizeof(short);
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + dataSize);
        writer.Write(Encoding.ASCII.GetBytes("WAVE"));
        writer.Write(Encoding.ASCII.GetBytes("fmt "));
        writer.Write(16);
        writer.Write((short)1);
        writer.Write(channels);
        writer.Write(sampleRate);
        writer.Write(sampleRate * channels * bitsPerSample / 8);
        writer.Write((short)(channels * bitsPerSample / 8));
        writer.Write(bitsPerSample);
        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write(dataSize);
        foreach (var sample in samples)
        {
            writer.Write(sample);
        }

        writer.Flush();
        return stream.ToArray();
    }

    private static byte[] MakePngHeader(int width, int height)
    {
        var bytes = new byte[24];
        var signature = new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a };
        Buffer.BlockCopy(signature, 0, bytes, 0, signature.Length);
        WriteUInt32BE(bytes, 16, width);
        WriteUInt32BE(bytes, 20, height);
        return bytes;
    }

    private static void WriteUInt32BE(byte[] bytes, int offset, int value)
    {
        bytes[offset] = (byte)((value >> 24) & 0xff);
        bytes[offset + 1] = (byte)((value >> 16) & 0xff);
        bytes[offset + 2] = (byte)((value >> 8) & 0xff);
        bytes[offset + 3] = (byte)(value & 0xff);
    }

    private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private sealed class FakeRelayClientFactory(IRelayClient client) : IRelayClientFactory
    {
        public IRelayClient CreateClient()
        {
            return client;
        }
    }

    private sealed class CountingRelayClientFactory(Func<IRelayClient> createClient) : IRelayClientFactory
    {
        private int _createCount;

        public int CreateCount => _createCount;

        public IRelayClient CreateClient()
        {
            Interlocked.Increment(ref _createCount);
            return createClient();
        }
    }

    private sealed class FailingRelayClient(Exception error) : IRelayClient
    {
        public Task ConnectAsync(Uri uri, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken)
        {
            throw error;
        }

        public Task<string?> ReceiveTextAsync(CancellationToken cancellationToken)
        {
            return Task.FromResult<string?>(null);
        }

        public Task SendTextAsync(string message, CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingLocalSystemService : ILocalSystemService
    {
        public List<Uri> OpenedUris { get; } = [];
        public int WakeDisplayCalls { get; private set; }
        public int KeepDisplayAwakeCalls { get; private set; }
        public int ClearKeepAwakeCalls { get; private set; }

        public void OpenPath(string path) { }

        public void OpenUri(Uri uri)
        {
            OpenedUris.Add(uri);
        }

        public void RevealFile(string path) { }

        public void WakeDisplay()
        {
            WakeDisplayCalls++;
        }

        public void KeepDisplayAwake()
        {
            KeepDisplayAwakeCalls++;
        }

        public void ClearKeepAwake()
        {
            ClearKeepAwakeCalls++;
        }
    }

    private sealed class FakeCodexTransportFactory(FakeCodexTransport transport) : ICodexTransportFactory
    {
        public ICodexTransport CreateTransport()
        {
            return transport;
        }
    }

    private sealed class FakeCodexTransport : ICodexTransport
    {
        public List<string> SentMessages { get; } = [];
        public string ResponseOnSend { get; set; } = "";
        public Func<string, string?>? ResponseFactory { get; set; }

        public event EventHandler<string>? MessageReceived;
        public event EventHandler<string>? TransportError
        {
            add => _transportError += value;
            remove => _transportError -= value;
        }

        private event EventHandler<string>? _transportError;

        public event EventHandler? Closed
        {
            add { }
            remove { }
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        public Task SendAsync(string message, CancellationToken cancellationToken)
        {
            SentMessages.Add(message);
            var response = ResponseFactory?.Invoke(message) ?? ResponseOnSend;
            if (!string.IsNullOrWhiteSpace(response))
            {
                MessageReceived?.Invoke(this, response);
            }

            return Task.CompletedTask;
        }

        public void EmitTransportError(string error)
        {
            _transportError?.Invoke(this, error);
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }

    private sealed class RecordingHttpMessageHandler(HttpResponseMessage response) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        public List<string> RequestBodies { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            RequestBodies.Add(request.Content?.ReadAsStringAsync(cancellationToken).GetAwaiter().GetResult() ?? "");
            return Task.FromResult(response);
        }
    }

    private sealed class FakeRelayClient(
        IReadOnlyList<string?> receiveMessages,
        Exception? connectError = null)
        : IRelayClient
    {
        private int _receiveIndex;

        public Uri? ConnectedUri { get; private set; }
        public Dictionary<string, string> Headers { get; } = [];
        public List<string> SentMessages { get; } = [];

        public Task ConnectAsync(Uri uri, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken)
        {
            if (connectError is not null)
            {
                throw connectError;
            }

            ConnectedUri = uri;
            foreach (var (name, value) in headers)
            {
                Headers[name] = value;
            }

            return Task.CompletedTask;
        }

        public Task<string?> ReceiveTextAsync(CancellationToken cancellationToken)
        {
            var message = _receiveIndex < receiveMessages.Count ? receiveMessages[_receiveIndex] : null;
            _receiveIndex += 1;
            return Task.FromResult(message);
        }

        public Task SendTextAsync(string message, CancellationToken cancellationToken)
        {
            SentMessages.Add(message);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }

    private sealed class SecureHandshakeRelayClient : IRelayClient
    {
        private readonly string _sessionId;
        private readonly WindowsBridgeDeviceIdentity _macIdentity;
        private readonly (string PrivateKey, string PublicKey) _phoneIdentity;
        private readonly (X25519PrivateKeyParameters PrivateParameter, string PublicKey) _phoneEphemeral;
        private readonly IReadOnlyList<string> _applicationRequests;
        private readonly bool _throwOnMacEncryptedEnvelope;
        private readonly Queue<string?> _receiveMessages = new();
        private byte[]? _phoneToMacKey;
        private byte[]? _macToPhoneKey;
        private int _keyEpoch;

        public SecureHandshakeRelayClient(
            string sessionId,
            WindowsBridgeDeviceIdentity macIdentity,
            (string PrivateKey, string PublicKey) phoneIdentity,
            string applicationRequest,
            bool throwOnMacEncryptedEnvelope = false)
            : this(sessionId, macIdentity, phoneIdentity, [applicationRequest], throwOnMacEncryptedEnvelope)
        {
        }

        public SecureHandshakeRelayClient(
            string sessionId,
            WindowsBridgeDeviceIdentity macIdentity,
            (string PrivateKey, string PublicKey) phoneIdentity,
            IReadOnlyList<string> applicationRequests,
            bool throwOnMacEncryptedEnvelope = false)
        {
            _sessionId = sessionId;
            _macIdentity = macIdentity;
            _phoneIdentity = phoneIdentity;
            _phoneEphemeral = CreateX25519KeyPair();
            _applicationRequests = applicationRequests;
            _throwOnMacEncryptedEnvelope = throwOnMacEncryptedEnvelope;
            _receiveMessages.Enqueue(JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["kind"] = "clientHello",
                ["protocolVersion"] = 1,
                ["sessionId"] = _sessionId,
                ["handshakeMode"] = "trusted_reconnect",
                ["phoneDeviceId"] = "phone-1",
                ["phoneIdentityPublicKey"] = _phoneIdentity.PublicKey,
                ["phoneEphemeralPublicKey"] = _phoneEphemeral.PublicKey,
                ["clientNonce"] = Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray()),
            }));
        }

        public Uri? ConnectedUri { get; private set; }

        public Dictionary<string, string> Headers { get; } = [];

        public List<string> SentMessages { get; } = [];

        public Task ConnectAsync(Uri uri, IReadOnlyDictionary<string, string> headers, CancellationToken cancellationToken)
        {
            ConnectedUri = uri;
            foreach (var (name, value) in headers)
            {
                Headers[name] = value;
            }

            return Task.CompletedTask;
        }

        public Task<string?> ReceiveTextAsync(CancellationToken cancellationToken)
        {
            if (_receiveMessages.Count == 0)
            {
                return Task.FromResult<string?>(null);
            }

            return Task.FromResult(_receiveMessages.Dequeue());
        }

        public Task SendTextAsync(string message, CancellationToken cancellationToken)
        {
            SentMessages.Add(message);
            using var document = JsonDocument.Parse(message);
            var root = document.RootElement;
            if (_throwOnMacEncryptedEnvelope &&
                root.TryGetProperty("kind", out var envelopeKind) &&
                envelopeKind.GetString() == "encryptedEnvelope" &&
                root.TryGetProperty("sender", out var sender) &&
                sender.GetString() == "mac")
            {
                throw new IOException("simulated relay disconnect");
            }

            if (root.TryGetProperty("kind", out var kindElement) && kindElement.GetString() == "serverHello")
            {
                EnqueueClientAuthAndApplicationRequest(root);
            }

            return Task.CompletedTask;
        }

        public JsonElement DecryptMacEnvelope(string message)
        {
            using var document = JsonDocument.Parse(message);
            var root = document.RootElement;
            var ciphertext = Convert.FromBase64String(root.GetProperty("ciphertext").GetString()!);
            var tag = Convert.FromBase64String(root.GetProperty("tag").GetString()!);
            var plaintext = new byte[ciphertext.Length];
            using var aes = new AesGcm(_macToPhoneKey!, tag.Length);
            aes.Decrypt(NonceForDirection("mac", root.GetProperty("counter").GetInt64()), ciphertext, tag, plaintext);
            return JsonDocument.Parse(Encoding.UTF8.GetString(plaintext)).RootElement.Clone();
        }

        public ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }

        private void EnqueueClientAuthAndApplicationRequest(JsonElement serverHello)
        {
            var clientNonce = Enumerable.Repeat((byte)7, 32).ToArray();
            _keyEpoch = serverHello.GetProperty("keyEpoch").GetInt32();
            var transcriptBytes = BuildTranscriptBytes(
                _sessionId,
                1,
                "trusted_reconnect",
                _keyEpoch,
                _macIdentity.DeviceId,
                "phone-1",
                _macIdentity.IdentityPublicKey,
                _phoneIdentity.PublicKey,
                serverHello.GetProperty("macEphemeralPublicKey").GetString()!,
                _phoneEphemeral.PublicKey,
                clientNonce,
                Convert.FromBase64String(serverHello.GetProperty("serverNonce").GetString()!),
                0);
            var clientAuthTranscript = Concat(transcriptBytes, EncodeLengthPrefixedUtf8("client-auth"));
            _receiveMessages.Enqueue(JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["kind"] = "clientAuth",
                ["sessionId"] = _sessionId,
                ["phoneDeviceId"] = "phone-1",
                ["keyEpoch"] = _keyEpoch,
                ["phoneSignature"] = SignEd25519(_phoneIdentity.PrivateKey, clientAuthTranscript),
            }));

            var sharedSecret = DeriveSharedSecret(_phoneEphemeral.PrivateParameter, serverHello.GetProperty("macEphemeralPublicKey").GetString()!);
            var salt = SHA256.HashData(transcriptBytes);
            var infoPrefix = $"remodex-e2ee-v1|{_sessionId}|{_macIdentity.DeviceId}|phone-1|{_keyEpoch}";
            _phoneToMacKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, sharedSecret, 32, salt, Encoding.UTF8.GetBytes($"{infoPrefix}|phoneToMac"));
            _macToPhoneKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, sharedSecret, 32, salt, Encoding.UTF8.GetBytes($"{infoPrefix}|macToPhone"));
            _receiveMessages.Enqueue(JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["kind"] = "resumeState",
                ["sessionId"] = _sessionId,
                ["keyEpoch"] = _keyEpoch,
                ["lastAppliedBridgeOutboundSeq"] = 0,
            }));
            for (var index = 0; index < _applicationRequests.Count; index++)
            {
                _receiveMessages.Enqueue(JsonSerializer.Serialize(EncryptEnvelope(
                    new Dictionary<string, object?> { ["payloadText"] = _applicationRequests[index] },
                    _phoneToMacKey,
                    "iphone",
                    index,
                    _sessionId,
                    _keyEpoch)));
            }

            _receiveMessages.Enqueue(null);
        }
    }

    private static (string PrivateKey, string PublicKey) CreateEd25519KeyPair()
    {
        var generator = new Ed25519KeyPairGenerator();
        generator.Init(new Ed25519KeyGenerationParameters(new SecureRandom()));
        var keyPair = generator.GenerateKeyPair();
        return (
            Convert.ToBase64String(((Ed25519PrivateKeyParameters)keyPair.Private).GetEncoded()),
            Convert.ToBase64String(((Ed25519PublicKeyParameters)keyPair.Public).GetEncoded()));
    }

    private static (X25519PrivateKeyParameters PrivateParameter, string PublicKey) CreateX25519KeyPair()
    {
        var generator = new X25519KeyPairGenerator();
        generator.Init(new X25519KeyGenerationParameters(new SecureRandom()));
        var keyPair = generator.GenerateKeyPair();
        return (
            (X25519PrivateKeyParameters)keyPair.Private,
            Convert.ToBase64String(((X25519PublicKeyParameters)keyPair.Public).GetEncoded()));
    }

    private static string SignEd25519(string privateKeyBase64, byte[] payload)
    {
        var signer = new Ed25519Signer();
        signer.Init(true, new Ed25519PrivateKeyParameters(Convert.FromBase64String(privateKeyBase64), 0));
        signer.BlockUpdate(payload, 0, payload.Length);
        return Convert.ToBase64String(signer.GenerateSignature());
    }

    private static byte[] DeriveSharedSecret(X25519PrivateKeyParameters privateKey, string peerPublicKeyBase64)
    {
        var agreement = new X25519Agreement();
        agreement.Init(privateKey);
        var sharedSecret = new byte[agreement.AgreementSize];
        agreement.CalculateAgreement(new X25519PublicKeyParameters(Convert.FromBase64String(peerPublicKeyBase64), 0), sharedSecret, 0);
        return sharedSecret;
    }

    private static IReadOnlyDictionary<string, object?> EncryptEnvelope(
        IReadOnlyDictionary<string, object?> payloadObject,
        byte[] key,
        string sender,
        long counter,
        string sessionId,
        int keyEpoch)
    {
        var plaintext = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payloadObject));
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(key, tag.Length);
        aes.Encrypt(NonceForDirection(sender, counter), plaintext, ciphertext, tag);
        return new Dictionary<string, object?>
        {
            ["kind"] = "encryptedEnvelope",
            ["v"] = 1,
            ["sessionId"] = sessionId,
            ["keyEpoch"] = keyEpoch,
            ["sender"] = sender,
            ["counter"] = counter,
            ["ciphertext"] = Convert.ToBase64String(ciphertext),
            ["tag"] = Convert.ToBase64String(tag),
        };
    }

    private static byte[] BuildTranscriptBytes(
        string sessionId,
        int protocolVersion,
        string handshakeMode,
        int keyEpoch,
        string macDeviceId,
        string phoneDeviceId,
        string macIdentityPublicKey,
        string phoneIdentityPublicKey,
        string macEphemeralPublicKey,
        string phoneEphemeralPublicKey,
        byte[] clientNonce,
        byte[] serverNonce,
        long expiresAtForTranscript)
    {
        return Concat(
            EncodeLengthPrefixedUtf8("remodex-e2ee-v1"),
            EncodeLengthPrefixedUtf8(sessionId),
            EncodeLengthPrefixedUtf8(protocolVersion.ToString()),
            EncodeLengthPrefixedUtf8(handshakeMode),
            EncodeLengthPrefixedUtf8(keyEpoch.ToString()),
            EncodeLengthPrefixedUtf8(macDeviceId),
            EncodeLengthPrefixedUtf8(phoneDeviceId),
            EncodeLengthPrefixedBuffer(Convert.FromBase64String(macIdentityPublicKey)),
            EncodeLengthPrefixedBuffer(Convert.FromBase64String(phoneIdentityPublicKey)),
            EncodeLengthPrefixedBuffer(Convert.FromBase64String(macEphemeralPublicKey)),
            EncodeLengthPrefixedBuffer(Convert.FromBase64String(phoneEphemeralPublicKey)),
            EncodeLengthPrefixedBuffer(clientNonce),
            EncodeLengthPrefixedBuffer(serverNonce),
            EncodeLengthPrefixedUtf8(expiresAtForTranscript.ToString()));
    }

    private static byte[] EncodeLengthPrefixedUtf8(string value)
    {
        return EncodeLengthPrefixedBuffer(Encoding.UTF8.GetBytes(value));
    }

    private static byte[] EncodeLengthPrefixedBuffer(byte[] buffer)
    {
        var result = new byte[buffer.Length + 4];
        BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(0, 4), (uint)buffer.Length);
        buffer.CopyTo(result.AsSpan(4));
        return result;
    }

    private static byte[] Concat(params byte[][] buffers)
    {
        var result = new byte[buffers.Sum(buffer => buffer.Length)];
        var offset = 0;
        foreach (var buffer in buffers)
        {
            buffer.CopyTo(result.AsSpan(offset));
            offset += buffer.Length;
        }

        return result;
    }

    private static byte[] NonceForDirection(string sender, long counter)
    {
        var nonce = new byte[12];
        nonce[0] = sender == "mac" ? (byte)1 : (byte)2;
        var value = counter;
        for (var index = 11; index >= 1; index -= 1)
        {
            nonce[index] = (byte)(value & 0xff);
            value >>= 8;
        }

        return nonce;
    }
}
