using System.Text.Json;

namespace RemodexWindows.BridgeRuntime;

public sealed class NativeThreadHistoryService(Func<string?>? codexHomeProvider = null)
{
    private const int CandidateLimit = 80;
    private const int MaxReturnedTurns = 5;
    private readonly Func<string?> _codexHomeProvider = codexHomeProvider ?? (() => Environment.GetEnvironmentVariable("CODEX_HOME"));

    public async Task<object?> ReadTurnsListAsync(JsonElement parameters, CodexRequestClient? codexClient, CancellationToken cancellationToken)
    {
        var threadId = FirstString(parameters, "threadId", "thread_id");
        if (string.IsNullOrWhiteSpace(threadId))
        {
            throw new NativeThreadHistoryException("missing_thread_id", "thread/turns/list requires a threadId.");
        }

        if (HasCursor(parameters))
        {
            return await ForwardTurnsListAsync(parameters, codexClient, cancellationToken);
        }

        var forwarded = await TryForwardTurnsListAsync(parameters, codexClient, cancellationToken);
        if (!IsEmptyTurnsListResult(forwarded))
        {
            return forwarded;
        }

        return await ReadJsonlFallbackAsync(threadId, ReadLimit(parameters), cancellationToken) ?? forwarded ?? EmptyTurnsList();
    }

    private async Task<object?> ForwardTurnsListAsync(JsonElement parameters, CodexRequestClient? codexClient, CancellationToken cancellationToken)
    {
        if (codexClient is null)
        {
            throw new NativeThreadHistoryException("bridge_not_ready", "Codex app-server is not available yet.");
        }

        try
        {
            return await codexClient.SendRequestAsync("thread/turns/list", parameters, cancellationToken);
        }
        catch (Exception ex) when (ex is CodexRequestException or TaskCanceledException)
        {
            throw new NativeThreadHistoryException("thread_turns_list_failed", ex.Message);
        }
    }

    private async Task<JsonElement?> TryForwardTurnsListAsync(JsonElement parameters, CodexRequestClient? codexClient, CancellationToken cancellationToken)
    {
        if (codexClient is null)
        {
            return null;
        }

        try
        {
            return await codexClient.SendRequestAsync("thread/turns/list", parameters, cancellationToken);
        }
        catch (Exception ex) when (ex is CodexRequestException or TaskCanceledException)
        {
            return null;
        }
    }

    private async Task<ThreadTurnsListResult?> ReadJsonlFallbackAsync(string threadId, int limit, CancellationToken cancellationToken)
    {
        var rolloutPath = FindRolloutFile(threadId);
        if (string.IsNullOrWhiteSpace(rolloutPath))
        {
            return null;
        }

        var content = await File.ReadAllTextAsync(rolloutPath, cancellationToken);
        var turns = ParseTurns(content, threadId);
        if (turns.Count == 0)
        {
            return null;
        }

        var safeLimit = Math.Clamp(limit, 1, MaxReturnedTurns);
        var pageTurns = turns
            .TakeLast(safeLimit)
            .Reverse()
            .ToArray();
        return new ThreadTurnsListResult(
            Data: pageTurns,
            NextCursor: turns.Count > pageTurns.Length ? "remodex-jsonl-fallback-older-unavailable" : null,
            RemodexJsonlFallback: true);
    }

    private List<ThreadTurnHistoryItem> ParseTurns(string content, string requestedThreadId)
    {
        var turns = new List<ThreadTurnHistoryItem>();
        var turnsById = new Dictionary<string, ThreadTurnHistoryItem>(StringComparer.Ordinal);
        var pendingUserMessages = new List<ThreadHistoryItem>();
        var toolCallsByCallId = new Dictionary<string, ToolCallSnapshot>(StringComparer.Ordinal);
        var sessionThreadId = requestedThreadId;
        var sessionCwd = "";
        var activeTurnId = "";
        var lineNumber = 0;

        foreach (var rawLine in content.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            cancellationSafeLineIncrement(ref lineNumber);
            var line = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            JsonElement root;
            try
            {
                using var document = JsonDocument.Parse(line);
                root = document.RootElement.Clone();
            }
            catch (JsonException)
            {
                continue;
            }

            var entryType = ReadString(root, "type");
            var timestamp = ReadString(root, "timestamp");
            var payload = ReadObject(root, "payload");
            if (entryType == "session_meta" && payload is not null)
            {
                sessionThreadId = FirstNonEmpty(
                    ReadString(payload.Value, "id"),
                    ReadString(payload.Value, "thread_id"),
                    ReadString(payload.Value, "threadId"),
                    sessionThreadId);
                sessionCwd = FirstNonEmpty(ReadString(payload.Value, "cwd"), sessionCwd);
                continue;
            }

            if (payload is null)
            {
                continue;
            }

            if (entryType == "event_msg")
            {
                var eventType = ReadString(payload.Value, "type");
                if (eventType == "task_started")
                {
                    activeTurnId = FirstNonEmpty(ReadString(payload.Value, "turn_id"), ReadString(payload.Value, "turnId"), activeTurnId, $"turn-line-{lineNumber}");
                    var turn = EnsureTurn(turns, turnsById, activeTurnId, sessionThreadId, timestamp);
                    FlushPendingUsers(turn, pendingUserMessages);
                    continue;
                }

                if (eventType == "task_complete")
                {
                    var turnId = FirstNonEmpty(ReadString(payload.Value, "turn_id"), ReadString(payload.Value, "turnId"), activeTurnId, $"turn-line-{lineNumber}");
                    EnsureTurn(turns, turnsById, turnId, sessionThreadId, timestamp).Status = "completed";
                    activeTurnId = "";
                    continue;
                }

                if (eventType == "user_message")
                {
                    var item = new ThreadHistoryItem(
                        Id: FirstNonEmpty(ReadString(payload.Value, "id"), $"user-message-line-{lineNumber}"),
                        Type: "user_message",
                        Role: "user",
                        Text: FirstNonEmpty(ReadString(payload.Value, "message"), ReadString(payload.Value, "text")),
                        CreatedAt: timestamp,
                        Timestamp: timestamp,
                        Status: null,
                        Command: null,
                        Cwd: null,
                        CallId: null,
                        ToolName: null,
                        Path: null,
                        Changes: null);
                    var explicitTurnId = FirstNonEmpty(ReadString(payload.Value, "turn_id"), ReadString(payload.Value, "turnId"));
                    if (string.IsNullOrWhiteSpace(explicitTurnId) && string.IsNullOrWhiteSpace(activeTurnId))
                    {
                        pendingUserMessages.Add(item);
                        continue;
                    }

                    AddItem(EnsureTurn(turns, turnsById, FirstNonEmpty(explicitTurnId, activeTurnId, $"turn-line-{lineNumber}"), sessionThreadId, timestamp), item);
                    continue;
                }
            }

            if (entryType == "response_item")
            {
                var item = CreateResponseHistoryItem(payload.Value, lineNumber, timestamp, sessionCwd, toolCallsByCallId);
                RememberToolCall(payload.Value, toolCallsByCallId);
                if (item is null)
                {
                    continue;
                }

                var turnId = FirstNonEmpty(ReadString(payload.Value, "turn_id"), ReadString(payload.Value, "turnId"), activeTurnId, $"turn-line-{lineNumber}");
                AddItem(EnsureTurn(turns, turnsById, turnId, sessionThreadId, timestamp), item);
            }
        }

        return turns.Where(static turn => turn.Items.Count > 0).ToList();

        static void cancellationSafeLineIncrement(ref int value)
        {
            value++;
        }
    }

    private static ThreadHistoryItem? CreateResponseHistoryItem(
        JsonElement payload,
        int lineNumber,
        string? timestamp,
        string sessionCwd,
        Dictionary<string, ToolCallSnapshot> toolCallsByCallId)
    {
        var type = ReadString(payload, "type");
        var toolOutputItem = CreateToolOutputHistoryItem(payload, type, lineNumber, timestamp, toolCallsByCallId);
        if (toolOutputItem is not null)
        {
            return toolOutputItem;
        }

        var toolItem = CreateToolHistoryItem(payload, type, lineNumber, timestamp, sessionCwd);
        if (toolItem is not null)
        {
            return toolItem;
        }

        var role = ReadString(payload, "role");
        if (type != "message" || (role is not ("assistant" or "user")))
        {
            return null;
        }

        var normalizedType = role == "user" ? "user_message" : "message";
        return new ThreadHistoryItem(
            Id: FirstNonEmpty(ReadString(payload, "id"), $"{role}-message-line-{lineNumber}"),
            Type: normalizedType,
            Role: role,
            Text: FirstNonEmpty(ReadString(payload, "text"), ReadString(payload, "message"), ReadContentText(payload)),
            CreatedAt: timestamp,
            Timestamp: timestamp,
            Status: null,
            Command: null,
            Cwd: null,
            CallId: null,
            ToolName: null,
            Path: null,
            Changes: null);
    }

    private static ThreadHistoryItem? CreateToolHistoryItem(JsonElement payload, string? type, int lineNumber, string? timestamp, string sessionCwd)
    {
        if (NormalizeToken(type) is not ("functioncall" or "toolcall" or "customtoolcall"))
        {
            return null;
        }

        var toolName = FirstNonEmpty(ReadString(payload, "name"), ReadString(payload, "tool_name"), ReadString(payload, "toolName"));
        if (string.IsNullOrWhiteSpace(toolName))
        {
            return null;
        }

        var arguments = ParseToolArguments(payload);
        var callId = FirstNonEmpty(ReadString(payload, "call_id"), ReadString(payload, "callId"), ReadString(payload, "id"));
        if (NormalizeToken(type) == "customtoolcall" && string.Equals(toolName, "apply_patch", StringComparison.Ordinal))
        {
            var changes = ParseApplyPatchChanges(ReadString(payload, "input"), sessionCwd);
            if (changes.Count > 0)
            {
                return new ThreadHistoryItem(
                    Id: FirstNonEmpty(callId, $"apply-patch-line-{lineNumber}"),
                    Type: "fileChange",
                    Role: "assistant",
                    Text: "Apply patch",
                    CreatedAt: timestamp,
                    Timestamp: timestamp,
                    Status: FirstNonEmpty(ReadString(payload, "status"), "completed"),
                    Command: null,
                    Cwd: null,
                    CallId: string.IsNullOrWhiteSpace(callId) ? null : callId,
                    ToolName: toolName,
                    Path: null,
                    Changes: changes);
            }
        }

        if (IsCommandTool(toolName))
        {
            var command = FirstNonEmpty(
                ReadString(arguments, "cmd"),
                ReadString(arguments, "command"),
                ReadString(arguments, "raw_command"),
                ReadString(arguments, "rawCommand"),
                ReadString(arguments, "input"),
                toolName);
            return new ThreadHistoryItem(
                Id: FirstNonEmpty(callId, $"tool-call-line-{lineNumber}"),
                Type: "commandExecution",
                Role: "assistant",
                Text: command,
                CreatedAt: timestamp,
                Timestamp: timestamp,
                Status: FirstNonEmpty(ReadString(payload, "status"), "completed"),
                Command: command,
                Cwd: FirstNonEmpty(
                    ReadString(arguments, "workdir"),
                    ReadString(arguments, "cwd"),
                    ReadString(arguments, "working_directory"),
                    ReadString(arguments, "workingDirectory"),
                    sessionCwd),
                CallId: string.IsNullOrWhiteSpace(callId) ? null : callId,
                ToolName: toolName,
                Path: null,
                Changes: null);
        }

        var message = ReadableToolActivityMessage(toolName, arguments);
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }

        return new ThreadHistoryItem(
            Id: FirstNonEmpty(callId, $"tool-call-line-{lineNumber}"),
            Type: "tool_call",
            Role: "assistant",
            Text: message,
            CreatedAt: timestamp,
            Timestamp: timestamp,
            Status: FirstNonEmpty(ReadString(payload, "status"), "completed"),
            Command: null,
            Cwd: null,
            CallId: string.IsNullOrWhiteSpace(callId) ? null : callId,
            ToolName: toolName,
            Path: null,
            Changes: null);
    }

    private static ThreadHistoryItem? CreateToolOutputHistoryItem(
        JsonElement payload,
        string? type,
        int lineNumber,
        string? timestamp,
        Dictionary<string, ToolCallSnapshot> toolCallsByCallId)
    {
        if (NormalizeToken(type) is not ("functioncalloutput" or "toolcalloutput"))
        {
            return null;
        }

        var callId = FirstNonEmpty(ReadString(payload, "call_id"), ReadString(payload, "callId"), ReadString(payload, "id"));
        var toolCall = !string.IsNullOrWhiteSpace(callId) && toolCallsByCallId.TryGetValue(callId, out var snapshot)
            ? snapshot
            : null;
        if (toolCall is not null &&
            string.Equals(toolCall.ToolName, "view_image", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(toolCall.ImagePath) &&
            ToolCallOutputContainsInlineImage(payload))
        {
            return new ThreadHistoryItem(
                Id: $"{FirstNonEmpty(callId, $"tool-output-line-{lineNumber}")}-image-view",
                Type: "imageView",
                Role: "assistant",
                Text: toolCall.ImagePath,
                CreatedAt: timestamp,
                Timestamp: timestamp,
                Status: FirstNonEmpty(ReadString(payload, "status"), "completed"),
                Command: null,
                Cwd: null,
                CallId: string.IsNullOrWhiteSpace(callId) ? null : callId,
                ToolName: toolCall.ToolName,
                Path: toolCall.ImagePath,
                Changes: null);
        }

        var outputText = FirstNonEmpty(ReadString(payload, "text"), ReadString(payload, "message"), ReadString(payload, "output"));
        if (string.IsNullOrWhiteSpace(outputText))
        {
            return null;
        }

        var message = ToolOutputActivityMessage(toolCall?.ToolName, outputText);
        if (string.IsNullOrWhiteSpace(message))
        {
            return null;
        }

        return new ThreadHistoryItem(
            Id: FirstNonEmpty(callId, $"tool-output-line-{lineNumber}"),
            Type: "tool_call",
            Role: "assistant",
            Text: message,
            CreatedAt: timestamp,
            Timestamp: timestamp,
            Status: FirstNonEmpty(ReadString(payload, "status"), "completed"),
            Command: null,
            Cwd: null,
            CallId: string.IsNullOrWhiteSpace(callId) ? null : callId,
            ToolName: null,
            Path: null,
            Changes: null);
    }

    private static JsonElement? ParseToolArguments(JsonElement payload)
    {
        var argumentsObject = ReadObject(payload, "arguments") ?? ReadObject(payload, "input");
        if (argumentsObject is not null)
        {
            return argumentsObject.Value.Clone();
        }

        var argumentText = FirstNonEmpty(ReadString(payload, "arguments"), ReadString(payload, "input"));
        if (string.IsNullOrWhiteSpace(argumentText))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(argumentText);
            return document.RootElement.ValueKind == JsonValueKind.Object
                ? document.RootElement.Clone()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsCommandTool(string toolName)
    {
        return NormalizeToken(toolName) is "execcommand" or "shellcommand";
    }

    private static string ReadableToolActivityMessage(string toolName, JsonElement? arguments)
    {
        return NormalizeToken(toolName) switch
        {
            "writestdin" => "Write to terminal",
            "readthreadterminal" => "Read terminal output",
            "viewimage" => FirstNonEmpty(ReadString(arguments, "path")) is { Length: > 0 } path ? $"Open image {CompactHistoryPath(path)}" : "Open image",
            "open" or "browser.open" => ReadableTargetMessage("Open", arguments),
            "click" or "browser.click" => ReadableTargetMessage("Click", arguments),
            "find" or "browser.find" => ReadableTargetMessage("Find", arguments),
            "screenshot" or "browser.screenshot" => "Capture screenshot",
            "searchquery" or "imagequery" or "webrun" => ReadableSearchMessage(arguments),
            "weather" => ReadableNamedMessage("Check weather", arguments, "location"),
            "finance" => ReadableNamedMessage("Check market data", arguments, "ticker", "symbol"),
            "sports" => ReadableNamedMessage("Check sports", arguments, "team", "league", "location"),
            "automationupdate" => "Update automation",
            "updategoal" => "Update goal",
            "creategoal" => "Create goal",
            "getgoal" => "Read goal",
            "requestuserinput" => "Request input",
            _ => $"Run {toolName.Replace('_', ' ')}",
        };
    }

    private static string ReadableTargetMessage(string verb, JsonElement? arguments)
    {
        var target = FirstNonEmpty(
            ReadString(arguments, "ref_id"),
            ReadString(arguments, "refId"),
            ReadString(arguments, "url"),
            ReadString(arguments, "pattern"),
            ReadString(arguments, "query"));
        return string.IsNullOrWhiteSpace(target) ? verb : $"{verb} {CompactHistoryPath(target)}";
    }

    private static string ReadableSearchMessage(JsonElement? arguments)
    {
        var query = FirstNonEmpty(ReadString(arguments, "q"), ReadString(arguments, "query"), ReadString(arguments, "search_query"));
        return string.IsNullOrWhiteSpace(query) ? "Search web" : $"Search {query}";
    }

    private static string ReadableNamedMessage(string verb, JsonElement? arguments, params string[] names)
    {
        var target = FirstNonEmpty(names.Select(name => ReadString(arguments, name)).ToArray());
        return string.IsNullOrWhiteSpace(target) ? verb : $"{verb} {target}";
    }

    private static string ToolOutputActivityMessage(string? toolName, string outputText)
    {
        return NormalizeToken(toolName) switch
        {
            "readthreadterminal" => "Read terminal output",
            "writestdin" => "Write to terminal",
            "viewimage" => "Open image",
            _ when IsActivityLikeOutput(outputText) => FirstShortLine(outputText),
            _ => "",
        };
    }

    private static bool IsActivityLikeOutput(string text)
    {
        var firstLine = FirstShortLine(text);
        if (string.IsNullOrWhiteSpace(firstLine))
        {
            return false;
        }

        var lower = firstLine.ToLowerInvariant();
        return lower.StartsWith("running ", StringComparison.Ordinal) ||
            lower.StartsWith("read ", StringComparison.Ordinal) ||
            lower.StartsWith("search ", StringComparison.Ordinal) ||
            lower.StartsWith("searched ", StringComparison.Ordinal) ||
            lower.StartsWith("open ", StringComparison.Ordinal) ||
            lower.StartsWith("opened ", StringComparison.Ordinal) ||
            lower.StartsWith("capture ", StringComparison.Ordinal) ||
            lower.StartsWith("captured ", StringComparison.Ordinal) ||
            lower.StartsWith("apply ", StringComparison.Ordinal) ||
            lower.StartsWith("applied ", StringComparison.Ordinal) ||
            lower.StartsWith("update ", StringComparison.Ordinal) ||
            lower.StartsWith("updated ", StringComparison.Ordinal);
    }

    private static string FirstShortLine(string text)
    {
        return text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault(static line => line.Length <= 140) ?? "";
    }

    private static string CompactHistoryPath(string path)
    {
        var normalized = path.Replace('\\', '/');
        var parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length <= 2 ? normalized : $".../{string.Join('/', parts.TakeLast(2))}";
    }

    private static string NormalizeToken(string? value)
    {
        return string.IsNullOrWhiteSpace(value)
            ? ""
            : new string(value.ToLowerInvariant().Where(static ch => ch is not ('_' or '-' or ' ')).ToArray());
    }

    private static string ReadContentText(JsonElement payload)
    {
        if (!payload.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
        {
            return "";
        }

        return string.Join("\n", content.EnumerateArray()
            .Select(static item => FirstNonEmpty(ReadString(item, "text"), ReadString(ReadObject(item, "data"), "text")))
            .Where(static text => !string.IsNullOrWhiteSpace(text)));
    }

    private static void RememberToolCall(JsonElement payload, Dictionary<string, ToolCallSnapshot> toolCallsByCallId)
    {
        var type = NormalizeToken(ReadString(payload, "type"));
        if (type is not ("functioncall" or "toolcall" or "customtoolcall"))
        {
            return;
        }

        var callId = FirstNonEmpty(ReadString(payload, "call_id"), ReadString(payload, "callId"), ReadString(payload, "id"));
        var toolName = FirstNonEmpty(ReadString(payload, "name"), ReadString(payload, "tool_name"), ReadString(payload, "toolName"));
        if (string.IsNullOrWhiteSpace(callId) || string.IsNullOrWhiteSpace(toolName))
        {
            return;
        }

        var arguments = ParseToolArguments(payload);
        toolCallsByCallId[callId] = new ToolCallSnapshot(toolName, ResolveToolImagePath(toolName, arguments, payload));
    }

    private static string ResolveToolImagePath(string toolName, JsonElement? arguments, JsonElement payload)
    {
        if (!string.Equals(toolName, "view_image", StringComparison.OrdinalIgnoreCase))
        {
            return "";
        }

        return FirstNonEmpty(
            ReadString(arguments, "path"),
            ReadString(arguments, "filePath"),
            ReadString(arguments, "file_path"),
            ReadString(arguments, "localPath"),
            ReadString(arguments, "local_path"),
            ReadString(payload, "path"),
            ReadString(payload, "filePath"),
            ReadString(payload, "file_path"),
            ReadString(payload, "localPath"),
            ReadString(payload, "local_path"));
    }

    private static bool ToolCallOutputContainsInlineImage(JsonElement payload)
    {
        var output = ReadString(payload, "output");
        if (string.IsNullOrWhiteSpace(output))
        {
            return false;
        }

        if (ContainsInlineImageDataUrl(output))
        {
            return true;
        }

        try
        {
            using var document = JsonDocument.Parse(output);
            return ContainsInlineImageDataUrl(document.RootElement);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool ContainsInlineImageDataUrl(JsonElement element)
    {
        return element.ValueKind switch
        {
            JsonValueKind.String => ContainsInlineImageDataUrl(element.GetString()),
            JsonValueKind.Array => element.EnumerateArray().Any(ContainsInlineImageDataUrl),
            JsonValueKind.Object => element.EnumerateObject().Any(property => ContainsInlineImageDataUrl(property.Value)),
            _ => false,
        };
    }

    private static bool ContainsInlineImageDataUrl(string? value)
    {
        return value?.TrimStart().StartsWith("data:image", StringComparison.OrdinalIgnoreCase) == true;
    }

    private static List<ThreadHistoryFileChange> ParseApplyPatchChanges(string? patchText, string cwd)
    {
        var changes = new List<ThreadHistoryFileChange>();
        ApplyPatchChangeBuilder? current = null;

        foreach (var line in (patchText ?? "").Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (line.StartsWith("*** Add File: ", StringComparison.Ordinal))
            {
                FlushApplyPatchChange(changes, ref current);
                current = new ApplyPatchChangeBuilder("add", NormalizePatchPath(line["*** Add File: ".Length..], cwd));
                continue;
            }

            if (line.StartsWith("*** Update File: ", StringComparison.Ordinal))
            {
                FlushApplyPatchChange(changes, ref current);
                current = new ApplyPatchChangeBuilder("update", NormalizePatchPath(line["*** Update File: ".Length..], cwd));
                continue;
            }

            if (line.StartsWith("*** Delete File: ", StringComparison.Ordinal))
            {
                FlushApplyPatchChange(changes, ref current);
                current = new ApplyPatchChangeBuilder("delete", NormalizePatchPath(line["*** Delete File: ".Length..], cwd));
                FlushApplyPatchChange(changes, ref current);
                continue;
            }

            if (line.StartsWith("*** Move to: ", StringComparison.Ordinal))
            {
                if (current is not null)
                {
                    current.Path = NormalizePatchPath(line["*** Move to: ".Length..], cwd);
                    current.Kind = "rename";
                }

                continue;
            }

            if (line == "*** End Patch")
            {
                FlushApplyPatchChange(changes, ref current);
                break;
            }

            if (line.StartsWith("***", StringComparison.Ordinal) || current is null)
            {
                continue;
            }

            current.BodyLines.Add(line);
            if (line.StartsWith("+", StringComparison.Ordinal) && !line.StartsWith("+++", StringComparison.Ordinal))
            {
                current.Additions++;
            }
            else if (line.StartsWith("-", StringComparison.Ordinal) && !line.StartsWith("---", StringComparison.Ordinal))
            {
                current.Deletions++;
            }
        }

        FlushApplyPatchChange(changes, ref current);
        return changes;
    }

    private static void FlushApplyPatchChange(List<ThreadHistoryFileChange> changes, ref ApplyPatchChangeBuilder? current)
    {
        if (current is null || string.IsNullOrWhiteSpace(current.Path))
        {
            current = null;
            return;
        }

        if (current.Additions > 0 || current.Deletions > 0 || current.Kind is "rename" or "delete")
        {
            changes.Add(new ThreadHistoryFileChange(
                Path: current.Path,
                Kind: current.Kind,
                Additions: current.Additions,
                Deletions: current.Deletions,
                Diff: BuildUnifiedDiffForApplyPatchChange(current)));
        }

        current = null;
    }

    private static string BuildUnifiedDiffForApplyPatchChange(ApplyPatchChangeBuilder change)
    {
        var oldPath = string.IsNullOrWhiteSpace(change.OriginalPath) ? change.Path : change.OriginalPath;
        var newPath = change.Path;
        var lines = new List<string> { $"diff --git {GitPatchPath("a", oldPath)} {GitPatchPath("b", newPath)}" };

        if (change.Kind == "add")
        {
            lines.AddRange(["new file mode 100644", "--- /dev/null", $"+++ {GitPatchPath("b", newPath)}"]);
        }
        else if (change.Kind == "delete")
        {
            lines.AddRange(["deleted file mode 100644", $"--- {GitPatchPath("a", oldPath)}", "+++ /dev/null"]);
        }
        else if (change.Kind == "rename")
        {
            lines.AddRange([$"rename from {oldPath}", $"rename to {newPath}"]);
            if (change.BodyLines.Count > 0)
            {
                lines.AddRange([$"--- {GitPatchPath("a", oldPath)}", $"+++ {GitPatchPath("b", newPath)}"]);
            }
        }
        else
        {
            lines.AddRange([$"--- {GitPatchPath("a", oldPath)}", $"+++ {GitPatchPath("b", newPath)}"]);
        }

        if (change.BodyLines.Count > 0)
        {
            if (!change.BodyLines.Any(static line => line.StartsWith("@@", StringComparison.Ordinal)))
            {
                lines.Add("@@");
            }

            lines.AddRange(change.BodyLines);
        }

        return string.Join('\n', lines).Trim();
    }

    private static string NormalizePatchPath(string rawPath, string cwd)
    {
        var path = rawPath.Trim().Replace('\\', '/');
        if (string.IsNullOrWhiteSpace(path))
        {
            return "";
        }

        if (!string.IsNullOrWhiteSpace(cwd) &&
            Path.IsPathFullyQualified(rawPath) &&
            Path.GetRelativePath(cwd, rawPath) is { } relative &&
            !relative.StartsWith("..", StringComparison.Ordinal) &&
            !Path.IsPathFullyQualified(relative))
        {
            return relative.Replace('\\', '/');
        }

        return path;
    }

    private static string GitPatchPath(string prefix, string path)
    {
        var trimmed = path.Replace('\\', '/').TrimStart('/');
        return $"{prefix}/{(string.IsNullOrWhiteSpace(trimmed) ? "unknown" : trimmed)}";
    }

    private string? FindRolloutFile(string threadId)
    {
        var sessionsRoot = Path.Combine(CodexHome(), "sessions");
        if (!Directory.Exists(sessionsRoot))
        {
            return null;
        }

        foreach (var candidate in Directory.EnumerateFiles(sessionsRoot, "rollout-*.jsonl", SearchOption.AllDirectories)
            .Select(static path => new FileInfo(path))
            .OrderByDescending(static info => info.LastWriteTimeUtc)
            .Take(CandidateLimit))
        {
            try
            {
                var content = File.ReadAllText(candidate.FullName);
                if (content.Contains($"\"id\":\"{threadId}\"", StringComparison.Ordinal) ||
                    content.Contains($"\"thread_id\":\"{threadId}\"", StringComparison.Ordinal) ||
                    content.Contains($"\"threadId\":\"{threadId}\"", StringComparison.Ordinal))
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

    private string CodexHome()
    {
        var home = _codexHomeProvider();
        return Path.GetFullPath(string.IsNullOrWhiteSpace(home)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex")
            : home);
    }

    private static ThreadTurnHistoryItem EnsureTurn(List<ThreadTurnHistoryItem> turns, Dictionary<string, ThreadTurnHistoryItem> turnsById, string turnId, string threadId, string? timestamp)
    {
        if (turnsById.TryGetValue(turnId, out var existing))
        {
            return existing;
        }

        var turn = new ThreadTurnHistoryItem(turnId, threadId, "running", timestamp, timestamp, []);
        turnsById[turnId] = turn;
        turns.Add(turn);
        return turn;
    }

    private static void FlushPendingUsers(ThreadTurnHistoryItem turn, List<ThreadHistoryItem> pendingUserMessages)
    {
        foreach (var item in pendingUserMessages)
        {
            AddItem(turn, item);
        }

        pendingUserMessages.Clear();
    }

    private static void AddItem(ThreadTurnHistoryItem turn, ThreadHistoryItem item)
    {
        if (string.IsNullOrWhiteSpace(item.Text))
        {
            return;
        }

        if (item.Role == "user" && turn.Items.Any(existing => existing.Role == "user" && string.Equals(existing.Text, item.Text, StringComparison.Ordinal)))
        {
            return;
        }

        turn.Items.Add(item);
    }

    private static bool IsEmptyTurnsListResult(JsonElement? result)
    {
        if (result is not { ValueKind: JsonValueKind.Object } value)
        {
            return true;
        }

        var array = FirstArray(value, "data", "items", "turns");
        return array is null || !array.Value.EnumerateArray().Any();
    }

    private static object EmptyTurnsList()
    {
        return new ThreadTurnsListResult([], null, false);
    }

    private static JsonElement? FirstArray(JsonElement element, params string[] names)
    {
        foreach (var name in names)
        {
            if (element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array)
            {
                return value;
            }
        }

        return null;
    }

    private static JsonElement? ReadObject(JsonElement? element, string name)
    {
        return element is { ValueKind: JsonValueKind.Object } value &&
            value.TryGetProperty(name, out var child) &&
            child.ValueKind == JsonValueKind.Object
            ? child
            : null;
    }

    private static string? ReadString(JsonElement? element, string name)
    {
        return element is { ValueKind: JsonValueKind.Object } value &&
            value.TryGetProperty(name, out var child) &&
            child.ValueKind == JsonValueKind.String
            ? child.GetString()?.Trim()
            : null;
    }

    private static string FirstString(JsonElement parameters, params string[] names)
    {
        if (parameters.ValueKind != JsonValueKind.Object)
        {
            return "";
        }

        return FirstNonEmpty(names.Select(name => ReadString(parameters, name)).ToArray());
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value)) ?? "";
    }

    private static int ReadLimit(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object ||
            !parameters.TryGetProperty("limit", out var value) ||
            value.ValueKind != JsonValueKind.Number ||
            !value.TryGetInt32(out var limit))
        {
            return MaxReturnedTurns;
        }

        return limit;
    }

    private static bool HasCursor(JsonElement parameters)
    {
        return parameters.ValueKind == JsonValueKind.Object &&
            parameters.TryGetProperty("cursor", out var cursor) &&
            cursor.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined;
    }
}

public sealed class NativeThreadHistoryException(string errorCode, string message) : Exception(message)
{
    public string ErrorCode { get; } = errorCode;
}

public sealed record ThreadTurnsListResult(ThreadTurnHistoryItem[] Data, string? NextCursor, bool RemodexJsonlFallback);

public sealed class ThreadTurnHistoryItem(
    string id,
    string threadId,
    string status,
    string? createdAt,
    string? timestamp,
    List<ThreadHistoryItem> items)
{
    public string Id { get; } = id;

    public string ThreadId { get; } = threadId;

    public string Status { get; set; } = status;

    public string? CreatedAt { get; } = createdAt;

    public string? Timestamp { get; } = timestamp;

    public List<ThreadHistoryItem> Items { get; } = items;
}

public sealed record ThreadHistoryItem(
    string Id,
    string Type,
    string Role,
    string Text,
    string? CreatedAt,
    string? Timestamp,
    string? Status,
    string? Command,
    string? Cwd,
    string? CallId,
    string? ToolName,
    string? Path,
    List<ThreadHistoryFileChange>? Changes);

public sealed record ThreadHistoryFileChange(
    string Path,
    string Kind,
    int Additions,
    int Deletions,
    string Diff);

internal sealed record ToolCallSnapshot(string ToolName, string ImagePath);

internal sealed class ApplyPatchChangeBuilder(string kind, string path)
{
    public string Kind { get; set; } = kind;

    public string Path { get; set; } = path;

    public string OriginalPath { get; } = path;

    public int Additions { get; set; }

    public int Deletions { get; set; }

    public List<string> BodyLines { get; } = [];
}
