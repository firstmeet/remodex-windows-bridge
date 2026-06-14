using System.Text;
using RemodexWindows.Models;

namespace RemodexWindows.Services;

public sealed class LocalDiagnosticLogStore
{
    private readonly string _stateRoot;

    public LocalDiagnosticLogStore(string? stateRoot = null)
    {
        _stateRoot = stateRoot ?? ResolveDefaultStateRoot();
    }

    public IReadOnlyList<DiagnosticEntry> ReadLogDiagnostics()
    {
        var logRoot = Path.Combine(_stateRoot, "logs");
        if (!Directory.Exists(logRoot))
        {
            return
            [
                new("Bridge logs", "Missing", "No local Remodex log directory exists yet.")
            ];
        }

        return Directory.EnumerateFiles(logRoot, "*.log", SearchOption.TopDirectoryOnly)
            .OrderBy(static path => path)
            .Select(ReadLogDiagnostic)
            .ToArray();
    }

    private static DiagnosticEntry ReadLogDiagnostic(string path)
    {
        var info = new FileInfo(path);
        var tail = ReadTail(path, 1600);
        return new DiagnosticEntry(
            Name: info.Name,
            State: info.Length > 0 ? "Available" : "Empty",
            Detail: RedactSensitiveIdentifiers(tail));
    }

    public static string RedactSensitiveIdentifiers(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "";
        }

        var redacted = System.Text.RegularExpressions.Regex.Replace(
            value,
            @"(/relay/)[A-Za-z0-9._~:-]{8,}",
            "$1[session]");
        redacted = System.Text.RegularExpressions.Regex.Replace(
            redacted,
            @"(sessionId[""'\s:=]+)[A-Za-z0-9._~:-]{8,}",
            "$1[redacted]");
        return redacted;
    }

    private static string ReadTail(string path, int maxChars)
    {
        try
        {
            var text = File.ReadAllText(path, Encoding.UTF8);
            if (text.Length <= maxChars)
            {
                return text;
            }

            return text[^maxChars..];
        }
        catch (Exception ex)
        {
            return $"Could not read log: {ex.Message}";
        }
    }

    private static string ResolveDefaultStateRoot()
    {
        var explicitStateRoot = Environment.GetEnvironmentVariable("REMODEX_DEVICE_STATE_DIR");
        if (!string.IsNullOrWhiteSpace(explicitStateRoot))
        {
            return explicitStateRoot;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, ".remodex");
    }
}
