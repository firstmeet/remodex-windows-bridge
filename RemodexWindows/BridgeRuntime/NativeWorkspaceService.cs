using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RemodexWindows.BridgeRuntime;

public sealed class NativeWorkspaceService
{
    private const long MaxTextFileReadBytes = 2 * 1024 * 1024;
    private const long MaxImageReadBytes = 8 * 1024 * 1024;
    private const long MaxImagePreviewReadBytes = 2 * 1024 * 1024;
    private const int BinarySniffBytes = 8 * 1024;
    private const int MinImagePreviewPixelDimension = 128;
    private const int MaxImagePreviewPixelDimension = 3200;
    private const string CheckpointRefsPrefix = "refs/remodex/checkpoints";
    private static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(30);
    private static readonly IReadOnlyDictionary<string, string> MimeTypesByExtension = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".png"] = "image/png",
        [".svg"] = "image/svg+xml",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
        [".bmp"] = "image/bmp",
        [".heic"] = "image/heic",
        [".heif"] = "image/heif",
    };

    public async Task<WorkspaceTextFileResult> ReadFileAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var cwd = ResolveWorkspaceCwd(parameters);
        var requestedPath = FirstString(parameters, "path", "filePath", "localPath");
        if (string.IsNullOrWhiteSpace(requestedPath))
        {
            throw new NativeWorkspaceException("missing_file_path", "The request must include a file path.");
        }

        var workspaceRoot = await ResolveReadableWorkspaceRootAsync(cwd, cancellationToken);
        var filePath = await ResolveWorkspaceTextFilePathAsync(cwd, requestedPath, workspaceRoot, cancellationToken);
        var info = new FileInfo(filePath);
        if (!info.Exists)
        {
            throw new NativeWorkspaceException("file_not_found", "The file no longer exists on this Windows PC.");
        }

        if (info.Length > MaxTextFileReadBytes)
        {
            throw new NativeWorkspaceException("file_too_large", "This file is too large to send to the phone. Open it on the PC or ask for a smaller section.");
        }

        var result = new WorkspaceTextFileResult(
            Path: info.FullName,
            FileName: info.Name,
            ByteLength: info.Length,
            MtimeMs: new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds(),
            Encoding: "utf-8",
            Content: null,
            LineCount: null,
            NotModified: null);
        if (Bool(parameters, "metadataOnly") || IsExplicitFalse(parameters, "includeContent"))
        {
            return result;
        }

        if (IsUnchangedTextRead(parameters, info))
        {
            return result with { NotModified = true };
        }

        var data = await File.ReadAllBytesAsync(info.FullName, cancellationToken);
        var content = DecodeUtf8Text(data);
        return result with
        {
            Content = content,
            LineCount = CountLines(content),
        };
    }

    public async Task<WorkspaceImageResult> ReadImageAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var requestedPath = FirstString(parameters, "path", "filePath", "localPath");
        if (string.IsNullOrWhiteSpace(requestedPath))
        {
            throw new NativeWorkspaceException("missing_image_path", "The request must include an image path.");
        }

        var cwd = FirstString(parameters, "cwd", "currentWorkingDirectory");
        var imagePath = await ResolveAllowedImagePathAsync(
            string.IsNullOrWhiteSpace(cwd) ? null : Path.GetFullPath(cwd),
            requestedPath,
            cancellationToken);
        var info = new FileInfo(imagePath);
        if (!info.Exists)
        {
            throw new NativeWorkspaceException("image_not_found", "The image no longer exists on this Windows PC.");
        }

        var maxPixelDimension = NormalizedPreviewPixelDimension(parameters);
        if (info.Length > MaxImageReadBytes && maxPixelDimension is null)
        {
            throw new NativeWorkspaceException("image_too_large", "This image is too large to send to the phone.");
        }

        var mimeType = await MimeTypeForAsync(info.FullName, cancellationToken) ?? throw new NativeWorkspaceException("unsupported_image_type", "This file is not a supported image type.");
        var result = new WorkspaceImageResult(
            Path: info.FullName,
            FileName: info.Name,
            MimeType: mimeType,
            ByteLength: info.Length,
            MtimeMs: new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds(),
            PreviewMaxPixelDimension: maxPixelDimension,
            DataByteLength: null,
            DataBase64: null,
            NotModified: null);
        if (Bool(parameters, "metadataOnly") || IsExplicitFalse(parameters, "includeData"))
        {
            return result;
        }

        if (IsUnchangedImageRead(parameters, info, maxPixelDimension))
        {
            return result with { NotModified = true };
        }

        var data = await ReadImageDataAsync(info.FullName, mimeType, maxPixelDimension, cancellationToken);
        return result with
        {
            MimeType = data.MimeType,
            DataByteLength = data.Length,
            DataBase64 = Convert.ToBase64String(data.Bytes),
        };
    }

    public async Task<WorkspacePatchPreviewResult> RevertPatchPreviewAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var cwd = ResolveWorkspaceCwd(parameters);
        var repoRoot = await ResolveRepoRootAsync(cwd, cancellationToken);
        var patch = ReadPatch(parameters);
        var analysis = AnalyzeUnifiedPatch(patch);
        var stagedFiles = await FindStagedTargetedFilesAsync(repoRoot, analysis.AffectedFiles, cancellationToken);
        if (analysis.UnsupportedReasons.Count > 0 || stagedFiles.Count > 0)
        {
            return WorkspacePatchPreviewResult.NotRevertable(analysis.AffectedFiles, analysis.UnsupportedReasons, stagedFiles);
        }

        var check = await GitApplyReverseAsync(repoRoot, patch, checkOnly: true, cancellationToken);
        var conflicts = check.ExitCode == 0 ? [] : ParseApplyConflicts(FirstNonEmpty(check.Stderr, check.Stdout, "Patch does not apply."));
        return new WorkspacePatchPreviewResult(
            CanApply: check.ExitCode == 0,
            CanRevert: check.ExitCode == 0 && conflicts.Count == 0,
            AffectedFiles: analysis.AffectedFiles,
            Conflicts: conflicts,
            UnsupportedReasons: [],
            StagedFiles: stagedFiles,
            Summary: check.ExitCode == 0 ? "Patch can be reversed cleanly." : "Patch cannot be reversed cleanly.");
    }

    public async Task<WorkspacePatchApplyResult> RevertPatchApplyAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var cwd = ResolveWorkspaceCwd(parameters);
        var repoRoot = await ResolveRepoRootAsync(cwd, cancellationToken);
        var patch = ReadPatch(parameters);
        var preview = await RevertPatchPreviewAsync(parameters, cancellationToken);
        if (!preview.CanRevert)
        {
            return WorkspacePatchApplyResult.NotReverted(preview.Conflicts, preview.UnsupportedReasons, preview.StagedFiles);
        }

        var apply = await GitApplyReverseAsync(repoRoot, patch, checkOnly: false, cancellationToken);
        if (apply.ExitCode != 0)
        {
            return WorkspacePatchApplyResult.NotReverted(ParseApplyConflicts(FirstNonEmpty(apply.Stderr, apply.Stdout, "Patch does not apply.")), [], [], await ReadGitStatusAsync(repoRoot, cancellationToken));
        }

        await ResetTargetedFilesIndexAsync(repoRoot, preview.AffectedFiles, cancellationToken);
        return new WorkspacePatchApplyResult(
            Success: true,
            RevertedFiles: preview.AffectedFiles,
            Conflicts: [],
            UnsupportedReasons: [],
            StagedFiles: [],
            Summary: "Patch reverted.",
            Status: await ReadGitStatusAsync(repoRoot, cancellationToken));
    }

    public async Task<WorkspacePatchPreviewResult> RevertPatchBatchPreviewAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var cwd = ResolveWorkspaceCwd(parameters);
        var repoRoot = await ResolveRepoRootAsync(cwd, cancellationToken);
        var patches = ReadPatchBatch(parameters);
        var analyses = patches.Select(static patch => AnalyzeUnifiedPatch(patch.PatchText)).ToArray();
        var affectedFiles = UniqueSorted(analyses.SelectMany(static analysis => analysis.AffectedFiles));
        var unsupportedReasons = UniqueSorted(analyses.SelectMany(static analysis => analysis.UnsupportedReasons));
        var stagedFiles = await FindStagedTargetedFilesAsync(repoRoot, affectedFiles, cancellationToken);
        var patchResults = patches.Select((patch, index) => new WorkspacePatchResult(
            patch.Id,
            CanRevert: analyses[index].UnsupportedReasons.Count == 0 && unsupportedReasons.Count == 0 && stagedFiles.Count == 0,
            Applied: null,
            UnsupportedReasons: analyses[index].UnsupportedReasons)).ToArray();

        if (unsupportedReasons.Count > 0 || stagedFiles.Count > 0)
        {
            return WorkspacePatchPreviewResult.NotRevertable(affectedFiles, unsupportedReasons, stagedFiles, patchResults);
        }

        var sequenceCheck = await PreviewReversePatchSequenceAsync(repoRoot, patches, affectedFiles, cancellationToken);
        var conflicts = sequenceCheck.ExitCode == 0 ? [] : ParseApplyConflicts(FirstNonEmpty(sequenceCheck.Stderr, sequenceCheck.Stdout, "Patch batch does not apply."));
        return new WorkspacePatchPreviewResult(
            CanApply: sequenceCheck.ExitCode == 0,
            CanRevert: sequenceCheck.ExitCode == 0 && conflicts.Count == 0,
            AffectedFiles: affectedFiles,
            Conflicts: conflicts,
            UnsupportedReasons: [],
            StagedFiles: stagedFiles,
            Summary: sequenceCheck.ExitCode == 0 ? "Patch batch can be reversed cleanly." : "Patch batch cannot be reversed cleanly.",
            PatchResults: patches.Select(patch => new WorkspacePatchResult(patch.Id, sequenceCheck.ExitCode == 0 && conflicts.Count == 0, null, [])).ToArray());
    }

    public async Task<WorkspacePatchApplyResult> RevertPatchBatchApplyAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var cwd = ResolveWorkspaceCwd(parameters);
        var repoRoot = await ResolveRepoRootAsync(cwd, cancellationToken);
        var patches = ReadPatchBatch(parameters);
        var preview = await RevertPatchBatchPreviewAsync(parameters, cancellationToken);
        if (!preview.CanRevert)
        {
            return WorkspacePatchApplyResult.NotReverted(preview.Conflicts, preview.UnsupportedReasons, preview.StagedFiles, patchResults: preview.PatchResults);
        }

        var applyResult = await ApplyReversePatchSequenceAsync(repoRoot, patches, preview.AffectedFiles, cancellationToken);
        if (applyResult.ExitCode != 0)
        {
            return WorkspacePatchApplyResult.NotReverted(
                ParseApplyConflicts(FirstNonEmpty(applyResult.Stderr, applyResult.Stdout, "Patch batch does not apply.")),
                [],
                [],
                await ReadGitStatusAsync(repoRoot, cancellationToken),
                patches.Select(patch => new WorkspacePatchResult(patch.Id, null, applyResult.AppliedPatchIds.Contains(patch.Id), [])).ToArray());
        }

        await ResetTargetedFilesIndexAsync(repoRoot, preview.AffectedFiles, cancellationToken);
        return new WorkspacePatchApplyResult(
            Success: true,
            RevertedFiles: preview.AffectedFiles,
            Conflicts: [],
            UnsupportedReasons: [],
            StagedFiles: [],
            Summary: "Patch batch reverted.",
            Status: await ReadGitStatusAsync(repoRoot, cancellationToken),
            PatchResults: patches.Select(patch => new WorkspacePatchResult(patch.Id, null, true, [])).ToArray());
    }

    public async Task<WorkspaceCheckpointCaptureResult> CheckpointCaptureAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var cwd = ResolveWorkspaceCwd(parameters);
        var repoRoot = await ResolveRepoRootAsync(cwd, cancellationToken);
        var checkpoint = ResolveCheckpointDescriptor(parameters);
        var commit = await CaptureGitCheckpointAsync(repoRoot, checkpoint.Ref, cancellationToken);
        return new WorkspaceCheckpointCaptureResult(
            RepoRoot: repoRoot,
            CheckpointRef: checkpoint.Ref,
            CheckpointKind: checkpoint.Kind,
            Commit: commit,
            ThreadId: checkpoint.ThreadId,
            TurnId: checkpoint.TurnId,
            MessageId: checkpoint.MessageId,
            Copied: null,
            SourceCheckpointRef: null);
    }

    public async Task<WorkspaceCheckpointCaptureResult> CheckpointCopyAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var cwd = ResolveWorkspaceCwd(parameters);
        var repoRoot = await ResolveRepoRootAsync(cwd, cancellationToken);
        var sourceRef = ResolveCheckpointRef(parameters, "source");
        var target = ResolveCheckpointDescriptor(parameters, "target");
        var sourceCommit = await ResolveCheckpointCommitAsync(repoRoot, sourceRef, cancellationToken);
        if (string.IsNullOrWhiteSpace(sourceCommit))
        {
            return new WorkspaceCheckpointCaptureResult(
                RepoRoot: repoRoot,
                CheckpointRef: target.Ref,
                CheckpointKind: target.Kind,
                Commit: null,
                ThreadId: target.ThreadId,
                TurnId: target.TurnId,
                MessageId: target.MessageId,
                Copied: false,
                SourceCheckpointRef: sourceRef);
        }

        await GitAsync(repoRoot, "", cancellationToken, "update-ref", target.Ref, sourceCommit);
        return new WorkspaceCheckpointCaptureResult(
            RepoRoot: repoRoot,
            CheckpointRef: target.Ref,
            CheckpointKind: target.Kind,
            Commit: sourceCommit,
            ThreadId: target.ThreadId,
            TurnId: target.TurnId,
            MessageId: target.MessageId,
            Copied: true,
            SourceCheckpointRef: sourceRef);
    }

    public async Task<WorkspaceCheckpointDiffResult> CheckpointDiffAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var cwd = ResolveWorkspaceCwd(parameters);
        var repoRoot = await ResolveRepoRootAsync(cwd, cancellationToken);
        var fromRef = ResolveCheckpointRef(parameters, "from");
        var toRef = ResolveCheckpointRef(parameters, "to");
        var fromCommit = await ResolveCheckpointCommitAsync(repoRoot, fromRef, cancellationToken);
        var toCommit = await ResolveCheckpointCommitAsync(repoRoot, toRef, cancellationToken);
        if (string.IsNullOrWhiteSpace(fromCommit) || string.IsNullOrWhiteSpace(toCommit))
        {
            throw new NativeWorkspaceException("checkpoint_missing", "One of the requested workspace checkpoints is unavailable.");
        }

        var diff = await GitAsync(repoRoot, "", cancellationToken, "diff", "--patch", "--minimal", "--no-color", fromCommit, toCommit);
        return new WorkspaceCheckpointDiffResult(repoRoot, fromRef, toRef, diff.Stdout);
    }

    public async Task<WorkspaceCheckpointRestorePreviewResult> CheckpointRestorePreviewAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var cwd = ResolveWorkspaceCwd(parameters);
        var repoRoot = await ResolveRepoRootAsync(cwd, cancellationToken);
        var checkpointRef = ResolveCheckpointRef(parameters, "target");
        var commit = await ResolveCheckpointCommitAsync(repoRoot, checkpointRef, cancellationToken);
        if (string.IsNullOrWhiteSpace(commit))
        {
            throw new NativeWorkspaceException("checkpoint_missing", "The requested workspace checkpoint is unavailable.");
        }

        var changedFiles = await ChangedFilesAgainstCommitAsync(repoRoot, commit, cancellationToken);
        var stagedFiles = await StagedFilesInRepoAsync(repoRoot, cancellationToken);
        var untrackedFiles = await UntrackedFilesInRepoAsync(repoRoot, cancellationToken);
        return new WorkspaceCheckpointRestorePreviewResult(
            CanRestore: true,
            RepoRoot: repoRoot,
            CheckpointRef: checkpointRef,
            Commit: commit,
            AffectedFiles: UniqueSorted(changedFiles.Concat(untrackedFiles)),
            StagedFiles: stagedFiles,
            UntrackedFiles: untrackedFiles);
    }

    public async Task<WorkspaceCheckpointRestoreApplyResult> CheckpointRestoreApplyAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        if (!Bool(parameters, "confirmDestructiveRestore"))
        {
            throw new NativeWorkspaceException("restore_confirmation_required", "Checkpoint restore requires explicit destructive-restore confirmation.");
        }

        var cwd = ResolveWorkspaceCwd(parameters);
        var repoRoot = await ResolveRepoRootAsync(cwd, cancellationToken);
        var preview = await CheckpointRestorePreviewAsync(parameters, cancellationToken);
        var expectedTargetCommit = FirstString(parameters, "expectedTargetCommit");
        if (!string.IsNullOrWhiteSpace(expectedTargetCommit) && preview.Commit != expectedTargetCommit)
        {
            throw new NativeWorkspaceException("checkpoint_changed", "The workspace checkpoint changed after preview. Review the restore again before applying it.");
        }

        var backup = BackupDescriptorForRestore(parameters);
        var backupCommit = await CaptureGitCheckpointAsync(repoRoot, backup.Ref, cancellationToken);
        await GitAsync(repoRoot, "", cancellationToken, "restore", "--source", preview.Commit!, "--worktree", "--staged", "--", ".");
        await GitAsync(repoRoot, "", cancellationToken, "clean", "-fd", "--", ".");
        if (await HasHeadCommitAsync(repoRoot, cancellationToken))
        {
            await GitAsync(repoRoot, "", cancellationToken, "reset", "--quiet", "--", ".");
        }

        return new WorkspaceCheckpointRestoreApplyResult(
            Success: true,
            RepoRoot: repoRoot,
            CheckpointRef: preview.CheckpointRef,
            BackupCheckpointRef: backup.Ref,
            BackupCommit: backupCommit,
            RestoredFiles: preview.AffectedFiles,
            Status: await ReadGitStatusAsync(repoRoot, cancellationToken));
    }

    private static string ResolveWorkspaceCwd(JsonElement parameters)
    {
        var cwd = FirstString(parameters, "cwd", "currentWorkingDirectory");
        if (string.IsNullOrWhiteSpace(cwd))
        {
            throw new NativeWorkspaceException("missing_working_directory", "Workspace actions require a bound local working directory.");
        }

        if (!Directory.Exists(cwd))
        {
            throw new NativeWorkspaceException("missing_working_directory", "The requested local working directory does not exist on this Windows PC.");
        }

        return Path.GetFullPath(cwd);
    }

    private static async Task<string> ResolveReadableWorkspaceRootAsync(string cwd, CancellationToken cancellationToken)
    {
        var repoRoot = await TryResolveRepoRootAsync(cwd, cancellationToken);
        return repoRoot ?? cwd;
    }

    private static async Task<string> ResolveAllowedImagePathAsync(string? cwd, string requestedPath, CancellationToken cancellationToken)
    {
        var candidate = Path.IsPathRooted(requestedPath)
            ? Path.GetFullPath(requestedPath)
            : !string.IsNullOrWhiteSpace(cwd)
                ? Path.GetFullPath(Path.Combine(cwd, requestedPath))
                : throw new NativeWorkspaceException("missing_working_directory", "Relative image paths require a bound local working directory.");

        var allowedRoots = new List<string>();
        if (!string.IsNullOrWhiteSpace(cwd))
        {
            allowedRoots.Add(await ResolveReadableWorkspaceRootAsync(cwd, cancellationToken));
        }

        allowedRoots.Add(ResolveCodexGeneratedImagesRoot());
        allowedRoots.Add(Path.GetTempPath());

        if (!allowedRoots.Any(root => IsPathInside(candidate, root)))
        {
            throw new NativeWorkspaceException("image_path_not_allowed", "Only images in this workspace, Codex generated images, or temporary screenshot files can be previewed.");
        }

        return candidate;
    }

    private static string ResolvePathInsideWorkspace(string cwd, string requestedPath, string workspaceRoot, string errorCode)
    {
        var candidate = Path.IsPathRooted(requestedPath)
            ? Path.GetFullPath(requestedPath)
            : Path.GetFullPath(Path.Combine(cwd, requestedPath));
        var root = Path.GetFullPath(workspaceRoot);
        if (!IsPathInside(candidate, root))
        {
            throw new NativeWorkspaceException(errorCode, "Only files in the current workspace can be viewed.");
        }

        return candidate;
    }

    private static async Task<string> ResolveWorkspaceTextFilePathAsync(
        string cwd,
        string requestedPath,
        string workspaceRoot,
        CancellationToken cancellationToken)
    {
        var candidate = Path.IsPathRooted(requestedPath)
            ? Path.GetFullPath(requestedPath)
            : Path.GetFullPath(Path.Combine(cwd, requestedPath));
        if (File.Exists(candidate) || Path.IsPathRooted(requestedPath) || !IsBareFileName(requestedPath))
        {
            return ResolvePathInsideWorkspace(cwd, requestedPath, workspaceRoot, "file_path_not_allowed");
        }

        var matches = await FindWorkspaceBasenameMatchesAsync(workspaceRoot, requestedPath, cancellationToken);
        return matches.Count switch
        {
            0 => ResolvePathInsideWorkspace(cwd, requestedPath, workspaceRoot, "file_path_not_allowed"),
            1 => matches[0],
            _ => throw new NativeWorkspaceException(
                "file_path_ambiguous",
                $"Multiple files named \"{requestedPath}\" exist in this workspace. Use a path with folders."),
        };
    }

    private static async Task<IReadOnlyList<string>> FindWorkspaceBasenameMatchesAsync(
        string workspaceRoot,
        string requestedFileName,
        CancellationToken cancellationToken)
    {
        var matches = new List<string>();
        var result = await GitAsync(workspaceRoot, "", cancellationToken, "ls-files", "-co", "--exclude-standard");
        foreach (var relativePath in result.Stdout.SplitLines().Select(static line => line.Trim()).Where(static line => line.Length > 0))
        {
            if (!string.Equals(Path.GetFileName(relativePath), requestedFileName, StringComparison.Ordinal))
            {
                continue;
            }

            var candidate = ResolveRelativePath(workspaceRoot, relativePath);
            if (File.Exists(candidate) && IsPathInside(candidate, workspaceRoot))
            {
                matches.Add(candidate);
                if (matches.Count >= 2)
                {
                    break;
                }
            }
        }

        return matches;
    }

    private static bool IsBareFileName(string candidatePath)
    {
        return string.Equals(candidatePath, Path.GetFileName(candidatePath), StringComparison.Ordinal) &&
            candidatePath is not "." and not "..";
    }

    private static string ResolveCodexGeneratedImagesRoot()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var codexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (string.IsNullOrWhiteSpace(codexHome))
        {
            codexHome = Path.Combine(home, ".codex");
        }

        return Path.Combine(Path.GetFullPath(codexHome), "generated_images");
    }

    private static async Task<string> ResolveRepoRootAsync(string cwd, CancellationToken cancellationToken)
    {
        return await TryResolveRepoRootAsync(cwd, cancellationToken)
            ?? throw new NativeWorkspaceException("not_git_repository", "Workspace patch operations require a Git repository.");
    }

    private static async Task<string?> TryResolveRepoRootAsync(string cwd, CancellationToken cancellationToken)
    {
        var result = await GitAsync(cwd, "", cancellationToken, "rev-parse", "--show-toplevel");
        return result.ExitCode == 0 && !string.IsNullOrWhiteSpace(result.Stdout)
            ? Path.GetFullPath(result.Stdout.Trim())
            : null;
    }

    private static async Task<WorkspaceGitStatusResult> ReadGitStatusAsync(string repoRoot, CancellationToken cancellationToken)
    {
        var result = await GitAsync(repoRoot, "", cancellationToken, "status", "--porcelain=v1", "-b");
        var lines = result.Stdout.SplitLines().Where(static line => !string.IsNullOrWhiteSpace(line)).ToArray();
        return new WorkspaceGitStatusResult(
            Dirty: lines.Length > 1,
            Files: lines.Skip(1).Select(static line => new WorkspaceChangedFile(line.Length >= 4 ? line[3..].Trim() : line.Trim(), line.Length >= 2 ? line[..2].Trim() : "")).ToArray());
    }

    private static async Task<IReadOnlyList<string>> FindStagedTargetedFilesAsync(string repoRoot, IReadOnlyList<string> affectedFiles, CancellationToken cancellationToken)
    {
        if (affectedFiles.Count == 0)
        {
            return [];
        }

        var args = new List<string> { "diff", "--name-only", "--cached", "--" };
        args.AddRange(affectedFiles);
        var result = await GitAsync(repoRoot, "", cancellationToken, [.. args]);
        return result.ExitCode == 0
            ? UniqueSorted(result.Stdout.SplitLines().Select(static line => line.Trim()))
            : [];
    }

    private static async Task ResetTargetedFilesIndexAsync(string repoRoot, IReadOnlyList<string> affectedFiles, CancellationToken cancellationToken)
    {
        if (affectedFiles.Count == 0)
        {
            return;
        }

        var args = new List<string> { "reset", "-q", "--" };
        args.AddRange(affectedFiles);
        await GitAsync(repoRoot, "", cancellationToken, [.. args]);
    }

    private static async Task<string> CaptureGitCheckpointAsync(string repoRoot, string checkpointRef, CancellationToken cancellationToken)
    {
        var tempDir = CreateTempDirectory("remodex-checkpoint-");
        var tempIndexPath = Path.Combine(tempDir, $"index-{Environment.ProcessId}-{Guid.NewGuid():N}");
        var environment = new Dictionary<string, string?>
        {
            ["GIT_INDEX_FILE"] = tempIndexPath,
            ["GIT_AUTHOR_NAME"] = "Remodex",
            ["GIT_AUTHOR_EMAIL"] = "remodex@users.noreply.github.com",
            ["GIT_COMMITTER_NAME"] = "Remodex",
            ["GIT_COMMITTER_EMAIL"] = "remodex@users.noreply.github.com",
        };
        try
        {
            if (await HasHeadCommitAsync(repoRoot, cancellationToken))
            {
                await GitAsync(repoRoot, "", cancellationToken, ["read-tree", "HEAD"], environment);
            }

            await GitAsync(repoRoot, "", cancellationToken, ["add", "-A", "--", "."], environment);
            var tree = await GitAsync(repoRoot, "", cancellationToken, ["write-tree"], environment);
            var treeOid = tree.Stdout.Trim();
            if (string.IsNullOrWhiteSpace(treeOid))
            {
                throw new NativeWorkspaceException("checkpoint_capture_failed", "Git did not produce a checkpoint tree.");
            }

            var commit = await GitAsync(repoRoot, "", cancellationToken, ["commit-tree", treeOid, "-m", $"remodex checkpoint ref={checkpointRef}"], environment);
            var commitOid = commit.Stdout.Trim();
            if (string.IsNullOrWhiteSpace(commitOid))
            {
                throw new NativeWorkspaceException("checkpoint_capture_failed", "Git did not produce a checkpoint commit.");
            }

            await GitAsync(repoRoot, "", cancellationToken, "update-ref", checkpointRef, commitOid);
            return commitOid;
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    private static async Task<string?> ResolveCheckpointCommitAsync(string repoRoot, string checkpointRef, CancellationToken cancellationToken)
    {
        var result = await GitAsync(repoRoot, "", cancellationToken, "rev-parse", "--verify", "--quiet", $"{checkpointRef}^{{commit}}");
        return result.ExitCode == 0 && !string.IsNullOrWhiteSpace(result.Stdout)
            ? result.Stdout.Trim()
            : null;
    }

    private static async Task<bool> HasHeadCommitAsync(string repoRoot, CancellationToken cancellationToken)
    {
        var result = await GitAsync(repoRoot, "", cancellationToken, "rev-parse", "--verify", "--quiet", "HEAD");
        return result.ExitCode == 0 && !string.IsNullOrWhiteSpace(result.Stdout);
    }

    private static async Task<IReadOnlyList<string>> ChangedFilesAgainstCommitAsync(string repoRoot, string commit, CancellationToken cancellationToken)
    {
        var result = await GitAsync(repoRoot, "", cancellationToken, "diff", "--name-only", commit, "--");
        return result.ExitCode == 0 ? UniqueSorted(result.Stdout.SplitLines().Select(static line => line.Trim())) : [];
    }

    private static async Task<IReadOnlyList<string>> StagedFilesInRepoAsync(string repoRoot, CancellationToken cancellationToken)
    {
        var result = await GitAsync(repoRoot, "", cancellationToken, "diff", "--name-only", "--cached");
        return result.ExitCode == 0 ? UniqueSorted(result.Stdout.SplitLines().Select(static line => line.Trim())) : [];
    }

    private static async Task<IReadOnlyList<string>> UntrackedFilesInRepoAsync(string repoRoot, CancellationToken cancellationToken)
    {
        var result = await GitAsync(repoRoot, "", cancellationToken, "ls-files", "--others", "--exclude-standard");
        return result.ExitCode == 0 ? UniqueSorted(result.Stdout.SplitLines().Select(static line => line.Trim())) : [];
    }

    private static async Task<ProcessResult> GitApplyReverseAsync(string repoRoot, string patch, bool checkOnly, CancellationToken cancellationToken)
    {
        var patchPath = Path.Combine(Path.GetTempPath(), $"remodex-revert-{Guid.NewGuid():N}.patch");
        try
        {
            await File.WriteAllTextAsync(patchPath, EnsureTrailingNewline(patch), new UTF8Encoding(false), cancellationToken);
            var args = checkOnly
                ? new[] { "apply", "--reverse", "--check", "--whitespace=nowarn", patchPath }
                : new[] { "apply", "--reverse", "--whitespace=nowarn", patchPath };
            return await GitAsync(repoRoot, "", cancellationToken, args);
        }
        finally
        {
            TryDeleteFile(patchPath);
        }
    }

    private static Task<ProcessResult> GitAsync(string cwd, string stdin, CancellationToken cancellationToken, params string[] args)
    {
        return GitAsync(cwd, stdin, cancellationToken, args, environment: null);
    }

    private static async Task<ProcessResult> GitAsync(string cwd, string stdin, CancellationToken cancellationToken, IReadOnlyList<string> args, IReadOnlyDictionary<string, string?>? environment = null)
    {
        using var timeoutCts = new CancellationTokenSource(GitTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        var startInfo = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = cwd,
            UseShellExecute = false,
            RedirectStandardInput = !string.IsNullOrEmpty(stdin),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true,
        };
        if (environment is not null)
        {
            foreach (var (name, value) in environment)
            {
                if (value is null)
                {
                    startInfo.Environment.Remove(name);
                }
                else
                {
                    startInfo.Environment[name] = value;
                }
            }
        }

        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = Process.Start(startInfo) ?? throw new NativeWorkspaceException("git_unavailable", "Git is not available on PATH.");
        if (!string.IsNullOrEmpty(stdin))
        {
            await process.StandardInput.WriteAsync(stdin.AsMemory(), linkedCts.Token);
            process.StandardInput.Close();
        }

        var stdoutTask = process.StandardOutput.ReadToEndAsync(linkedCts.Token);
        var stderrTask = process.StandardError.ReadToEndAsync(linkedCts.Token);
        await process.WaitForExitAsync(linkedCts.Token);
        return new ProcessResult(process.ExitCode, await stdoutTask, await stderrTask);
    }

    private static CheckpointDescriptor ResolveCheckpointDescriptor(JsonElement parameters, string prefix = "")
    {
        var directRef = FirstString(parameters, $"{prefix}CheckpointRef");
        if (string.IsNullOrWhiteSpace(directRef) && string.IsNullOrEmpty(prefix))
        {
            directRef = FirstString(parameters, "checkpointRef");
        }

        if (!string.IsNullOrWhiteSpace(directRef))
        {
            return new CheckpointDescriptor(
                ValidateCheckpointRef(directRef),
                FirstString(parameters, $"{prefix}CheckpointKind", "checkpointKind") is { Length: > 0 } kind ? kind : "custom",
                FirstString(parameters, "threadId"),
                FirstString(parameters, "turnId") is { Length: > 0 } turnId ? turnId : null,
                FirstString(parameters, "messageId") is { Length: > 0 } messageId ? messageId : null);
        }

        var threadId = RequireIdentifier(FirstString(parameters, "threadId"), "threadId");
        var checkpointKind = FirstString(parameters, $"{prefix}CheckpointKind", $"{prefix}Kind", "checkpointKind", "kind");
        var kindValue = string.IsNullOrWhiteSpace(checkpointKind) ? "turnEnd" : checkpointKind;
        var resolvedTurnId = FirstString(parameters, $"{prefix}TurnId", "turnId");
        var resolvedMessageId = FirstString(parameters, $"{prefix}MessageId", "messageId");
        var descriptor = new CheckpointDescriptor(
            CheckpointRefFor(
                threadId,
                kindValue,
                resolvedTurnId,
                resolvedMessageId),
            kindValue,
            threadId,
            string.IsNullOrWhiteSpace(resolvedTurnId) ? null : resolvedTurnId,
            string.IsNullOrWhiteSpace(resolvedMessageId) ? null : resolvedMessageId);
        return descriptor;
    }

    private static string ResolveCheckpointRef(JsonElement parameters, string prefix)
    {
        var directRef = FirstString(parameters, $"{prefix}CheckpointRef", $"{prefix}Ref");
        if (string.IsNullOrWhiteSpace(directRef) && prefix == "target")
        {
            directRef = FirstString(parameters, "checkpointRef");
        }

        return string.IsNullOrWhiteSpace(directRef)
            ? ResolveCheckpointDescriptor(parameters, prefix).Ref
            : ValidateCheckpointRef(directRef);
    }

    private static string CheckpointRefFor(string threadId, string kind, string? turnId, string? messageId)
    {
        var threadKey = EncodeRefSegment(threadId);
        return kind switch
        {
            "messageStart" => $"{CheckpointRefsPrefix}/{threadKey}/message-start/{EncodeRefSegment(RequireIdentifier(messageId, "messageId"))}",
            "turnStart" => $"{CheckpointRefsPrefix}/{threadKey}/turn-start/{EncodeRefSegment(RequireIdentifier(turnId, "turnId"))}",
            "turnEnd" or "turn" => $"{CheckpointRefsPrefix}/{threadKey}/turn/{EncodeRefSegment(RequireIdentifier(turnId, "turnId"))}",
            "restoreBackup" => $"{CheckpointRefsPrefix}/{threadKey}/restore-backup/{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}-{Guid.NewGuid():N}",
            _ => throw new NativeWorkspaceException("invalid_checkpoint_kind", $"Unsupported workspace checkpoint kind: {kind}"),
        };
    }

    private static CheckpointDescriptor BackupDescriptorForRestore(JsonElement parameters)
    {
        var threadId = RequireIdentifier(FirstString(parameters, "threadId"), "threadId");
        return new CheckpointDescriptor(
            CheckpointRefFor(threadId, "restoreBackup", null, null),
            "restoreBackup",
            threadId,
            null,
            null);
    }

    private static string ValidateCheckpointRef(string checkpointRef)
    {
        var normalized = checkpointRef.Trim();
        if (!normalized.StartsWith(CheckpointRefsPrefix + "/", StringComparison.Ordinal))
        {
            throw new NativeWorkspaceException("invalid_checkpoint_ref", "Workspace checkpoint refs must stay inside the Remodex checkpoint namespace.");
        }

        if (normalized.Contains("..", StringComparison.Ordinal) || normalized.Contains(' '))
        {
            throw new NativeWorkspaceException("invalid_checkpoint_ref", "Workspace checkpoint ref contains invalid path segments.");
        }

        return normalized;
    }

    private static string RequireIdentifier(string? value, string name)
    {
        var normalized = value?.Trim() ?? "";
        return !string.IsNullOrWhiteSpace(normalized)
            ? normalized
            : throw new NativeWorkspaceException("missing_checkpoint_identifier", $"Workspace checkpoint requires {name}.");
    }

    private static string EncodeRefSegment(string value)
    {
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(RequireIdentifier(value, "checkpoint segment")))
            .Replace('+', '-')
            .Replace('/', '_')
            .Replace("=", "", StringComparison.Ordinal);
    }

    private static string ReadPatch(JsonElement parameters)
    {
        var patch = FirstString(parameters, "forwardPatch", "patch", "unifiedPatch");
        if (string.IsNullOrWhiteSpace(patch))
        {
            throw new NativeWorkspaceException("missing_patch", "A unified patch is required.");
        }

        return patch;
    }

    private static IReadOnlyList<ForwardPatch> ReadPatchBatch(JsonElement parameters)
    {
        if (parameters.ValueKind != JsonValueKind.Object ||
            !parameters.TryGetProperty("patches", out var patchesElement) ||
            patchesElement.ValueKind != JsonValueKind.Array)
        {
            throw new NativeWorkspaceException("missing_patch", "The request must include at least one non-empty patch.");
        }

        var patches = new List<ForwardPatch>();
        var index = 0;
        foreach (var patchElement in patchesElement.EnumerateArray())
        {
            string id;
            string forwardPatch;
            if (patchElement.ValueKind == JsonValueKind.String)
            {
                id = index.ToString(System.Globalization.CultureInfo.InvariantCulture);
                forwardPatch = patchElement.GetString() ?? "";
            }
            else if (patchElement.ValueKind == JsonValueKind.Object)
            {
                id = patchElement.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String
                    ? idElement.GetString() ?? index.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : index.ToString(System.Globalization.CultureInfo.InvariantCulture);
                forwardPatch = patchElement.TryGetProperty("forwardPatch", out var patchValue) && patchValue.ValueKind == JsonValueKind.String
                    ? patchValue.GetString() ?? ""
                    : "";
            }
            else
            {
                index++;
                continue;
            }

            if (!string.IsNullOrWhiteSpace(forwardPatch))
            {
                patches.Add(new ForwardPatch(id, EnsureTrailingNewline(forwardPatch)));
            }

            index++;
        }

        return patches.Count > 0
            ? patches
            : throw new NativeWorkspaceException("missing_patch", "The request must include at least one non-empty patch.");
    }

    private static PatchAnalysis AnalyzeUnifiedPatch(string rawPatch)
    {
        var patch = rawPatch.Trim();
        if (string.IsNullOrWhiteSpace(patch))
        {
            return new PatchAnalysis([], ["No exact patch was captured."]);
        }

        var chunks = SplitPatchIntoChunks(patch);
        if (chunks.Count == 0)
        {
            return new PatchAnalysis([], ["No exact patch was captured."]);
        }

        var affectedFiles = new List<string>();
        var unsupportedReasons = new List<string>();
        foreach (var chunk in chunks)
        {
            var analysis = AnalyzePatchChunk(chunk);
            if (!string.IsNullOrWhiteSpace(analysis.Path))
            {
                affectedFiles.Add(analysis.Path);
            }

            unsupportedReasons.AddRange(analysis.UnsupportedReasons);
        }

        if (affectedFiles.Count == 0)
        {
            unsupportedReasons.Add("No exact patch was captured.");
        }

        return new PatchAnalysis(UniqueSorted(affectedFiles), UniqueSorted(unsupportedReasons));
    }

    private static IReadOnlyList<IReadOnlyList<string>> SplitPatchIntoChunks(string patch)
    {
        var chunks = new List<IReadOnlyList<string>>();
        var current = new List<string>();
        foreach (var line in patch.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (line.StartsWith("diff --git ", StringComparison.Ordinal) && current.Count > 0)
            {
                chunks.Add(current);
                current = [];
            }

            current.Add(line);
        }

        if (current.Count > 0)
        {
            chunks.Add(current);
        }

        return chunks;
    }

    private static PatchChunkAnalysis AnalyzePatchChunk(IReadOnlyList<string> lines)
    {
        var path = ExtractPatchPath(lines);
        var isBinary = lines.Any(static line => line.StartsWith("Binary files ", StringComparison.Ordinal) || line == "GIT binary patch");
        var isRenameOrModeOnly = lines.Any(static line =>
            line.StartsWith("rename from ", StringComparison.Ordinal) ||
            line.StartsWith("rename to ", StringComparison.Ordinal) ||
            line.StartsWith("copy from ", StringComparison.Ordinal) ||
            line.StartsWith("copy to ", StringComparison.Ordinal) ||
            line.StartsWith("old mode ", StringComparison.Ordinal) ||
            line.StartsWith("new mode ", StringComparison.Ordinal) ||
            line.StartsWith("similarity index ", StringComparison.Ordinal) ||
            line.StartsWith("new file mode 120", StringComparison.Ordinal) ||
            line.StartsWith("deleted file mode 120", StringComparison.Ordinal));
        var additions = lines.Count(static line => line.StartsWith("+", StringComparison.Ordinal) && !line.StartsWith("+++", StringComparison.Ordinal));
        var deletions = lines.Count(static line => line.StartsWith("-", StringComparison.Ordinal) && !line.StartsWith("---", StringComparison.Ordinal));
        var unsupportedReasons = new List<string>();
        if (isBinary)
        {
            unsupportedReasons.Add("Binary changes are not auto-revertable in v1.");
        }

        if (isRenameOrModeOnly)
        {
            unsupportedReasons.Add("Rename, mode-only, or symlink changes are not auto-revertable in v1.");
        }

        if (string.IsNullOrWhiteSpace(path) ||
            (additions == 0 && deletions == 0 && !lines.Contains("--- /dev/null") && !lines.Contains("+++ /dev/null")))
        {
            if (!isBinary && !isRenameOrModeOnly)
            {
                unsupportedReasons.Add("No exact patch was captured.");
            }
        }

        return new PatchChunkAnalysis(path, unsupportedReasons);
    }

    private static string ExtractPatchPath(IReadOnlyList<string> lines)
    {
        foreach (var line in lines)
        {
            if (line.StartsWith("+++ ", StringComparison.Ordinal))
            {
                var normalized = NormalizeDiffPath(line[4..].Trim());
                if (!string.IsNullOrWhiteSpace(normalized) && normalized != "/dev/null")
                {
                    return normalized;
                }
            }
        }

        foreach (var line in lines)
        {
            if (!line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                continue;
            }

            var components = line.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (components.Length >= 4)
            {
                return NormalizeDiffPath(components[3]);
            }
        }

        return "";
    }

    private static string NormalizeDiffPath(string rawPath)
    {
        return rawPath.StartsWith("a/", StringComparison.Ordinal) || rawPath.StartsWith("b/", StringComparison.Ordinal)
            ? rawPath[2..]
            : rawPath;
    }

    private static IReadOnlyList<WorkspacePatchConflict> ParseApplyConflicts(string output)
    {
        var conflicts = new Dictionary<string, WorkspacePatchConflict>(StringComparer.Ordinal);
        foreach (var line in output.SplitLines().Select(static value => value.Trim()).Where(static value => value.Length > 0))
        {
            var path = "unknown";
            const string patchFailedPrefix = "error: patch failed: ";
            if (line.StartsWith(patchFailedPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var value = line[patchFailedPrefix.Length..];
                var lastColon = value.LastIndexOf(':');
                path = lastColon > 0 ? value[..lastColon] : value;
            }
            else if (line.StartsWith("error: ", StringComparison.OrdinalIgnoreCase) &&
                line.EndsWith(": patch does not apply", StringComparison.OrdinalIgnoreCase))
            {
                path = line["error: ".Length..^": patch does not apply".Length];
            }

            conflicts.TryAdd(path, new WorkspacePatchConflict(path, line));
        }

        return conflicts.Count > 0 ? conflicts.Values.ToArray() : [];
    }

    private static async Task<ProcessResult> PreviewReversePatchSequenceAsync(string repoRoot, IReadOnlyList<ForwardPatch> patches, IReadOnlyList<string> affectedFiles, CancellationToken cancellationToken)
    {
        var sandboxRoot = CreateTempDirectory("remodex-revert-preview-");
        try
        {
            await CopyAffectedFilesAsync(repoRoot, sandboxRoot, affectedFiles, cancellationToken);
            await InitializePatchSandboxGitRepoAsync(sandboxRoot, cancellationToken);
            foreach (var patch in patches)
            {
                var check = await GitApplyReverseAsync(sandboxRoot, patch.PatchText, checkOnly: true, cancellationToken);
                if (check.ExitCode != 0)
                {
                    return check;
                }

                var applied = await GitApplyReverseAsync(sandboxRoot, patch.PatchText, checkOnly: false, cancellationToken);
                if (applied.ExitCode != 0)
                {
                    return applied;
                }

                await GitAsync(sandboxRoot, "", cancellationToken, "add", "-A");
            }

            return new ProcessResult(0, "", "");
        }
        finally
        {
            TryDeleteDirectory(sandboxRoot);
        }
    }

    private static async Task<SequenceApplyResult> ApplyReversePatchSequenceAsync(string repoRoot, IReadOnlyList<ForwardPatch> patches, IReadOnlyList<string> affectedFiles, CancellationToken cancellationToken)
    {
        var backupRoot = CreateTempDirectory("remodex-revert-backup-");
        var backup = await BackupAffectedFilesAsync(repoRoot, backupRoot, affectedFiles, cancellationToken);
        var appliedPatchIds = new List<string>();
        try
        {
            foreach (var patch in patches)
            {
                var check = await GitApplyReverseAsync(repoRoot, patch.PatchText, checkOnly: true, cancellationToken);
                if (check.ExitCode != 0)
                {
                    await RestoreAffectedFilesAsync(repoRoot, backupRoot, backup, cancellationToken);
                    return new SequenceApplyResult(check.ExitCode, check.Stdout, check.Stderr, appliedPatchIds);
                }

                var applied = await GitApplyReverseAsync(repoRoot, patch.PatchText, checkOnly: false, cancellationToken);
                if (applied.ExitCode != 0)
                {
                    await RestoreAffectedFilesAsync(repoRoot, backupRoot, backup, cancellationToken);
                    return new SequenceApplyResult(applied.ExitCode, applied.Stdout, applied.Stderr, appliedPatchIds);
                }

                appliedPatchIds.Add(patch.Id);
            }

            return new SequenceApplyResult(0, "", "", appliedPatchIds);
        }
        finally
        {
            TryDeleteDirectory(backupRoot);
        }
    }

    private static async Task InitializePatchSandboxGitRepoAsync(string sandboxRoot, CancellationToken cancellationToken)
    {
        await GitAsync(sandboxRoot, "", cancellationToken, "init", "-q");
        await GitAsync(sandboxRoot, "", cancellationToken, "config", "user.email", "remodex@example.local");
        await GitAsync(sandboxRoot, "", cancellationToken, "config", "user.name", "Remodex");
        await GitAsync(sandboxRoot, "", cancellationToken, "config", "core.autocrlf", "false");
        await GitAsync(sandboxRoot, "", cancellationToken, "add", "-A");
        await GitAsync(sandboxRoot, "", cancellationToken, "commit", "-qm", "snapshot", "--allow-empty");
    }

    private static async Task CopyAffectedFilesAsync(string sourceRoot, string destinationRoot, IReadOnlyList<string> affectedFiles, CancellationToken cancellationToken)
    {
        foreach (var affectedFile in affectedFiles)
        {
            var sourcePath = ResolveRelativePath(sourceRoot, affectedFile);
            var destinationPath = ResolveRelativePath(destinationRoot, affectedFile);
            if (!IsPathInside(sourcePath, sourceRoot) || !IsPathInside(destinationPath, destinationRoot) || !File.Exists(sourcePath))
            {
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
            await using var sourceStream = File.OpenRead(sourcePath);
            await using var destinationStream = File.Create(destinationPath);
            await sourceStream.CopyToAsync(destinationStream, cancellationToken);
        }
    }

    private static async Task<IReadOnlyList<BackupEntry>> BackupAffectedFilesAsync(string repoRoot, string backupRoot, IReadOnlyList<string> affectedFiles, CancellationToken cancellationToken)
    {
        var entries = new List<BackupEntry>();
        foreach (var affectedFile in affectedFiles)
        {
            var sourcePath = ResolveRelativePath(repoRoot, affectedFile);
            var backupPath = ResolveRelativePath(backupRoot, affectedFile);
            if (!IsPathInside(sourcePath, repoRoot) || !IsPathInside(backupPath, backupRoot))
            {
                continue;
            }

            var exists = File.Exists(sourcePath);
            entries.Add(new BackupEntry(affectedFile, exists));
            if (!exists)
            {
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(backupPath)!);
            await using var sourceStream = File.OpenRead(sourcePath);
            await using var destinationStream = File.Create(backupPath);
            await sourceStream.CopyToAsync(destinationStream, cancellationToken);
        }

        return entries;
    }

    private static async Task RestoreAffectedFilesAsync(string repoRoot, string backupRoot, IReadOnlyList<BackupEntry> entries, CancellationToken cancellationToken)
    {
        foreach (var entry in entries)
        {
            var targetPath = ResolveRelativePath(repoRoot, entry.RelativePath);
            if (!IsPathInside(targetPath, repoRoot))
            {
                continue;
            }

            if (!entry.Exists)
            {
                TryDeleteFile(targetPath);
                continue;
            }

            var backupPath = ResolveRelativePath(backupRoot, entry.RelativePath);
            if (!IsPathInside(backupPath, backupRoot) || !File.Exists(backupPath))
            {
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
            await using var sourceStream = File.OpenRead(backupPath);
            await using var destinationStream = File.Create(targetPath);
            await sourceStream.CopyToAsync(destinationStream, cancellationToken);
        }

        await ResetTargetedFilesIndexAsync(repoRoot, entries.Select(static entry => entry.RelativePath).ToArray(), cancellationToken);
    }

    private static string ResolveRelativePath(string root, string relativePath)
    {
        return Path.GetFullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
    }

    private static string CreateTempDirectory(string prefix)
    {
        var path = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }

    private static IReadOnlyList<string> UniqueSorted(IEnumerable<string> values)
    {
        return values.Where(static value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    }

    private static string EnsureTrailingNewline(string value)
    {
        return value.EndsWith('\n') ? value : value + "\n";
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
            // Best-effort cleanup for a temporary patch file.
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort cleanup for temporary patch state.
        }
    }

    private static string DecodeUtf8Text(byte[] data)
    {
        if (data.Take(Math.Min(data.Length, BinarySniffBytes)).Contains((byte)0))
        {
            throw new NativeWorkspaceException("binary_file", "This file looks binary, so it cannot be shown as text.");
        }

        try
        {
            var content = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(data);
            return content.Length > 0 && content[0] == '\uFEFF'
                ? content[1..]
                : content;
        }
        catch (DecoderFallbackException)
        {
            throw new NativeWorkspaceException("unsupported_text_encoding", "Only UTF-8 text files can be viewed.");
        }
    }

    private static int CountLines(string content)
    {
        if (content.Length == 0)
        {
            return 0;
        }

        var count = content.Count(static ch => ch == '\n');
        return content.EndsWith('\n') ? count : count + 1;
    }

    private static bool IsUnchangedTextRead(JsonElement parameters, FileInfo info)
    {
        return IsUnchangedByFileStat(parameters, info);
    }

    private static bool IsUnchangedImageRead(JsonElement parameters, FileInfo info, int? maxPixelDimension)
    {
        if (!IsUnchangedByFileStat(parameters, info))
        {
            return false;
        }

        var cachedPreviewMaxPixelDimension = IntValue(parameters, "ifPreviewMaxPixelDimension", "ifMaxPixelDimension");
        return maxPixelDimension is null
            ? cachedPreviewMaxPixelDimension is null
            : cachedPreviewMaxPixelDimension == maxPixelDimension;
    }

    private static bool IsUnchangedByFileStat(JsonElement parameters, FileInfo info)
    {
        var expectedBytes = LongValue(parameters, "ifByteLength");
        var expectedMtime = DoubleValue(parameters, "ifMtimeMs");
        if (expectedBytes is null || expectedMtime is null)
        {
            return false;
        }

        var mtimeMs = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds();
        return expectedBytes == info.Length && Math.Abs(expectedMtime.Value - mtimeMs) < 1;
    }

    private static async Task<string?> MimeTypeForAsync(string path, CancellationToken cancellationToken)
    {
        if (MimeTypesByExtension.TryGetValue(Path.GetExtension(path), out var mime))
        {
            return mime;
        }

        byte[] header;
        await using (var stream = File.OpenRead(path))
        {
            header = new byte[Math.Min(512, (int)Math.Min(stream.Length, 512))];
            var read = await stream.ReadAsync(header.AsMemory(), cancellationToken);
            if (read != header.Length)
            {
                Array.Resize(ref header, read);
            }
        }

        return SniffImageMimeType(header);
    }

    private static string? SniffImageMimeType(byte[] header)
    {
        if (header.Length >= 8 &&
            header[0] == 0x89 &&
            header[1] == 0x50 &&
            header[2] == 0x4e &&
            header[3] == 0x47 &&
            header[4] == 0x0d &&
            header[5] == 0x0a &&
            header[6] == 0x1a &&
            header[7] == 0x0a)
        {
            return "image/png";
        }

        if (header.Length >= 3 && header[0] == 0xff && header[1] == 0xd8 && header[2] == 0xff)
        {
            return "image/jpeg";
        }

        if (header.Length >= 6)
        {
            var gif = Encoding.ASCII.GetString(header, 0, 6);
            if (gif is "GIF87a" or "GIF89a")
            {
                return "image/gif";
            }
        }

        if (header.Length >= 12 &&
            Encoding.ASCII.GetString(header, 0, 4) == "RIFF" &&
            Encoding.ASCII.GetString(header, 8, 4) == "WEBP")
        {
            return "image/webp";
        }

        var sample = Encoding.UTF8.GetString(header)
            .TrimStart('\uFEFF')
            .TrimStart()
            .ToLowerInvariant();
        if (sample.StartsWith("<svg", StringComparison.Ordinal) ||
            (sample.StartsWith("<?xml", StringComparison.Ordinal) && sample.Contains("<svg", StringComparison.Ordinal)))
        {
            return "image/svg+xml";
        }

        return null;
    }

    private static async Task<ImageDataResult> ReadImageDataAsync(
        string path,
        string sourceMimeType,
        int? maxPixelDimension,
        CancellationToken cancellationToken)
    {
        if (sourceMimeType == "image/svg+xml")
        {
            var info = new FileInfo(path);
            if (maxPixelDimension is not null && info.Length > MaxImagePreviewReadBytes)
            {
                throw new NativeWorkspaceException(
                    "image_too_large",
                    "This SVG is too large to send to the phone. Open it on the Windows PC or move a smaller preview into the workspace.");
            }

            var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
            return new ImageDataResult(bytes, sourceMimeType);
        }

        if (maxPixelDimension is null)
        {
            var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
            return new ImageDataResult(bytes, sourceMimeType);
        }

        var preview = await TryCreateJpegPreviewAsync(path, maxPixelDimension.Value, cancellationToken);
        if (preview.Bytes.Length <= MaxImagePreviewReadBytes)
        {
            return preview;
        }

        throw new NativeWorkspaceException(
            "image_preview_too_large",
            "This image preview is still too large to send to the phone.");
    }

    private static Task<ImageDataResult> TryCreateJpegPreviewAsync(string path, int maxPixelDimension, CancellationToken cancellationToken)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var source = Image.FromFile(path);
                var boundedDimension = Math.Clamp(maxPixelDimension, MinImagePreviewPixelDimension, MaxImagePreviewPixelDimension);
                var scale = Math.Min(1.0, boundedDimension / (double)Math.Max(source.Width, source.Height));
                var targetWidth = Math.Max(1, (int)Math.Round(source.Width * scale));
                var targetHeight = Math.Max(1, (int)Math.Round(source.Height * scale));
                using var bitmap = new Bitmap(targetWidth, targetHeight);
                using (var graphics = Graphics.FromImage(bitmap))
                {
                    graphics.CompositingQuality = System.Drawing.Drawing2D.CompositingQuality.HighQuality;
                    graphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.HighQuality;
                    graphics.DrawImage(source, 0, 0, targetWidth, targetHeight);
                }

                using var stream = new MemoryStream();
                var jpegCodec = ImageCodecInfo.GetImageEncoders().FirstOrDefault(static codec => codec.MimeType == "image/jpeg");
                if (jpegCodec is null)
                {
                    bitmap.Save(stream, ImageFormat.Jpeg);
                    return new ImageDataResult(stream.ToArray(), "image/jpeg");
                }

                using var encoderParameters = new EncoderParameters(1);
                encoderParameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 82L);
                bitmap.Save(stream, jpegCodec, encoderParameters);
                return new ImageDataResult(stream.ToArray(), "image/jpeg");
            }
            catch (Exception ex) when (ex is ArgumentException or ExternalException or OutOfMemoryException)
            {
                throw new NativeWorkspaceException("image_preview_failed", "This image could not be converted into a lightweight phone preview.");
            }
        }, cancellationToken);
    }

    private static bool IsPathInside(string candidatePath, string rootPath)
    {
        var candidate = Path.GetFullPath(candidatePath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var root = Path.GetFullPath(rootPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return candidate.StartsWith(root, StringComparison.OrdinalIgnoreCase);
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

    private static bool Bool(JsonElement parameters, string name)
    {
        return parameters.ValueKind == JsonValueKind.Object &&
            parameters.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.True;
    }

    private static bool IsExplicitFalse(JsonElement parameters, string name)
    {
        return parameters.ValueKind == JsonValueKind.Object &&
            parameters.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.False;
    }

    private static int? IntValue(JsonElement parameters, params string[] names)
    {
        foreach (var name in names)
        {
            if (parameters.ValueKind == JsonValueKind.Object &&
                parameters.TryGetProperty(name, out var value) &&
                value.ValueKind == JsonValueKind.Number &&
                value.TryGetInt32(out var result))
            {
                return result;
            }
        }

        return null;
    }

    private static int? NormalizedPreviewPixelDimension(JsonElement parameters)
    {
        var requested = IntValue(parameters, "maxPixelDimension", "previewMaxPixelDimension");
        if (requested is null || requested <= 0)
        {
            return null;
        }

        return Math.Min(MaxImagePreviewPixelDimension, Math.Max(MinImagePreviewPixelDimension, requested.Value));
    }

    private static long? LongValue(JsonElement parameters, string name)
    {
        return parameters.ValueKind == JsonValueKind.Object &&
            parameters.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt64(out var result)
            ? result
            : null;
    }

    private static double? DoubleValue(JsonElement parameters, string name)
    {
        return parameters.ValueKind == JsonValueKind.Object &&
            parameters.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.Number &&
            value.TryGetDouble(out var result)
            ? result
            : null;
    }

    private static string FirstNonEmpty(params string[] values)
    {
        return values.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value)) ?? "";
    }

    private sealed record ProcessResult(int ExitCode, string Stdout, string Stderr);

    private sealed record ImageDataResult(byte[] Bytes, string MimeType)
    {
        public int Length => Bytes.Length;
    }

    private sealed record ForwardPatch(string Id, string PatchText);

    private sealed record PatchAnalysis(IReadOnlyList<string> AffectedFiles, IReadOnlyList<string> UnsupportedReasons);

    private sealed record PatchChunkAnalysis(string Path, IReadOnlyList<string> UnsupportedReasons);

    private sealed record SequenceApplyResult(int ExitCode, string Stdout, string Stderr, IReadOnlyList<string> AppliedPatchIds);

    private sealed record BackupEntry(string RelativePath, bool Exists);

    private sealed record CheckpointDescriptor(string Ref, string Kind, string ThreadId, string? TurnId, string? MessageId);
}

public sealed class NativeWorkspaceException(string errorCode, string message) : Exception(message)
{
    public string ErrorCode { get; } = errorCode;
}

public sealed record WorkspaceTextFileResult(
    string Path,
    string FileName,
    long ByteLength,
    double MtimeMs,
    string Encoding,
    string? Content,
    int? LineCount,
    bool? NotModified);

public sealed record WorkspaceImageResult(
    string Path,
    string FileName,
    string MimeType,
    long ByteLength,
    double MtimeMs,
    int? PreviewMaxPixelDimension,
    int? DataByteLength,
    string? DataBase64,
    bool? NotModified);

public sealed record WorkspacePatchConflict(string Path, string Message);

public sealed record WorkspacePatchResult(string Id, bool? CanRevert, bool? Applied, IReadOnlyList<string> UnsupportedReasons);

public sealed record WorkspacePatchPreviewResult(
    bool CanApply,
    bool CanRevert,
    IReadOnlyList<string> AffectedFiles,
    IReadOnlyList<WorkspacePatchConflict> Conflicts,
    IReadOnlyList<string> UnsupportedReasons,
    IReadOnlyList<string> StagedFiles,
    string Summary,
    IReadOnlyList<WorkspacePatchResult>? PatchResults = null)
{
    public static WorkspacePatchPreviewResult NotRevertable(
        IReadOnlyList<string> affectedFiles,
        IReadOnlyList<string> unsupportedReasons,
        IReadOnlyList<string> stagedFiles,
        IReadOnlyList<WorkspacePatchResult>? patchResults = null)
    {
        return new WorkspacePatchPreviewResult(
            CanApply: false,
            CanRevert: false,
            AffectedFiles: affectedFiles,
            Conflicts: [],
            UnsupportedReasons: unsupportedReasons,
            StagedFiles: stagedFiles,
            Summary: "Patch cannot be reversed cleanly.",
            PatchResults: patchResults);
    }
}

public sealed record WorkspacePatchApplyResult(
    bool Success,
    IReadOnlyList<string> RevertedFiles,
    IReadOnlyList<WorkspacePatchConflict> Conflicts,
    IReadOnlyList<string> UnsupportedReasons,
    IReadOnlyList<string> StagedFiles,
    string Summary,
    WorkspaceGitStatusResult? Status = null,
    IReadOnlyList<WorkspacePatchResult>? PatchResults = null)
{
    public static WorkspacePatchApplyResult NotReverted(
        IReadOnlyList<WorkspacePatchConflict> conflicts,
        IReadOnlyList<string> unsupportedReasons,
        IReadOnlyList<string> stagedFiles,
        WorkspaceGitStatusResult? status = null,
        IReadOnlyList<WorkspacePatchResult>? patchResults = null)
    {
        return new WorkspacePatchApplyResult(
            Success: false,
            RevertedFiles: [],
            Conflicts: conflicts,
            UnsupportedReasons: unsupportedReasons,
            StagedFiles: stagedFiles,
            Summary: "Patch was not reverted.",
            Status: status,
            PatchResults: patchResults);
    }
}

public sealed record WorkspaceGitStatusResult(bool Dirty, IReadOnlyList<WorkspaceChangedFile> Files);

public sealed record WorkspaceChangedFile(string Path, string Status);

public sealed record WorkspaceCheckpointCaptureResult(
    string RepoRoot,
    string CheckpointRef,
    string CheckpointKind,
    string? Commit,
    string ThreadId,
    string? TurnId,
    string? MessageId,
    bool? Copied,
    string? SourceCheckpointRef);

public sealed record WorkspaceCheckpointDiffResult(
    string RepoRoot,
    string FromCheckpointRef,
    string ToCheckpointRef,
    string Diff);

public sealed record WorkspaceCheckpointRestorePreviewResult(
    bool CanRestore,
    string RepoRoot,
    string CheckpointRef,
    string? Commit,
    IReadOnlyList<string> AffectedFiles,
    IReadOnlyList<string> StagedFiles,
    IReadOnlyList<string> UntrackedFiles);

public sealed record WorkspaceCheckpointRestoreApplyResult(
    bool Success,
    string RepoRoot,
    string CheckpointRef,
    string BackupCheckpointRef,
    string BackupCommit,
    IReadOnlyList<string> RestoredFiles,
    WorkspaceGitStatusResult? Status);

file static class NativeWorkspaceStringExtensions
{
    public static IEnumerable<string> SplitLines(this string value)
    {
        return value.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
    }
}
