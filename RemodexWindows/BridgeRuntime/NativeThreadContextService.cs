using System.Text.Json;

namespace RemodexWindows.BridgeRuntime;

public sealed class NativeThreadContextService(Func<string?>? codexHomeProvider = null)
{
    private const int CandidateLimit = 40;
    private const int ScanBytes = 512 * 1024;
    private readonly Func<string?> _codexHomeProvider = codexHomeProvider ?? (() => Environment.GetEnvironmentVariable("CODEX_HOME"));

    public async Task<ThreadContextWindowResult> ReadAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var threadId = FirstString(parameters, "threadId", "thread_id");
        if (string.IsNullOrWhiteSpace(threadId))
        {
            throw new NativeThreadContextException("missing_thread_id", "thread/contextWindow/read requires a threadId.");
        }

        var rolloutPath = FindRolloutFile(threadId);
        if (string.IsNullOrWhiteSpace(rolloutPath))
        {
            return new ThreadContextWindowResult(threadId, null, null);
        }

        var usage = await ReadLatestUsageAsync(rolloutPath, cancellationToken);
        return new ThreadContextWindowResult(threadId, usage, usage is null ? null : rolloutPath);
    }

    private string? FindRolloutFile(string threadId)
    {
        var sessionsRoot = Path.Combine(CodexHome(), "sessions");
        if (!Directory.Exists(sessionsRoot))
        {
            return null;
        }

        var candidates = Directory.EnumerateFiles(sessionsRoot, "rollout-*.jsonl", SearchOption.AllDirectories)
            .Select(static path => new FileInfo(path))
            .OrderByDescending(static info => info.LastWriteTimeUtc)
            .Take(CandidateLimit)
            .ToArray();

        var nameMatch = candidates.FirstOrDefault(info => info.Name.Contains(threadId, StringComparison.OrdinalIgnoreCase));
        if (nameMatch is not null)
        {
            return nameMatch.FullName;
        }

        foreach (var candidate in candidates)
        {
            try
            {
                var text = ReadTail(candidate.FullName);
                if (text.Contains($"\"thread_id\":\"{threadId}\"", StringComparison.Ordinal) ||
                    text.Contains($"\"threadId\":\"{threadId}\"", StringComparison.Ordinal) ||
                    text.Contains($"\"conversation_id\":\"{threadId}\"", StringComparison.Ordinal) ||
                    text.Contains($"\"conversationId\":\"{threadId}\"", StringComparison.Ordinal))
                {
                    return candidate.FullName;
                }
            }
            catch
            {
            }
        }

        return null;
    }

    private static async Task<ThreadContextUsage?> ReadLatestUsageAsync(string rolloutPath, CancellationToken cancellationToken)
    {
        var lines = (await File.ReadAllTextAsync(rolloutPath, cancellationToken))
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        for (var index = lines.Length - 1; index >= 0; index--)
        {
            var usage = ExtractUsage(lines[index]);
            if (usage is not null)
            {
                return usage;
            }
        }

        return null;
    }

    private static ThreadContextUsage? ExtractUsage(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (ReadString(root, "type") != "event_msg" ||
                !root.TryGetProperty("payload", out var payload) ||
                ReadString(payload, "type") != "token_count" ||
                !payload.TryGetProperty("info", out var info))
            {
                return null;
            }

            var usageRoot = FirstObject(info, "last_token_usage", "lastTokenUsage", "total_token_usage", "totalTokenUsage");
            var tokenLimit = FirstPositiveInt(info, "model_context_window", "modelContextWindow", "context_window", "contextWindow");
            if (tokenLimit <= 0 || usageRoot is null)
            {
                return null;
            }

            var tokensUsed = FirstPositiveInt(usageRoot.Value, "total_tokens", "totalTokens");
            if (tokensUsed <= 0)
            {
                tokensUsed =
                    FirstPositiveInt(usageRoot.Value, "input_tokens", "inputTokens") +
                    FirstPositiveInt(usageRoot.Value, "output_tokens", "outputTokens") +
                    FirstPositiveInt(usageRoot.Value, "reasoning_output_tokens", "reasoningOutputTokens");
            }

            return tokensUsed <= 0 ? null : new ThreadContextUsage(Math.Min(tokensUsed, tokenLimit), tokenLimit);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string ReadTail(string path)
    {
        using var stream = File.OpenRead(path);
        var length = Math.Min(stream.Length, ScanBytes);
        stream.Seek(-length, SeekOrigin.End);
        var buffer = new byte[length];
        _ = stream.Read(buffer, 0, buffer.Length);
        return System.Text.Encoding.UTF8.GetString(buffer);
    }

    private string CodexHome()
    {
        var home = _codexHomeProvider();
        if (string.IsNullOrWhiteSpace(home))
        {
            home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        }

        return Path.GetFullPath(home);
    }

    private static JsonElement? FirstObject(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (element.ValueKind == JsonValueKind.Object &&
                element.TryGetProperty(name, out var value) &&
                value.ValueKind == JsonValueKind.Object)
            {
                return value;
            }
        }

        return null;
    }

    private static int FirstPositiveInt(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
            {
                continue;
            }

            var parsed = value.ValueKind switch
            {
                JsonValueKind.Number when value.TryGetInt32(out var number) => number,
                JsonValueKind.String when int.TryParse(value.GetString(), out var number) => number,
                _ => 0,
            };
            if (parsed > 0)
            {
                return parsed;
            }
        }

        return 0;
    }

    private static string? ReadString(JsonElement element, string name)
    {
        return element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static string FirstString(JsonElement parameters, params string[] names)
    {
        if (parameters.ValueKind != JsonValueKind.Object)
        {
            return "";
        }

        foreach (var name in names)
        {
            if (parameters.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
            {
                var text = value.GetString()?.Trim() ?? "";
                if (!string.IsNullOrWhiteSpace(text))
                {
                    return text;
                }
            }
        }

        return "";
    }
}

public sealed class NativeThreadContextException(string errorCode, string message) : Exception(message)
{
    public string ErrorCode { get; } = errorCode;
}

public sealed record ThreadContextWindowResult(string ThreadId, ThreadContextUsage? Usage, string? RolloutPath);

public sealed record ThreadContextUsage(int TokensUsed, int TokenLimit);
