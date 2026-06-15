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
            var threadId = ThreadIdFromFileName(path);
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
                var payload = ReadObject(root, "payload");
                var source = payload ?? root;
                if (ReadString(root, "type") == "session_meta")
                {
                    threadId = FirstNonEmpty(
                        ReadString(source, "id"),
                        ReadString(source, "thread_id"),
                        ReadString(source, "threadId"),
                        threadId);
                    cwd = FirstNonEmpty(ReadString(source, "cwd"), cwd);
                    title = FirstNonEmpty(ReadString(source, "title"), ReadString(source, "name"), title);
                    continue;
                }

                title = FirstNonEmpty(
                    ReadString(source, "title"),
                    ReadString(source, "name"),
                    title);
                cwd = FirstNonEmpty(
                    ReadString(source, "cwd"),
                    ReadString(source, "workingDirectory"),
                    ReadString(source, "working_directory"),
                    cwd);
                state = FirstNonEmpty(
                    ReadString(source, "state"),
                    ReadString(source, "status"),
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

    private static JsonElement? ReadObject(JsonElement element, string propertyName)
    {
        return element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(propertyName, out var value) &&
            value.ValueKind == JsonValueKind.Object
            ? value
            : null;
    }

    private static string ThreadIdFromFileName(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        const int rolloutPrefixLength = 28;
        return name.StartsWith("rollout-", StringComparison.Ordinal) && name.Length > rolloutPrefixLength
            ? name[rolloutPrefixLength..]
            : name;
    }

    private static string FirstNonEmpty(params string[] values)
    {
        return values.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value)) ?? "";
    }
}
