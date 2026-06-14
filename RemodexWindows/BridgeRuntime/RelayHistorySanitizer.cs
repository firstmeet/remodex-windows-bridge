using System.Text.Json;
using System.Text.Json.Nodes;

namespace RemodexWindows.BridgeRuntime;

public static class RelayHistorySanitizer
{
    public const string ImageReferenceUrl = "remodex-history-image://inline-image-elided";

    public static string SanitizeNotificationForRelay(string payloadText)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(payloadText);
        }
        catch (JsonException)
        {
            return payloadText;
        }

        if (root is not JsonObject rootObject ||
            rootObject["params"] is not JsonObject parameters)
        {
            return payloadText;
        }

        return SanitizeLiveGeneratedImageParams(parameters)
            ? rootObject.ToJsonString()
            : payloadText;
    }

    public static string SanitizeForRelay(string payloadText, string requestMethod)
    {
        if (requestMethod is not ("thread/read" or "thread/resume" or "thread/turns/list"))
        {
            return payloadText;
        }

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(payloadText);
        }
        catch (JsonException)
        {
            return payloadText;
        }

        if (root is not JsonObject rootObject)
        {
            return payloadText;
        }

        var changed = requestMethod == "thread/turns/list"
            ? SanitizeTurnsList(rootObject)
            : SanitizeThreadRead(rootObject);
        return changed ? rootObject.ToJsonString() : payloadText;
    }

    private static bool SanitizeThreadRead(JsonObject root)
    {
        if (root["result"] is not JsonObject result ||
            result["thread"] is not JsonObject thread ||
            thread["turns"] is not JsonArray turns)
        {
            return false;
        }

        return SanitizeTurns(turns);
    }

    private static bool SanitizeTurnsList(JsonObject root)
    {
        if (root["result"] is not JsonObject result)
        {
            return false;
        }

        foreach (var key in new[] { "data", "items", "turns" })
        {
            if (result[key] is JsonArray turns)
            {
                return SanitizeTurns(turns);
            }
        }

        return false;
    }

    private static bool SanitizeTurns(JsonArray turns)
    {
        var changed = false;
        foreach (var turn in turns)
        {
            if (turn is JsonObject turnObject &&
                turnObject["items"] is JsonArray items &&
                SanitizeItems(items))
            {
                changed = true;
            }
        }

        return changed;
    }

    private static bool SanitizeItems(JsonArray items)
    {
        var changed = false;
        foreach (var item in items)
        {
            if (item is not JsonObject itemObject)
            {
                continue;
            }

            if (SanitizeGeneratedImageItem(itemObject))
            {
                changed = true;
            }

            if (itemObject["content"] is JsonArray content && SanitizeContentItems(content))
            {
                changed = true;
            }

            if (RemoveReplacementHistory(itemObject))
            {
                changed = true;
            }
        }

        return changed;
    }

    private static bool SanitizeGeneratedImageItem(JsonObject item)
    {
        var type = NormalizeToken(item["type"]?.GetValue<string>());
        if (type is not ("imagegeneration" or "imagegenerationcall" or "imagegenerationend" or "imageview"))
        {
            return false;
        }

        var changed = false;
        if (GeneratedImagePathForItem(item, "") is { Length: > 0 } generatedPath &&
            FirstNonEmptyString(item, "saved_path", "savedPath", "path", "file_path") is not { Length: > 0 })
        {
            item["saved_path"] = generatedPath;
            changed = true;
        }

        if (item["result"] is JsonValue resultValue &&
            resultValue.TryGetValue<string>(out var result) &&
            !string.IsNullOrWhiteSpace(result))
        {
            item.Remove("result");
            item["result_elided_for_relay"] = true;
            changed = true;
        }

        return changed;
    }

    private static bool SanitizeLiveGeneratedImageParams(JsonObject parameters)
    {
        var changed = false;
        var threadId = LiveGeneratedImageThreadId(parameters);

        if (parameters["item"] is JsonObject item && SanitizeGeneratedImagePayloadTree(item, threadId))
        {
            changed = true;
        }

        if (parameters["event"] is JsonObject eventObject && SanitizeGeneratedImagePayloadTree(eventObject, threadId))
        {
            changed = true;
        }

        if (SanitizeGeneratedImagePayloadTree(parameters, threadId))
        {
            changed = true;
        }

        return changed;
    }

    private static bool SanitizeGeneratedImagePayloadTree(JsonObject value, string threadId)
    {
        var changed = SanitizeGeneratedImagePayload(value, threadId);
        foreach (var key in new[] { "item", "payload", "data" })
        {
            if (value[key] is JsonObject child && SanitizeGeneratedImagePayloadTree(child, threadId))
            {
                changed = true;
            }
        }

        return changed;
    }

    private static bool SanitizeGeneratedImagePayload(JsonObject item, string threadId)
    {
        var type = NormalizeToken(item["type"]?.GetValue<string>());
        if (type is not ("imagegeneration" or "imagegenerationcall" or "imagegenerationend" or "imageview"))
        {
            return false;
        }

        var changed = false;
        var existingPath = FirstNonEmptyString(item, "saved_path", "savedPath", "path", "file_path");
        var generatedPath = existingPath;
        if (string.IsNullOrWhiteSpace(generatedPath))
        {
            generatedPath = GeneratedImagePathForItem(item, threadId);
            if (!string.IsNullOrWhiteSpace(generatedPath))
            {
                item["saved_path"] = generatedPath;
                changed = true;
            }
        }

        if (item["result"] is JsonValue resultValue &&
            resultValue.TryGetValue<string>(out var result) &&
            !string.IsNullOrWhiteSpace(result))
        {
            item.Remove("result");
            item["result_elided_for_relay"] = true;
            changed = true;
        }

        return changed;
    }

    private static bool SanitizeContentItems(JsonArray content)
    {
        var changed = false;
        foreach (var contentItem in content)
        {
            if (contentItem is not JsonObject item)
            {
                continue;
            }

            var type = NormalizeToken(item["type"]?.GetValue<string>());
            if (type is not ("image" or "localimage" or "inputimage" or "outputimage"))
            {
                continue;
            }

            if (!ContainsInlineImageDataUrl(item["url"]) &&
                !ContainsInlineImageDataUrl(item["image_url"]) &&
                !ContainsInlineImageDataUrl(item["path"]))
            {
                continue;
            }

            item.Remove("image_url");
            item.Remove("path");
            item["url"] = ImageReferenceUrl;
            changed = true;
        }

        return changed;
    }

    private static bool RemoveReplacementHistory(JsonObject item)
    {
        var changed = false;
        if (item.Remove("replacement_history"))
        {
            changed = true;
        }

        if (item.Remove("replacementHistory"))
        {
            changed = true;
        }

        if (item["payload"] is JsonObject payload)
        {
            if (payload.Remove("replacement_history"))
            {
                changed = true;
            }

            if (payload.Remove("replacementHistory"))
            {
                changed = true;
            }
        }

        return changed;
    }

    private static bool ContainsInlineImageDataUrl(JsonNode? value)
    {
        if (value is JsonValue jsonValue)
        {
            return jsonValue.TryGetValue<string>(out var text) &&
                text.TrimStart().StartsWith("data:image", StringComparison.OrdinalIgnoreCase);
        }

        if (value is JsonArray array)
        {
            return array.Any(ContainsInlineImageDataUrl);
        }

        if (value is JsonObject obj)
        {
            return obj.Any(property => ContainsInlineImageDataUrl(property.Value));
        }

        return false;
    }

    private static string LiveGeneratedImageThreadId(JsonObject parameters)
    {
        var direct = FirstNonEmptyString(parameters, "threadId", "thread_id", "conversationId", "conversation_id");
        if (!string.IsNullOrWhiteSpace(direct))
        {
            return direct;
        }

        foreach (var key in new[] { "event", "item" })
        {
            if (parameters[key] is JsonObject child)
            {
                var nested = FirstNonEmptyString(child, "threadId", "thread_id", "conversationId", "conversation_id");
                if (!string.IsNullOrWhiteSpace(nested))
                {
                    return nested;
                }
            }
        }

        return "";
    }

    private static string GeneratedImagePathForItem(JsonObject item, string threadId)
    {
        var resolvedThreadId = FirstNonEmptyString(
            item,
            ["threadId", "thread_id", "conversationId", "conversation_id"],
            threadId);
        if (string.IsNullOrWhiteSpace(resolvedThreadId))
        {
            return "";
        }

        var type = NormalizeToken(item["type"]?.GetValue<string>());
        var callId = type == "imagegenerationend"
            ? FirstNonEmptyString(item, "call_id", "callId", "itemId", "item_id", "id")
            : FirstNonEmptyString(item, "id", "call_id", "callId", "itemId", "item_id");
        return string.IsNullOrWhiteSpace(callId)
            ? ""
            : Path.Combine(CodexGeneratedImagesRoot(), resolvedThreadId, $"{callId}.png");
    }

    private static string FirstNonEmptyString(JsonObject obj, params string[] keys)
    {
        return FirstNonEmptyString(obj, keys, fallback: "");
    }

    private static string FirstNonEmptyString(JsonObject obj, string[] keys, string fallback)
    {
        foreach (var key in keys)
        {
            if (obj[key] is JsonValue value &&
                value.TryGetValue<string>(out var text) &&
                !string.IsNullOrWhiteSpace(text))
            {
                return text.Trim();
            }
        }

        return fallback;
    }

    private static string CodexGeneratedImagesRoot()
    {
        var codexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (string.IsNullOrWhiteSpace(codexHome))
        {
            codexHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        }

        return Path.Combine(codexHome, "generated_images");
    }

    private static string NormalizeToken(string? value)
    {
        return string.IsNullOrWhiteSpace(value)
            ? ""
            : new string(value.ToLowerInvariant().Where(static ch => ch is not ('_' or '-' or ' ')).ToArray());
    }
}
