using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RemodexWindows.BridgeRuntime;

public sealed class NativeGitService
{
    private const string EmptyTreeHash = "4b825dc642cb6eb9a060e54bf8d69288fbee4904";
    private const int GitDraftPatchMaxBytes = 80_000;
    private static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(30);

    public async Task<NativeGitStatusResult> StatusAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var cwd = ResolveGitCwd(parameters);
        if (!await IsInsideWorkTreeAsync(cwd, cancellationToken))
        {
            return NativeGitStatusResult.NotRepository();
        }

        var porcelain = await GitAsync(cwd, cancellationToken, "status", "--porcelain=v1", "-b");
        var lines = porcelain.SplitLines().Where(static line => !string.IsNullOrWhiteSpace(line)).ToArray();
        var branchLine = lines.FirstOrDefault() ?? "";
        var fileLines = lines.Skip(1).ToArray();
        var branch = ParseBranch(branchLine);
        var tracking = ParseTracking(branchLine);
        var detached = branchLine.Contains("HEAD detached", StringComparison.OrdinalIgnoreCase) ||
            branchLine.Contains("no branch", StringComparison.OrdinalIgnoreCase);
        var repoRoot = await ResolveRepoRootAsync(cwd, cancellationToken);
        var aheadBehind = await ReadAheadBehindAsync(cwd, cancellationToken);
        var hasHeadCommit = await GitSucceedsAsync(cwd, cancellationToken, "rev-parse", "--verify", "HEAD");
        var hasPushRemote = await RemoteExistsAsync(cwd, TrackingRemoteName(tracking) ?? "origin", cancellationToken);
        var noUpstream = tracking is null && !detached;
        var dirty = fileLines.Length > 0;
        var publishedToRemote = !detached &&
            !string.IsNullOrWhiteSpace(branch) &&
            await GitSucceedsAsync(cwd, cancellationToken, "show-ref", "--verify", "--quiet", $"refs/remotes/origin/{branch}");

        return new NativeGitStatusResult(
            IsRepo: true,
            RepoRoot: repoRoot,
            Branch: branch,
            Tracking: tracking,
            Dirty: dirty,
            HasHeadCommit: hasHeadCommit,
            HasPushRemote: hasPushRemote,
            Ahead: aheadBehind.Ahead,
            Behind: aheadBehind.Behind,
            LocalOnlyCommitCount: 0,
            State: ComputeState(dirty, aheadBehind.Ahead, aheadBehind.Behind, detached, noUpstream),
            CanPush: hasPushRemote && hasHeadCommit && (aheadBehind.Ahead > 0 || noUpstream) && !detached,
            PublishedToRemote: publishedToRemote,
            Files: fileLines.Select(ParseChangedFile).Where(static file => file is not null).Cast<NativeGitChangedFile>().ToArray(),
            Diff: new NativeGitDiffTotals(0, 0, 0));
    }

    public async Task<NativeGitBranchesResult> BranchesAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var cwd = ResolveGitCwd(parameters);
        var output = await GitAsync(cwd, cancellationToken, "branch", "--no-color");
        var branches = new SortedSet<string>(StringComparer.Ordinal);
        var checkedOutElsewhere = new SortedSet<string>(StringComparer.Ordinal);
        var current = "";

        foreach (var line in output.SplitLines())
        {
            var entry = NormalizeBranchListEntry(line);
            if (entry is null)
            {
                continue;
            }

            if (entry.Name.Contains("HEAD detached", StringComparison.OrdinalIgnoreCase) || entry.Name == "(no branch)")
            {
                if (entry.IsCurrent)
                {
                    current = "HEAD";
                }

                continue;
            }

            branches.Add(entry.Name);
            if (entry.IsCheckedOutElsewhere)
            {
                checkedOutElsewhere.Add(entry.Name);
            }

            if (entry.IsCurrent)
            {
                current = entry.Name;
            }
        }

        if (string.IsNullOrWhiteSpace(current))
        {
            current = ParseBranch((await GitAsync(cwd, cancellationToken, "status", "--porcelain=v1", "-b")).SplitLines().FirstOrDefault() ?? "") ?? "";
            if (!string.IsNullOrWhiteSpace(current))
            {
                branches.Add(current);
            }
        }

        var defaultBranch = await DetectDefaultBranchAsync(cwd, branches.ToArray(), cancellationToken);
        var repoRoot = await ResolveRepoRootAsync(cwd, cancellationToken);
        var projectRelativePath = repoRoot is null ? "" : ResolveProjectRelativePath(cwd, repoRoot);
        var worktreePathByBranch = repoRoot is null
            ? new Dictionary<string, string>()
            : await WorktreePathByBranchAsync(cwd, projectRelativePath, cancellationToken);
        return new NativeGitBranchesResult(
            Branches: branches.ToArray(),
            BranchesCheckedOutElsewhere: checkedOutElsewhere.ToArray(),
            WorktreePathByBranch: worktreePathByBranch,
            LocalCheckoutPath: ScopedLocalCheckoutPath(repoRoot, projectRelativePath),
            Current: current,
            Default: defaultBranch,
            DefaultBranch: defaultBranch);
    }

    public async Task<NativeGitBranchesWithStatusResult> BranchesWithStatusAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var cwd = ResolveGitCwd(parameters);
        var status = await StatusAsync(parameters, cancellationToken);
        if (!status.IsRepo)
        {
            return new NativeGitBranchesWithStatusResult([], [], new Dictionary<string, string>(), null, null, null, null, status);
        }

        var branches = await BranchesAsync(parameters, cancellationToken);
        return new NativeGitBranchesWithStatusResult(
            branches.Branches,
            branches.BranchesCheckedOutElsewhere,
            branches.WorktreePathByBranch,
            branches.LocalCheckoutPath,
            branches.Current,
            branches.Default,
            branches.DefaultBranch,
            status);
    }

    public async Task<NativeGitInitResult> InitAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var cwd = ResolveExistingDirectory(parameters);
        if (await IsInsideWorkTreeAsync(cwd, cancellationToken))
        {
            throw new NativeGitException("already_git_repository", "This folder is already inside a Git repository.");
        }

        if (File.Exists(Path.Combine(cwd, ".git")) || Directory.Exists(Path.Combine(cwd, ".git")))
        {
            throw new NativeGitException("git_metadata_exists", "A .git entry already exists in this folder.");
        }

        try
        {
            await GitAsync(cwd, cancellationToken, "init", "-b", "main");
        }
        catch (NativeGitException ex) when (ex.Message.Contains("unknown switch", StringComparison.OrdinalIgnoreCase) ||
                                            ex.Message.Contains("unknown option", StringComparison.OrdinalIgnoreCase) ||
                                            ex.Message.Contains("usage: git init", StringComparison.OrdinalIgnoreCase))
        {
            await GitAsync(cwd, cancellationToken, "init");
            await GitAsync(cwd, cancellationToken, "symbolic-ref", "HEAD", "refs/heads/main");
        }

        return new NativeGitInitResult(await StatusAsync(parameters, cancellationToken));
    }

    public async Task<NativeGitDiffResult> DiffAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var cwd = ResolveGitCwd(parameters);
        var baseRef = await GitSucceedsAsync(cwd, cancellationToken, "rev-parse", "--verify", "HEAD")
            ? "HEAD"
            : EmptyTreeHash;
        var patch = await GitAsync(cwd, cancellationToken, "diff", "--binary", "--find-renames", baseRef);
        var untracked = await UntrackedFilesAsync(cwd, cancellationToken);
        if (untracked.Count > 0)
        {
            var untrackedPatches = new List<string>();
            foreach (var file in untracked)
            {
                var filePatch = await GitDiffNoIndexAsync(cwd, file, cancellationToken);
                if (!string.IsNullOrWhiteSpace(filePatch))
                {
                    untrackedPatches.Add(filePatch.Trim());
                }
            }

            patch = string.Join("\n\n", new[] { patch.Trim() }.Concat(untrackedPatches).Where(static value => !string.IsNullOrWhiteSpace(value)));
        }

        return new NativeGitDiffResult(patch.Trim());
    }

    public async Task<NativeGitCommitResult> CommitAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var cwd = ResolveGitCwd(parameters);
        var status = await GitAsync(cwd, cancellationToken, "status", "--porcelain");
        if (string.IsNullOrWhiteSpace(status))
        {
            throw new NativeGitException("nothing_to_commit", "Nothing to commit.");
        }

        var message = FirstString(parameters, "message");
        if (string.IsNullOrWhiteSpace(message))
        {
            message = "Changes from Codex";
        }

        await GitAsync(cwd, cancellationToken, "add", "-A");
        string output;
        try
        {
            output = await GitAsync(cwd, cancellationToken, "commit", "-m", message);
        }
        catch (NativeGitException ex)
        {
            throw new NativeGitException("commit_failed", ex.Message);
        }

        var hash = (await GitAsync(cwd, cancellationToken, "rev-parse", "--short", "HEAD")).Trim();
        var branch = (await GitAsync(cwd, cancellationToken, "rev-parse", "--abbrev-ref", "HEAD")).Trim();
        var summary = output.SplitLines().Select(static line => line.Trim()).LastOrDefault(static line => !string.IsNullOrWhiteSpace(line)) ?? "";
        return new NativeGitCommitResult(hash, branch, summary);
    }

    public async Task<NativeGitPushResult> PushAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var cwd = ResolveGitCwd(parameters);
        var statusOutput = await GitAsync(cwd, cancellationToken, "status", "--porcelain=v1", "-b");
        var branchLine = statusOutput.SplitLines().FirstOrDefault(static line => !string.IsNullOrWhiteSpace(line)) ?? "";
        var tracking = ParseTracking(branchLine);
        var remote = TrackingRemoteName(tracking) ?? "origin";
        if (!await RemoteExistsAsync(cwd, remote, cancellationToken))
        {
            throw new NativeGitException("no_remote", "Add a Git remote before pushing.");
        }

        var branch = (await GitAsync(cwd, cancellationToken, "rev-parse", "--abbrev-ref", "HEAD")).Trim();
        if (branch == "HEAD")
        {
            throw new NativeGitException("detached_head", "Cannot push from a detached HEAD.");
        }

        try
        {
            await GitAsync(cwd, cancellationToken, "push");
        }
        catch (NativeGitException ex) when (ex.Message.Contains("no upstream", StringComparison.OrdinalIgnoreCase) ||
                                            ex.Message.Contains("has no upstream branch", StringComparison.OrdinalIgnoreCase) ||
                                            string.IsNullOrWhiteSpace(tracking))
        {
            await GitAsync(cwd, cancellationToken, "push", "--set-upstream", remote, branch);
        }
        catch (NativeGitException ex) when (ex.Message.Contains("rejected", StringComparison.OrdinalIgnoreCase))
        {
            throw new NativeGitException("push_rejected", "Push rejected. Pull changes first.");
        }
        catch (NativeGitException ex)
        {
            throw new NativeGitException("push_failed", ex.Message);
        }

        return new NativeGitPushResult(branch, remote, await StatusAsync(parameters, cancellationToken));
    }

    public async Task<NativeGitPullResult> PullAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var cwd = ResolveGitCwd(parameters);
        try
        {
            await GitAsync(cwd, cancellationToken, "pull", "--rebase");
            return new NativeGitPullResult(true, await StatusAsync(parameters, cancellationToken));
        }
        catch (NativeGitException ex)
        {
            await GitSucceedsAsync(cwd, cancellationToken, "rebase", "--abort");
            throw new NativeGitException("pull_conflict", ex.Message.Contains("conflict", StringComparison.OrdinalIgnoreCase)
                ? "Pull failed due to conflicts. Rebase aborted."
                : ex.Message);
        }
    }

    public async Task<NativeGitCheckoutResult> CheckoutAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var cwd = ResolveGitCwd(parameters);
        var branch = FirstString(parameters, "branch");
        if (string.IsNullOrWhiteSpace(branch))
        {
            throw new NativeGitException("missing_branch", "Branch name is required.");
        }

        try
        {
            await GitAsync(cwd, cancellationToken, "switch", branch);
        }
        catch (NativeGitException ex) when (ex.Message.Contains("untracked working tree files would be overwritten", StringComparison.OrdinalIgnoreCase))
        {
            throw new NativeGitException("checkout_conflict_untracked_collision", "Cannot switch branches: untracked files would be overwritten.");
        }
        catch (NativeGitException ex) when (ex.Message.Contains("local changes to the following files would be overwritten", StringComparison.OrdinalIgnoreCase))
        {
            throw new NativeGitException("checkout_conflict_dirty_tree", "Cannot switch branches: tracked local changes would be overwritten.");
        }
        catch (NativeGitException ex) when (ex.Message.Contains("already used by worktree", StringComparison.OrdinalIgnoreCase) ||
                                            ex.Message.Contains("already checked out at", StringComparison.OrdinalIgnoreCase))
        {
            throw new NativeGitException("checkout_branch_in_other_worktree", "Cannot switch branches: this branch is already open in another worktree.");
        }
        catch (NativeGitException ex) when (ex.Message.Contains("invalid reference", StringComparison.OrdinalIgnoreCase) ||
                                            ex.Message.Contains("unknown revision", StringComparison.OrdinalIgnoreCase))
        {
            throw new NativeGitException("branch_not_found", $"Branch '{branch}' does not exist locally.");
        }
        catch (NativeGitException ex)
        {
            throw new NativeGitException("checkout_failed", ex.Message);
        }

        var status = await StatusAsync(parameters, cancellationToken);
        return new NativeGitCheckoutResult(status.Branch ?? branch, status.Tracking, status);
    }

    public async Task<NativeGitCreateBranchResult> CreateBranchAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var cwd = ResolveGitCwd(parameters);
        var branch = NormalizeBranchName(FirstString(parameters, "name"));
        if (string.IsNullOrWhiteSpace(branch))
        {
            throw new NativeGitException("missing_branch_name", "Branch name is required.");
        }

        try
        {
            await GitAsync(cwd, cancellationToken, "check-ref-format", "--branch", branch);
        }
        catch
        {
            throw new NativeGitException("invalid_branch_name", $"Branch '{branch}' is not a valid Git branch name.");
        }

        try
        {
            await GitAsync(cwd, cancellationToken, "switch", "-c", branch);
        }
        catch (NativeGitException ex) when (ex.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase))
        {
            throw new NativeGitException("branch_exists", $"Branch '{branch}' already exists.");
        }
        catch (NativeGitException ex)
        {
            throw new NativeGitException("create_branch_failed", ex.Message);
        }

        return new NativeGitCreateBranchResult(branch, await StatusAsync(parameters, cancellationToken));
    }

    public async Task<NativeGitCreateWorktreeResult> CreateWorktreeAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var cwd = ResolveGitCwd(parameters);
        var branch = NormalizeCreatedBranchName(FirstString(parameters, "name"));
        if (string.IsNullOrWhiteSpace(branch))
        {
            throw new NativeGitException("missing_branch_name", "Branch name is required.");
        }

        await AssertValidBranchNameAsync(cwd, branch, cancellationToken);
        var branches = await BranchesAsync(parameters, cancellationToken);
        var repoRoot = await ResolveRepoRootAsync(cwd, cancellationToken)
            ?? throw new NativeGitException("missing_working_directory", "Could not resolve the repository root.");
        var projectRelativePath = ResolveProjectRelativePath(cwd, repoRoot);
        var baseBranch = ResolveBaseBranchName(FirstString(parameters, "baseBranch"), branches.DefaultBranch);
        if (string.IsNullOrWhiteSpace(baseBranch))
        {
            throw new NativeGitException("missing_base_branch", "Base branch is required.");
        }

        if (!await LocalBranchExistsAsync(cwd, baseBranch, cancellationToken))
        {
            throw new NativeGitException("missing_base_branch", $"Base branch '{baseBranch}' is not available locally. Create or check out that branch first.");
        }

        if (branches.WorktreePathByBranch.TryGetValue(branch, out var existingPath))
        {
            if (SameFilePath(existingPath, cwd))
            {
                throw new NativeGitException("branch_already_open_here", $"Branch '{branch}' is already open in this project.");
            }

            return new NativeGitCreateWorktreeResult(branch, existingPath, AlreadyExisted: true);
        }

        if (await LocalBranchExistsAsync(cwd, branch, cancellationToken))
        {
            throw new NativeGitException("branch_exists", $"Branch '{branch}' already exists locally. Choose another name or open that branch instead.");
        }

        var worktreeRootPath = AllocateManagedWorktreePath(repoRoot);
        var transfer = ResolveWorktreeChangeTransfer(FirstString(parameters, "changeTransfer"));
        var transferState = await PrepareWorktreeChangeTransferAsync(repoRoot, worktreeRootPath, baseBranch, transfer, cancellationToken);
        var didCreateWorktree = false;
        try
        {
            await GitAsync(repoRoot, cancellationToken, "worktree", "add", "-b", branch, worktreeRootPath, baseBranch);
            didCreateWorktree = true;
            await ApplyPreparedWorktreeChangesAsync(repoRoot, worktreeRootPath, transferState, cancellationToken);
        }
        catch (NativeGitException ex)
        {
            if (didCreateWorktree)
            {
                await CleanupManagedWorktreeAsync(repoRoot, worktreeRootPath, branch, cancellationToken);
            }
            else
            {
                TryDeleteDirectory(Path.GetDirectoryName(worktreeRootPath));
            }

            await RestorePreparedWorktreeChangesAsync(repoRoot, transferState, cancellationToken);
            throw new NativeGitException("create_worktree_failed", ex.Message);
        }

        return new NativeGitCreateWorktreeResult(branch, ScopedWorktreePath(worktreeRootPath, projectRelativePath), AlreadyExisted: false);
    }

    public async Task<NativeGitCreateManagedWorktreeResult> CreateManagedWorktreeAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var cwd = ResolveGitCwd(parameters);
        var branches = await BranchesAsync(parameters, cancellationToken);
        var repoRoot = await ResolveRepoRootAsync(cwd, cancellationToken)
            ?? throw new NativeGitException("missing_working_directory", "Could not resolve the repository root.");
        var projectRelativePath = ResolveProjectRelativePath(cwd, repoRoot);
        var baseBranch = ResolveBaseBranchName(FirstString(parameters, "baseBranch"), branches.DefaultBranch);
        if (string.IsNullOrWhiteSpace(baseBranch))
        {
            throw new NativeGitException("missing_base_branch", "Base branch is required.");
        }

        if (!await LocalBranchExistsAsync(cwd, baseBranch, cancellationToken))
        {
            throw new NativeGitException("missing_base_branch", $"Base branch '{baseBranch}' is not available locally. Create or check out that branch first.");
        }

        var worktreeRootPath = AllocateManagedWorktreePath(repoRoot);
        var transfer = ResolveWorktreeChangeTransfer(FirstString(parameters, "changeTransfer"));
        var transferState = await PrepareWorktreeChangeTransferAsync(repoRoot, worktreeRootPath, baseBranch, transfer, cancellationToken);
        var didCreateWorktree = false;
        try
        {
            await GitAsync(repoRoot, cancellationToken, "worktree", "add", "--detach", worktreeRootPath, baseBranch);
            didCreateWorktree = true;
            await ApplyPreparedWorktreeChangesAsync(repoRoot, worktreeRootPath, transferState, cancellationToken);
        }
        catch (NativeGitException ex)
        {
            if (didCreateWorktree)
            {
                await CleanupManagedWorktreeAsync(repoRoot, worktreeRootPath, branchName: null, cancellationToken);
            }
            else
            {
                TryDeleteDirectory(Path.GetDirectoryName(worktreeRootPath));
            }

            await RestorePreparedWorktreeChangesAsync(repoRoot, transferState, cancellationToken);
            throw new NativeGitException("create_worktree_failed", ex.Message);
        }

        return new NativeGitCreateManagedWorktreeResult(
            WorktreePath: ScopedWorktreePath(worktreeRootPath, projectRelativePath),
            AlreadyExisted: false,
            BaseBranch: baseBranch,
            HeadMode: "detached",
            TransferredChanges: transferState.TransferredChanges);
    }

    public async Task<NativeGitRemoveWorktreeResult> RemoveWorktreeAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var cwd = ResolveGitCwd(parameters);
        var worktreeRootPath = await ResolveRepoRootAsync(cwd, cancellationToken)
            ?? throw new NativeGitException("missing_working_directory", "Could not resolve the worktree root for cleanup.");
        var localCheckoutRoot = await ResolveLocalCheckoutRootAsync(cwd, cancellationToken)
            ?? throw new NativeGitException("missing_working_directory", "Could not resolve the main checkout root for cleanup.");
        var branch = FirstString(parameters, "branch");
        if (SameFilePath(worktreeRootPath, localCheckoutRoot))
        {
            throw new NativeGitException("cannot_remove_local_checkout", "Cannot remove the main local checkout.");
        }

        if (!IsManagedWorktreePath(worktreeRootPath))
        {
            throw new NativeGitException("unmanaged_worktree", "Only managed worktrees can be removed automatically.");
        }

        await CleanupManagedWorktreeAsync(localCheckoutRoot, worktreeRootPath, string.IsNullOrWhiteSpace(branch) ? null : branch, cancellationToken);
        if (!string.IsNullOrWhiteSpace(branch) && await LocalBranchExistsAsync(localCheckoutRoot, branch, cancellationToken))
        {
            throw new NativeGitException("worktree_cleanup_failed", $"The temporary worktree was removed, but branch '{branch}' could not be deleted automatically.");
        }

        return new NativeGitRemoveWorktreeResult(Success: true);
    }

    public async Task<NativeGitManagedHandoffTransferResult> TransferManagedHandoffAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var cwd = ResolveGitCwd(parameters);
        var targetPath = FirstString(parameters, "targetPath", "targetProjectPath");
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            throw new NativeGitException("missing_handoff_target", "A handoff target path is required.");
        }

        if (!Directory.Exists(targetPath))
        {
            throw new NativeGitException("missing_handoff_target", "The destination for this handoff is not available on this Windows PC.");
        }

        var sourceRepoRoot = await ResolveRepoRootAsync(cwd, cancellationToken)
            ?? throw new NativeGitException("missing_handoff_source", "The current handoff source is not available on this Windows PC.");
        var sourceCheckoutRoot = await ResolveLocalCheckoutRootAsync(cwd, cancellationToken) ?? sourceRepoRoot;
        var targetRepoRoot = await ResolveRepoRootAsync(targetPath, cancellationToken)
            ?? throw new NativeGitException("missing_handoff_target", "The destination for this handoff is not inside a Git worktree.");
        var targetCheckoutRoot = await ResolveLocalCheckoutRootAsync(targetPath, cancellationToken) ?? targetRepoRoot;
        if (!SameFilePath(sourceCheckoutRoot, targetCheckoutRoot))
        {
            throw new NativeGitException("handoff_target_mismatch", "The selected handoff destination belongs to a different checkout.");
        }

        if (SameFilePath(cwd, targetPath))
        {
            return new NativeGitManagedHandoffTransferResult(true, NormalizeExistingPath(targetPath), TransferredChanges: false);
        }

        var sourceDirty = !string.IsNullOrWhiteSpace(await GitAsync(sourceRepoRoot, cancellationToken, "status", "--porcelain=v1"));
        if (!sourceDirty)
        {
            return new NativeGitManagedHandoffTransferResult(true, NormalizeExistingPath(targetPath), TransferredChanges: false);
        }

        var targetDirty = !string.IsNullOrWhiteSpace(await GitAsync(targetRepoRoot, cancellationToken, "status", "--porcelain=v1"));
        if (targetDirty)
        {
            throw new NativeGitException("handoff_target_dirty", "The handoff destination already has uncommitted changes. Clean it up before moving this thread there.");
        }

        var stashRef = await StashChangesForWorktreeHandoffAsync(sourceRepoRoot, cancellationToken);
        if (string.IsNullOrWhiteSpace(stashRef))
        {
            return new NativeGitManagedHandoffTransferResult(true, NormalizeExistingPath(targetPath), TransferredChanges: false);
        }

        try
        {
            await GitAsync(targetRepoRoot, cancellationToken, "stash", "apply", stashRef);
            await GitAsync(targetRepoRoot, cancellationToken, "stash", "drop", stashRef);
        }
        catch (NativeGitException ex)
        {
            await RollbackFailedHandoffTransferAsync(targetRepoRoot, cancellationToken);
            await RestorePreparedWorktreeChangesAsync(sourceRepoRoot, new WorktreeTransferState("move", stashRef, null), cancellationToken);
            throw new NativeGitException("handoff_transfer_failed", ex.Message);
        }

        return new NativeGitManagedHandoffTransferResult(true, NormalizeExistingPath(targetPath), TransferredChanges: true);
    }

    public async Task<NativeGitStackedActionResult> RunStackedActionAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var cwd = ResolveGitCwd(parameters);
        var action = NormalizeStackedGitAction(FirstString(parameters, "action"));

        if (Bool(parameters, "featureBranch"))
        {
            await CreateFeatureBranchAsync(parameters, cancellationToken);
        }

        var initialStatus = await StatusAsync(parameters, cancellationToken);
        var result = new NativeGitStackedActionResult(
            Action: action,
            Branch: new NativeGitStackedBranchResult(
                Status: Bool(parameters, "featureBranch") ? "created" : "skipped_not_requested",
                Name: Bool(parameters, "featureBranch") ? await CurrentBranchNameAsync(cwd, cancellationToken) : null),
            Commit: new NativeGitStackedCommitResult("skipped_not_requested", null, null, null, null, null),
            Push: new NativeGitStackedPushResult("skipped_not_requested", null, null, null),
            Pr: new NativeGitPullRequestResult("skipped_not_requested", null, null, null, null, null),
            Status: initialStatus);

        if (action == "push" && initialStatus.Dirty)
        {
            throw new NativeGitException("dirty_worktree", "Commit or stash local changes before pushing.");
        }

        var wantsCommit = action is "commit" or "commit_push" or "commit_push_pr";
        if (wantsCommit)
        {
            var beforeCommit = await StatusAsync(parameters, cancellationToken);
            if (beforeCommit.Dirty)
            {
                var message = FirstString(parameters, "commitMessage", "message");
                var commit = await CommitAsync(CloneWithString(parameters, "message", message), cancellationToken);
                result = result with
                {
                    Commit = new NativeGitStackedCommitResult(
                        Status: "created",
                        Hash: commit.Hash,
                        Branch: commit.Branch,
                        Summary: commit.Summary,
                        CommitSha: commit.Hash,
                        Subject: FirstCommitMessageLine(message)),
                };
            }
            else if (action == "commit")
            {
                throw new NativeGitException("nothing_to_commit", "Nothing to commit.");
            }
            else
            {
                result = result with { Commit = new NativeGitStackedCommitResult("skipped_clean", null, null, null, null, null) };
            }
        }

        var beforePush = await StatusAsync(parameters, cancellationToken);
        var wantsPr = action is "create_pr" or "commit_push_pr";
        var shouldPush = action is "push" or "commit_push" or "commit_push_pr" ||
            (action == "create_pr" && (string.IsNullOrWhiteSpace(beforePush.Tracking) || beforePush.Ahead > 0));
        if (shouldPush)
        {
            if (action == "push" && !beforePush.CanPush)
            {
                throw new NativeGitException("nothing_to_push", "Nothing to push.");
            }

            if (action == "commit_push" && result.Commit.Status == "skipped_clean" && !beforePush.CanPush)
            {
                throw new NativeGitException("nothing_to_commit", "Nothing to commit or push.");
            }

            if (beforePush.Dirty)
            {
                throw new NativeGitException("dirty_worktree", "Commit or stash local changes before pushing.");
            }

            var push = await PushAsync(parameters, cancellationToken);
            result = result with
            {
                Push = new NativeGitStackedPushResult("pushed", push.Branch, push.Remote, push.Status),
            };
        }

        if (wantsPr)
        {
            var pr = await CreatePullRequestAsync(CloneWithBool(parameters, "pushBeforeCreate", false), cancellationToken);
            result = result with { Pr = pr };
        }

        return result with { Status = await StatusAsync(parameters, cancellationToken) };
    }

    public async Task<NativeGitGeneratedCommitMessageResult> GenerateCommitMessageAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var cwd = ResolveGitCwd(parameters);
        var status = await StatusAsync(parameters, cancellationToken);
        if (!status.Dirty)
        {
            throw new NativeGitException("nothing_to_commit", "Nothing to commit.");
        }

        var subject = BuildCommitSubject(status.Files);
        var body = string.Join("\n", BuildCommitBody(status.Files));
        return new NativeGitGeneratedCommitMessageResult(subject, body, $"{subject}\n\n{body}");
    }

    public async Task<NativeGitPullRequestDraftResult> GeneratePullRequestDraftAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var cwd = ResolveGitCwd(parameters);
        var context = await BuildPullRequestDraftContextAsync(cwd, parameters, cancellationToken);
        var title = BuildPullRequestTitle(context);
        var body = BuildPullRequestBody(context);
        return new NativeGitPullRequestDraftResult(title, body);
    }

    public async Task<NativeGitPullRequestResult> CreatePullRequestAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var cwd = ResolveGitCwd(parameters);
        var status = await StatusAsync(parameters, cancellationToken);
        if (status.Dirty)
        {
            throw new NativeGitException("dirty_worktree", "Commit local changes before creating a PR.");
        }

        var branch = status.Branch ?? await CurrentBranchNameAsync(cwd, cancellationToken);
        if (string.IsNullOrWhiteSpace(branch) || branch == "HEAD")
        {
            throw new NativeGitException("no_branch", "No current branch found.");
        }

        if (Bool(parameters, "pushBeforeCreate", defaultValue: true) &&
            (string.IsNullOrWhiteSpace(status.Tracking) || status.Ahead > 0))
        {
            await PushAsync(parameters, cancellationToken);
            status = await StatusAsync(parameters, cancellationToken);
        }

        var branches = await BranchesAsync(parameters, cancellationToken);
        var baseBranch = ResolveBaseBranchName(FirstString(parameters, "baseBranch"), branches.Default ?? branches.DefaultBranch);
        if (string.IsNullOrWhiteSpace(baseBranch))
        {
            throw new NativeGitException("no_default_branch", "Could not determine the repository default branch.");
        }

        if (string.Equals(baseBranch, branch, StringComparison.Ordinal))
        {
            throw new NativeGitException("pull_request_same_branch", $"Cannot create a pull request from '{branch}' into itself. Create or switch to a feature branch first.");
        }

        await EnsureGitHubCliReadyAsync(cwd, cancellationToken);
        var existing = await FindOpenPullRequestAsync(cwd, branch, cancellationToken);
        if (existing is not null)
        {
            return PullRequestResult("opened_existing", existing, baseBranch, branch);
        }

        var draft = await GeneratePullRequestDraftAsync(parameters, cancellationToken);
        var bodyFile = Path.Combine(Path.GetTempPath(), $"remodex-pr-body-{Environment.ProcessId}-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}-{RandomHex(4)}.md");
        await File.WriteAllTextAsync(bodyFile, draft.Body, Encoding.UTF8, cancellationToken);
        try
        {
            var createOutput = await GitHubCliAsync(cwd, cancellationToken,
                "pr", "create",
                "--base", baseBranch,
                "--head", branch,
                "--title", draft.Title,
                "--body-file", bodyFile);
            var created = await FindOpenPullRequestAsync(cwd, branch, cancellationToken);
            var createdUrl = ParsePullRequestUrlFromText(createOutput.Stdout + "\n" + createOutput.Stderr);
            return PullRequestResult("created", created, baseBranch, branch, draft.Title, createdUrl);
        }
        catch (NativeGitException ex) when (IsPullRequestAlreadyExistsMessage(ex.Message))
        {
            var existingFromError = await FindOpenPullRequestAsync(cwd, branch, cancellationToken);
            return PullRequestResult("opened_existing", existingFromError, baseBranch, branch, draft.Title);
        }
        finally
        {
            TryDeleteFile(bodyFile);
        }
    }

    public async Task<NativeGitStashResult> StashAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var cwd = ResolveGitCwd(parameters);
        var output = await GitAsync(cwd, cancellationToken, "stash", "push", "-u");
        return new NativeGitStashResult(
            Success: true,
            Message: string.IsNullOrWhiteSpace(output) ? "No local changes to save." : output.Trim(),
            Status: await StatusAsync(parameters, cancellationToken));
    }

    public async Task<NativeGitStashResult> StashPopAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var cwd = ResolveGitCwd(parameters);
        string output;
        try
        {
            output = await GitAsync(cwd, cancellationToken, "stash", "pop");
        }
        catch (NativeGitException ex) when (ex.Message.Contains("No stash entries found", StringComparison.OrdinalIgnoreCase))
        {
            throw new NativeGitException("stash_empty", "No stashed changes to apply.");
        }
        catch (NativeGitException ex)
        {
            throw new NativeGitException("stash_pop_failed", ex.Message);
        }

        return new NativeGitStashResult(
            Success: true,
            Message: output.Trim(),
            Status: await StatusAsync(parameters, cancellationToken));
    }

    public async Task<NativeGitResetResult> ResetToRemoteAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var cwd = ResolveGitCwd(parameters);
        var confirm = FirstString(parameters, "confirm");
        if (confirm != "discard_runtime_changes")
        {
            throw new NativeGitException("confirmation_required", "Reset requires confirm=discard_runtime_changes.");
        }

        var hasUpstream = await GitSucceedsAsync(cwd, cancellationToken, "rev-parse", "--verify", "@{u}");
        if (hasUpstream)
        {
            await GitAsync(cwd, cancellationToken, "fetch");
            await GitAsync(cwd, cancellationToken, "reset", "--hard", "@{u}");
        }
        else
        {
            await GitAsync(cwd, cancellationToken, "checkout", "--", ".");
        }

        await GitAsync(cwd, cancellationToken, "clean", "-fd");
        return new NativeGitResetResult(true, await StatusAsync(parameters, cancellationToken));
    }

    public async Task<NativeGitLogResult> LogAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var cwd = ResolveGitCwd(parameters);
        var output = await GitAsync(cwd, cancellationToken, "log", "-20", "--format=%H%x00%s%x00%an%x00%aI");
        var commits = output.SplitLines()
            .Where(static line => !string.IsNullOrWhiteSpace(line))
            .Select(static line =>
            {
                var parts = line.Split('\0');
                return new NativeGitCommit(
                    Hash: (parts.ElementAtOrDefault(0) ?? "").Substring(0, Math.Min(7, parts.ElementAtOrDefault(0)?.Length ?? 0)),
                    Message: parts.ElementAtOrDefault(1) ?? "",
                    Author: parts.ElementAtOrDefault(2) ?? "",
                    Date: parts.ElementAtOrDefault(3) ?? "");
            })
            .ToArray();

        return new NativeGitLogResult(commits);
    }

    public async Task<NativeGitRemoteUrlResult> RemoteUrlAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var cwd = ResolveGitCwd(parameters);
        var raw = (await GitAsync(cwd, cancellationToken, "config", "--get", "remote.origin.url")).Trim();
        return new NativeGitRemoteUrlResult(raw, ParseOwnerRepo(raw));
    }

    private static string ResolveGitCwd(JsonElement parameters)
    {
        var requested = FirstString(parameters, "cwd", "currentWorkingDirectory");
        if (string.IsNullOrWhiteSpace(requested))
        {
            throw new NativeGitException("missing_working_directory", "Git actions require a bound local working directory.");
        }

        if (!Directory.Exists(requested))
        {
            throw new NativeGitException("missing_working_directory", "The requested local working directory does not exist on this Windows PC.");
        }

        return requested;
    }

    private static string ResolveExistingDirectory(JsonElement parameters)
    {
        var requested = FirstString(parameters, "cwd", "currentWorkingDirectory");
        if (string.IsNullOrWhiteSpace(requested))
        {
            throw new NativeGitException("missing_working_directory", "Git actions require a bound local working directory.");
        }

        if (!Directory.Exists(requested))
        {
            throw new NativeGitException("missing_working_directory", "The requested local working directory does not exist on this Windows PC.");
        }

        return requested;
    }

    private static async Task<bool> IsInsideWorkTreeAsync(string cwd, CancellationToken cancellationToken)
    {
        try
        {
            return (await GitAsync(cwd, cancellationToken, "rev-parse", "--is-inside-work-tree")).Trim() == "true";
        }
        catch
        {
            return false;
        }
    }

    private static async Task<string?> ResolveRepoRootAsync(string cwd, CancellationToken cancellationToken)
    {
        try
        {
            var root = (await GitAsync(cwd, cancellationToken, "rev-parse", "--show-toplevel")).Trim();
            return string.IsNullOrWhiteSpace(root) ? null : root;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<(int Ahead, int Behind)> ReadAheadBehindAsync(string cwd, CancellationToken cancellationToken)
    {
        try
        {
            var output = await GitAsync(cwd, cancellationToken, "rev-list", "--left-right", "--count", "HEAD...@{u}");
            var parts = output.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            return (ParseInt(parts.ElementAtOrDefault(0)), ParseInt(parts.ElementAtOrDefault(1)));
        }
        catch
        {
            return (0, 0);
        }
    }

    private static Task<bool> RemoteExistsAsync(string cwd, string remoteName, CancellationToken cancellationToken)
    {
        return GitSucceedsAsync(cwd, cancellationToken, "config", "--get", $"remote.{remoteName}.url");
    }

    private static async Task<IReadOnlyDictionary<string, string>> WorktreePathByBranchAsync(string cwd, string projectRelativePath, CancellationToken cancellationToken)
    {
        var output = await GitAsync(cwd, cancellationToken, "worktree", "list", "--porcelain");
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var record in output.Replace("\r\n", "\n", StringComparison.Ordinal).Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var lines = record.Split('\n').Select(static line => line.Trim()).Where(static line => line.Length > 0).ToArray();
            var worktreePath = lines.FirstOrDefault(static line => line.StartsWith("worktree ", StringComparison.Ordinal))?["worktree ".Length..].Trim();
            var branchRef = lines.FirstOrDefault(static line => line.StartsWith("branch ", StringComparison.Ordinal))?["branch ".Length..].Trim();
            var branchName = NormalizeWorktreeBranchRef(branchRef);
            if (!string.IsNullOrWhiteSpace(worktreePath) && !string.IsNullOrWhiteSpace(branchName))
            {
                result[branchName] = ScopedWorktreePath(worktreePath, projectRelativePath);
            }
        }

        return result;
    }

    private static async Task<string?> ResolveLocalCheckoutRootAsync(string cwd, CancellationToken cancellationToken)
    {
        var root = await ResolveRepoRootAsync(cwd, cancellationToken);
        if (root is null)
        {
            return null;
        }

        var output = await GitAsync(root, cancellationToken, "worktree", "list", "--porcelain");
        foreach (var record in output.Replace("\r\n", "\n", StringComparison.Ordinal).Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
        {
            var lines = record.Split('\n').Select(static line => line.Trim()).Where(static line => line.Length > 0).ToArray();
            var worktreePath = lines.FirstOrDefault(static line => line.StartsWith("worktree ", StringComparison.Ordinal))?["worktree ".Length..].Trim();
            var bare = lines.Any(static line => line == "bare");
            var detached = lines.Any(static line => line == "detached");
            if (!string.IsNullOrWhiteSpace(worktreePath) && !bare && !detached && !IsManagedWorktreePath(worktreePath))
            {
                return NormalizeExistingPath(worktreePath);
            }
        }

        return root;
    }

    private static async Task<bool> LocalBranchExistsAsync(string cwd, string branchName, CancellationToken cancellationToken)
    {
        return await GitSucceedsAsync(cwd, cancellationToken, "show-ref", "--verify", "--quiet", $"refs/heads/{branchName}");
    }

    private static async Task AssertValidBranchNameAsync(string cwd, string branchName, CancellationToken cancellationToken)
    {
        if (!await GitSucceedsAsync(cwd, cancellationToken, "check-ref-format", "--branch", branchName))
        {
            throw new NativeGitException("invalid_branch_name", $"Branch '{branchName}' is not a valid Git branch name.");
        }
    }

    private static async Task<WorktreeTransferState> PrepareWorktreeChangeTransferAsync(string repoRoot, string worktreeRootPath, string baseBranch, string transfer, CancellationToken cancellationToken)
    {
        if (transfer == "none")
        {
            return WorktreeTransferState.None;
        }

        var currentBranch = (await GitAsync(repoRoot, cancellationToken, "rev-parse", "--abbrev-ref", "HEAD")).Trim();
        var dirty = !string.IsNullOrWhiteSpace(await GitAsync(repoRoot, cancellationToken, "status", "--porcelain=v1"));
        if (!dirty)
        {
            return WorktreeTransferState.None;
        }

        if (!string.Equals(currentBranch, baseBranch, StringComparison.Ordinal))
        {
            var transferVerb = transfer == "copy" ? "copy" : "move";
            throw new NativeGitException("dirty_worktree_base_mismatch", $"Uncommitted changes can {transferVerb} into a new worktree only from {currentBranch}. Switch the base branch to match or clean up local changes first.");
        }

        if (transfer == "copy")
        {
            return new WorktreeTransferState(TransferMode: "copy", StashRef: null, PatchText: await CaptureLocalChangesPatchAsync(repoRoot, cancellationToken));
        }

        var stashRef = await StashChangesForWorktreeHandoffAsync(repoRoot, cancellationToken);
        return string.IsNullOrWhiteSpace(stashRef)
            ? WorktreeTransferState.None
            : new WorktreeTransferState(TransferMode: "move", StashRef: stashRef, PatchText: null);
    }

    private static async Task ApplyPreparedWorktreeChangesAsync(string repoRoot, string worktreeRootPath, WorktreeTransferState state, CancellationToken cancellationToken)
    {
        if (state.TransferMode == "copy" && !string.IsNullOrWhiteSpace(state.PatchText))
        {
            await ApplyPatchFileAsync(worktreeRootPath, state.PatchText, cancellationToken);
        }
        else if (state.TransferMode == "move" && !string.IsNullOrWhiteSpace(state.StashRef))
        {
            await GitAsync(worktreeRootPath, cancellationToken, "stash", "pop", state.StashRef);
        }
    }

    private static async Task RestorePreparedWorktreeChangesAsync(string repoRoot, WorktreeTransferState state, CancellationToken cancellationToken)
    {
        if (state.TransferMode == "move" && !string.IsNullOrWhiteSpace(state.StashRef))
        {
            try
            {
                await GitAsync(repoRoot, cancellationToken, "stash", "pop", state.StashRef);
            }
            catch
            {
                // Best effort restore after a failed handoff.
            }
        }
    }

    private static async Task<string?> StashChangesForWorktreeHandoffAsync(string repoRoot, CancellationToken cancellationToken)
    {
        var label = $"remodex-worktree-handoff-{RandomHex(6)}";
        var output = await GitAsync(repoRoot, cancellationToken, "stash", "push", "--include-untracked", "--message", label);
        if (output.Contains("No local changes", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var list = await GitAsync(repoRoot, cancellationToken, "stash", "list", "--format=%gd%x00%s");
        foreach (var line in list.SplitLines().Select(static line => line.Trim()).Where(static line => line.Length > 0))
        {
            var parts = line.Split('\0');
            if (parts.Length >= 2 && parts[1].Contains(label, StringComparison.Ordinal))
            {
                return parts[0].Trim();
            }
        }

        throw new NativeGitException("create_worktree_failed", "Could not prepare local changes for the worktree handoff.");
    }

    private static async Task<string> CaptureLocalChangesPatchAsync(string repoRoot, CancellationToken cancellationToken)
    {
        var trackedPatch = await GitAsync(repoRoot, cancellationToken, "diff", "--binary", "--find-renames", "HEAD");
        var untracked = await UntrackedFilesAsync(repoRoot, cancellationToken);
        var untrackedPatches = new List<string>();
        foreach (var file in untracked)
        {
            var patch = await GitDiffNoIndexAsync(repoRoot, file, cancellationToken);
            if (!string.IsNullOrWhiteSpace(patch))
            {
                untrackedPatches.Add(patch);
            }
        }

        return string.Join("\n", new[] { trackedPatch }.Concat(untrackedPatches).Where(static patch => !string.IsNullOrWhiteSpace(patch)).Select(EnsureTrailingNewline));
    }

    private static async Task ApplyPatchFileAsync(string cwd, string patchText, CancellationToken cancellationToken)
    {
        var patchPath = Path.Combine(Path.GetTempPath(), $"remodex-worktree-copy-{Guid.NewGuid():N}.patch");
        try
        {
            await File.WriteAllTextAsync(patchPath, EnsureTrailingNewline(patchText), new UTF8Encoding(false), cancellationToken);
            await GitAsync(cwd, cancellationToken, "apply", "--binary", "--whitespace=nowarn", patchPath);
        }
        finally
        {
            TryDeleteFile(patchPath);
        }
    }

    private static async Task CleanupManagedWorktreeAsync(string repoRoot, string worktreeRootPath, string? branchName, CancellationToken cancellationToken)
    {
        try
        {
            await GitAsync(repoRoot, cancellationToken, "worktree", "remove", "--force", worktreeRootPath);
        }
        catch
        {
            // Directory cleanup below is the fallback.
        }

        if (!string.IsNullOrWhiteSpace(branchName))
        {
            try
            {
                await GitAsync(repoRoot, cancellationToken, "branch", "-D", branchName);
            }
            catch
            {
                // Best effort: Git may refuse if the branch was not created by this flow.
            }
        }

        TryDeleteDirectory(Path.GetDirectoryName(worktreeRootPath));
    }

    private static async Task RollbackFailedHandoffTransferAsync(string targetRepoRoot, CancellationToken cancellationToken)
    {
        try
        {
            await GitAsync(targetRepoRoot, cancellationToken, "reset", "--hard", "HEAD");
        }
        catch
        {
        }

        try
        {
            await GitAsync(targetRepoRoot, cancellationToken, "clean", "-fd");
        }
        catch
        {
        }
    }

    private static async Task<bool> GitSucceedsAsync(string cwd, CancellationToken cancellationToken, params string[] args)
    {
        try
        {
            await GitAsync(cwd, cancellationToken, args);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<string> GitAsync(string cwd, CancellationToken cancellationToken, params string[] args)
    {
        using var timeoutCts = new CancellationTokenSource(GitTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        var startInfo = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = cwd,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true,
        };

        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = Process.Start(startInfo) ?? throw new NativeGitException("git_unavailable", "Git is not available on PATH.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync(linkedCts.Token);
        var stderrTask = process.StandardError.ReadToEndAsync(linkedCts.Token);
        await process.WaitForExitAsync(linkedCts.Token);
        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        if (process.ExitCode == 0)
        {
            return stdout;
        }

        var message = string.IsNullOrWhiteSpace(stderr) ? "git command failed" : stderr.Trim();
        throw new NativeGitException("git_error", message);
    }

    private static async Task<NativeProcessResult> GitHubCliAsync(string cwd, CancellationToken cancellationToken, params string[] args)
    {
        using var timeoutCts = new CancellationTokenSource(GitTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        var startInfo = new ProcessStartInfo
        {
            FileName = "gh",
            WorkingDirectory = cwd,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true,
        };

        foreach (var arg in args)
        {
            startInfo.ArgumentList.Add(arg);
        }

        Process process;
        try
        {
            process = Process.Start(startInfo) ?? throw new NativeGitException("github_cli_unavailable", "GitHub CLI is unavailable.");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new NativeGitException("github_cli_unavailable", ex.Message);
        }

        using (process)
        {
            var stdoutTask = process.StandardOutput.ReadToEndAsync(linkedCts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(linkedCts.Token);
            await process.WaitForExitAsync(linkedCts.Token);
            var stdout = await stdoutTask;
            var stderr = await stderrTask;
            if (process.ExitCode == 0)
            {
                return new NativeProcessResult(stdout, stderr);
            }

            var message = string.IsNullOrWhiteSpace(stderr) ? stdout.Trim() : stderr.Trim();
            throw new NativeGitException("github_cli_unavailable", string.IsNullOrWhiteSpace(message) ? "GitHub CLI command failed." : message);
        }
    }

    private static async Task EnsureGitHubCliReadyAsync(string cwd, CancellationToken cancellationToken)
    {
        await GitHubCliAsync(cwd, cancellationToken, "auth", "status");
    }

    private static async Task<NativeGitHubPullRequest?> FindOpenPullRequestAsync(string cwd, string branch, CancellationToken cancellationToken)
    {
        var output = await GitHubCliAsync(cwd, cancellationToken,
            "pr", "list",
            "--head", branch,
            "--state", "open",
            "--limit", "1",
            "--json", "number,title,url,baseRefName,headRefName,state");
        try
        {
            using var document = JsonDocument.Parse(output.Stdout.Trim().Length == 0 ? "[]" : output.Stdout);
            var first = document.RootElement.ValueKind == JsonValueKind.Array
                ? document.RootElement.EnumerateArray().FirstOrDefault()
                : default;
            if (first.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            return new NativeGitHubPullRequest(
                Number: first.TryGetProperty("number", out var number) && number.TryGetInt32(out var n) ? n : null,
                Title: JsonString(first, "title"),
                Url: JsonString(first, "url"),
                BaseRefName: JsonString(first, "baseRefName"),
                HeadRefName: JsonString(first, "headRefName"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<NativePullRequestDraftContext> BuildPullRequestDraftContextAsync(string cwd, JsonElement parameters, CancellationToken cancellationToken)
    {
        var branches = await BranchesAsync(parameters, cancellationToken);
        var currentBranch = branches.Current.Trim();
        var baseBranch = ResolveBaseBranchName(FirstString(parameters, "baseBranch"), branches.Default ?? branches.DefaultBranch);
        if (string.IsNullOrWhiteSpace(currentBranch))
        {
            throw new NativeGitException("no_branch", "No current branch found.");
        }

        if (string.IsNullOrWhiteSpace(baseBranch))
        {
            throw new NativeGitException("no_default_branch", "Could not determine the repository default branch.");
        }

        var baseRef = await ResolvePullRequestBaseRefAsync(cwd, baseBranch, cancellationToken);
        var mergeBase = (await GitAsync(cwd, cancellationToken, "merge-base", "HEAD", baseRef)).Trim();
        var numstat = await GitAsync(cwd, cancellationToken, "diff", "--numstat", $"{mergeBase}..HEAD");
        var diff = ParseNumstatTotals(numstat);
        var patch = TruncateDraftPatch((await GitAsync(cwd, cancellationToken, "diff", "--binary", "--find-renames", $"{mergeBase}..HEAD")).Trim());
        var commits = (await GitAsync(cwd, cancellationToken, "log", "--format=%h %s", $"{mergeBase}..HEAD"))
            .SplitLines()
            .Select(static line => line.Trim())
            .Where(static line => !string.IsNullOrWhiteSpace(line))
            .Take(40)
            .ToArray();

        if (string.IsNullOrWhiteSpace(patch) && commits.Length == 0)
        {
            throw new NativeGitException("nothing_to_compare", "No branch changes are available for a pull request.");
        }

        var repoRoot = await ResolveRepoRootAsync(cwd, cancellationToken) ?? cwd;
        return new NativePullRequestDraftContext(repoRoot, currentBranch, baseBranch, mergeBase, diff, commits, patch);
    }

    private static async Task<string> ResolvePullRequestBaseRefAsync(string cwd, string branchName, CancellationToken cancellationToken)
    {
        var remoteRef = $"refs/remotes/origin/{branchName}";
        if (await GitSucceedsAsync(cwd, cancellationToken, "show-ref", "--verify", "--quiet", remoteRef))
        {
            return remoteRef;
        }

        var localRef = $"refs/heads/{branchName}";
        if (await GitSucceedsAsync(cwd, cancellationToken, "show-ref", "--verify", "--quiet", localRef))
        {
            return localRef;
        }

        return branchName;
    }

    private static NativeGitDiffTotals ParseNumstatTotals(string output)
    {
        var additions = 0;
        var deletions = 0;
        var binaryFiles = 0;
        foreach (var line in output.SplitLines())
        {
            var parts = line.Split('\t');
            if (parts.Length < 2)
            {
                continue;
            }

            if (parts[0] == "-" || parts[1] == "-")
            {
                binaryFiles++;
                continue;
            }

            additions += ParseInt(parts[0]);
            deletions += ParseInt(parts[1]);
        }

        return new NativeGitDiffTotals(additions, deletions, binaryFiles);
    }

    private static string TruncateDraftPatch(string patch)
    {
        if (Encoding.UTF8.GetByteCount(patch) <= GitDraftPatchMaxBytes)
        {
            return patch;
        }

        var kept = new List<string>();
        var byteCount = 0;
        foreach (var line in patch.SplitLines())
        {
            var lineBytes = Encoding.UTF8.GetByteCount(line + "\n");
            if (byteCount + lineBytes > GitDraftPatchMaxBytes)
            {
                break;
            }

            kept.Add(line);
            byteCount += lineBytes;
        }

        kept.Add("");
        kept.Add($"[Diff truncated for draft generation after {GitDraftPatchMaxBytes} bytes.]");
        return string.Join("\n", kept);
    }

    private static string BuildCommitSubject(IReadOnlyList<NativeGitChangedFile> files)
    {
        if (files.Count == 0)
        {
            return "Update project files";
        }

        var primary = files[0].Path;
        var name = Path.GetFileName(primary);
        if (string.IsNullOrWhiteSpace(name))
        {
            name = primary;
        }

        var subject = files.Count == 1 ? $"Update {name}" : $"Update {name} and related files";
        return subject.Length <= 72 ? subject : subject[..72].TrimEnd();
    }

    private static IReadOnlyList<string> BuildCommitBody(IReadOnlyList<NativeGitChangedFile> files)
    {
        var groups = files
            .GroupBy(static file => NormalizeStatusLabel(file.Status))
            .Select(static group => $"- {group.Key} {group.Count()} file{(group.Count() == 1 ? "" : "s")}.")
            .Take(4)
            .ToList();
        if (groups.Count == 0)
        {
            groups.Add("- Update project files.");
        }

        var examples = files.Take(3).Select(static file => file.Path).ToArray();
        if (examples.Length > 0)
        {
            groups.Add($"- Touch {string.Join(", ", examples)}{(files.Count > examples.Length ? ", and more" : "")}.");
        }

        return groups;
    }

    private static string NormalizeStatusLabel(string status)
    {
        return status.Trim() switch
        {
            "??" => "Add",
            "D" or "D " or " D" => "Remove",
            "R" or "R " or " R" => "Rename",
            _ => "Update",
        };
    }

    private static string BuildPullRequestTitle(NativePullRequestDraftContext context)
    {
        var firstCommit = context.CommitList.FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(firstCommit))
        {
            var space = firstCommit.IndexOf(' ');
            var subject = space >= 0 ? firstCommit[(space + 1)..].Trim() : firstCommit.Trim();
            if (!string.IsNullOrWhiteSpace(subject))
            {
                return subject.Length <= 90 ? subject : subject[..90].TrimEnd();
            }
        }

        return $"Update {context.CurrentBranch}";
    }

    private static string BuildPullRequestBody(NativePullRequestDraftContext context)
    {
        var commitCount = context.CommitList.Count;
        var commitLines = commitCount == 0
            ? "- No commits listed."
            : string.Join("\n", context.CommitList.Take(8).Select(static commit => $"- {commit}"));
        return string.Join("\n", new[]
        {
            "## Summary",
            $"- Prepare changes from `{context.CurrentBranch}` for review.",
            $"- Includes {commitCount} commit{(commitCount == 1 ? "" : "s")} with diff totals +{context.Diff.Additions} -{context.Diff.Deletions} binary={context.Diff.BinaryFiles}.",
            "",
            "## Testing",
            "- Not run from Remodex.",
            "",
            "## Notes",
            $"- Base branch: `{context.BaseBranch}`.",
            $"- Merge base: `{context.MergeBase}`.",
            "- Commits:",
            commitLines,
        });
    }

    private static NativeGitPullRequestResult PullRequestResult(
        string status,
        NativeGitHubPullRequest? pullRequest,
        string baseBranch,
        string branch,
        string fallbackTitle = "",
        string? fallbackUrl = null)
    {
        return new NativeGitPullRequestResult(
            status,
            pullRequest?.Url ?? fallbackUrl,
            pullRequest?.Number,
            pullRequest?.BaseRefName ?? baseBranch,
            pullRequest?.HeadRefName ?? branch,
            pullRequest?.Title ?? fallbackTitle);
    }

    private static bool IsPullRequestAlreadyExistsMessage(string message)
    {
        return message.Contains("pull request", StringComparison.OrdinalIgnoreCase) &&
            message.Contains("already exists", StringComparison.OrdinalIgnoreCase);
    }

    private static string? ParsePullRequestUrlFromText(string text)
    {
        const string marker = "https://github.com/";
        var start = text.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        while (start >= 0)
        {
            var end = start;
            while (end < text.Length && IsPullRequestUrlCharacter(text[end]))
            {
                end++;
            }

            var candidate = text[start..end];
            if (candidate.Contains("/pull/", StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }

            start = text.IndexOf(marker, end, StringComparison.OrdinalIgnoreCase);
        }

        return null;
    }

    private static bool IsPullRequestUrlCharacter(char value)
    {
        return !char.IsWhiteSpace(value) && value != '"' && value != '\'' && value != '<' && value != '>';
    }

    private static string? JsonString(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static async Task<IReadOnlyList<string>> UntrackedFilesAsync(string cwd, CancellationToken cancellationToken)
    {
        var output = await GitAsync(cwd, cancellationToken, "ls-files", "--others", "--exclude-standard");
        return output.SplitLines()
            .Select(static line => line.Trim())
            .Where(static line => !string.IsNullOrWhiteSpace(line))
            .ToArray();
    }

    private static async Task<string> GitDiffNoIndexAsync(string cwd, string filePath, CancellationToken cancellationToken)
    {
        return await GitNoIndexAllowDifferenceAsync(cwd, filePath, cancellationToken);
    }

    private static async Task<string> GitNoIndexAllowDifferenceAsync(string cwd, string filePath, CancellationToken cancellationToken)
    {
        using var timeoutCts = new CancellationTokenSource(GitTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        var startInfo = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = cwd,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true,
        };
        foreach (var arg in new[] { "diff", "--no-index", "--binary", "--", "NUL", filePath })
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = Process.Start(startInfo) ?? throw new NativeGitException("git_unavailable", "Git is not available on PATH.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync(linkedCts.Token);
        var stderrTask = process.StandardError.ReadToEndAsync(linkedCts.Token);
        await process.WaitForExitAsync(linkedCts.Token);
        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        if (process.ExitCode is 0 or 1)
        {
            return stdout;
        }

        throw new NativeGitException("git_error", string.IsNullOrWhiteSpace(stderr) ? "git diff --no-index failed" : stderr.Trim());
    }

    private static NativeGitChangedFile? ParseChangedFile(string line)
    {
        if (line.Length < 4)
        {
            return null;
        }

        return new NativeGitChangedFile(
            Path: line[3..].Trim(),
            Status: line[..2].Trim());
    }

    private static string? ParseBranch(string line)
    {
        if (!line.StartsWith("## ", StringComparison.Ordinal))
        {
            return null;
        }

        var value = line[3..];
        var separatorIndex = value.IndexOf("...", StringComparison.Ordinal);
        if (separatorIndex >= 0)
        {
            value = value[..separatorIndex];
        }

        value = value.Trim();
        const string unbornPrefix = "No commits yet on ";
        if (value.StartsWith(unbornPrefix, StringComparison.Ordinal))
        {
            return value[unbornPrefix.Length..].Trim();
        }

        if (value == "HEAD (no branch)" || value.Contains("HEAD detached", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static string? ParseTracking(string line)
    {
        var start = line.IndexOf("...", StringComparison.Ordinal);
        if (start < 0)
        {
            return null;
        }

        var tracking = line[(start + 3)..].Trim();
        var spaceIndex = tracking.IndexOf(' ');
        if (spaceIndex >= 0)
        {
            tracking = tracking[..spaceIndex];
        }

        return string.IsNullOrWhiteSpace(tracking) ? null : tracking;
    }

    private static NativeGitBranchEntry? NormalizeBranchListEntry(string rawLine)
    {
        var line = rawLine.TrimEnd();
        if (string.IsNullOrWhiteSpace(line))
        {
            return null;
        }

        var isCurrent = line.StartsWith("*", StringComparison.Ordinal);
        var body = isCurrent ? line[1..].Trim() : line.Trim();
        var isCheckedOutElsewhere = body.StartsWith("+", StringComparison.Ordinal);
        if (isCheckedOutElsewhere)
        {
            body = body[1..].Trim();
        }

        var worktreeMarkerIndex = body.IndexOf(" + ", StringComparison.Ordinal);
        if (worktreeMarkerIndex >= 0)
        {
            body = body[..worktreeMarkerIndex].Trim();
            isCheckedOutElsewhere = true;
        }

        return string.IsNullOrWhiteSpace(body)
            ? null
            : new NativeGitBranchEntry(body, isCurrent, isCheckedOutElsewhere);
    }

    private static async Task<string?> DetectDefaultBranchAsync(string cwd, IReadOnlyCollection<string> branches, CancellationToken cancellationToken)
    {
        try
        {
            var remoteHead = (await GitAsync(cwd, cancellationToken, "symbolic-ref", "refs/remotes/origin/HEAD")).Trim();
            var prefix = "refs/remotes/origin/";
            if (remoteHead.StartsWith(prefix, StringComparison.Ordinal))
            {
                return remoteHead[prefix.Length..];
            }
        }
        catch
        {
        }

        if (branches.Contains("main"))
        {
            return "main";
        }

        if (branches.Contains("master"))
        {
            return "master";
        }

        return branches.FirstOrDefault();
    }

    private static string ComputeState(bool dirty, int ahead, int behind, bool detached, bool noUpstream)
    {
        if (detached)
        {
            return "detached_head";
        }

        if (noUpstream)
        {
            return "no_upstream";
        }

        if (dirty && behind > 0)
        {
            return "dirty_and_behind";
        }

        if (dirty)
        {
            return "dirty";
        }

        if (ahead > 0 && behind > 0)
        {
            return "diverged";
        }

        if (behind > 0)
        {
            return "behind_only";
        }

        if (ahead > 0)
        {
            return "ahead_only";
        }

        return "up_to_date";
    }

    private static string? TrackingRemoteName(string? tracking)
    {
        if (string.IsNullOrWhiteSpace(tracking))
        {
            return null;
        }

        var slashIndex = tracking.IndexOf('/');
        return slashIndex <= 0 ? null : tracking[..slashIndex];
    }

    private static string? ParseOwnerRepo(string remoteUrl)
    {
        var trimmed = remoteUrl.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return null;
        }

        var normalized = trimmed.EndsWith(".git", StringComparison.OrdinalIgnoreCase)
            ? trimmed[..^4]
            : trimmed;
        var slashIndex = normalized.LastIndexOf('/');
        if (slashIndex < 0 || slashIndex == normalized.Length - 1)
        {
            var colonIndex = normalized.LastIndexOf(':');
            if (colonIndex < 0 || colonIndex == normalized.Length - 1)
            {
                return null;
            }

            normalized = normalized[(colonIndex + 1)..];
        }
        else
        {
            normalized = normalized[(slashIndex + 1)..];
            var ownerStart = trimmed[..slashIndex].LastIndexOf('/');
            if (ownerStart >= 0)
            {
                var owner = trimmed[(ownerStart + 1)..slashIndex];
                return string.IsNullOrWhiteSpace(owner) ? null : $"{owner}/{normalized}";
            }
        }

        return normalized.Contains('/') ? normalized : null;
    }

    private static string NormalizeBranchName(string value)
    {
        return value.Trim().Replace('\\', '/');
    }

    private static string NormalizeCreatedBranchName(string value)
    {
        var trimmed = value.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return "";
        }

        var normalized = string.Join("/", trimmed.Split('/').Select(static segment => segment.Trim().Replace(' ', '-')));
        return normalized.StartsWith("remodex/", StringComparison.Ordinal) ? normalized : $"remodex/{normalized}";
    }

    private static string ResolveBaseBranchName(string value, string? fallback)
    {
        return string.IsNullOrWhiteSpace(value) ? fallback?.Trim() ?? "" : value.Trim();
    }

    private static string ResolveWorktreeChangeTransfer(string value)
    {
        return value.Trim().ToLowerInvariant() switch
        {
            "copy" => "copy",
            "none" => "none",
            _ => "move",
        };
    }

    private static string NormalizeStackedGitAction(string value)
    {
        return value.Trim().ToLowerInvariant() switch
        {
            "commit" => "commit",
            "push" => "push",
            "commit_push" or "commit-push" or "commitPush" => "commit_push",
            "create_pr" or "create-pr" or "createPR" => "create_pr",
            "commit_push_pr" or "commit-push-pr" or "commitPushPR" => "commit_push_pr",
            _ => "commit",
        };
    }

    private async Task<NativeGitCreateBranchResult> CreateFeatureBranchAsync(JsonElement parameters, CancellationToken cancellationToken)
    {
        var requestedName = FirstString(parameters, "branchName", "featureBranchName", "name");
        if (string.IsNullOrWhiteSpace(requestedName))
        {
            requestedName = $"feature-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}";
        }

        return await CreateBranchAsync(CloneWithString(parameters, "name", NormalizeCreatedBranchName(requestedName)), cancellationToken);
    }

    private static async Task<string> CurrentBranchNameAsync(string cwd, CancellationToken cancellationToken)
    {
        return (await GitAsync(cwd, cancellationToken, "rev-parse", "--abbrev-ref", "HEAD")).Trim();
    }

    private static string FirstCommitMessageLine(string value)
    {
        return value.Split('\n').FirstOrDefault()?.Trim() ?? "";
    }

    private static JsonElement CloneWithString(JsonElement parameters, string name, string value)
    {
        var map = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (parameters.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in parameters.EnumerateObject())
            {
                map[property.Name] = JsonSerializer.Deserialize<object?>(property.Value.GetRawText());
            }
        }

        map[name] = value;
        return JsonDocument.Parse(JsonSerializer.Serialize(map)).RootElement.Clone();
    }

    private static JsonElement CloneWithBool(JsonElement parameters, string name, bool value)
    {
        var map = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (parameters.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in parameters.EnumerateObject())
            {
                map[property.Name] = JsonSerializer.Deserialize<object?>(property.Value.GetRawText());
            }
        }

        map[name] = value;
        return JsonDocument.Parse(JsonSerializer.Serialize(map)).RootElement.Clone();
    }

    private static bool Bool(JsonElement parameters, string name)
    {
        return parameters.ValueKind == JsonValueKind.Object &&
            parameters.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.True;
    }

    private static bool Bool(JsonElement parameters, string name, bool defaultValue)
    {
        return parameters.ValueKind == JsonValueKind.Object &&
            parameters.TryGetProperty(name, out var value) &&
            value.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? value.GetBoolean()
            : defaultValue;
    }

    private static string ResolveProjectRelativePath(string cwd, string repoRoot)
    {
        var normalizedCwd = NormalizeExistingPath(cwd);
        var normalizedRepoRoot = NormalizeExistingPath(repoRoot);
        var relative = Path.GetRelativePath(normalizedRepoRoot, normalizedCwd);
        return relative == "." ? "" : relative;
    }

    private static string ScopedWorktreePath(string worktreeRootPath, string projectRelativePath)
    {
        var normalized = NormalizeExistingPath(worktreeRootPath);
        if (string.IsNullOrWhiteSpace(projectRelativePath))
        {
            return normalized;
        }

        var candidate = Path.GetFullPath(Path.Combine(normalized, projectRelativePath));
        return Directory.Exists(candidate) ? NormalizeExistingPath(candidate) : normalized;
    }

    private static string? ScopedLocalCheckoutPath(string? checkoutRootPath, string projectRelativePath)
    {
        if (string.IsNullOrWhiteSpace(checkoutRootPath))
        {
            return null;
        }

        var normalized = NormalizeExistingPath(checkoutRootPath);
        if (string.IsNullOrWhiteSpace(projectRelativePath))
        {
            return normalized;
        }

        var candidate = Path.GetFullPath(Path.Combine(normalized, projectRelativePath));
        return Directory.Exists(candidate) ? NormalizeExistingPath(candidate) : null;
    }

    private static string AllocateManagedWorktreePath(string repoRoot)
    {
        var codexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (string.IsNullOrWhiteSpace(codexHome))
        {
            codexHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        }

        var worktreesRoot = Path.Combine(codexHome, "worktrees");
        Directory.CreateDirectory(worktreesRoot);
        var repoName = Path.GetFileName(repoRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(repoName))
        {
            repoName = "repo";
        }

        for (var attempt = 0; attempt < 16; attempt++)
        {
            var tokenDirectory = Path.Combine(worktreesRoot, RandomHex(2));
            var worktreePath = Path.Combine(tokenDirectory, repoName);
            if (Directory.Exists(tokenDirectory) || Directory.Exists(worktreePath))
            {
                continue;
            }

            Directory.CreateDirectory(tokenDirectory);
            return worktreePath;
        }

        throw new NativeGitException("create_worktree_failed", "Could not allocate a managed worktree path.");
    }

    private static bool IsManagedWorktreePath(string candidatePath)
    {
        var normalizedCandidate = NormalizeExistingPath(candidatePath);
        var codexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (string.IsNullOrWhiteSpace(codexHome))
        {
            codexHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        }

        var root = NormalizeExistingPath(Path.Combine(codexHome, "worktrees"));
        var relative = Path.GetRelativePath(root, normalizedCandidate);
        return relative != "." && !relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative);
    }

    private static string NormalizeExistingPath(string candidatePath)
    {
        return Path.GetFullPath(candidatePath.Trim());
    }

    private static bool SameFilePath(string leftPath, string rightPath)
    {
        return string.Equals(NormalizeExistingPath(leftPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            NormalizeExistingPath(rightPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);
    }

    private static string? NormalizeWorktreeBranchRef(string? rawRef)
    {
        const string prefix = "refs/heads/";
        return rawRef?.StartsWith(prefix, StringComparison.Ordinal) == true ? rawRef[prefix.Length..].Trim() : null;
    }

    private static string EnsureTrailingNewline(string value)
    {
        return value.EndsWith('\n') ? value : value + "\n";
    }

    private static string RandomHex(int byteCount)
    {
        return Convert.ToHexString(RandomNumberGenerator.GetBytes(byteCount)).ToLowerInvariant();
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
        }
    }

    private static void TryDeleteDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch
        {
        }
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

    private static int ParseInt(string? value)
    {
        return int.TryParse(value, out var result) ? result : 0;
    }

    private sealed record NativeGitBranchEntry(string Name, bool IsCurrent, bool IsCheckedOutElsewhere);

    private sealed record WorktreeTransferState(string TransferMode, string? StashRef, string? PatchText)
    {
        public static WorktreeTransferState None { get; } = new("none", null, null);

        public bool TransferredChanges => TransferMode is "copy" or "move";
    }
}

public sealed class NativeGitException(string errorCode, string message) : Exception(message)
{
    public string ErrorCode { get; } = errorCode;
}

public sealed record NativeGitStatusResult(
    bool IsRepo,
    string? RepoRoot,
    string? Branch,
    string? Tracking,
    bool Dirty,
    bool HasHeadCommit,
    bool HasPushRemote,
    int Ahead,
    int Behind,
    int LocalOnlyCommitCount,
    string State,
    bool CanPush,
    bool PublishedToRemote,
    IReadOnlyList<NativeGitChangedFile> Files,
    NativeGitDiffTotals Diff)
{
    public static NativeGitStatusResult NotRepository()
    {
        return new NativeGitStatusResult(
            IsRepo: false,
            RepoRoot: null,
            Branch: null,
            Tracking: null,
            Dirty: false,
            HasHeadCommit: false,
            HasPushRemote: false,
            Ahead: 0,
            Behind: 0,
            LocalOnlyCommitCount: 0,
            State: "not_initialized",
            CanPush: false,
            PublishedToRemote: false,
            Files: [],
            Diff: new NativeGitDiffTotals(0, 0, 0));
    }
}

public sealed record NativeGitChangedFile(string Path, string Status);

public sealed record NativeGitDiffTotals(int Additions, int Deletions, int BinaryFiles);

public sealed record NativeGitInitResult(NativeGitStatusResult Status);

public sealed record NativeGitDiffResult(string Patch);

public sealed record NativeGitCommitResult(string Hash, string Branch, string Summary);

public sealed record NativeGitGeneratedCommitMessageResult(string Subject, string Body, string FullMessage);

public sealed record NativeGitPushResult(string Branch, string? Remote, NativeGitStatusResult Status);

public sealed record NativeGitPullResult(bool Success, NativeGitStatusResult Status);

public sealed record NativeGitCheckoutResult(string Current, string? Tracking, NativeGitStatusResult Status);

public sealed record NativeGitCreateBranchResult(string Branch, NativeGitStatusResult Status);

public sealed record NativeGitStashResult(bool Success, string Message, NativeGitStatusResult Status);

public sealed record NativeGitResetResult(bool Success, NativeGitStatusResult Status);

public sealed record NativeGitBranchesResult(
    IReadOnlyList<string> Branches,
    IReadOnlyList<string> BranchesCheckedOutElsewhere,
    IReadOnlyDictionary<string, string> WorktreePathByBranch,
    string? LocalCheckoutPath,
    string Current,
    string? Default,
    string? DefaultBranch);

public sealed record NativeGitBranchesWithStatusResult(
    IReadOnlyList<string> Branches,
    IReadOnlyList<string> BranchesCheckedOutElsewhere,
    IReadOnlyDictionary<string, string> WorktreePathByBranch,
    string? LocalCheckoutPath,
    string? Current,
    string? Default,
    string? DefaultBranch,
    NativeGitStatusResult Status);

public sealed record NativeGitCreateWorktreeResult(string Branch, string WorktreePath, bool AlreadyExisted);

public sealed record NativeGitCreateManagedWorktreeResult(
    string WorktreePath,
    bool AlreadyExisted,
    string BaseBranch,
    string HeadMode,
    bool TransferredChanges);

public sealed record NativeGitRemoveWorktreeResult(bool Success);

public sealed record NativeGitManagedHandoffTransferResult(bool Success, string? TargetPath, bool TransferredChanges);

public sealed record NativeGitStackedActionResult(
    string Action,
    NativeGitStackedBranchResult Branch,
    NativeGitStackedCommitResult Commit,
    NativeGitStackedPushResult Push,
    NativeGitPullRequestResult Pr,
    NativeGitStatusResult Status);

public sealed record NativeGitStackedBranchResult(string Status, string? Name);

public sealed record NativeGitStackedCommitResult(
    string Status,
    string? Hash,
    string? Branch,
    string? Summary,
    string? CommitSha,
    string? Subject);

public sealed record NativeGitStackedPushResult(string State, string? Branch, string? Remote, NativeGitStatusResult? Status);

public sealed record NativeGitPullRequestResult(
    string Status,
    string? Url,
    int? Number,
    string? BaseBranch,
    string? HeadBranch,
    string? Title);

public sealed record NativeGitPullRequestDraftResult(string Title, string Body);

internal sealed record NativeProcessResult(string Stdout, string Stderr);

internal sealed record NativeGitHubPullRequest(
    int? Number,
    string? Title,
    string? Url,
    string? BaseRefName,
    string? HeadRefName);

internal sealed record NativePullRequestDraftContext(
    string RepoRoot,
    string CurrentBranch,
    string BaseBranch,
    string MergeBase,
    NativeGitDiffTotals Diff,
    IReadOnlyList<string> CommitList,
    string Patch);

public sealed record NativeGitLogResult(IReadOnlyList<NativeGitCommit> Commits);

public sealed record NativeGitCommit(string Hash, string Message, string Author, string Date);

public sealed record NativeGitRemoteUrlResult(string Url, string? OwnerRepo);

file static class NativeGitStringExtensions
{
    public static IEnumerable<string> SplitLines(this string value)
    {
        return value.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
    }
}
