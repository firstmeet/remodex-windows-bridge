using System.Text;

namespace RemodexWindows.Services;

internal static class StartupDiagnostics
{
    private static readonly object Gate = new();

    public static string LogPath { get; } = Path.Combine(Path.GetTempPath(), "RemodexWindows-startup.log");

    public static void Write(string message)
    {
        lock (Gate)
        {
            File.AppendAllText(
                LogPath,
                $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}",
                Encoding.UTF8);
        }
    }

    public static void WriteException(string source, Exception exception)
    {
        Write($"{source}: {exception}");
    }
}
