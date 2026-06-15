using System.Text.Json;

namespace RemodexWindows.BridgeRuntime;

public sealed class LocalJsonRpcHandler(
    NativeGitService? gitService = null,
    NativeWorkspaceService? workspaceService = null,
    NativeDesktopService? desktopService = null,
    NativeAccountService? accountService = null,
    NativeNotificationsService? notificationsService = null,
    NativeVoiceService? voiceService = null,
    NativeProjectService? projectService = null,
    NativePetService? petService = null,
    NativeThreadContextService? threadContextService = null,
    NativeThreadHistoryService? threadHistoryService = null,
    NativeThreadListService? threadListService = null)
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };
    private readonly NativeGitService _gitService = gitService ?? new NativeGitService();
    private readonly NativeWorkspaceService _workspaceService = workspaceService ?? new NativeWorkspaceService();
    private readonly NativeDesktopService _desktopService = desktopService ?? new NativeDesktopService();
    private readonly NativeAccountService _accountService = accountService ?? new NativeAccountService();
    private readonly NativeNotificationsService _notificationsService = notificationsService ?? new NativeNotificationsService();
    private readonly NativeVoiceService _voiceService = voiceService ?? new NativeVoiceService();
    private readonly NativeProjectService _projectService = projectService ?? new NativeProjectService();
    private readonly NativePetService _petService = petService ?? new NativePetService();
    private readonly NativeThreadContextService _threadContextService = threadContextService ?? new NativeThreadContextService();
    private readonly NativeThreadHistoryService _threadHistoryService = threadHistoryService ?? new NativeThreadHistoryService();
    private readonly NativeThreadListService _threadListService = threadListService ?? new NativeThreadListService();

    public bool CanHandle(string payloadText)
    {
        return TryReadMethod(payloadText, out var method) && IsLocalMethod(method);
    }

    public async Task<string?> HandleAsync(string payloadText, CancellationToken cancellationToken)
    {
        return await HandleAsync(payloadText, null, cancellationToken);
    }

    public async Task<string?> HandleAsync(string payloadText, CodexRequestClient? codexClient, CancellationToken cancellationToken)
    {
        if (!TryReadRequest(payloadText, out var request))
        {
            return null;
        }

        if (!IsLocalMethod(request.Method))
        {
            return null;
        }

        try
        {
            var result = await HandleMethodAsync(request.Method, request.Params, codexClient, cancellationToken);
            return JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["id"] = request.Id,
                ["result"] = result,
            }, JsonOptions);
        }
        catch (NativeGitException ex)
        {
            return JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["id"] = request.Id,
                ["error"] = new
                {
                    code = -32000,
                    message = ex.Message,
                    data = new { errorCode = ex.ErrorCode },
                },
            }, JsonOptions);
        }
        catch (NativeWorkspaceException ex)
        {
            return JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["id"] = request.Id,
                ["error"] = new
                {
                    code = -32000,
                    message = ex.Message,
                    data = new { errorCode = ex.ErrorCode },
                },
            }, JsonOptions);
        }
        catch (NativeDesktopException ex)
        {
            return JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["id"] = request.Id,
                ["error"] = new
                {
                    code = -32000,
                    message = ex.Message,
                    data = new { errorCode = ex.ErrorCode },
                },
            }, JsonOptions);
        }
        catch (NativeAccountException ex)
        {
            return JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["id"] = request.Id,
                ["error"] = new
                {
                    code = -32000,
                    message = ex.Message,
                    data = new { errorCode = ex.ErrorCode },
                },
            }, JsonOptions);
        }
        catch (NativeNotificationsException ex)
        {
            return JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["id"] = request.Id,
                ["error"] = new
                {
                    code = -32000,
                    message = ex.Message,
                    data = new { errorCode = ex.ErrorCode },
                },
            }, JsonOptions);
        }
        catch (NativeVoiceException ex)
        {
            return JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["id"] = request.Id,
                ["error"] = new
                {
                    code = -32000,
                    message = ex.Message,
                    data = new { errorCode = ex.ErrorCode },
                },
            }, JsonOptions);
        }
        catch (NativeProjectException ex)
        {
            return JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["id"] = request.Id,
                ["error"] = new
                {
                    code = -32000,
                    message = ex.Message,
                    data = new { errorCode = ex.ErrorCode },
                },
            }, JsonOptions);
        }
        catch (NativePetException ex)
        {
            return JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["id"] = request.Id,
                ["error"] = new
                {
                    code = -32000,
                    message = ex.Message,
                    data = new { errorCode = ex.ErrorCode },
                },
            }, JsonOptions);
        }
        catch (NativeThreadContextException ex)
        {
            return JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["id"] = request.Id,
                ["error"] = new
                {
                    code = -32000,
                    message = ex.Message,
                    data = new { errorCode = ex.ErrorCode },
                },
            }, JsonOptions);
        }
        catch (NativeThreadHistoryException ex)
        {
            return JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["id"] = request.Id,
                ["error"] = new
                {
                    code = -32000,
                    message = ex.Message,
                    data = new { errorCode = ex.ErrorCode },
                },
            }, JsonOptions);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["id"] = request.Id,
                ["error"] = new
                {
                    code = -32000,
                    message = ex.Message,
                    data = new { errorCode = "bridge_error" },
                },
            }, JsonOptions);
        }
    }

    private Task<object?> HandleMethodAsync(string method, JsonElement parameters, CodexRequestClient? codexClient, CancellationToken cancellationToken)
    {
        if (method == "thread/name/set")
        {
            return Task.FromResult<object?>(ReadThreadNameSetResult(parameters));
        }

        if (method == "thread/generateTitle")
        {
            return Task.FromResult<object?>(GenerateThreadTitle(parameters));
        }

        return method switch
        {
            "workspace/readFile" => Wrap(_workspaceService.ReadFileAsync(parameters, cancellationToken)),
            "workspace/readImage" => Wrap(_workspaceService.ReadImageAsync(parameters, cancellationToken)),
            "workspace/revertPatchPreview" => Wrap(_workspaceService.RevertPatchPreviewAsync(parameters, cancellationToken)),
            "workspace/revertPatchApply" => Wrap(_workspaceService.RevertPatchApplyAsync(parameters, cancellationToken)),
            "workspace/revertPatchBatchPreview" => Wrap(_workspaceService.RevertPatchBatchPreviewAsync(parameters, cancellationToken)),
            "workspace/revertPatchBatchApply" => Wrap(_workspaceService.RevertPatchBatchApplyAsync(parameters, cancellationToken)),
            "workspace/checkpointCapture" => Wrap(_workspaceService.CheckpointCaptureAsync(parameters, cancellationToken)),
            "workspace/checkpointCopy" => Wrap(_workspaceService.CheckpointCopyAsync(parameters, cancellationToken)),
            "workspace/checkpointDiff" => Wrap(_workspaceService.CheckpointDiffAsync(parameters, cancellationToken)),
            "workspace/checkpointRestorePreview" => Wrap(_workspaceService.CheckpointRestorePreviewAsync(parameters, cancellationToken)),
            "workspace/checkpointRestoreApply" => Wrap(_workspaceService.CheckpointRestoreApplyAsync(parameters, cancellationToken)),
            "project/quickLocations" => Wrap(_projectService.QuickLocationsAsync(cancellationToken)),
            "project/projectlessRoots" => Wrap(_projectService.ProjectlessRootsAsync(cancellationToken)),
            "project/listDirectory" => Wrap(_projectService.ListDirectoryAsync(parameters, cancellationToken)),
            "project/searchDirectories" => Wrap(_projectService.SearchDirectoriesAsync(parameters, cancellationToken)),
            "project/validatePath" => Wrap(_projectService.ValidatePathAsync(parameters, cancellationToken)),
            "project/createDirectory" => Wrap(_projectService.CreateDirectoryAsync(parameters, cancellationToken)),
            "project/createRootlessChatRoot" => Wrap(_projectService.CreateRootlessChatRootAsync(parameters, cancellationToken)),
            "pet/list" => Wrap(_petService.ListAsync(parameters, cancellationToken)),
            "custom-avatars" => Wrap(_petService.ListAsync(parameters, cancellationToken)),
            "pet/read" => Wrap(_petService.ReadAsync(parameters, cancellationToken)),
            "custom-avatar/read" => Wrap(_petService.ReadAsync(parameters, cancellationToken)),
            "thread/list" => Wrap(_threadListService.ListAsync(parameters, codexClient, cancellationToken)),
            "thread/contextWindow/read" => Wrap(_threadContextService.ReadAsync(parameters, cancellationToken)),
            "thread/turns/list" => Wrap(_threadHistoryService.ReadTurnsListAsync(parameters, codexClient, cancellationToken)),
            "desktop/continueOnDesktop" => Wrap(_desktopService.ContinueOnDesktopAsync(parameters, cancellationToken)),
            "desktop/continueOnMac" => Wrap(_desktopService.ContinueOnDesktopAsync(parameters, cancellationToken)),
            "desktop/wakeDisplay" => Wrap(_desktopService.WakeDisplayAsync(cancellationToken)),
            "desktop/preferences/read" => Wrap(_desktopService.ReadPreferencesAsync(cancellationToken)),
            "desktop/preferences/update" => Wrap(_desktopService.UpdatePreferencesAsync(parameters, cancellationToken)),
            "desktop/bridge/updateAndRestart" => Wrap(_desktopService.UpdateAndRestartAsync(cancellationToken)),
            "account/status/read" => Wrap(_accountService.ReadStatusAsync(codexClient, cancellationToken)),
            "getAuthStatus" => Wrap(_accountService.ReadStatusAsync(codexClient, cancellationToken)),
            "account/rateLimits/read" => Wrap(_accountService.ReadRateLimitsAsync(parameters, codexClient, cancellationToken)),
            "account/login/start" => Wrap(_accountService.StartLoginAsync(parameters, codexClient, cancellationToken)),
            "account/login/cancel" => Wrap(_accountService.CancelLoginAsync(parameters, codexClient, cancellationToken)),
            "account/login/complete" => Wrap(_accountService.CompleteLoginAsync(parameters, codexClient, cancellationToken)),
            "account/logout" => Wrap(_accountService.LogoutAsync(parameters, codexClient, cancellationToken)),
            "account/login/openOnMac" => Wrap(_accountService.OpenLoginOnWindowsAsync(parameters, cancellationToken)),
            "voice/resolveAuth" => Wrap(_accountService.ResolveVoiceAuthAsync(codexClient, cancellationToken)),
            "voice/transcribe" => Wrap(_voiceService.TranscribeAsync(parameters, codexClient, cancellationToken)),
            "notifications/push/register" => Wrap(_notificationsService.RegisterPushAsync(parameters, cancellationToken)),
            "git/status" => Wrap(_gitService.StatusAsync(parameters, cancellationToken)),
            "git/init" => Wrap(_gitService.InitAsync(parameters, cancellationToken)),
            "git/diff" => Wrap(_gitService.DiffAsync(parameters, cancellationToken)),
            "git/commit" => Wrap(_gitService.CommitAsync(parameters, cancellationToken)),
            "git/generateCommitMessage" => Wrap(_gitService.GenerateCommitMessageAsync(parameters, cancellationToken)),
            "git/push" => Wrap(_gitService.PushAsync(parameters, cancellationToken)),
            "git/pull" => Wrap(_gitService.PullAsync(parameters, cancellationToken)),
            "git/runStackedAction" => Wrap(_gitService.RunStackedActionAsync(parameters, cancellationToken)),
            "git/branches" => Wrap(_gitService.BranchesAsync(parameters, cancellationToken)),
            "git/branchesWithStatus" => Wrap(_gitService.BranchesWithStatusAsync(parameters, cancellationToken)),
            "git/checkout" => Wrap(_gitService.CheckoutAsync(parameters, cancellationToken)),
            "git/createBranch" => Wrap(_gitService.CreateBranchAsync(parameters, cancellationToken)),
            "git/createWorktree" => Wrap(_gitService.CreateWorktreeAsync(parameters, cancellationToken)),
            "git/createManagedWorktree" => Wrap(_gitService.CreateManagedWorktreeAsync(parameters, cancellationToken)),
            "git/transferManagedHandoff" => Wrap(_gitService.TransferManagedHandoffAsync(parameters, cancellationToken)),
            "git/removeWorktree" => Wrap(_gitService.RemoveWorktreeAsync(parameters, cancellationToken)),
            "git/log" => Wrap(_gitService.LogAsync(parameters, cancellationToken)),
            "git/stash" => Wrap(_gitService.StashAsync(parameters, cancellationToken)),
            "git/stashPop" => Wrap(_gitService.StashPopAsync(parameters, cancellationToken)),
            "git/resetToRemote" => Wrap(_gitService.ResetToRemoteAsync(parameters, cancellationToken)),
            "git/remoteUrl" => Wrap(_gitService.RemoteUrlAsync(parameters, cancellationToken)),
            "git/generatePullRequestDraft" => Wrap(_gitService.GeneratePullRequestDraftAsync(parameters, cancellationToken)),
            "git/createPullRequest" => Wrap(_gitService.CreatePullRequestAsync(parameters, cancellationToken)),
            _ => throw new NativeGitException("unknown_method", $"Unknown local bridge method: {method}"),
        };
    }

    private static async Task<object?> Wrap<T>(Task<T> task)
    {
        return await task;
    }

    private static object ReadThreadNameSetResult(JsonElement parameters)
    {
        var threadId = FirstString(parameters, "threadId", "thread_id", "conversationId", "conversation_id");
        var name = FirstString(parameters, "name", "threadName", "thread_name", "title");
        if (string.IsNullOrWhiteSpace(threadId))
        {
            throw new NativeGitException("missing_thread_id", "A thread ID is required to rename a thread.");
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            throw new NativeGitException("missing_thread_name", "A thread name is required.");
        }

        return new
        {
            threadId,
            thread_id = threadId,
            name,
            title = name,
        };
    }

    private static object GenerateThreadTitle(JsonElement parameters)
    {
        var message = FirstString(parameters, "message", "firstMessage", "prompt", "text");
        var title = BuildThreadTitleFallback(message);
        return new { title };
    }

    private static string BuildThreadTitleFallback(string message)
    {
        var words = message
            .Replace("`", " ", StringComparison.Ordinal)
            .Replace("*", " ", StringComparison.Ordinal)
            .Replace("_", " ", StringComparison.Ordinal)
            .Replace("#", " ", StringComparison.Ordinal)
            .Replace("\"", " ", StringComparison.Ordinal)
            .Replace("'", " ", StringComparison.Ordinal)
            .Split([' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(static word => word.Trim('.', '!', '?', ';', ':', ',', '，', '。', '！', '？', '；', '：', '“', '”', '‘', '’'))
            .Where(static word => !string.IsNullOrWhiteSpace(word))
            .Take(4)
            .ToArray();
        var title = words.Length == 0 ? "New Thread" : string.Join(" ", words);
        return char.ToUpperInvariant(title[0]) + title[1..];
    }

    private static bool IsLocalMethod(string method)
    {
        return method is
            "workspace/readFile" or
            "workspace/readImage" or
            "workspace/revertPatchPreview" or
            "workspace/revertPatchApply" or
            "workspace/revertPatchBatchPreview" or
            "workspace/revertPatchBatchApply" or
            "workspace/checkpointCapture" or
            "workspace/checkpointCopy" or
            "workspace/checkpointDiff" or
            "workspace/checkpointRestorePreview" or
            "workspace/checkpointRestoreApply" or
            "project/quickLocations" or
            "project/projectlessRoots" or
            "project/listDirectory" or
            "project/searchDirectories" or
            "project/validatePath" or
            "project/createDirectory" or
            "project/createRootlessChatRoot" or
            "pet/list" or
            "custom-avatars" or
            "pet/read" or
            "custom-avatar/read" or
            "thread/list" or
            "thread/contextWindow/read" or
            "thread/turns/list" or
            "desktop/continueOnDesktop" or
            "desktop/continueOnMac" or
            "desktop/wakeDisplay" or
            "desktop/preferences/read" or
            "desktop/preferences/update" or
            "desktop/bridge/updateAndRestart" or
            "account/status/read" or
            "getAuthStatus" or
            "account/rateLimits/read" or
            "account/login/start" or
            "account/login/cancel" or
            "account/login/complete" or
            "account/logout" or
            "account/login/openOnMac" or
            "voice/resolveAuth" or
            "voice/transcribe" or
            "notifications/push/register" or
            "git/status" or
            "git/init" or
            "git/diff" or
            "git/commit" or
            "git/generateCommitMessage" or
            "git/push" or
            "git/pull" or
            "git/runStackedAction" or
            "git/branches" or
            "git/branchesWithStatus" or
            "git/checkout" or
            "git/createBranch" or
            "git/createWorktree" or
            "git/createManagedWorktree" or
            "git/transferManagedHandoff" or
            "git/removeWorktree" or
            "git/log" or
            "git/stash" or
            "git/stashPop" or
            "git/resetToRemote" or
            "git/remoteUrl" or
            "git/generatePullRequestDraft" or
            "git/createPullRequest" or
            "thread/generateTitle" or
            "thread/name/set";
    }

    private static bool TryReadMethod(string payloadText, out string method)
    {
        method = "";
        try
        {
            using var document = JsonDocument.Parse(payloadText);
            if (document.RootElement.TryGetProperty("method", out var methodElement) &&
                methodElement.ValueKind == JsonValueKind.String)
            {
                method = methodElement.GetString()?.Trim() ?? "";
                return !string.IsNullOrWhiteSpace(method);
            }
        }
        catch (JsonException)
        {
        }

        return false;
    }

    private static bool TryReadRequest(string payloadText, out LocalJsonRpcRequest request)
    {
        request = new LocalJsonRpcRequest(null, "", default);
        try
        {
            using var document = JsonDocument.Parse(payloadText);
            var root = document.RootElement;
            if (!root.TryGetProperty("method", out var methodElement) ||
                methodElement.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var id = root.TryGetProperty("id", out var idElement)
                ? JsonSerializer.Deserialize<object?>(idElement.GetRawText())
                : null;
            var parameters = root.TryGetProperty("params", out var paramsElement)
                ? paramsElement.Clone()
                : JsonDocument.Parse("{}").RootElement.Clone();
            request = new LocalJsonRpcRequest(id, methodElement.GetString()?.Trim() ?? "", parameters);
            return !string.IsNullOrWhiteSpace(request.Method);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string FirstString(JsonElement parameters, params string[] names)
    {
        foreach (var name in names)
        {
            if (parameters.ValueKind == JsonValueKind.Object &&
                parameters.TryGetProperty(name, out var value) &&
                value.ValueKind == JsonValueKind.String)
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

    private sealed record LocalJsonRpcRequest(object? Id, string Method, JsonElement Params);
}
