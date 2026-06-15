using RemodexWindows.Models;
using RemodexWindows.Services;
using RemodexWindows.Tests.Support;
using Xunit;

namespace RemodexWindows.Tests;

public sealed class WindowsCompanionServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"remodex-windows-companion-{Guid.NewGuid():N}");

    [Fact]
    public void PairingPayloadStoreReadsLocalPayloadWithoutRedactingUiPayload()
    {
        var stateRoot = Path.Combine(_root, ".remodex");
        Directory.CreateDirectory(stateRoot);
        File.WriteAllText(Path.Combine(stateRoot, "pairing-session.json"), """
        {
          "pairingCode": "ABC234WXYZ",
          "pairingPayload": {
            "v": 1,
            "sessionId": "live-session-for-local-ui",
            "macDeviceId": "device-a",
            "expiresAt": 1780000000000
          }
        }
        """);

        var display = new PairingPayloadStore(stateRoot).ReadLatest("terminal", "ready");

        Assert.Equal("Ready", display.State);
        Assert.Equal("ABC234WXYZ", display.PairingCode);
        Assert.Contains("live-session-for-local-ui", display.QrPayload);
        Assert.NotNull(display.QrPng);
        Assert.Equal("terminal", display.TerminalOutput);
        Assert.Equal("ready", display.Message);
    }

    [Fact]
    public void AppSettingsValidatorRejectsMissingRepoRoot()
    {
        var settings = AppSettings.CreateDefault() with
        {
            RepoRoot = Path.Combine(_root, "missing-repo"),
            StateDirectory = Path.Combine(_root, ".remodex"),
            SessionsDirectory = Path.Combine(_root, ".codex", "sessions"),
        };

        var result = new AppSettingsValidator().Validate(settings);

        Assert.False(result.IsValid);
        Assert.Equal("Repository root does not exist.", result.Message);
    }

    [Fact]
    public void AppSettingsValidatorAcceptsNativeWindowsSettingsWithoutNodeBridge()
    {
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(Path.Combine(_root, ".codex", "sessions"));
        var settings = AppSettings.CreateDefault() with
        {
            RepoRoot = _root,
            StateDirectory = Path.Combine(_root, ".remodex"),
            SessionsDirectory = Path.Combine(_root, ".codex", "sessions"),
        };

        var result = new AppSettingsValidator().Validate(settings);

        Assert.True(result.IsValid);
    }

    [Fact]
    public void AppSettingsStoreUsesExplicitEnvironmentSettingsPath()
    {
        var settingsPath = Path.Combine(_root, "custom-settings.json");
        var previous = Environment.GetEnvironmentVariable("REMODEX_WINDOWS_SETTINGS_PATH");
        try
        {
            Environment.SetEnvironmentVariable("REMODEX_WINDOWS_SETTINGS_PATH", settingsPath);
            var store = new AppSettingsStore();
            var settings = AppSettings.CreateDefault() with
            {
                StateDirectory = Path.Combine(_root, ".remodex-custom"),
                SessionsDirectory = Path.Combine(_root, ".codex", "sessions"),
                RelayUrl = "ws://127.0.0.1:9000/relay",
                PushServiceUrl = "http://127.0.0.1:9100/push",
                CodexEndpoint = "ws://127.0.0.1:8080",
                Theme = "Dark",
                KeepAwakeEnabled = true,
            };

            store.Save(settings);

            Assert.True(File.Exists(settingsPath));
            Assert.Equal(settings.StateDirectory, store.Load().StateDirectory);
            Assert.Equal(settings.SessionsDirectory, store.Load().SessionsDirectory);
            Assert.Equal(settings.RelayUrl, store.Load().RelayUrl);
            Assert.Equal(settings.PushServiceUrl, store.Load().PushServiceUrl);
            Assert.Equal(settings.CodexEndpoint, store.Load().CodexEndpoint);
            Assert.Equal("Dark", store.Load().Theme);
            Assert.True(store.Load().KeepAwakeEnabled);
            Assert.True(store.Load().AutoRefreshEnabled);
            Assert.Equal(AppSettings.DefaultAutoRefreshIntervalSeconds, store.Load().AutoRefreshIntervalSeconds);
            var savedJson = File.ReadAllText(settingsPath);
            Assert.DoesNotContain("BridgeScriptPath", savedJson);
            Assert.DoesNotContain("BridgeWorkingDirectory", savedJson);
        }
        finally
        {
            Environment.SetEnvironmentVariable("REMODEX_WINDOWS_SETTINGS_PATH", previous);
        }
    }

    [Fact]
    public void AppSettingsStoreNormalizesRefreshSettingsFromOlderOrInvalidJson()
    {
        Directory.CreateDirectory(_root);
        var settingsPath = Path.Combine(_root, "legacy-settings.json");
        File.WriteAllText(settingsPath, $$"""
        {
          "RepoRoot": "{{_root.Replace("\\", "\\\\")}}",
          "StateDirectory": "{{Path.Combine(_root, ".remodex").Replace("\\", "\\\\")}}",
          "SessionsDirectory": "{{Path.Combine(_root, ".codex", "sessions").Replace("\\", "\\\\")}}",
          "RelayUrl": "",
          "PushServiceUrl": "",
          "CodexEndpoint": "",
          "Theme": "Default",
          "StartBridgeInForeground": true,
          "KeepAwakeEnabled": false
        }
        """);

        var legacy = new AppSettingsStore(settingsPath).Load();

        Assert.True(legacy.AutoRefreshEnabled);
        Assert.Equal(AppSettings.DefaultAutoRefreshIntervalSeconds, legacy.AutoRefreshIntervalSeconds);

        var store = new AppSettingsStore(settingsPath);
        store.Save(legacy with { AutoRefreshEnabled = true, AutoRefreshIntervalSeconds = 1 });

        var normalized = store.Load();
        Assert.True(normalized.AutoRefreshEnabled);
        Assert.Equal(AppSettings.MinAutoRefreshIntervalSeconds, normalized.AutoRefreshIntervalSeconds);
    }

    [Fact]
    public async Task NativeBridgeControlServiceStartsBridgeWithKeepAwakeSetting()
    {
        Directory.CreateDirectory(_root);
        var settingsPath = Path.Combine(_root, "settings.json");
        var stateStore = new InMemoryBridgeRuntimeStateStore();
        var controller = new InMemoryWindowsBridgeService(new InMemoryTaskSchedulerGateway(), stateStore);
        var settings = AppSettings.CreateDefault() with
        {
            RepoRoot = _root,
            StateDirectory = Path.Combine(_root, ".remodex"),
            SessionsDirectory = Path.Combine(_root, ".codex", "sessions"),
            RelayUrl = "ws://127.0.0.1:9000/relay",
            KeepAwakeEnabled = true,
        };
        new AppSettingsStore(settingsPath).Save(settings);
        var service = new NativeBridgeControlService(
            settingsStore: new AppSettingsStore(settingsPath),
            bridgeController: controller);

        await service.StartBridgeAsync();

        Assert.True(stateStore.Config?.KeepAwakeEnabled);
    }

    [Fact]
    public async Task SavingSettingsRestartsRunningNativeBridgeWithNewConfig()
    {
        Directory.CreateDirectory(_root);
        var settingsPath = Path.Combine(_root, "restart-settings.json");
        var oldScheduler = new InMemoryTaskSchedulerGateway { Running = true };
        var oldStateStore = new InMemoryBridgeRuntimeStateStore
        {
            Config = new RemodexWindows.BridgeRuntime.WindowsBridgeConfig(
                Path.Combine(_root, "old-state"),
                "ws://127.0.0.1:9000/relay",
                null,
                null,
                false),
            RuntimeStatus = new RemodexWindows.BridgeRuntime.WindowsBridgeRuntimeStatus(
                RemodexWindows.BridgeRuntime.WindowsBridgeConnectionState.Running),
        };
        var newScheduler = new InMemoryTaskSchedulerGateway();
        var newStateStore = new InMemoryBridgeRuntimeStateStore();
        var oldSettings = AppSettings.CreateDefault() with
        {
            RepoRoot = _root,
            StateDirectory = Path.Combine(_root, "old-state"),
            SessionsDirectory = Path.Combine(_root, "old-sessions"),
            RelayUrl = "ws://127.0.0.1:9000/relay",
        };
        var newSettings = oldSettings with
        {
            StateDirectory = Path.Combine(_root, "new-state"),
            SessionsDirectory = Path.Combine(_root, "new-sessions"),
            RelayUrl = "ws://203.195.182.219:9000/relay",
            KeepAwakeEnabled = true,
        };
        new AppSettingsStore(settingsPath).Save(oldSettings);
        var service = new NativeBridgeControlService(
            settingsStore: new AppSettingsStore(settingsPath),
            bridgeController: new InMemoryWindowsBridgeService(oldScheduler, oldStateStore),
            controllerFactory: _ => new InMemoryWindowsBridgeService(newScheduler, newStateStore));

        await service.SaveSettingsAsync(newSettings);

        Assert.Contains("stop:Remodex Bridge", oldScheduler.Calls);
        Assert.Equal(["register-or-update", "start:Remodex Bridge"], newScheduler.Calls);
        Assert.Equal(newSettings.StateDirectory, newStateStore.Config?.StateDirectory);
        Assert.Equal(newSettings.RelayUrl, newStateStore.Config?.RelayUrl);
        Assert.True(newStateStore.Config?.KeepAwakeEnabled);
        Assert.Equal(newSettings.RelayUrl, service.LoadSettings().RelayUrl);
    }

    [Fact]
    public async Task SavingSettingsDoesNotStartBridgeWhenItWasStopped()
    {
        Directory.CreateDirectory(_root);
        var settingsPath = Path.Combine(_root, "stopped-settings.json");
        var oldScheduler = new InMemoryTaskSchedulerGateway { Running = false };
        var oldStateStore = new InMemoryBridgeRuntimeStateStore
        {
            Config = new RemodexWindows.BridgeRuntime.WindowsBridgeConfig(
                Path.Combine(_root, "state"),
                "",
                null,
                null,
                false),
        };
        var newScheduler = new InMemoryTaskSchedulerGateway();
        var newStateStore = new InMemoryBridgeRuntimeStateStore();
        var settings = AppSettings.CreateDefault() with
        {
            RepoRoot = _root,
            StateDirectory = Path.Combine(_root, "state"),
            SessionsDirectory = Path.Combine(_root, "sessions"),
        };
        new AppSettingsStore(settingsPath).Save(settings);
        var service = new NativeBridgeControlService(
            settingsStore: new AppSettingsStore(settingsPath),
            bridgeController: new InMemoryWindowsBridgeService(oldScheduler, oldStateStore),
            controllerFactory: _ => new InMemoryWindowsBridgeService(newScheduler, newStateStore));

        await service.SaveSettingsAsync(settings with { RelayUrl = "ws://127.0.0.1:9000/relay" });

        Assert.Empty(newScheduler.Calls);
        Assert.Null(newStateStore.Config);
    }

    [Fact]
    public async Task NativeBridgeControlServiceReportsWindowsVersionInStatusAndDiagnostics()
    {
        Directory.CreateDirectory(_root);
        var settingsPath = Path.Combine(_root, "version-settings.json");
        var stateStore = new InMemoryBridgeRuntimeStateStore
        {
            RuntimeStatus = new RemodexWindows.BridgeRuntime.WindowsBridgeRuntimeStatus(RemodexWindows.BridgeRuntime.WindowsBridgeConnectionState.Running),
            Config = new RemodexWindows.BridgeRuntime.WindowsBridgeConfig(
                Path.Combine(_root, ".remodex"),
                "ws://127.0.0.1:9000/relay",
                null,
                null,
                false),
        };
        new AppSettingsStore(settingsPath).Save(AppSettings.CreateDefault() with
        {
            RepoRoot = _root,
            StateDirectory = Path.Combine(_root, ".remodex"),
            SessionsDirectory = Path.Combine(_root, ".codex", "sessions"),
        });
        var service = new NativeBridgeControlService(
            settingsStore: new AppSettingsStore(settingsPath),
            bridgeController: new InMemoryWindowsBridgeService(new InMemoryTaskSchedulerGateway(), stateStore));

        var status = await service.GetStatusAsync();
        var diagnostics = await service.GetDiagnosticsAsync();

        Assert.False(string.IsNullOrWhiteSpace(status.CurrentVersion));
        Assert.Contains(diagnostics, diagnostic =>
            diagnostic.Name == "Remodex Windows" &&
            diagnostic.State == status.CurrentVersion);
    }

    [Fact]
    public async Task NativeBridgeControlServiceTestsRelayWithCurrentSettings()
    {
        Directory.CreateDirectory(_root);
        var settingsPath = Path.Combine(_root, "relay-test-settings.json");
        var relayProbe = new RecordingRelayConnectivityProbe(new RelayProbeResult(
            Ok: true,
            Message: "Relay responded.",
            RelayUrl: "ws://127.0.0.1:9000/relay",
            CheckedAt: DateTimeOffset.Parse("2026-06-14T12:00:00Z")));
        var settings = AppSettings.CreateDefault() with
        {
            RepoRoot = _root,
            StateDirectory = Path.Combine(_root, ".remodex"),
            SessionsDirectory = Path.Combine(_root, ".codex", "sessions"),
            RelayUrl = "ws://127.0.0.1:9000/relay",
        };
        new AppSettingsStore(settingsPath).Save(settings);
        var service = new NativeBridgeControlService(
            settingsStore: new AppSettingsStore(settingsPath),
            bridgeController: new InMemoryWindowsBridgeService(new InMemoryTaskSchedulerGateway(), new InMemoryBridgeRuntimeStateStore()),
            relayProbe: relayProbe);

        var result = await service.TestRelayAsync(settings);

        Assert.True(result.Ok);
        Assert.Equal("ws://127.0.0.1:9000/relay", relayProbe.TestedRelayUrl);
        Assert.Equal("Relay responded.", result.Message);
    }

    [Fact]
    public async Task NativeBridgeControlServiceRunDiagnosticsAddsRelayConnectivityResult()
    {
        Directory.CreateDirectory(_root);
        var settingsPath = Path.Combine(_root, "relay-diagnostics-settings.json");
        var relayProbe = new RecordingRelayConnectivityProbe(new RelayProbeResult(
            Ok: true,
            Message: "Relay responded.",
            RelayUrl: "ws://127.0.0.1:9000/relay",
            CheckedAt: DateTimeOffset.Parse("2026-06-14T12:00:00Z")));
        var settings = AppSettings.CreateDefault() with
        {
            RepoRoot = _root,
            StateDirectory = Path.Combine(_root, ".remodex"),
            SessionsDirectory = Path.Combine(_root, ".codex", "sessions"),
            RelayUrl = "ws://127.0.0.1:9000/relay",
        };
        new AppSettingsStore(settingsPath).Save(settings);
        var service = new NativeBridgeControlService(
            settingsStore: new AppSettingsStore(settingsPath),
            bridgeController: new InMemoryWindowsBridgeService(new InMemoryTaskSchedulerGateway(), new InMemoryBridgeRuntimeStateStore()),
            relayProbe: relayProbe);

        var diagnostics = await service.RunDiagnosticsAsync(settings);

        Assert.Equal("ws://127.0.0.1:9000/relay", relayProbe.TestedRelayUrl);
        Assert.Contains(diagnostics, diagnostic =>
            diagnostic.Name == "Relay connectivity" &&
            diagnostic.State == "Reachable" &&
            diagnostic.Detail == "Relay responded.");
    }

    [Fact]
    public async Task NativeBridgeControlServiceRunDiagnosticsReportsMissingRelayWithoutProbe()
    {
        var previousRelay = Environment.GetEnvironmentVariable("REMODEX_RELAY");
        Directory.CreateDirectory(_root);
        try
        {
            Environment.SetEnvironmentVariable("REMODEX_RELAY", null);
            var settingsPath = Path.Combine(_root, "missing-relay-diagnostics-settings.json");
            var relayProbe = new RecordingRelayConnectivityProbe(new RelayProbeResult(
                Ok: false,
                Message: "Should not be called.",
                RelayUrl: "",
                CheckedAt: DateTimeOffset.Parse("2026-06-14T12:00:00Z")));
            var settings = AppSettings.CreateDefault() with
            {
                RepoRoot = _root,
                StateDirectory = Path.Combine(_root, ".remodex"),
                SessionsDirectory = Path.Combine(_root, ".codex", "sessions"),
                RelayUrl = "",
            };
            new AppSettingsStore(settingsPath).Save(settings);
            var service = new NativeBridgeControlService(
                settingsStore: new AppSettingsStore(settingsPath),
                bridgeController: new InMemoryWindowsBridgeService(new InMemoryTaskSchedulerGateway(), new InMemoryBridgeRuntimeStateStore()),
                relayProbe: relayProbe);

            var diagnostics = await service.RunDiagnosticsAsync(settings);

            Assert.Null(relayProbe.TestedRelayUrl);
            Assert.Contains(diagnostics, diagnostic =>
                diagnostic.Name == "Relay connectivity" &&
                diagnostic.State == "Not configured");
        }
        finally
        {
            Environment.SetEnvironmentVariable("REMODEX_RELAY", previousRelay);
        }
    }

    [Fact]
    public void AppSettingsValidatorValidatesRelayAndPushUrls()
    {
        Directory.CreateDirectory(_root);
        var settings = AppSettings.CreateDefault() with
        {
            RepoRoot = _root,
            StateDirectory = Path.Combine(_root, ".remodex"),
            SessionsDirectory = Path.Combine(_root, ".codex", "sessions"),
        };

        Assert.True(new AppSettingsValidator().Validate(settings with
        {
            RelayUrl = "wss://relay.local/relay",
            PushServiceUrl = "https://relay.local/push",
            CodexEndpoint = "wss://codex.local/app-server",
        }).IsValid);
        Assert.Equal(
            "Relay URL must start with ws:// or wss://.",
            new AppSettingsValidator().Validate(settings with { RelayUrl = "https://relay.local/relay" }).Message);
        Assert.Equal(
            "Push service URL must start with http:// or https://.",
            new AppSettingsValidator().Validate(settings with { PushServiceUrl = "ws://relay.local/push" }).Message);
        Assert.Equal(
            "Codex endpoint must start with ws:// or wss://.",
            new AppSettingsValidator().Validate(settings with { CodexEndpoint = "http://127.0.0.1:8080" }).Message);
    }

    [Fact]
    public void LocalDiagnosticLogStoreReadsUtf8Logs()
    {
        var logRoot = Path.Combine(_root, ".remodex", "logs");
        Directory.CreateDirectory(logRoot);
        File.WriteAllText(Path.Combine(logRoot, "bridge.stdout.log"), "桥接服务已启动");

        var diagnostic = Assert.Single(new LocalDiagnosticLogStore(Path.Combine(_root, ".remodex")).ReadLogDiagnostics());

        Assert.Equal("bridge.stdout.log", diagnostic.Name);
        Assert.Contains("桥接服务已启动", diagnostic.Detail);
    }

    [Fact]
    public void PairingPayloadStoreReadsUtf8PairingCode()
    {
        var stateRoot = Path.Combine(_root, ".remodex");
        Directory.CreateDirectory(stateRoot);
        File.WriteAllText(Path.Combine(stateRoot, "pairing-session.json"), """
        {
          "pairingCode": "配对-123",
          "pairingPayload": {
            "v": 1,
            "sessionId": "live-session-for-local-ui",
            "label": "本机 Remodex"
          }
        }
        """);

        var display = new PairingPayloadStore(stateRoot).ReadLatest();

        Assert.Equal("配对-123", display.PairingCode);
        using var payload = System.Text.Json.JsonDocument.Parse(display.QrPayload);
        Assert.Equal("本机 Remodex", payload.RootElement.GetProperty("label").GetString());
    }

    [Fact]
    public void TrustedDeviceStoreReadsSafeDeviceSummaryWithoutSecrets()
    {
        var stateRoot = Path.Combine(_root, ".remodex");
        Directory.CreateDirectory(stateRoot);
        File.WriteAllText(Path.Combine(stateRoot, "windows-device-identity.json"), """
        {
          "DeviceId": "windows-device",
          "IdentityPublicKey": "windows-public-key",
          "IdentityPrivateKey": "windows-private-key",
          "TrustedPhones": {
            "phone-device-long-1234567890": "phone-public-key-secret"
          }
        }
        """);

        var summary = new TrustedDeviceStore(stateRoot).ReadSummary();
        var combinedText = string.Join(" ", [summary.State, summary.Detail, .. summary.DeviceLabels]);

        Assert.Equal(1, summary.DeviceCount);
        Assert.Equal("1 trusted device", summary.State);
        Assert.Contains("phone-de...7890", summary.DeviceLabels);
        Assert.DoesNotContain("phone-public-key-secret", combinedText);
        Assert.DoesNotContain("windows-private-key", combinedText);
        Assert.DoesNotContain("sessionId", combinedText);
    }

    [Fact]
    public void CodexRuntimeInspectorReportsConfiguredEndpointWithoutPathProbe()
    {
        var settings = AppSettings.CreateDefault() with
        {
            CodexEndpoint = "ws://127.0.0.1:8080/app-server",
        };
        var inspector = new CodexRuntimeInspector(
            pathProvider: () => "",
            fileExists: _ => throw new InvalidOperationException("PATH should not be probed when endpoint is configured."));

        var summary = inspector.Inspect(settings);

        Assert.Equal("Configured endpoint", summary.State);
        Assert.Equal("ws://127.0.0.1:8080/app-server", summary.Source);
    }

    [Fact]
    public void CodexRuntimeInspectorReportsLaunchableCommandAfterProbe()
    {
        var codexDirectory = Path.Combine(_root, "bin");
        var codexPath = Path.Combine(codexDirectory, OperatingSystem.IsWindows() ? "codex.cmd" : "codex");
        var inspector = new CodexRuntimeInspector(
            pathProvider: () => codexDirectory,
            fileExists: path => string.Equals(path, codexPath, StringComparison.OrdinalIgnoreCase),
            enumerateDirectories: _ => [],
            enumerateFiles: (_, _) => [],
            probeCommand: command => command.Command == codexPath
                ? RemodexWindows.BridgeRuntime.CodexCommandProbeResult.Success()
                : RemodexWindows.BridgeRuntime.CodexCommandProbeResult.Unavailable("unexpected command"));

        var summary = inspector.Inspect(AppSettings.CreateDefault() with { CodexEndpoint = "" });

        Assert.Equal("Launchable", summary.State);
        Assert.Equal($"{codexPath} app-server", summary.Source);
        Assert.DoesNotContain("node", summary.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CodexRuntimeInspectorRejectsPathCommandWhenProbeFails()
    {
        var codexDirectory = Path.Combine(_root, "bin");
        var codexPath = Path.Combine(codexDirectory, OperatingSystem.IsWindows() ? "codex.cmd" : "codex");
        var inspector = new CodexRuntimeInspector(
            pathProvider: () => codexDirectory,
            fileExists: path => string.Equals(path, codexPath, StringComparison.OrdinalIgnoreCase),
            enumerateDirectories: _ => [],
            enumerateFiles: (_, _) => [],
            probeCommand: _ => RemodexWindows.BridgeRuntime.CodexCommandProbeResult.Unavailable("Access is denied."));

        var summary = inspector.Inspect(AppSettings.CreateDefault() with { CodexEndpoint = "" });

        Assert.Equal("Unavailable", summary.State);
        Assert.Contains("Access is denied", summary.Detail);
        Assert.Contains("configure a Codex app-server endpoint", summary.ActionHint);
    }

    [Fact]
    public void CodexRuntimeInspectorReportsMissingRuntime()
    {
        var inspector = new CodexRuntimeInspector(
            pathProvider: () => "",
            fileExists: _ => false,
            enumerateDirectories: _ => [],
            enumerateFiles: (_, _) => []);

        var summary = inspector.Inspect(AppSettings.CreateDefault() with { CodexEndpoint = "" });

        Assert.Equal("Unavailable", summary.State);
        Assert.Contains("configure a Codex app-server endpoint", summary.ActionHint);
    }

    [Fact]
    public void DiagnosticBundleBuilderRedactsLivePairingIdentifiers()
    {
        var bundle = DiagnosticBundleBuilder.Build(
            new BridgeStatus(
                ConnectionStatus: "connected",
                PairingState: "ready",
                CodexRuntimeState: "connected",
                LastError: "connected /relay/live-session-123456789 sessionId: live-session-123456789",
                RelayConfigured: true,
                PushServiceConfigured: false,
                CurrentVersion: "dev",
                LastUpdatedAt: DateTimeOffset.Parse("2026-06-15T00:00:00Z")),
            AppSettings.CreateDefault() with
            {
                RelayUrl = "ws://relay.local/relay/live-session-123456789",
                CodexEndpoint = "",
            },
            new PairingDisplay(
                State: "Ready",
                PairingCode: "ABC123SECRET",
                QrPayload: """{"sessionId":"live-session-123456789"}""",
                QrPng: null,
                ExpiresAt: DateTimeOffset.Parse("2026-06-15T01:00:00Z"),
                TerminalOutput: "",
                Message: "ready"),
            new TrustedDeviceSummary(
                State: "1 trusted device",
                DeviceCount: 1,
                DeviceLabels: ["phone-de...7890"],
                Detail: "trusted"),
            new CodexRuntimeSummary(
                State: "Found on PATH",
                Source: @"C:\Tools\codex.cmd",
                Detail: "Remodex can launch `codex app-server` from PATH when the bridge starts.",
                ActionHint: "Start or restart the bridge."),
            [
                new DiagnosticEntry(
                    "relay.log",
                    "Available",
                    "connected /relay/live-session-123456789 sessionId: live-session-123456789")
            ]);

        Assert.Contains("Remodex Windows diagnostic bundle", bundle);
        Assert.Contains("Relay configured: True", bundle);
        Assert.Contains("Pairing code available: True", bundle);
        Assert.Contains("Codex runtime", bundle);
        Assert.DoesNotContain("ABC123SECRET", bundle);
        Assert.DoesNotContain("QrPayload", bundle);
        Assert.DoesNotContain("live-session-123456789", bundle);
        Assert.Contains("/relay/[session]", bundle);
        Assert.Contains("sessionId: [redacted]", bundle);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class RecordingRelayConnectivityProbe(RelayProbeResult result) : IRelayConnectivityProbe
    {
        public string? TestedRelayUrl { get; private set; }

        public Task<RelayProbeResult> TestAsync(string relayUrl, CancellationToken cancellationToken = default)
        {
            TestedRelayUrl = relayUrl;
            return Task.FromResult(result);
        }
    }

}
