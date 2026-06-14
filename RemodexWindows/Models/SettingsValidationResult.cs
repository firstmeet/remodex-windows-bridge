namespace RemodexWindows.Models;

public sealed record SettingsValidationResult(
    bool IsValid,
    string Message)
{
    public static SettingsValidationResult Valid { get; } = new(true, "Settings are valid.");
}
