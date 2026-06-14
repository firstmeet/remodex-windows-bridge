using System.Text;
using System.Text.Json;
using RemodexWindows.Models;

namespace RemodexWindows.Services;

public sealed class LocalCodexThreadActivationService(
    string stateDirectory,
    ILocalSystemService? localSystemService = null)
{
    private readonly ILocalSystemService _localSystemService = localSystemService ?? new LocalSystemService();

    public ThreadSummary? ReadLastActiveThread()
    {
        try
        {
            var path = LastThreadPath;
            if (!File.Exists(path))
            {
                return null;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            var root = document.RootElement;
            var threadId = ReadString(root, "threadId");
            if (string.IsNullOrWhiteSpace(threadId))
            {
                return null;
            }

            var source = ReadString(root, "source");
            var updatedAt = ReadDateTimeOffset(root, "updatedAt") ?? File.GetLastWriteTimeUtc(path);
            return new ThreadSummary(
                Title: threadId,
                ThreadId: threadId,
                Cwd: string.IsNullOrWhiteSpace(source) ? "Last active Codex thread" : source,
                State: "remembered",
                LastActivityAt: updatedAt);
        }
        catch
        {
            return null;
        }
    }

    public BridgeCommandResult OpenLastActiveThread()
    {
        var thread = ReadLastActiveThread();
        if (thread is null)
        {
            return new BridgeCommandResult(false, "No remembered Remodex thread found yet.", "");
        }

        return OpenThread(thread);
    }

    public BridgeCommandResult OpenThread(ThreadSummary thread)
    {
        if (string.IsNullOrWhiteSpace(thread.ThreadId))
        {
            return new BridgeCommandResult(false, "Select a thread first.", "");
        }

        var uri = BuildThreadUri(thread.ThreadId);
        _localSystemService.OpenUri(uri);
        return new BridgeCommandResult(
            true,
            $"Opened Codex thread {thread.ThreadId}.",
            JsonSerializer.Serialize(new
            {
                ok = true,
                threadId = thread.ThreadId,
                url = uri.AbsoluteUri,
            }));
    }

    public static Uri BuildThreadUri(string threadId)
    {
        if (string.IsNullOrWhiteSpace(threadId))
        {
            throw new ArgumentException("Thread id is required.", nameof(threadId));
        }

        return new Uri($"codex://threads/{Uri.EscapeDataString(threadId.Trim())}");
    }

    private string LastThreadPath => Path.Combine(stateDirectory, "last-thread.json");

    private static string ReadString(JsonElement element, string propertyName)
    {
        return element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(propertyName, out var value) &&
            value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";
    }

    private static DateTimeOffset? ReadDateTimeOffset(JsonElement element, string propertyName)
    {
        var value = ReadString(element, propertyName);
        return DateTimeOffset.TryParse(value, out var parsed) ? parsed : null;
    }
}
