namespace RemodexWindows.Models;

public sealed record TrustedDeviceSummary(
    string State,
    int DeviceCount,
    IReadOnlyList<string> DeviceLabels,
    string Detail)
{
    public static TrustedDeviceSummary Empty { get; } = new(
        State: "No trusted devices",
        DeviceCount: 0,
        DeviceLabels: [],
        Detail: "Pair an iPhone with the QR code to enable trusted reconnect.");
}
