using System.Text;

namespace RemodexWindows.Services;

internal static class StartupDiagnostics
{
    private static readonly object Gate = new();

    public static string LogPath { get; } = Path.Combine(Path.GetTempPath(), "RemodexWindows-startup.log");

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                File.AppendAllText(
                    LogPath,
                    $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}",
                    Encoding.UTF8);
            }
        }
        catch
        {
            // Diagnostics must never become the reason the app exits.
        }
    }

    public static void WriteException(string source, Exception exception)
    {
        Write($"{source}: {exception}");
    }
}
