using RemodexWindows.Models;

namespace RemodexWindows.Services;

public interface IRelayConnectivityProbe
{
    Task<RelayProbeResult> TestAsync(string relayUrl, CancellationToken cancellationToken = default);
}
