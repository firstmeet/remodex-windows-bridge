namespace RemodexWindows.Models;

public sealed record PairingDisplay(
    string State,
    string PairingCode,
    string QrPayload,
    byte[]? QrPng,
    DateTimeOffset? ExpiresAt,
    string TerminalOutput,
    string Message)
{
    public static PairingDisplay Empty { get; } = new(
        State: "Not ready",
        PairingCode: "",
        QrPayload: "",
        QrPng: null,
        ExpiresAt: null,
        TerminalOutput: "",
        Message: "Start or refresh pairing to generate a local QR payload.");
}
