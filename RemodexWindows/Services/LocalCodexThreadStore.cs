using System.Text;
using System.Text.Json;
using RemodexWindows.Models;

namespace RemodexWindows.Services;

public sealed class LocalCodexThreadStore
{
    private readonly string _sessionsRoot;

    public LocalCodexThreadStore(string? sessionsRoot = null)
    {
        _sessionsRoot = sessionsRoot ?? ResolveDefaultSessionsRoot();
    }

    public IReadOnlyList<ThreadSummary> ReadRecentThreads(int limit = 30)
    {
        if (!Directory.Exists(_sessionsRoot))
        {
            return [];
        }

        return Directory.EnumerateFiles(_sessionsRoot, "*.jsonl", SearchOption.AllDirectories)
            .Select(ReadThreadSummary)
            .Where(static summary => summary is not null)
            .Cast<ThreadSummary>()
            .OrderByDescending(static summary => summary.LastActivityAt)
            .Take(Math.Max(1, limit))
            .ToArray();
    }

    private ThreadSummary? ReadThreadSummary(string path)
    {
        try
        {
            var fileInfo = new FileInfo(path);
            var threadId = Path.GetFileNameWithoutExtension(path);
            var title = threadId;
            var cwd = "";
            var state = "Saved";

            foreach (var line in File.ReadLines(path, Encoding.UTF8).Take(400))
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                title = FirstNonEmpty(
                    ReadString(root, "title"),
                    ReadString(root, "name"),
                    title);
                cwd = FirstNonEmpty(
                    ReadString(root, "cwd"),
                    ReadString(root, "workingDirectory"),
                    ReadString(root, "working_directory"),
                    cwd);
                state = FirstNonEmpty(
                    ReadString(root, "state"),
                    ReadString(root, "status"),
                    state);
            }

            return new ThreadSummary(
                Title: string.IsNullOrWhiteSpace(title) ? threadId : title,
                ThreadId: threadId,
                Cwd: string.IsNullOrWhiteSpace(cwd) ? "Local Codex session" : cwd,
                State: state,
                LastActivityAt: fileInfo.LastWriteTimeUtc);
        }
        catch
        {
            return null;
        }
    }

    private static string ResolveDefaultSessionsRoot()
    {
        var codexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (!string.IsNullOrWhiteSpace(codexHome))
        {
            return Path.Combine(codexHome, "sessions");
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, ".codex", "sessions");
    }

    private static string ReadString(JsonElement element, string propertyName)
    {
        return element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(propertyName, out var value) &&
            value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";
    }

    private static string FirstNonEmpty(params string[] values)
    {
        return values.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value)) ?? "";
    }
}
