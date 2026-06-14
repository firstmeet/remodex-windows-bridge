using RemodexWindows.Services;
using Xunit;

namespace RemodexWindows.Tests;

public sealed class BridgeStatusJsonParserTests
{
    [Fact]
    public void ParsesSanitizedWindowsStatusShape()
    {
        const string json = """
        {
          "platform": "win32",
          "scheduledTaskStatus": "Running",
          "daemonConfig": {
            "relayConfigured": true,
            "pushServiceConfigured": false
          },
          "bridgeStatus": {
            "connectionStatus": "connected",
            "codexLaunchState": "connected",
            "lastError": ""
          },
          "pairingSession": {
            "pairingPayload": {
              "hasRelay": true,
              "hasSessionId": true,
              "hasMacIdentityPublicKey": true
            }
          },
          "currentVersion": "2.0.0"
        }
        """;

        var observedAt = DateTimeOffset.Parse("2026-06-14T12:30:00Z");
        var status = BridgeStatusJsonParser.Parse(json, observedAt);

        Assert.Equal("connected", status.ConnectionStatus);
        Assert.Equal("ready", status.PairingState);
        Assert.Equal("connected", status.CodexRuntimeState);
        Assert.True(status.RelayConfigured);
        Assert.False(status.PushServiceConfigured);
        Assert.Equal("2.0.0", status.CurrentVersion);
        Assert.Equal(observedAt, status.LastUpdatedAt);
    }

    [Fact]
    public void ParsesLegacyTopLevelBridgeStatusShape()
    {
        const string json = """
        {
          "connectionStatus": "connecting",
          "codexLaunchState": "starting",
          "lastError": "relay unavailable",
          "daemonConfig": {
            "relayConfigured": true,
            "pushServiceConfigured": true
          },
          "currentVersion": "2.0.0"
        }
        """;

        var status = BridgeStatusJsonParser.Parse(json, DateTimeOffset.UnixEpoch);

        Assert.Equal("connecting", status.ConnectionStatus);
        Assert.Equal("not paired", status.PairingState);
        Assert.Equal("starting", status.CodexRuntimeState);
        Assert.Equal("relay unavailable", status.LastError);
        Assert.True(status.RelayConfigured);
        Assert.True(status.PushServiceConfigured);
    }
}
