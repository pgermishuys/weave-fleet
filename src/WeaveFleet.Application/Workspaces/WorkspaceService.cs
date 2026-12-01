using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using WeaveFleet.Application.Configuration;
using WeaveFleet.Application.Git;
using WeaveFleet.Application.SessionSources;
using WeaveFleet.Application.Users;
using WeaveFleet.Application.Workspaces.Worktrees;
using WeaveFleet.Domain.Common;
using WeaveFleet.Domain.Entities;
using WeaveFleet.Domain.Repositories;

namespace WeaveFleet.Application.Workspaces;

/// <summary>
/// Manages workspace lifecycle — creation with isolation strategies, cleanup, and metadata updates.
/// Mirrors the TypeScript workspace-manager.ts logic.
/// </summary>
/// <param name="naming">
/// The worktree naming templates. Null names worktrees the way Fleet always has
/// (<see cref="WorktreeNaming.Defaults"/>), which is what the tests that don't care about naming get.
/// </param>
public sealed partial class WorkspaceService(
    IWorkspaceRepository workspaceRepository,
    IUserContext userContext,
    FleetOptions options,
    ILogger<WorkspaceService> logger,
    WorktreeNamingService? naming = null)
{
    /// <summary>
    /// Creates a new workspace, applying the specified isolation strategy.
    /// In cloud mode, the strategy is overridden to "managed" and the directory is computed
    /// under <see cref="CloudOptions.WorkspaceRoot"/>.
    /// </summary>
    public async Task<Result<Workspace>> CreateWorkspaceAsync(
        string sourceDirectory,
        string strategy = "existing",
        string? branch = null)
        => await CreateWorkspaceAsync(sourceDirectory, strategy, branch, provenance: null);

    /// <param name="baseBranch">
    /// Where a new worktree branch starts: <c>origin/&lt;name&gt;</c> or a local branch. Null means the
    /// repository's default (<see cref="ResolveDefaultBaseAsync"/>).
    /// </param>
    /// <param name="fetchOrigin">Fetch an <c>origin/…</c> base before starting from it.</param>
    /// <param name="message">
    /// The session's first message, which a new worktree's name is derived from when no
    /// <paramref name="branch"/> was chosen. Naming happens here rather than in the composer so
    /// automations, the GitHub source and API callers all name worktrees the same way.
    /// </param>
    public async Task<Result<Workspace>> CreateWorkspaceAsync(
        string sourceDirectory,
        string strategy,
        string? branch,
        ProvenanceRecord? provenance,
        string? baseBranch = null,
        bool fetchOrigin = true,
        string? message = null)
    {
        var created = await CreateNewWorkspaceAsync(sourceDirectory, strategy, branch, provenance, baseBranch, fetchOrigin, message);
        return created.IsFailure ? created.Error : created.Value.Workspace;
    }

    /// <summary>
    /// <see cref="CreateWorkspaceAsync(string, string, string?, ProvenanceRecord?, string?, bool, string?)"/>, saying
    /// what it made, so a session that then fails to start can take it back (<see cref="DiscardNewWorkspaceAsync"/>).
    /// </summary>
    public async Task<Result<NewWorkspace>> CreateNewWorkspaceAsync(
        string sourceDirectory,
        string strategy,
        string? branch,
        ProvenanceRecord? provenance,
        string? baseBranch = null,
        bool fetchOrigin = true,
        string? message = null)
    {
        if (baseBranch is not null && !IsValidBranchName(baseBranch))
            return FleetError.ValidationError("Workspace.BaseBranch", $"'{baseBranch}' is not a valid branch name.");

        string workingDirectory;
        string? madeBranchAt = null;

        // Cloud mode: override strategy to "managed" and derive path under WorkspaceRoot
        if (options.Cloud.Enabled)
        {
            var managedResult = CreateManagedWorkspacePath();
            if (managedResult.IsFailure)
                return managedResult.Error;

            workingDirectory = managedResult.Value;
            strategy = "managed";

            try
            {
                System.IO.Directory.CreateDirectory(workingDirectory);
            }
            catch (Exception ex)
            {
                LogWorkspaceCreateFailed(ex, strategy, workingDirectory);
                return FleetError.Unexpected;
            }
        }
        else
        {
            try
            {
                switch (strategy)
                {
                    case "worktree":
                        (workingDirectory, branch, madeBranchAt) = await CreateWorktreeAsync(sourceDirectory, branch, baseBranch, fetchOrigin, message);
                        break;
                    case "clone":
                        workingDirectory = await CreateCloneAsync(sourceDirectory, branch);
                        break;
                    default:
                        workingDirectory = sourceDirectory;
                        break;
                }
            }
            catch (GitCommandException ex)
            {
                LogWorkspaceCreateFailed(ex, strategy, sourceDirectory);
                return FleetError.ValidationError("Workspace", $"Couldn't create the {strategy}: {ex.GitMessage}");
            }
            catch (Exception ex)
            {
                LogWorkspaceCreateFailed(ex, strategy, sourceDirectory);
                return FleetError.Unexpected;
            }
        }

        var workspace = new Workspace
        {
            Id = Guid.NewGuid().ToString(),
            Directory = workingDirectory,
            SourceDirectory = strategy == "existing" ? null : sourceDirectory,
            IsolationStrategy = strategy,
            Branch = branch,
            CreatedAt = DateTime.UtcNow.ToString("O"),
            SourceProviderId = provenance?.ProviderId,
            SourceType = provenance?.SourceType,
            SourceResourceId = provenance?.ResourceId,
            SourceResourceUrl = provenance?.ResourceUrl,
            SourceTitle = provenance?.Title,
            SourceSummary = provenance?.Summary,
            SourceResolvedAt = provenance?.ResolvedAt,
            UserId = userContext.UserId
        };

        await workspaceRepository.InsertAsync(workspace);
        return new NewWorkspace(workspace, madeBranchAt);
    }

    /// <summary>
    /// Takes back a workspace whose session failed to start: the worktree or clone it made, and the branch a new worktree
    /// was given, unless that branch has moved since. Never the repository it came from, nor a branch that was already
    /// there (one the user picked); for a session in the folder itself only the workspace's record goes. Best effort:
    /// what can't be removed is logged and left.
    /// </summary>
    public async Task DiscardNewWorkspaceAsync(NewWorkspace created)
    {
        var workspace = created.Workspace;
        try
        {
            switch (workspace.IsolationStrategy)
            {
                case "worktree" when workspace.SourceDirectory is { } source:
                    await UnlockInterruptedCreateAsync(source, workspace.Directory).ConfigureAwait(false);
                    if (await TryRunGitAsync(source, "worktree", "remove", "--force", workspace.Directory).ConfigureAwait(false) is null)
                    {
                        DeleteFolder(workspace.Directory);
                        await ForgetWorktreeAsync(source, workspace.Directory).ConfigureAwait(false);
                    }

                    // update-ref with the old value deletes the branch only while it's still where it was made.
                    if (created.MadeBranchAt is { } at && workspace.Branch is { } branch
                        && await TryRunGitAsync(source, "update-ref", "-d", $"refs/heads/{branch}", at).ConfigureAwait(false) is null)
                    {
                        LogNewBranchKept(branch, source);
                    }

                    await RemoveEmptyWorktreeRootAsync(workspace).ConfigureAwait(false);
                    break;
                case "clone" or "managed":
                    DeleteFolder(workspace.Directory);
                    break;
            }

            await workspaceRepository.DeleteAsync(workspace.Id).ConfigureAwait(false);
            LogNewWorkspaceDiscarded(workspace.IsolationStrategy, workspace.Directory);
        }
        catch (Exception ex)
        {
            LogNewWorkspaceDiscardFailed(ex, workspace.IsolationStrategy, workspace.Directory);
        }

        void DeleteFolder(string directory)
        {
            if (!System.IO.Directory.Exists(directory))
                return;
            try
            {
                // Git writes its objects read-only, which Windows won't delete.
                foreach (var file in System.IO.Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
                    File.SetAttributes(file, FileAttributes.Normal);
                System.IO.Directory.Delete(directory, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogCloneDeleteFailed(ex, directory);
            }
        }
    }

    /// <summary>
    /// Derives a fully-qualified managed workspace path under the configured <see cref="CloudOptions.WorkspaceRoot"/>.
    /// Path: <c>{WorkspaceRoot}/{userStorageKey}/{workspaceId}</c>
    /// The <c>userStorageKey</c> is a filesystem-safe representation of the user ID.
    /// The path is canonicalized and verified to be under the workspace root.
    /// </summary>
    private Result<string> CreateManagedWorkspacePath()
    {
        var workspaceRoot = options.Cloud.WorkspaceRoot;
        if (string.IsNullOrWhiteSpace(workspaceRoot))
            return FleetError.ValidationError("Cloud.WorkspaceRoot", "Cloud.WorkspaceRoot must be configured when Cloud.Enabled is true.");

        var userStorageKey = ToPathSafeKey(userContext.UserId);
        var workspaceId = Guid.NewGuid().ToString("N");
        var candidatePath = Path.Combine(workspaceRoot, userStorageKey, workspaceId);
        var canonicalPath = Path.GetFullPath(candidatePath);
        var canonicalRoot = Path.GetFullPath(workspaceRoot);

        // Guard: ensure the resolved path stays under the workspace root
        if (!canonicalPath.StartsWith(canonicalRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            && !canonicalPath.StartsWith(canonicalRoot + Path.AltDirectorySeparatorChar, StringComparison.Ordinal)
            && canonicalPath != canonicalRoot)
        {
            return FleetError.ValidationError("WorkspacePath",
                "Resolved workspace path escapes the configured workspace root.");
        }

        return canonicalPath;
    }

    /// <summary>
    /// Converts a user ID to a filesystem-safe storage key.
    /// Strips unsafe characters; uses first 64 chars to bound length.
    /// Example: "user_abc|org:123" → "user_abcorg123"
    /// </summary>
    private static string ToPathSafeKey(string userId)
    {
        // Allow alphanumeric, hyphen, underscore only
        var safe = PathUnsafeChars().Replace(userId, "");
        if (string.IsNullOrEmpty(safe))
            safe = "user";
        return safe.Length > 64 ? safe[..64] : safe;
    }

    [GeneratedRegex(@"[^a-zA-Z0-9_\-]")]
    private static partial Regex PathUnsafeChars();

    public async Task<Result<Unit>> CleanupWorkspaceAsync(string id)
    {
        var workspace = await workspaceRepository.GetByIdAsync(id);
        if (workspace is null)
            return FleetError.NotFoundFor(nameof(Workspace), id);

        if (workspace.IsolationStrategy == "worktree" && workspace.Directory is not null)
        {
            try
            {
                // Plain remove first: git itself refuses a checkout with uncommitted work or a paused merge/rebase.
                var source = workspace.SourceDirectory ?? workspace.Directory;
                await UnlockInterruptedCreateAsync(source, workspace.Directory).ConfigureAwait(false);
                try
                {
                    await RunGitAsync(source, "worktree", "remove", workspace.Directory);
                }
                catch (GitCommandException ex)
                {
                    if (await HasUnsavedWorkAsync(workspace.Directory).ConfigureAwait(false))
                    {
                        // The session goes; the folder stays, so the user's unsaved work isn't lost without their say.
                        LogCheckoutKeptUnsaved(ex, workspace.Directory);
                        await workspaceRepository.MarkCleanedAsync(id);
                        return Unit.Value;
                    }

                    await RunGitAsync(source, "worktree", "remove", "--force", workspace.Directory);
                }
            }
            catch (Exception ex)
            {
                // Fall back to manual directory removal if git worktree remove fails
                LogCloneDeleteFailed(ex, workspace.Directory);
                try { DeleteFolderMakingWritable(workspace.Directory); }
                catch (Exception deleteEx) when (deleteEx is IOException or UnauthorizedAccessException)
                {
                    // The session still goes, but the folder stays: say so rather than leave it silently behind.
                    LogCloneDeleteFailed(deleteEx, workspace.Directory);
                }
                // The folder is gone by hand; drop git's entry too, or its branch stays "checked out".
                await ForgetWorktreeAsync(workspace.SourceDirectory ?? workspace.Directory, workspace.Directory).ConfigureAwait(false);
            }

            await RemoveEmptyWorktreeRootAsync(workspace).ConfigureAwait(false);
        }
        else if (workspace.IsolationStrategy is "clone" or "managed" && workspace.Directory is not null)
        {
            try
            {
                System.IO.Directory.Delete(workspace.Directory, recursive: true);
            }
            catch (Exception ex)
            {
                LogCloneDeleteFailed(ex, workspace.Directory);
            }
        }

        await workspaceRepository.MarkCleanedAsync(id);
        return Unit.Value;
    }

    /// <summary>
    /// Deletes a folder tree, first giving back the write permission that tools take away (a Go module cache, a
    /// read-only build cache): without it the delete fails and the folder is left on disk.
    /// </summary>
    private static void DeleteFolderMakingWritable(string directory)
    {
        if (!System.IO.Directory.Exists(directory))
            return;
        if (!OperatingSystem.IsWindows())
        {
            const UnixFileMode writable = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0 };
            foreach (var folder in new[] { directory }.Concat(System.IO.Directory.EnumerateDirectories(directory, "*", options)))
            {
                try { File.SetUnixFileMode(folder, File.GetUnixFileMode(folder) | writable); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        else
        {
            foreach (var file in System.IO.Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
        }

        System.IO.Directory.Delete(directory, recursive: true);
    }

    /// <summary>True when the checkout has uncommitted changes, untracked files, or a merge, rebase or cherry-pick paused.</summary>
    private static async Task<bool> HasUnsavedWorkAsync(string directory)
    {
        if (!System.IO.Directory.Exists(directory))
            return false;
        var status = await TryRunGitAsync(directory, "status", "--porcelain", "--untracked-files=normal");
        if (!string.IsNullOrWhiteSpace(status))
            return true;
        foreach (var marker in new[] { "MERGE_HEAD", "CHERRY_PICK_HEAD", "REVERT_HEAD", "rebase-merge", "rebase-apply" })
        {
            var path = await TryRunGitAsync(directory, "rev-parse", "--git-path", marker);
            if (path is not null)
            {
                var full = Path.IsPathRooted(path.Trim()) ? path.Trim() : Path.Combine(directory, path.Trim());
                if (File.Exists(full) || System.IO.Directory.Exists(full))
                    return true;
            }
        }
        return false;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Kept {Dir}: git refused to remove it and it holds unsaved work")]
    private partial void LogCheckoutKeptUnsaved(Exception ex, string dir);

    /// <summary>
    /// Puts back a worktree checkout that Clean now removed (<see cref="WorktreeCleanup"/>): the same folder, on its
    /// branch. The same folder matters: harnesses keep their conversations by the folder's path. Does nothing for a
    /// workspace whose checkout wasn't removed.
    /// </summary>
    public async Task<Result<Unit>> RestoreCheckoutAsync(Workspace workspace)
    {
        if (workspace is not { IsolationStrategy: "worktree", CleanedUpAt: not null, SourceDirectory: { } repository })
            return Unit.Value;

        var branch = workspace.Branch;
        if (System.IO.Directory.Exists(workspace.Directory) && System.IO.Directory.EnumerateFileSystemEntries(workspace.Directory).Any())
        {
            // Put back by hand already: it's the checkout if git says it's a worktree of this branch.
            var current = GitCommand.BranchNameOf(await TryRunGitAsync(workspace.Directory, "symbolic-ref", "--quiet", "HEAD"));
            if (current is null || current != branch)
                return FleetError.ValidationError("Workspace.Restore", $"Something else is in {workspace.Directory} now, so the checkout can't come back there. The conversation is kept.");
        }
        else
        {
            if (branch is null || !await RefExistsAsync(repository, $"refs/heads/{branch}"))
                return FleetError.ValidationError("Workspace.Restore", $"The branch {branch} isn't there any more. The conversation is kept.");

            try
            {
                await ForgetWorktreeAsync(repository, workspace.Directory);
                await RunGitAsync(repository, "worktree", "add", workspace.Directory, branch);
            }
            catch (GitCommandException ex)
            {
                return FleetError.ValidationError("Workspace.Restore", $"Couldn't put the checkout back: {ex.GitMessage}. The conversation is kept.");
            }
        }

        await workspaceRepository.ClearCleanedAsync(workspace.Id);
        workspace.CleanedUpAt = null;
        LogCheckoutRestored(workspace.Directory, branch ?? "");
        return Unit.Value;
    }

    public async Task<Result<string>> GetWorkspaceDirectoryAsync(string id)
    {
        var workspace = await workspaceRepository.GetByIdAsync(id);
        if (workspace is null)
            return FleetError.NotFoundFor(nameof(Workspace), id);
        return workspace.Directory;
    }

    public async Task<Result<Workspace>> GetWorkspaceAsync(string id)
    {
        var workspace = await workspaceRepository.GetByIdAsync(id);
        if (workspace is null)
            return FleetError.NotFoundFor(nameof(Workspace), id);
        return workspace;
    }

    public async Task<Result<IReadOnlyList<Workspace>>> ListWorkspacesAsync()
    {
        var workspaces = await workspaceRepository.ListAsync();
        return Result.Success(workspaces);
    }

    public async Task<Result<Unit>> UpdateDisplayNameAsync(string id, string displayName)
    {
        var workspace = await workspaceRepository.GetByIdAsync(id);
        if (workspace is null)
            return FleetError.NotFoundFor(nameof(Workspace), id);

        await workspaceRepository.UpdateDisplayNameAsync(id, displayName);
        return Unit.Value;
    }

    /// <summary>
    /// Removes the worktree's parent folder once the last worktree in it is gone. The folder is
    /// only Fleet's to remove when it's the one the templates put worktrees in — which is why this
    /// asks the templates rather than matching a <c>-worktrees</c> suffix, as it did when that
    /// name was the only possibility.
    /// </summary>
    private async Task RemoveEmptyWorktreeRootAsync(Workspace workspace)
    {
        var parent = Path.GetDirectoryName(workspace.Directory);
        if (parent is null
            || !System.IO.Directory.Exists(parent)
            || System.IO.Directory.GetFileSystemEntries(parent).Length > 0)
        {
            return;
        }

        var isWorktreeRoot = parent.EndsWith("-worktrees", StringComparison.Ordinal);
        if (!isWorktreeRoot && workspace.SourceDirectory is { } sourceDirectory && naming is not null)
        {
            var templates = (await naming.GetAsync(sourceDirectory).ConfigureAwait(false)).Effective;
            var root = WorktreeNameResolver.ResolveRoot(
                templates, WorktreeNamingService.BuildContext(sourceDirectory, "00000000"));

            // Never the repository's own folder, whatever the template says.
            isWorktreeRoot = PathsEqual(parent, root)
                && !PathsEqual(parent, sourceDirectory)
                && !PathsEqual(parent, Path.GetDirectoryName(sourceDirectory));
        }

        if (!isWorktreeRoot)
            return;

        try { System.IO.Directory.Delete(parent); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* best effort */ }
    }

    private static bool PathsEqual(string? left, string? right)
    {
        if (left is null || right is null)
            return false;

        return string.Equals(
            WorkspaceRootService.CanonicalizePath(left),
            WorkspaceRootService.CanonicalizePath(right),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    private static readonly TimeSpan _baseFetchTimeout = TimeSpan.FromSeconds(20);

    /// <summary>
    /// The longest any other git command here may take. Checking out a worktree runs the repository's hooks and
    /// Git LFS downloads, which take minutes in a big repository; a hook or sign-in that never finishes would
    /// otherwise leave the session starting, and git running, for good.
    /// </summary>
    private static readonly TimeSpan GitTimeout = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Creates a worktree next to the repository and returns its directory and branch.
    /// With no <paramref name="baseBranch"/>, a requested branch that exists and isn't checked out
    /// anywhere is checked out as is; otherwise a new branch starts from the repository's default
    /// branch, never from whatever the main checkout happens to have checked out. A chosen base
    /// always gets a new branch that starts there. When the branch is checked out elsewhere or
    /// already exists, or the folder is taken, a numeric suffix is added.
    /// </summary>
    /// <returns>The folder, its branch, and the commit the branch was made at when the branch is new (null when an
    /// existing branch was checked out).</returns>
    private async Task<(string Directory, string Branch, string? MadeBranchAt)> CreateWorktreeAsync(
        string sourceDir,
        string? branch,
        string? baseBranch,
        bool fetchOrigin,
        string? message)
    {
        // Picking a free branch and folder, then adding the worktree, is one step: two sessions started at
        // once for one repository would otherwise pick the same name and the second `git worktree add` fail.
        var gate = _worktreeGates.GetOrAdd(WorkspaceRootService.CanonicalizePath(sourceDir), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await CreateWorktreeCoreAsync(sourceDir, branch, baseBranch, fetchOrigin, message).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _worktreeGates =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    private async Task<(string Directory, string Branch, string? MadeBranchAt)> CreateWorktreeCoreAsync(
        string sourceDir,
        string? branch,
        string? baseBranch,
        bool fetchOrigin,
        string? message)
    {
        var shortId = Guid.NewGuid().ToString("N")[..8];
        var templates = naming is null
            ? WorktreeNaming.Defaults
            : (await naming.GetAsync(sourceDir).ConfigureAwait(false)).Effective;
        var context = WorktreeNamingService.BuildContext(sourceDir, shortId);

        // A branch chosen by the caller (typed in the composer, suggested by a source) wins; the
        // templates name the rest, a session started without a message included ({slug} is then
        // "session-<shortid>"). The bare session-id name is only for a template that names nothing.
        var names = WorktreeNameResolver.Resolve(templates, context, message, branch);
        var requestedBranch = names.Branch ?? $"weave-session-{shortId}";
        if (names.NeedsServerName)
            names = WorktreeNameResolver.Resolve(templates, context, message, requestedBranch);

        var worktreesRoot = ExpandHome(names.Root);
        worktreesRoot = Path.IsPathRooted(worktreesRoot)
            ? Path.GetFullPath(worktreesRoot)
            : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(sourceDir) ?? sourceDir, worktreesRoot));

        // A worktree folder deleted without `git worktree remove` keeps its branch "checked out"
        // until its entry is dropped, which would make `git worktree add` refuse it. Only the entry holding the
        // branch asked for goes: `git worktree prune` would drop every worktree whose folder is missing right now,
        // such as one on a drive that isn't mounted.
        await ForgetMissingWorktreesAsync(sourceDir, requestedBranch, null);

        var caseInsensitive = BranchNamesAreCaseInsensitive;
        var checkedOutBranches = BranchSet(await GetCheckedOutBranchesAsync(sourceDir), caseInsensitive);
        // Where branch names live in files (macOS, Windows), "Fix/Login" and "fix/login" are one ref to git even
        // though `show-ref` of one can miss the other when it is packed; the list of branches settles it either way.
        var localBranchNames = (await ListLocalBranchesAsync(sourceDir)).ToList();
        var localBranches = caseInsensitive ? BranchSet(localBranchNames, true) : null;
        async Task<bool> BranchExistsAsync(string name)
            => (localBranches?.Contains(name) ?? false) || await RefExistsAsync(sourceDir, $"refs/heads/{name}");
        // Branches are files in git, so `fix` and `fix/login` can't both exist ("cannot lock ref").
        bool ClashesAtASlash(string name) => BranchesClashAtASlash(name, localBranchNames, caseInsensitive);

        var reuseExistingBranch = baseBranch is null
            && !checkedOutBranches.Contains(requestedBranch)
            && await BranchExistsAsync(requestedBranch);

        var branchName = requestedBranch;
        if (!reuseExistingBranch)
        {
            for (var n = 2; checkedOutBranches.Contains(branchName) || await BranchExistsAsync(branchName) || ClashesAtASlash(branchName); n++)
                branchName = NumberedBranch(requestedBranch, n, localBranchNames, caseInsensitive);
        }

        // Resolved (and fetched) before anything is created, so an unknown base leaves nothing behind.
        var baseRef = reuseExistingBranch ? null : await ResolveBaseRefAsync(sourceDir, baseBranch, fetchOrigin);

        // The folder follows the branch the worktree actually gets, suffix and all.
        var folderName = branchName == requestedBranch
            ? names.Folder
            : WorktreeNameResolver.Resolve(templates, context, message, branchName).Folder;
        var worktreeDir = ResolveFreeWorktreeDirectory(worktreesRoot, folderName);
        Directory.CreateDirectory(worktreesRoot);

        // A folder the user deleted by hand, still registered at the path about to be used (the same name picked
        // again), makes `git worktree add` refuse: "missing but already registered worktree".
        await ForgetMissingWorktreesAsync(sourceDir, null, worktreeDir);

        // A big repository's checkout is most of the wait; git writes the files on every core when asked to.
        var checkoutWorkers = await ParallelCheckoutArgsAsync(sourceDir);
        if (reuseExistingBranch)
        {
            await RunGitAsync(sourceDir, [.. checkoutWorkers, "worktree", "add", worktreeDir, branchName]);
        }
        else
        {
            // --no-track: origin/main is where the branch starts, not where it gets pushed.
            string[] args = baseRef is null
                ? ["worktree", "add", "-b", branchName, worktreeDir]
                : ["worktree", "add", "--no-track", "-b", branchName, worktreeDir, baseRef];
            await RunGitAsync(sourceDir, [.. checkoutWorkers, .. args]);
        }

        var madeBranchAt = reuseExistingBranch
            ? null
            : (await RunGitAsync(sourceDir, "rev-parse", "--verify", $"refs/heads/{branchName}")).Trim();
        return (worktreeDir, branchName, madeBranchAt);
    }

    /// <summary>
    /// <c>-c checkout.workers=0</c> (every core; git 2.32 and later, older git ignores it) unless the user or
    /// the repository set their own. Git only goes parallel past 100 files, so a small repository is untouched.
    /// </summary>
    private static async Task<string[]> ParallelCheckoutArgsAsync(string sourceDir)
        => await TryRunGitAsync(sourceDir, "config", "--get", "checkout.workers") is null
            ? ["-c", "checkout.workers=0"]
            : [];

    /// <summary>A leading <c>~</c> in a typed root, which the <c>{home}</c> token resolves for itself.</summary>
    private static string ExpandHome(string path)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return path switch
        {
            "~" => home,
            ['~', '/' or '\\', ..] => Path.Combine(home, path[2..]),
            _ => path,
        };
    }

    private static string ResolveFreeWorktreeDirectory(string worktreesRoot, string folderName)
    {
        var candidate = Path.GetFullPath(Path.Combine(worktreesRoot, folderName));
        if (!candidate.StartsWith(worktreesRoot + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidOperationException($"That folder name lands outside the worktree root: {folderName}");

        var directory = candidate;
        for (var n = 2; Directory.Exists(directory) || File.Exists(directory); n++)
            directory = $"{candidate}-{n}";

        return directory;
    }

    /// <summary>
    /// The ref a new worktree branch starts from. A chosen base is <c>origin/&lt;name&gt;</c>, fetched
    /// first when asked (best effort), or a local branch; it must exist. With no choice it's the
    /// default from <see cref="ResolveDefaultBaseAsync"/>, fetched first when it's on origin; when
    /// that isn't there after all, a local <c>main</c> or <c>master</c>; otherwise null, meaning the
    /// current HEAD.
    /// </summary>
    private async Task<string?> ResolveBaseRefAsync(string sourceDir, string? baseBranch, bool fetchOrigin)
    {
        if (baseBranch is not null)
        {
            if (baseBranch.StartsWith(OriginPrefix, StringComparison.Ordinal))
            {
                if (fetchOrigin)
                    await FetchOriginBranchAsync(sourceDir, baseBranch[OriginPrefix.Length..]);

                if (await RefExistsAsync(sourceDir, $"refs/remotes/{baseBranch}"))
                    return baseBranch;
            }
            else if (await RefExistsAsync(sourceDir, $"refs/heads/{baseBranch}"))
            {
                return baseBranch;
            }

            throw new GitCommandException("worktree add", $"there's no branch {baseBranch} to start from");
        }

        var defaults = await ResolveDefaultBaseAsync(sourceDir);
        if (defaults.Ref is null || !defaults.Ref.StartsWith(OriginPrefix, StringComparison.Ordinal))
            return defaults.Ref;

        if (fetchOrigin)
            await FetchOriginBranchAsync(sourceDir, defaults.Branch!);

        if (await RefExistsAsync(sourceDir, $"refs/remotes/{defaults.Ref}"))
            return defaults.Ref;

        return await FirstLocalDefaultCandidateAsync(sourceDir);
    }

    private async Task FetchOriginBranchAsync(string sourceDir, string branch)
    {
        if (await TryRunGitAsync(sourceDir, _baseFetchTimeout, "fetch", "--quiet", "--no-tags", "origin", branch) is null)
            LogBaseFetchFailed(sourceDir, branch);
    }

    /// <summary>
    /// The repository's default branch and the ref a new worktree starts from when none is chosen,
    /// without fetching: <c>origin/&lt;default&gt;</c> when the repository has an origin that knows
    /// its default; otherwise a local <c>main</c> or <c>master</c>; otherwise nothing (the worktree
    /// starts from HEAD).
    /// </summary>
    public static async Task<DefaultWorktreeBase> ResolveDefaultBaseAsync(string sourceDir)
    {
        var remotes = await TryRunGitAsync(sourceDir, "remote");
        if (remotes is not null && ParseLines(remotes).Contains("origin"))
        {
            var originDefault = await ResolveOriginDefaultBranchAsync(sourceDir);
            if (originDefault is not null)
                return new DefaultWorktreeBase(originDefault, $"{OriginPrefix}{originDefault}");
        }

        var local = await FirstLocalDefaultCandidateAsync(sourceDir);
        return new DefaultWorktreeBase(local, local);
    }

    private static async Task<string?> FirstLocalDefaultCandidateAsync(string sourceDir)
    {
        foreach (var candidate in _defaultBranchCandidates)
        {
            if (await RefExistsAsync(sourceDir, $"refs/heads/{candidate}"))
                return candidate;
        }

        return null;
    }

    /// <summary>
    /// Whether <paramref name="name"/> can be a branch (the rules of <c>git check-ref-format --branch</c>),
    /// so a base can never be read by git as an option or a refspec with a destination.
    /// </summary>
    public static bool IsValidBranchName(string name)
    {
        if (name.Length is 0 or > 255
            || name[0] is '-' or '/' or '.' or '+'
            || name[^1] is '/' or '.'
            || name.EndsWith(".lock", StringComparison.Ordinal)
            || name.Contains("..", StringComparison.Ordinal)
            || name.Contains("//", StringComparison.Ordinal)
            || name.Contains("/.", StringComparison.Ordinal)
            || name.Contains("@{", StringComparison.Ordinal)
            || name == "@")
        {
            return false;
        }

        foreach (var c in name)
        {
            if (char.IsControl(c) || c is ' ' or '~' or '^' or ':' or '?' or '*' or '[' or '\\')
                return false;
        }

        return true;
    }

    private const string OriginPrefix = "origin/";
    private static readonly string[] _defaultBranchCandidates = ["main", "master"];

    private static async Task<string?> ResolveOriginDefaultBranchAsync(string sourceDir)
    {
        var originHead = (await TryRunGitAsync(sourceDir, "symbolic-ref", "--quiet", "refs/remotes/origin/HEAD"))?.Trim();
        const string OriginRemote = "refs/remotes/origin/";
        if (originHead is not null && originHead.StartsWith(OriginRemote, StringComparison.Ordinal))
            return originHead[OriginRemote.Length..];

        foreach (var candidate in _defaultBranchCandidates)
        {
            if (await RefExistsAsync(sourceDir, $"refs/remotes/origin/{candidate}"))
                return candidate;
        }

        return null;
    }

    /// <summary>Whether this file system folds case in ref and folder names (Windows, macOS).</summary>
    internal static bool BranchNamesAreCaseInsensitive => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();

    /// <summary>Branch names compared the way the file system will: <c>Fix/Login</c> is <c>fix/login</c> where case folds.</summary>
    internal static HashSet<string> BranchSet(IEnumerable<string> names, bool caseInsensitive)
        => names.ToHashSet(caseInsensitive ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    /// <summary>
    /// The <paramref name="n"/>th other name for a branch that can't be used as it is: <c>fix/login-2</c>, or, when
    /// an existing branch <c>fix</c> is in the way of <c>fix/login</c>, <c>fix-2/login</c> (a suffix at the end
    /// would still sit under <c>fix</c>).
    /// </summary>
    internal static string NumberedBranch(string requested, int n, IEnumerable<string> existing, bool caseInsensitive)
    {
        var comparison = caseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var parent = existing
            .Where(b => requested.StartsWith(b + "/", comparison))
            .OrderBy(b => b.Length)
            .FirstOrDefault();
        return parent is null
            ? $"{requested}-{n}"
            : $"{requested[..parent.Length]}-{n}{requested[parent.Length..]}";
    }

    /// <summary>True when <paramref name="name"/> sits under an existing branch (<c>fix</c> and <c>fix/login</c>) or one sits under it.</summary>
    internal static bool BranchesClashAtASlash(string name, IEnumerable<string> existing, bool caseInsensitive)
    {
        var comparison = caseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return existing.Any(b =>
            b.StartsWith(name + "/", comparison) || name.StartsWith(b + "/", comparison));
    }

    private static async Task<IEnumerable<string>> ListLocalBranchesAsync(string sourceDir)
        => ParseLines(await RunGitAsync(sourceDir, "for-each-ref", "--format=%(refname:short)", "refs/heads"));

    /// <summary>
    /// A `git worktree add` that was killed leaves its entry locked "initializing", which neither `worktree remove`
    /// (even with --force) nor `prune` will touch. That one lock is git's own and safe to lift; a lock a person put
    /// there for another reason is left alone.
    /// </summary>
    private static async Task UnlockInterruptedCreateAsync(string sourceDir, string worktreeDir)
    {
        var porcelain = await TryRunGitAsync(sourceDir, "worktree", "list", "--porcelain").ConfigureAwait(false);
        if (porcelain is null)
            return;

        const string worktreePrefix = "worktree ";
        const string lockedPrefix = "locked";
        var comparison = BranchNamesAreCaseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var target = Path.GetFullPath(worktreeDir).TrimEnd('/', '\\');
        var inTarget = false;
        foreach (var line in ParseLines(porcelain))
        {
            if (line.StartsWith(worktreePrefix, StringComparison.Ordinal))
                inTarget = string.Equals(Path.GetFullPath(line[worktreePrefix.Length..]).TrimEnd('/', '\\'), target, comparison);
            else if (inTarget && line.StartsWith(lockedPrefix, StringComparison.Ordinal))
            {
                if (line[lockedPrefix.Length..].Trim() == "initializing")
                    await TryRunGitAsync(sourceDir, "worktree", "unlock", worktreeDir).ConfigureAwait(false);
                return;
            }
        }
    }

    /// <summary>
    /// Drops git's entry for the worktree at <paramref name="directory"/> whose folder is gone, and only that one
    /// (<c>git worktree prune</c> drops every worktree whose folder is missing, including one on an unmounted drive).
    /// A checkout that is still there is left alone, and so is an entry git has already dropped.
    /// </summary>
    private static async Task ForgetWorktreeAsync(string repository, string directory)
    {
        if (!System.IO.Directory.Exists(directory))
            await TryRunGitAsync(repository, "worktree", "remove", "--force", directory).ConfigureAwait(false);
    }

    /// <summary>
    /// Drops the entries of worktrees git marks prunable (their folder is missing) that have <paramref name="branch"/>
    /// checked out or sit at <paramref name="directory"/>, whatever they have checked out (detached included).
    /// </summary>
    private static async Task ForgetMissingWorktreesAsync(string sourceDir, string? branch, string? directory)
    {
        string? porcelain;
        try { porcelain = await RunGitAsync(sourceDir, "worktree", "list", "--porcelain"); }
        catch (GitCommandException) { return; }

        string? path = null, held = null;
        var missing = false;
        foreach (var line in porcelain.Split('\n').Select(l => l.TrimEnd('\r')).Append(string.Empty))
        {
            if (line.Length == 0)
            {
                if (path is not null && missing
                    && ((branch is not null && string.Equals(held, branch, StringComparison.Ordinal))
                        || (directory is not null && SamePath(path, directory))))
                    await TryRunGitAsync(sourceDir, "worktree", "remove", "--force", path);
                path = held = null;
                missing = false;
            }
            else if (line.StartsWith("worktree ", StringComparison.Ordinal))
                path = line["worktree ".Length..];
            else if (line.StartsWith("branch refs/heads/", StringComparison.Ordinal))
                held = line["branch refs/heads/".Length..];
            else if (line.StartsWith("prunable", StringComparison.Ordinal))
                missing = true;
        }
    }

    private static bool SamePath(string a, string b)
        => string.Equals(
            Path.GetFullPath(a).TrimEnd('/', '\\'), Path.GetFullPath(b).TrimEnd('/', '\\'),
            OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    private static async Task<IEnumerable<string>> GetCheckedOutBranchesAsync(string sourceDir)
    {
        const string branchPrefix = "branch refs/heads/";
        var porcelain = await RunGitAsync(sourceDir, "worktree", "list", "--porcelain");
        return ParseLines(porcelain)
            .Where(line => line.StartsWith(branchPrefix, StringComparison.Ordinal))
            .Select(line => line[branchPrefix.Length..])
            .ToList();
    }

    private static async Task<bool> RefExistsAsync(string sourceDir, string refName) =>
        await TryRunGitAsync(sourceDir, "show-ref", "--verify", "--quiet", refName) is not null;

    private static async Task<string> CreateCloneAsync(string sourceDir, string? branch)
    {
        var cloneDir = Path.Combine(
            Path.GetDirectoryName(sourceDir) ?? sourceDir,
            $".fleet-clone-{Guid.NewGuid().ToString("N")[..8]}");

        var args = branch is not null
            ? new[] { "clone", "--branch", branch, sourceDir, cloneDir }
            : new[] { "clone", sourceDir, cloneDir };

        await RunGitAsync(sourceDir, args);
        return cloneDir;
    }

    private static Task<string> RunGitAsync(string workingDir, params string[] args) =>
        GitCommand.RunAsync(workingDir, GitTimeout, args);

    private static async Task<string?> TryRunGitAsync(string workingDir, params string[] args)
    {
        try { return await GitCommand.RunAsync(workingDir, GitTimeout, args); }
        catch (GitCommandException) { return null; }
    }

    private static async Task<string?> TryRunGitAsync(string workingDir, TimeSpan timeout, params string[] args)
    {
        try { return await GitCommand.RunAsync(workingDir, timeout, args); }
        catch (GitCommandException) { return null; }
    }

    private static string[] ParseLines(string output) => GitCommand.ParseLines(output);

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to create workspace with strategy {Strategy} for {Dir}")]
    private partial void LogWorkspaceCreateFailed(Exception ex, string strategy, string dir);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Failed to delete clone/managed directory: {Dir}")]
    private partial void LogCloneDeleteFailed(Exception ex, string dir);

    [LoggerMessage(Level = LogLevel.Information, Message = "Took back the {Strategy} workspace {Dir}: its session didn't start")]
    private partial void LogNewWorkspaceDiscarded(string strategy, string dir);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Couldn't take back the {Strategy} workspace {Dir} after its session didn't start")]
    private partial void LogNewWorkspaceDiscardFailed(Exception ex, string strategy, string dir);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Kept branch {Branch} in {Repository}: it moved after its session's worktree was made")]
    private partial void LogNewBranchKept(string branch, string repository);

    [LoggerMessage(Level = LogLevel.Information, Message = "Put the checkout {Dir} back on branch {Branch}")]
    private partial void LogCheckoutRestored(string dir, string branch);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Couldn't fetch origin/{Branch} in {Dir}; starting the worktree from the last fetched copy")]
    private partial void LogBaseFetchFailed(string dir, string branch);
}

/// <summary>
/// A repository's default branch (e.g. <c>main</c>) and the ref a new worktree starts from when no
/// base is chosen (e.g. <c>origin/main</c>); both null when there's neither an origin default nor a
/// local main or master.
/// </summary>
public sealed record DefaultWorktreeBase(string? Branch, string? Ref);

/// <summary>
/// A workspace just made for a session, and the commit its new branch was made at (null when no branch was made: an
/// existing branch was checked out, or it isn't a worktree).
/// </summary>
public sealed record NewWorkspace(Workspace Workspace, string? MadeBranchAt);
