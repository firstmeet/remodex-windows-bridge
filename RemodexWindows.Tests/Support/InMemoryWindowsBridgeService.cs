using RemodexWindows.BridgeRuntime;
using RemodexWindows.Tests.Contracts;

namespace RemodexWindows.Tests.Support;

public sealed class InMemoryWindowsBridgeService(
    IWindowsTaskSchedulerGateway scheduler,
    IBridgeRuntimeStateStore stateStore,
    string taskName = "Remodex Bridge",
    string remodexExecutablePath = @"C:\Users\tester\AppData\Local\Programs\remodex\remodex.exe",
    string workingDirectory = @"C:\Users\tester")
    : IWindowsBridgeServiceController
{
    public async Task ConfigureAndStartAsync(WindowsBridgeConfig config, CancellationToken cancellationToken = default)
    {
        stateStore.SaveConfig(config);
        stateStore.SaveRuntimeStatus(new WindowsBridgeRuntimeStatus(WindowsBridgeConnectionState.Starting));

        var definition = new WindowsTaskDefinition(
            taskName,
            remodexExecutablePath,
            ["run-service"],
            workingDirectory,
            new Dictionary<string, string>
            {
                ["REMODEX_DEVICE_STATE_DIR"] = config.StateDirectory,
                ["REMODEX_RELAY"] = config.RelayUrl,
            },
            RunOnlyWhenUserIsLoggedOn: true);

        await scheduler.RegisterOrUpdateAsync(definition, cancellationToken);
        await scheduler.StartAsync(taskName, cancellationToken);

        stateStore.SaveRuntimeStatus(new WindowsBridgeRuntimeStatus(WindowsBridgeConnectionState.Running));
    }

    public async Task RestartAsync(CancellationToken cancellationToken = default)
    {
        await scheduler.StartAsync(taskName, cancellationToken);
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await scheduler.StopAsync(taskName, cancellationToken);
        stateStore.ClearTransientRuntimeState();
    }

    public async Task ResetPairingAsync(CancellationToken cancellationToken = default)
    {
        await StopAsync(cancellationToken);
        stateStore.RevokeTrust();
    }

    public async Task<WindowsBridgeServiceStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        return new WindowsBridgeServiceStatus(
            await scheduler.IsRunningAsync(taskName, cancellationToken),
            stateStore.LoadRuntimeStatus(),
            stateStore.LoadConfig(),
            stateStore.LoadPairingPayload());
    }
}

public sealed class InMemoryTaskSchedulerGateway : IWindowsTaskSchedulerGateway
{
    public List<string> Calls { get; } = [];
    public WindowsTaskDefinition? Definition { get; private set; }
    public bool Installed { get; set; }
    public bool Running { get; set; }

    public Task RegisterOrUpdateAsync(WindowsTaskDefinition definition, CancellationToken cancellationToken = default)
    {
        Calls.Add("register-or-update");
        Definition = definition;
        Installed = true;
        return Task.CompletedTask;
    }

    public Task StartAsync(string taskName, CancellationToken cancellationToken = default)
    {
        Calls.Add($"start:{taskName}");
        Running = true;
        return Task.CompletedTask;
    }

    public Task StopAsync(string taskName, CancellationToken cancellationToken = default)
    {
        Calls.Add($"stop:{taskName}");
        Running = false;
        return Task.CompletedTask;
    }

    public Task<bool> IsInstalledAsync(string taskName, CancellationToken cancellationToken = default)
    {
        Calls.Add($"is-installed:{taskName}");
        return Task.FromResult(Installed);
    }

    public Task<bool> IsRunningAsync(string taskName, CancellationToken cancellationToken = default)
    {
        Calls.Add($"is-running:{taskName}");
        return Task.FromResult(Running);
    }
}

public sealed class InMemoryBridgeRuntimeStateStore : IBridgeRuntimeStateStore
{
    public WindowsBridgeConfig? Config { get; set; }
    public WindowsBridgeRuntimeStatus? RuntimeStatus { get; set; }
    public WindowsBridgePairingPayload? PairingPayload { get; set; }
    public bool TrustRevoked { get; set; }

    public WindowsBridgeConfig? LoadConfig()
    {
        return Config;
    }

    public void SaveConfig(WindowsBridgeConfig config)
    {
        Config = config;
    }

    public WindowsBridgeRuntimeStatus? LoadRuntimeStatus()
    {
        return RuntimeStatus;
    }

    public void SaveRuntimeStatus(WindowsBridgeRuntimeStatus status)
    {
        RuntimeStatus = status;
    }

    public WindowsBridgePairingPayload? LoadPairingPayload()
    {
        return PairingPayload;
    }

    public void SavePairingPayload(WindowsBridgePairingPayload payload)
    {
        PairingPayload = payload;
    }

    public WindowsBridgeDeviceIdentity LoadOrCreateDeviceIdentity()
    {
        return new WindowsBridgeDeviceIdentity("windows-device", "mac-public", "mac-private");
    }

    public void SaveDeviceIdentity(WindowsBridgeDeviceIdentity identity)
    {
    }

    public IReadOnlyList<string> ReadLogTail()
    {
        return [];
    }

    public void AppendLog(string message)
    {
    }

    public void ClearTransientRuntimeState()
    {
        RuntimeStatus = null;
        PairingPayload = null;
    }

    public void RevokeTrust()
    {
        TrustRevoked = true;
    }
}
