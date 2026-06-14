using System.Text;
using System.Text.Json;
using RemodexWindows.Models;

namespace RemodexWindows.Services;

public sealed class AppSettingsStore
{
    private readonly string _settingsPath;

    public AppSettingsStore(string? settingsPath = null)
    {
        _settingsPath = settingsPath ?? Environment.GetEnvironmentVariable("REMODEX_WINDOWS_SETTINGS_PATH") ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Remodex",
            "settings.json");
    }

    public AppSettings Load()
    {
        try
        {
            if (File.Exists(_settingsPath))
            {
                var json = File.ReadAllText(_settingsPath, Encoding.UTF8);
                var settings = JsonSerializer.Deserialize<AppSettings>(json);
                if (settings is not null)
                {
                    return ApplyMissingDefaults(json, settings).Normalized();
                }
            }
        }
        catch
        {
            // Invalid local settings should not prevent the companion from opening.
        }

        return AppSettings.CreateDefault().Normalized();
    }

    public void Save(AppSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
        File.WriteAllText(
            _settingsPath,
            JsonSerializer.Serialize(settings.Normalized(), new JsonSerializerOptions { WriteIndented = true }),
            Encoding.UTF8);
    }

    private static AppSettings ApplyMissingDefaults(string json, AppSettings settings)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var defaults = AppSettings.CreateDefault();
            return settings with
            {
                AutoRefreshEnabled = HasProperty(root, nameof(AppSettings.AutoRefreshEnabled))
                    ? settings.AutoRefreshEnabled
                    : defaults.AutoRefreshEnabled,
                AutoRefreshIntervalSeconds = HasProperty(root, nameof(AppSettings.AutoRefreshIntervalSeconds))
                    ? settings.AutoRefreshIntervalSeconds
                    : defaults.AutoRefreshIntervalSeconds,
            };
        }
        catch
        {
            return settings;
        }
    }

    private static bool HasProperty(JsonElement element, string propertyName)
    {
        return element.ValueKind == JsonValueKind.Object &&
            (element.TryGetProperty(propertyName, out _) ||
             element.TryGetProperty(char.ToLowerInvariant(propertyName[0]) + propertyName[1..], out _));
    }
}
