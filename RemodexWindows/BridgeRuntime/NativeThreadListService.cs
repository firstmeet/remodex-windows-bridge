using System.Text;
using System.Text.Json;

namespace RemodexWindows.BridgeRuntime;

public sealed class NativeThreadListService(Func<string?>? codexHomeProvider = null)
{
    private const int CandidateLimit = 120;
    private const int DefaultLimit = 30;
    private const int MaxLimit = 100;
    private readonly Func<string?> _codexHomeProvider = codexHomeProvider ?? (() => Environment.GetEnvironmentVariable("CODEX_HOME"));

    public async Task<object?> ListAsync(JsonElement parameters, CodexRequestClient? codexClient, CancellationToken cancellationToken)
    {
        var forwarded = await TryForwardListAsync(parameters, codexClient, cancellationToken);
        if (HasCursor(parameters))
        {
            return forwarded ?? EmptyListResult();
        }

        var localThreads = ReadLocalThreads(ReadLimit(parameters));
        if (localThreads.Count == 0)
        {
            return forwarded ?? EmptyListResult();
        }

        var forwardedThreads = ReadThreadArray(forwarded, out var arrayPropertyName, out var hasForwardedArray);
        if (forwarded is { ValueKind: JsonValueKind.Object } && !hasForwardedArray)
        {
            return forwarded;
        }
        var seenThreadIds = new HashSet<string>(StringComparer.Ordinal);
        var mergedThreads = new List<object?>();
        foreach (var thread in forwardedThreads)
        {
            var cloned = thread.Clone();
            var threadId = ReadThreadId(cloned);
            if (!string.IsNullOrWhiteSpace(threadId))
            {
                seenThreadIds.Add(threadId);
            }

            mergedThreads.Add(cloned);
        }

        var addedLocalThread = false;
        foreach (var thread in localThreads)
        {
            if (!seenThreadIds.Add(thread.ThreadId))
            {
                continue;
            }

            mergedThreads.Add(thread.ToWireObject());
            addedLocalThread = true;
        }

        if (!addedLocalThread)
        {
            return forwarded ?? EmptyListResult();
        }

        var result = CopyForwardedObject(forwarded);
        result[arrayPropertyName] = mergedThreads;
        if (!result.ContainsKey("nextCursor"))
        {
            result["nextCursor"] = null;
        }

        if (!result.ContainsKey("remodexJsonlFallback"))
        {
            result["remodexJsonlFallback"] = true;
        }

        return result;
    }

    private async Task<JsonElement?> TryForwardListAsync(JsonElement parameters, CodexRequestClient? codexClient, CancellationToken cancellationToken)
    {
        if (codexClient is null)
        {
            return null;
        }

        try
        {
            return await codexClient.SendRequestAsync("thread/list", parameters, cancellationToken);
        }
        catch (Exception ex) when (ex is CodexRequestException or TaskCanceledException)
        {
            return null;
        }
    }

    private IReadOnlyList<LocalThreadSummary> ReadLocalThreads(int limit)
    {
        var sessionsRoot = Path.Combine(CodexHome(), "sessions");
        if (!Directory.Exists(sessionsRoot))
        {
            return [];
        }

        return Directory.EnumerateFiles(sessionsRoot, "*.jsonl", SearchOption.AllDirectories)
            .Select(static path => new FileInfo(path))
            .OrderByDescending(static info => info.LastWriteTimeUtc)
            .Take(CandidateLimit)
            .Select(ReadLocalThread)
            .Where(static thread => thread is not null)
            .Cast<LocalThreadSummary>()
            .GroupBy(static thread => thread.ThreadId, StringComparer.Ordinal)
            .Select(static group => group.OrderByDescending(thread => thread.LastActivityAt).First())
            .OrderByDescending(static thread => thread.LastActivityAt)
            .Take(Math.Clamp(limit, 1, MaxLimit))
            .ToArray();
    }

    private static LocalThreadSummary? ReadLocalThread(FileInfo fileInfo)
    {
        try
        {
            var fallbackThreadId = ThreadIdFromFileName(fileInfo);
            var threadId = fallbackThreadId;
            var title = "";
            var cwd = "";
            var state = "saved";

            foreach (var line in ReadInitialLines(fileInfo.FullName, 600))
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

                title = FirstNonEmpty(ReadString(source, "title"), ReadString(source, "name"), title);
                cwd = FirstNonEmpty(
                    ReadString(source, "cwd"),
                    ReadString(source, "workingDirectory"),
                    ReadString(source, "working_directory"),
                    cwd);
                state = FirstNonEmpty(ReadString(source, "state"), ReadString(source, "status"), state);

                if (ReadString(root, "type") == "event_msg")
                {
                    var eventType = ReadString(source, "type");
                    state = eventType switch
                    {
                        "task_started" => "running",
                        "task_complete" => "completed",
                        _ => state,
                    };
                    if (eventType == "user_message" && string.IsNullOrWhiteSpace(title))
                    {
                        title = BuildTitle(FirstNonEmpty(ReadString(source, "message"), ReadString(source, "text")));
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(threadId))
            {
                return null;
            }

            return new LocalThreadSummary(
                ThreadId: threadId,
                Title: FirstNonEmpty(title, "Codex session"),
                Cwd: FirstNonEmpty(cwd, "Local Codex session"),
                State: FirstNonEmpty(state, "saved"),
                LastActivityAt: fileInfo.LastWriteTimeUtc);
        }
        catch
        {
            return null;
        }
    }

    private static IEnumerable<string> ReadInitialLines(string path, int maxLines)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        for (var index = 0; index < maxLines && !reader.EndOfStream; index += 1)
        {
            yield return reader.ReadLine() ?? "";
        }
    }

    private static List<JsonElement> ReadThreadArray(JsonElement? forwarded, out string arrayPropertyName, out bool foundArray)
    {
        arrayPropertyName = "data";
        foundArray = false;
        if (forwarded is not { ValueKind: JsonValueKind.Object } result)
        {
            return [];
        }

        foreach (var name in new[] { "data", "items", "threads" })
        {
            if (result.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array)
            {
                arrayPropertyName = name;
                foundArray = true;
                return value.EnumerateArray().Select(static item => item.Clone()).ToList();
            }
        }

        return [];
    }

    private static Dictionary<string, object?> CopyForwardedObject(JsonElement? forwarded)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (forwarded is not { ValueKind: JsonValueKind.Object } root)
        {
            return result;
        }

        foreach (var property in root.EnumerateObject())
        {
            result[property.Name] = property.Value.Clone();
        }

        return result;
    }

    private static string ReadThreadId(JsonElement thread)
    {
        return FirstNonEmpty(
            ReadString(thread, "id"),
            ReadString(thread, "threadId"),
            ReadString(thread, "thread_id"));
    }

    private static string ThreadIdFromFileName(FileInfo fileInfo)
    {
        var name = Path.GetFileNameWithoutExtension(fileInfo.Name);
        const int rolloutPrefixLength = 28;
        return name.StartsWith("rollout-", StringComparison.Ordinal) && name.Length > rolloutPrefixLength
            ? name[rolloutPrefixLength..]
            : name;
    }

    private static string BuildTitle(string text)
    {
        var words = text
            .Replace("`", " ", StringComparison.Ordinal)
            .Replace("*", " ", StringComparison.Ordinal)
            .Replace("_", " ", StringComparison.Ordinal)
            .Replace("#", " ", StringComparison.Ordinal)
            .Split([' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Take(6)
            .ToArray();
        return words.Length == 0 ? "" : string.Join(" ", words);
    }

    private string CodexHome()
    {
        var home = _codexHomeProvider();
        return Path.GetFullPath(string.IsNullOrWhiteSpace(home)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex")
            : home);
    }

    private static object EmptyListResult()
    {
        return new Dictionary<string, object?>
        {
            ["data"] = Array.Empty<object>(),
            ["nextCursor"] = null,
        };
    }

    private static int ReadLimit(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object ||
            !parameters.TryGetProperty("limit", out var value) ||
            value.ValueKind != JsonValueKind.Number ||
            !value.TryGetInt32(out var limit))
        {
            return DefaultLimit;
        }

        return limit;
    }

    private static bool HasCursor(JsonElement parameters)
    {
        return parameters.ValueKind == JsonValueKind.Object &&
            parameters.TryGetProperty("cursor", out var cursor) &&
            cursor.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined;
    }

    private static JsonElement? ReadObject(JsonElement element, string name)
    {
        return element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(name, out var child) &&
            child.ValueKind == JsonValueKind.Object
            ? child
            : null;
    }

    private static string ReadString(JsonElement? element, string propertyName)
    {
        return element is { ValueKind: JsonValueKind.Object } value &&
            value.TryGetProperty(propertyName, out var child) &&
            child.ValueKind == JsonValueKind.String
            ? child.GetString()?.Trim() ?? ""
            : "";
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value)) ?? "";
    }

    private sealed record LocalThreadSummary(
        string ThreadId,
        string Title,
        string Cwd,
        string State,
        DateTimeOffset LastActivityAt)
    {
        public object ToWireObject()
        {
            return new Dictionary<string, object?>
            {
                ["id"] = ThreadId,
                ["threadId"] = ThreadId,
                ["thread_id"] = ThreadId,
                ["title"] = Title,
                ["name"] = Title,
                ["cwd"] = Cwd,
                ["workingDirectory"] = Cwd,
                ["state"] = State,
                ["status"] = State,
                ["lastActivityAt"] = LastActivityAt,
                ["updatedAt"] = LastActivityAt,
                ["remodexJsonlFallback"] = true,
            };
        }
    }
}
