using System.Text.Json;
using RemodexWindows.BridgeRuntime;
using RemodexWindows.Tests.Contracts;
using RemodexWindows.Tests.Support;
using Xunit;

namespace RemodexWindows.Tests;

public sealed class WindowsBridgeServiceContractTests
{
    [Fact]
    public async Task ConfigureAndStartRegistersUserScopedRunServiceTask()
    {
        var scheduler = new InMemoryTaskSchedulerGateway();
        var stateStore = new InMemoryBridgeRuntimeStateStore();
        var service = new InMemoryWindowsBridgeService(scheduler, stateStore);

        await service.ConfigureAndStartAsync(new WindowsBridgeConfig(
            StateDirectory: @"C:\Users\tester\.remodex",
            RelayUrl: "ws://127.0.0.1:9000/relay",
            PushServiceUrl: null,
            CodexEndpoint: null,
            KeepAwakeEnabled: false));

        Assert.Equal(["register-or-update", "start:Remodex Bridge"], scheduler.Calls);
        Assert.NotNull(scheduler.Definition);
        Assert.Equal(["run-service"], scheduler.Definition.Arguments);
        Assert.True(scheduler.Definition.RunOnlyWhenUserIsLoggedOn);
        Assert.Equal(@"C:\Users\tester\.remodex", scheduler.Definition.Environment["REMODEX_DEVICE_STATE_DIR"]);
        Assert.Equal("ws://127.0.0.1:9000/relay", scheduler.Definition.Environment["REMODEX_RELAY"]);
        Assert.Equal(WindowsBridgeConnectionState.Running, stateStore.RuntimeStatus?.State);
    }

    [Fact]
    public async Task StopClearsTransientRuntimeStateButPreservesDurableConfig()
    {
        var scheduler = new InMemoryTaskSchedulerGateway { Running = true };
        var stateStore = new InMemoryBridgeRuntimeStateStore
        {
            Config = new WindowsBridgeConfig(@"C:\Users\tester\.remodex", "ws://127.0.0.1:9000/relay", null, null, false),
            RuntimeStatus = new WindowsBridgeRuntimeStatus(WindowsBridgeConnectionState.Connected, ProcessId: 4242),
            PairingPayload = CreatePairingPayload(),
        };
        var service = new InMemoryWindowsBridgeService(scheduler, stateStore);

        await service.StopAsync();

        Assert.Equal(["stop:Remodex Bridge"], scheduler.Calls);
        Assert.False(scheduler.Running);
        Assert.NotNull(stateStore.Config);
        Assert.Null(stateStore.RuntimeStatus);
        Assert.Null(stateStore.PairingPayload);
    }

    [Fact]
    public async Task ResetPairingStopsServiceBeforeRevokingTrust()
    {
        var scheduler = new InMemoryTaskSchedulerGateway { Running = true };
        var stateStore = new InMemoryBridgeRuntimeStateStore
        {
            PairingPayload = CreatePairingPayload(),
        };
        var service = new InMemoryWindowsBridgeService(scheduler, stateStore);

        await service.ResetPairingAsync();

        Assert.Equal(["stop:Remodex Bridge"], scheduler.Calls);
        Assert.False(scheduler.Running);
        Assert.True(stateStore.TrustRevoked);
        Assert.Null(stateStore.PairingPayload);
    }

    [Fact]
    public async Task StatusCombinesSchedulerAndRuntimeState()
    {
        var scheduler = new InMemoryTaskSchedulerGateway
        {
            Installed = true,
            Running = true,
        };
        var stateStore = new InMemoryBridgeRuntimeStateStore
        {
            Config = new WindowsBridgeConfig(@"C:\Users\tester\.remodex", "ws://127.0.0.1:9000/relay", "http://127.0.0.1:9100/push", null, true),
            RuntimeStatus = new WindowsBridgeRuntimeStatus(WindowsBridgeConnectionState.Connected, ProcessId: 4242, SessionId: "live-session"),
            PairingPayload = CreatePairingPayload(),
        };
        var service = new InMemoryWindowsBridgeService(scheduler, stateStore);

        var status = await service.GetStatusAsync();

        Assert.True(status.RuntimeRunning);
        Assert.Equal(4242, status.RuntimeStatus?.ProcessId);
        Assert.Equal("live-session", status.RuntimeStatus?.SessionId);
        Assert.Equal("ws://127.0.0.1:9000/relay", status.Config?.RelayUrl);
    }

    [Fact]
    public async Task SafeStatusOutputRedactsRelayUrlsAndPairingIdentifiers()
    {
        var scheduler = new InMemoryTaskSchedulerGateway
        {
            Installed = true,
            Running = true,
        };
        var stateStore = new InMemoryBridgeRuntimeStateStore
        {
            Config = new WindowsBridgeConfig(@"C:\Users\tester\.remodex", "ws://127.0.0.1:9000/relay", "http://127.0.0.1:9100/push", null, true),
            RuntimeStatus = new WindowsBridgeRuntimeStatus(WindowsBridgeConnectionState.Connected, ProcessId: 4242, SessionId: "live-session"),
            PairingPayload = CreatePairingPayload(),
        };
        var service = new InMemoryWindowsBridgeService(scheduler, stateStore);

        var safeOutput = (await service.GetStatusAsync()).ToSafeOutput();
        var serialized = JsonSerializer.Serialize(safeOutput);

        Assert.DoesNotContain("live-session", serialized);
        Assert.DoesNotContain("sessionId", serialized);
        Assert.DoesNotContain("ws://127.0.0.1:9000/relay", serialized);
        Assert.DoesNotContain("http://127.0.0.1:9100/push", serialized);
        Assert.Contains("relayConfigured", serialized);
        Assert.Contains("pushServiceConfigured", serialized);
        Assert.Contains("codexEndpointConfigured", serialized);
    }

    private static WindowsBridgePairingPayload CreatePairingPayload()
    {
        return new WindowsBridgePairingPayload(
            "live-session",
            "remodex://pair?sessionId=live-session",
            DateTimeOffset.Parse("2026-06-14T00:00:00Z"),
            DateTimeOffset.Parse("2026-06-14T00:10:00Z"),
            "ABCDEFGHJK",
            new Dictionary<string, object?>());
    }
}
