using RemodexWindows.Models;

namespace RemodexWindows.Services;

public sealed class AppSettingsValidator
{
    public SettingsValidationResult Validate(AppSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.RepoRoot) ||
            !Directory.Exists(settings.RepoRoot))
        {
            return Invalid("Repository root does not exist.");
        }

        if (string.IsNullOrWhiteSpace(settings.StateDirectory))
        {
            return Invalid("Device state directory is required.");
        }

        if (string.IsNullOrWhiteSpace(settings.SessionsDirectory))
        {
            return Invalid("Codex sessions directory is required.");
        }

        if (!string.IsNullOrWhiteSpace(settings.RelayUrl) &&
            (!Uri.TryCreate(settings.RelayUrl.Trim(), UriKind.Absolute, out var relayUri) ||
             relayUri.Scheme is not "ws" and not "wss"))
        {
            return Invalid("Relay URL must start with ws:// or wss://.");
        }

        if (!string.IsNullOrWhiteSpace(settings.PushServiceUrl) &&
            (!Uri.TryCreate(settings.PushServiceUrl.Trim(), UriKind.Absolute, out var pushUri) ||
             pushUri.Scheme is not "http" and not "https"))
        {
            return Invalid("Push service URL must start with http:// or https://.");
        }

        if (!string.IsNullOrWhiteSpace(settings.CodexEndpoint) &&
            (!Uri.TryCreate(settings.CodexEndpoint.Trim(), UriKind.Absolute, out var codexUri) ||
             codexUri.Scheme is not "ws" and not "wss"))
        {
            return Invalid("Codex endpoint must start with ws:// or wss://.");
        }

        return SettingsValidationResult.Valid;
    }

    private static SettingsValidationResult Invalid(string message)
    {
        return new SettingsValidationResult(false, message);
    }
}
