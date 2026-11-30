using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace WeaveFleet.Application.Git;

public sealed partial class GitDiffService
{
    private const int MaxFileContentBytes = 512 * 1024;
    private const int MaxConcurrentContentFetches = 8;

    private readonly IGitDiffCommandRunner _commandRunner;
    private readonly ILogger<GitDiffService> _logger;

    public GitDiffService(ILogger<GitDiffService>? logger = null)
        : this(new GitDiffProcessCommandRunner(), logger)
    {
    }

    public GitDiffService(IGitDiffCommandRunner commandRunner, ILogger<GitDiffService>? logger = null)
    {
        _commandRunner = commandRunner;
        _logger = logger ?? NullLogger<GitDiffService>.Instance;
    }

    public Task<GitBaselineCapture?> CaptureBaselineAsync(string workDir, CancellationToken ct)
    {
        var baselineId = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);
        return CaptureBaselineAsync(workDir, baselineId, ct);
    }

    public async Task<GitBaselineCapture?> CaptureBaselineAsync(string workDir, string baselineId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(workDir))
            return null;

        var repoRoot = await FindRepoRootAsync(workDir, ct).ConfigureAwait(false);
        if (repoRoot is null)
            return null;

        // `git stash create` fails, silently, when the index has stale file times but nothing really changed (a
        // copied folder, a file saved unchanged). Refreshing the index first clears that. It exits 1 when files
        // really changed, which is fine: the stash takes them.
        await RunGitAsync(repoRoot, ["update-index", "-q", "--refresh"], ct).ConfigureAwait(false);

        var stashResult = await RunGitAsync(repoRoot, ["stash", "create", $"fleet baseline {baselineId}"], ct).ConfigureAwait(false);
        if (!stashResult.IsSuccess)
            return BaselineFailed(repoRoot, "stash create", stashResult);

        var baselineObject = stashResult.StandardOutput.Trim();
        if (string.IsNullOrWhiteSpace(baselineObject))
        {
            var headResult = await RunGitAsync(repoRoot, ["rev-parse", "HEAD"], ct).ConfigureAwait(false);
            if (!headResult.IsSuccess)
                return BaselineFailed(repoRoot, "rev-parse HEAD", headResult);

            baselineObject = headResult.StandardOutput.Trim();
            if (string.IsNullOrWhiteSpace(baselineObject))
                return null;
        }

        var refName = $"refs/fleet/baselines/{ToRefComponent(baselineId)}";
        var updateResult = await RunGitAsync(repoRoot, ["update-ref", refName, baselineObject], ct).ConfigureAwait(false);
        if (!updateResult.IsSuccess)
            return BaselineFailed(repoRoot, "update-ref", updateResult);

        return new GitBaselineCapture(refName, repoRoot);
    }

    /// <summary>Removes a baseline no session kept: the session it was taken for failed to start.</summary>
    public async Task DeleteBaselineAsync(GitBaselineCapture baseline, CancellationToken ct)
    {
        var result = await RunGitAsync(baseline.RepoRoot, ["update-ref", "-d", baseline.RefName], ct).ConfigureAwait(false);
        if (!result.IsSuccess)
            LogBaselineDeleteFailed(baseline.RefName, baseline.RepoRoot, result.ExitCode, result.StandardError.Trim());
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Couldn't remove {RefName} in {RepoRoot}: git update-ref -d exited {ExitCode}. {Error}")]
    private partial void LogBaselineDeleteFailed(string refName, string repoRoot, int exitCode, string error);

    private GitBaselineCapture? BaselineFailed(string repoRoot, string step, GitCommandResult result)
    {
        LogBaselineFailed(repoRoot, step, result.ExitCode, result.StandardError.Trim());
        return null;
    }

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "No change baseline for the session in {RepoRoot}: git {Step} exited {ExitCode}. {Error}")]
    private partial void LogBaselineFailed(string repoRoot, string step, int exitCode, string error);

    /// <summary>The root of the git repository <paramref name="directory"/> is in, or null when it isn't in one.</summary>
    public async Task<string?> FindRepoRootAsync(string directory, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(directory))
            return null;

        var result = await RunGitAsync(directory, ["rev-parse", "--show-toplevel"], ct).ConfigureAwait(false);
        var repoRoot = result.StandardOutput.Trim();
        return result.IsSuccess && !string.IsNullOrWhiteSpace(repoRoot) ? repoRoot : null;
    }

    /// <summary>
    /// Why git refuses to read <paramref name="directory"/> ("detected dubious ownership": another user owns it), or null
    /// when it doesn't refuse. <see cref="FindRepoRootAsync"/> returns null for that too, so callers that would show
    /// nothing ask here to tell "not a repository" from "git won't look".
    /// </summary>
    public async Task<GitFolderRefusal?> FindRefusalAsync(string directory, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return null;

        var result = await RunGitAsync(directory, ["rev-parse", "--show-toplevel"], ct).ConfigureAwait(false);
        return result.IsSuccess ? null : GitFolderRefusal.FromGitError(result.StandardError, directory);
    }

    /// <summary>The branch checked out in <paramref name="directory"/>, or null when it isn't in a git repository or HEAD is detached.</summary>
    public async Task<string?> CurrentBranchAsync(string directory, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return null;

        var result = await RunGitAsync(directory, ["symbolic-ref", "--quiet", "HEAD"], ct).ConfigureAwait(false);
        return result.IsSuccess ? GitCommand.BranchNameOf(result.StandardOutput) : null;
    }

    /// <summary>
    /// The commit <paramref name="reference"/> names (a branch, a tag, a commit, <c>origin/main</c>), or null when it
    /// names none. Something that reads as an option is no reference.
    /// </summary>
    public async Task<string?> ResolveCommitAsync(string repoRoot, string reference, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(reference) || reference.StartsWith('-') || reference.Contains("..", StringComparison.Ordinal))
            return null;

        var result = await RunGitAsync(repoRoot, ["rev-parse", "--verify", "--quiet", "--end-of-options", reference + "^{commit}"], ct).ConfigureAwait(false);
        var commit = result.StandardOutput.Trim();
        return result.IsSuccess && commit.Length > 0 ? commit : null;
    }

    /// <summary>Where <paramref name="a"/> and <paramref name="b"/> (commits) last met, or null when they never did.</summary>
    public async Task<string?> MergeBaseAsync(string repoRoot, string a, string b, CancellationToken ct)
    {
        var result = await RunGitAsync(repoRoot, ["merge-base", a, b], ct).ConfigureAwait(false);
        var commit = result.StandardOutput.Trim();
        return result.IsSuccess && commit.Length > 0 ? commit : null;
    }

    /// <summary>
    /// What a session's changes are compared with. On a branch other than the repository's main branch it's where
    /// the branch left main, as a pull request shows it: rebasing onto a newer main, pulling it, or switching
    /// branches then doesn't list other people's work as the session's. On main itself or a detached HEAD there's
    /// no branch to compare, so it's the baseline taken when the session started. Null when there's neither.
    /// </summary>
    public async Task<GitDiffBase?> ResolveDiffBaseAsync(string repoRoot, string? sessionBaselineRef, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(repoRoot))
            return null;

        var branchBase = await ResolveBranchBaseAsync(repoRoot, ct).ConfigureAwait(false);
        if (branchBase is not null)
            return branchBase;

        return string.IsNullOrWhiteSpace(sessionBaselineRef)
            ? null
            : new GitDiffBase(sessionBaselineRef, GitDiffBaseKind.SessionStart, MainBranch: null);
    }

    private async Task<GitDiffBase?> ResolveBranchBaseAsync(string repoRoot, CancellationToken ct)
    {
        var branchResult = await RunGitAsync(repoRoot, ["symbolic-ref", "--quiet", "HEAD"], ct).ConfigureAwait(false);
        var branch = branchResult.IsSuccess ? GitCommand.BranchNameOf(branchResult.StandardOutput) : null;
        if (branch is null)
            return null;

        var main = await FindMainBranchAsync(repoRoot, ct).ConfigureAwait(false);
        if (main is null || string.Equals(branch, main.Value.Name, StringComparison.Ordinal))
            return null;

        var mergeBaseResult = await RunGitAsync(repoRoot, ["merge-base", "HEAD", main.Value.Ref], ct).ConfigureAwait(false);
        var mergeBase = mergeBaseResult.StandardOutput.Trim();
        if (!mergeBaseResult.IsSuccess || mergeBase.Length == 0)
            return null;

        return new GitDiffBase(mergeBase, GitDiffBaseKind.Branch, main.Value.Name);
    }

    // The branch pull requests go to: origin's default branch, else main or master. Origin's copy comes first,
    // because that's what a branch is rebased onto.
    private static readonly string[] MainBranchCandidates =
        ["refs/remotes/origin/main", "refs/remotes/origin/master", "refs/heads/main", "refs/heads/master"];

    private async Task<(string Ref, string Name)?> FindMainBranchAsync(string repoRoot, CancellationToken ct)
    {
        const string OriginHead = "refs/remotes/origin/HEAD";
        var result = await RunGitAsync(
            repoRoot,
            ["for-each-ref", "--format=%(refname)%09%(symref)", OriginHead, .. MainBranchCandidates],
            ct).ConfigureAwait(false);
        if (!result.IsSuccess)
            return null;

        var refs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in SplitLines(result.StandardOutput))
        {
            var columns = line.Split('\t');
            refs[columns[0]] = columns.Length > 1 ? columns[1] : string.Empty;
        }

        var found = refs.TryGetValue(OriginHead, out var originDefault) && originDefault.Length > 0
            ? originDefault
            : MainBranchCandidates.FirstOrDefault(refs.ContainsKey);
        if (found is null)
            return null;

        var name = found.StartsWith("refs/remotes/origin/", StringComparison.Ordinal)
            ? found["refs/remotes/origin/".Length..]
            : found.StartsWith("refs/heads/", StringComparison.Ordinal) ? found["refs/heads/".Length..] : found;
        return (found, name);
    }

    public async Task<IReadOnlyList<FileDiffSummary>> ComputeDiffsAsync(
        string repoRoot,
        string baselineRef,
        string workspacePrefix,
        CancellationToken ct)
    {
        var result = await ComputeDiffsWithAvailabilityAsync(repoRoot, baselineRef, workspacePrefix, ct).ConfigureAwait(false);
        return result.Diffs;
    }

    public async Task<IReadOnlyList<FileDiffContent>> ComputeDiffsWithContentAsync(
        string repoRoot,
        string baselineRef,
        string workspacePrefix,
        CancellationToken ct)
    {
        var result = await ComputeDiffsWithAvailabilityAsync(repoRoot, baselineRef, workspacePrefix, ct).ConfigureAwait(false);
        if (!result.Available || result.Diffs.Count == 0)
            return [];

        var content = new FileDiffContent[result.Diffs.Count];
        await Parallel.ForEachAsync(
            Enumerable.Range(0, result.Diffs.Count),
            new ParallelOptions
            {
                CancellationToken = ct,
                MaxDegreeOfParallelism = MaxConcurrentContentFetches
            },
            async (index, cancellationToken) =>
            {
                var summary = result.Diffs[index];
                content[index] = await ToFileDiffContentAsync(repoRoot, baselineRef, summary, cancellationToken).ConfigureAwait(false);
            }).ConfigureAwait(false);

        return content;
    }

    /// <summary>
    /// One changed file with its baseline and working-tree contents, or null when <paramref name="path"/> isn't
    /// among the session's changes. Git is asked about that path only: Changes asks for each file it draws, and listing
    /// every change in the repository again for each one takes seconds a file in a big repository.
    /// </summary>
    public async Task<FileDiffContent?> ComputeFileDiffWithContentAsync(
        string repoRoot,
        string baselineRef,
        string workspacePrefix,
        string path,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || string.IsNullOrWhiteSpace(baselineRef) || !IsWithinPrefix(path, NormalizeWorkspacePrefix(workspacePrefix)))
            return null;

        var result = await ComputeDiffsWithAvailabilityAsync(repoRoot, baselineRef, $":(literal){path}", ct).ConfigureAwait(false);
        var summary = result.Diffs.FirstOrDefault(diff => string.Equals(diff.Path, path, StringComparison.Ordinal));
        return summary is null
            ? null
            : await ToFileDiffContentAsync(repoRoot, baselineRef, summary, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// The changed files whose text, before or after, holds <paramref name="query"/> (any case, as written), each with how
    /// many of its lines do on the side with more. One <c>git grep</c> of the working tree and one of the baseline over the
    /// changed paths, instead of reading every file. Binary files aren't searched. Null when git fails.
    /// </summary>
    public async Task<IReadOnlyList<ChangeSearchMatch>?> SearchChangesAsync(
        string repoRoot,
        string baselineRef,
        string workspacePrefix,
        string query,
        CancellationToken ct)
    {
        var listing = await ComputeDiffsWithAvailabilityAsync(repoRoot, baselineRef, workspacePrefix, ct).ConfigureAwait(false);
        if (!listing.Available)
            return null;

        var after = listing.Diffs.Where(diff => !diff.IsBinary && diff.Status != "deleted").Select(diff => diff.Path).ToList();
        var before = listing.Diffs.Where(diff => !diff.IsBinary && !diff.IsUntracked && diff.Status != "added").Select(diff => diff.Path).ToList();
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var chunk in PathspecChunks(after))
        {
            var found = await GrepCountsAsync(repoRoot, ["grep", "--untracked", "-I", "-i", "-F", "-c", "-e", query], null, chunk, ct).ConfigureAwait(false);
            if (found is null)
                return null;
            foreach (var (path, count) in found)
                counts[path] = Math.Max(count, counts.GetValueOrDefault(path));
        }

        foreach (var chunk in PathspecChunks(before))
        {
            var found = await GrepCountsAsync(repoRoot, ["grep", "-I", "-i", "-F", "-c", "-e", query, baselineRef], baselineRef, chunk, ct).ConfigureAwait(false);
            if (found is null)
                return null;
            foreach (var (path, count) in found)
                counts[path] = Math.Max(count, counts.GetValueOrDefault(path));
        }

        return [.. counts.Select(pair => new ChangeSearchMatch(pair.Key, pair.Value))];
    }

    /// <summary>Runs one <c>git grep -c</c>; its lines are <c>[ref:]path:count</c>. Exit 1 is "no match"; anything else non-zero is a failure (null).</summary>
    private async Task<List<(string Path, int Count)>?> GrepCountsAsync(
        string repoRoot,
        IReadOnlyList<string> arguments,
        string? treePrefix,
        IReadOnlyList<string> paths,
        CancellationToken ct)
    {
        var result = await RunGitAsync(repoRoot, [.. arguments, "--", .. paths.Select(path => $":(literal){path}")], ct).ConfigureAwait(false);
        if (result.ExitCode == 1)
            return [];
        if (!result.IsSuccess)
            return null;

        var found = new List<(string, int)>();
        foreach (var line in result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var text = line.TrimEnd('\r');
            if (treePrefix is not null && text.StartsWith(treePrefix + ":", StringComparison.Ordinal))
                text = text[(treePrefix.Length + 1)..];
            var colon = text.LastIndexOf(':');
            if (colon > 0 && int.TryParse(text.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var count))
                found.Add((text[..colon], count));
        }

        return found;
    }

    /// <summary>The paths in groups short enough for one command line (Windows allows about 32,000 characters).</summary>
    private static IEnumerable<IReadOnlyList<string>> PathspecChunks(IReadOnlyList<string> paths)
    {
        var chunk = new List<string>();
        var length = 0;
        foreach (var path in paths)
        {
            if (chunk.Count > 0 && length + path.Length > 16_000)
            {
                yield return chunk;
                chunk = [];
                length = 0;
            }

            chunk.Add(path);
            length += path.Length + 14;
        }

        if (chunk.Count > 0)
            yield return chunk;
    }

    /// <summary>Whether a repository path is a plain path inside the session's folder (no <c>..</c> to climb out of it).</summary>
    private static bool IsWithinPrefix(string path, string prefix)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains('\\', StringComparison.Ordinal) || path.StartsWith('/') || path.StartsWith(':'))
            return false;
        if (path.Split('/').Any(segment => segment is "" or "." or ".."))
            return false;
        return prefix.Length == 0 || path.StartsWith(prefix + "/", StringComparison.Ordinal);
    }

    public Task<string?> GetFileContentAsync(string repoRoot, string @ref, string path) =>
        GetFileContentAsync(repoRoot, @ref, path, CancellationToken.None);

    public async Task<string?> GetFileContentAsync(string repoRoot, string? @ref, string path, CancellationToken ct)
    {
        var result = await GetFileContentResultAsync(repoRoot, @ref, path, ct).ConfigureAwait(false);
        return result.State == FileContentReadState.Available ? result.Content : null;
    }

    private async Task<FileContentReadResult> GetFileContentResultAsync(string repoRoot, string? @ref, string path, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || string.IsNullOrWhiteSpace(path))
            return FileContentReadResult.Missing;

        var normalizedPath = NormalizeRepositoryRelativePath(repoRoot, path);
        if (normalizedPath is null)
            return FileContentReadResult.Missing;

        if (string.IsNullOrWhiteSpace(@ref))
            return await ReadWorkingTreeFileContentAsync(repoRoot, normalizedPath, ct).ConfigureAwait(false);

        var result = await RunGitAsync(repoRoot, ["show", $"{@ref}:{normalizedPath}"], ct).ConfigureAwait(false);
        if (!result.IsSuccess)
            return FileContentReadResult.Missing;

        return ToTextContent(result.StandardOutput);
    }

    /// <summary>
    /// Puts one path's entry in the index back as <paramref name="baselineRef"/> has it (the entry goes if the baseline
    /// has no such path), so a revert of a staged change, a <c>git mv</c> say, leaves neither name staged. The working
    /// tree is not touched. A path that is in neither is left alone.
    /// </summary>
    public async Task RestoreIndexPathAsync(string repoRoot, string baselineRef, string repoPath, CancellationToken ct)
    {
        await RunGitAsync(repoRoot, ["restore", "--staged", $"--source={baselineRef}", "--", $":(literal){repoPath}"], ct).ConfigureAwait(false);
    }

    /// <param name="baselineRef">What the folder is compared with; or a range (<c>a...b</c>) between two commits, with
    /// <paramref name="includeUntracked"/> off, since the folder isn't part of it.</param>
    public async Task<GitDiffComputationResult> ComputeDiffsWithAvailabilityAsync(
        string repoRoot,
        string baselineRef,
        string workspacePrefix,
        CancellationToken ct,
        bool includeUntracked = true)
    {
        if (string.IsNullOrWhiteSpace(repoRoot) || string.IsNullOrWhiteSpace(baselineRef))
            return GitDiffComputationResult.Unavailable;

        var prefix = NormalizeWorkspacePrefix(workspacePrefix);
        var diffArgs = BuildPathspecArguments(["diff", "--numstat", "--no-renames", baselineRef, "--"], prefix);
        var diffResult = await RunGitAsync(repoRoot, diffArgs, ct).ConfigureAwait(false);
        if (!diffResult.IsSuccess)
            return GitDiffComputationResult.Unavailable;

        var statusArgs = BuildPathspecArguments(["diff", "--name-status", "--no-renames", baselineRef, "--"], prefix);
        var statusResult = await RunGitAsync(repoRoot, statusArgs, ct).ConfigureAwait(false);
        if (!statusResult.IsSuccess)
            return GitDiffComputationResult.Unavailable;

        var untracked = string.Empty;
        if (includeUntracked)
        {
            var untrackedArgs = BuildPathspecArguments(["ls-files", "--others", "--exclude-standard", "--"], prefix);
            var untrackedResult = await RunGitAsync(repoRoot, untrackedArgs, ct).ConfigureAwait(false);
            if (!untrackedResult.IsSuccess)
                return GitDiffComputationResult.Unavailable;
            untracked = untrackedResult.StandardOutput;
        }

        var untrackedLineCounts = CountUntrackedLines(repoRoot, untracked);

        return new GitDiffComputationResult(
            ParseDiffs(diffResult.StandardOutput, statusResult.StandardOutput, untracked, untrackedLineCounts),
            Available: true);
    }

    /// <summary>
    /// One changed file as a unified diff, three lines of context, against <paramref name="baselineRef"/> (as
    /// <see cref="ComputeDiffsWithAvailabilityAsync"/> takes it). An untracked file comes as one hunk of added lines, so
    /// every file reads the same way. No text for a binary file, or one too big to show.
    /// </summary>
    public async Task<FilePatch> ReadPatchAsync(string repoRoot, string baselineRef, FileDiffSummary file, CancellationToken ct)
    {
        if (file.IsBinary)
            return FilePatch.BinaryFile;

        if (file.IsUntracked)
        {
            var content = await ReadWorkingTreeFileContentAsync(repoRoot, file.Path, ct).ConfigureAwait(false);
            return content.State switch
            {
                FileContentReadState.Available => new FilePatch(AddedLinesPatch(content.Content!), Binary: false, TooBig: false),
                FileContentReadState.Binary => FilePatch.BinaryFile,
                FileContentReadState.Truncated => FilePatch.TooBigFile,
                _ => FilePatch.Missing,
            };
        }

        var result = await RunGitAsync(
            repoRoot, ["diff", "-U3", "--no-color", "--no-ext-diff", "--no-textconv", baselineRef, "--", file.Path], ct).ConfigureAwait(false);
        if (!result.IsSuccess)
            return FilePatch.Missing;
        if (Encoding.UTF8.GetByteCount(result.StandardOutput) > MaxFileContentBytes)
            return FilePatch.TooBigFile;
        return new FilePatch(result.StandardOutput, Binary: result.StandardOutput.Contains("\nBinary files ", StringComparison.Ordinal), TooBig: false);
    }

    internal static string AddedLinesPatch(string content)
    {
        var lines = content.ReplaceLineEndings("\n").Split('\n');
        if (lines.Length > 0 && lines[^1].Length == 0)
            lines = lines[..^1];
        if (lines.Length == 0)
            return string.Empty;

        var patch = new StringBuilder().Append("@@ -0,0 +1,").Append(lines.Length).Append(" @@\n");
        foreach (var line in lines)
            patch.Append('+').Append(line).Append('\n');
        return patch.ToString();
    }

    private async Task<FileDiffContent> ToFileDiffContentAsync(
        string repoRoot,
        string baselineRef,
        FileDiffSummary summary,
        CancellationToken ct)
    {
        var status = summary.Status ?? (summary.IsUntracked ? "added" : "modified");
        FileContentReadResult? beforeResult = null;
        FileContentReadResult? afterResult = null;

        if (!summary.IsBinary)
        {
            if (status != "added" && !summary.IsUntracked)
                beforeResult = await GetFileContentResultAsync(repoRoot, baselineRef, summary.Path, ct).ConfigureAwait(false);

            if (status != "deleted")
                afterResult = await GetFileContentResultAsync(repoRoot, null, summary.Path, ct).ConfigureAwait(false);
        }

        var isBinary = summary.IsBinary
            || beforeResult?.State == FileContentReadState.Binary
            || afterResult?.State == FileContentReadState.Binary;
        var isTruncated = beforeResult?.State == FileContentReadState.Truncated
            || afterResult?.State == FileContentReadState.Truncated;

        var before = ResolveContentSide(status == "added" || summary.IsUntracked, beforeResult, isBinary, isTruncated);
        var after = ResolveContentSide(status == "deleted", afterResult, isBinary, isTruncated);

        return new FileDiffContent(
            summary.Path,
            before,
            after,
            isBinary,
            isTruncated,
            summary.AddedLines ?? 0,
            summary.DeletedLines ?? 0,
            status);
    }

    private static string? ResolveContentSide(
        bool isEmptyForStatus,
        FileContentReadResult? contentResult,
        bool isBinary,
        bool isTruncated)
    {
        if (isBinary || isTruncated || isEmptyForStatus)
            return string.Empty;

        return contentResult?.State == FileContentReadState.Available ? contentResult.Content : null;
    }

    internal static IReadOnlyList<FileDiffSummary> ParseDiffs(string numstatOutput, string untrackedOutput) =>
        ParseDiffs(numstatOutput, string.Empty, untrackedOutput);

    internal static IReadOnlyList<FileDiffSummary> ParseDiffs(string numstatOutput, string nameStatusOutput, string untrackedOutput)
    {
        return ParseDiffs(numstatOutput, nameStatusOutput, untrackedOutput, new Dictionary<string, int?>(StringComparer.Ordinal));
    }

    private static IReadOnlyList<FileDiffSummary> ParseDiffs(
        string numstatOutput,
        string nameStatusOutput,
        string untrackedOutput,
        IReadOnlyDictionary<string, int?> untrackedLineCounts)
    {
        var statuses = ParseNameStatuses(nameStatusOutput);
        var summaries = new Dictionary<string, FileDiffSummary>(StringComparer.Ordinal);

        foreach (var rawLine in SplitLines(numstatOutput))
        {
            var columns = rawLine.Split('\t');
            if (columns.Length < 3)
                continue;

            var path = columns[^1].Trim();
            if (string.IsNullOrWhiteSpace(path))
                continue;

            var isBinary = columns[0] == "-" || columns[1] == "-";
            var addedLines = ParseNullableLineCount(columns[0]);
            var deletedLines = ParseNullableLineCount(columns[1]);
            var summary = new FileDiffSummary(path, addedLines, deletedLines, isBinary, IsUntracked: false)
            {
                Status = statuses.GetValueOrDefault(path)
            };
            summaries[path] = summary;
        }

        foreach (var rawLine in SplitLines(untrackedOutput))
        {
            var path = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(path) || summaries.ContainsKey(path))
                continue;

            summaries[path] = new FileDiffSummary(path, untrackedLineCounts.GetValueOrDefault(path), DeletedLines: 0, IsBinary: false, IsUntracked: true)
            {
                Status = "added"
            };
        }

        return [.. summaries.Values.OrderBy(summary => summary.Path, StringComparer.Ordinal)];
    }

    private static Dictionary<string, int?> CountUntrackedLines(string repoRoot, string untrackedOutput)
    {
        var lineCounts = new Dictionary<string, int?>(StringComparer.Ordinal);
        foreach (var rawLine in SplitLines(untrackedOutput))
        {
            var path = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(path))
                continue;

            lineCounts[path] = TryCountTextLines(repoRoot, path);
        }

        return lineCounts;
    }

    private static int? TryCountTextLines(string repoRoot, string relativePath)
    {
        try
        {
            var repoRootFullPath = Path.GetFullPath(repoRoot);
            var fullPath = Path.GetFullPath(Path.Combine(repoRootFullPath, relativePath));
            if (!IsSameOrChildPath(fullPath, repoRootFullPath) || !File.Exists(fullPath))
                return null;

            return CountTextLines(fullPath);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static int? CountTextLines(string fullPath)
    {
        using var stream = File.OpenRead(fullPath);
        var buffer = new byte[8192];
        var lines = 0;
        var hasBytes = false;
        byte lastByte = 0;

        while (true)
        {
            var bytesRead = stream.Read(buffer, 0, buffer.Length);
            if (bytesRead == 0)
                break;

            hasBytes = true;
            for (var index = 0; index < bytesRead; index++)
            {
                var value = buffer[index];
                if (value == 0)
                    return null;

                if (value == '\n')
                    lines++;

                lastByte = value;
            }
        }

        if (hasBytes && lastByte != '\n')
            lines++;

        return lines;
    }

    private static async Task<FileContentReadResult> ReadWorkingTreeFileContentAsync(string repoRoot, string relativePath, CancellationToken ct)
    {
        try
        {
            var repoRootFullPath = Path.GetFullPath(repoRoot);
            var fullPath = Path.GetFullPath(Path.Combine(repoRootFullPath, relativePath));
            if (!IsSameOrChildPath(fullPath, repoRootFullPath) || !File.Exists(fullPath))
                return FileContentReadResult.Missing;

            var fileInfo = new FileInfo(fullPath);
            if (fileInfo.Length > MaxFileContentBytes)
                return FileContentReadResult.Truncated;

            var bytes = await File.ReadAllBytesAsync(fullPath, ct).ConfigureAwait(false);
            return ToTextContent(bytes);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            return FileContentReadResult.Missing;
        }
    }

    private static FileContentReadResult ToTextContent(string content)
    {
        if (Encoding.UTF8.GetByteCount(content) > MaxFileContentBytes)
            return FileContentReadResult.Truncated;

        if (content.Contains('\0', StringComparison.Ordinal))
            return FileContentReadResult.Binary;

        return FileContentReadResult.Available(content);
    }

    private static FileContentReadResult ToTextContent(byte[] bytes)
    {
        if (bytes.Length > MaxFileContentBytes)
            return FileContentReadResult.Truncated;

        if (bytes.Contains((byte)0))
            return FileContentReadResult.Binary;

        try
        {
            return FileContentReadResult.Available(new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(bytes));
        }
        catch (DecoderFallbackException)
        {
            return FileContentReadResult.Binary;
        }
    }

    private static string? NormalizeRepositoryRelativePath(string repoRoot, string relativePath)
    {
        try
        {
            var repoRootFullPath = Path.GetFullPath(repoRoot);
            var fullPath = Path.GetFullPath(Path.Combine(repoRootFullPath, relativePath));
            if (!IsSameOrChildPath(fullPath, repoRootFullPath))
                return null;

            return Path.GetRelativePath(repoRootFullPath, fullPath).Replace(Path.DirectorySeparatorChar, '/');
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsSameOrChildPath(string candidatePath, string rootPath)
    {
        var root = TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
        var candidate = TrimEndingDirectorySeparator(Path.GetFullPath(candidatePath));
        if (string.Equals(candidate, root, PathStringComparison))
            return true;

        return candidate.StartsWith(EnsureEndingDirectorySeparator(root), PathStringComparison);
    }

    private static string EnsureEndingDirectorySeparator(string path) =>
        Path.EndsInDirectorySeparator(path) ? path : path + Path.DirectorySeparatorChar;

    private static string TrimEndingDirectorySeparator(string path) =>
        Path.GetPathRoot(path) == path
            ? path
            : path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static StringComparison PathStringComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static Dictionary<string, string> ParseNameStatuses(string nameStatusOutput)
    {
        var statuses = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var rawLine in SplitLines(nameStatusOutput))
        {
            var columns = rawLine.Split('\t');
            if (columns.Length < 2)
                continue;

            var path = columns[^1].Trim();
            if (string.IsNullOrWhiteSpace(path))
                continue;

            statuses[path] = ToClientStatus(columns[0]);
        }

        return statuses;
    }

    private static string ToClientStatus(string gitStatus) =>
        gitStatus switch
        {
            var status when status.StartsWith('A') => "added",
            var status when status.StartsWith('D') => "deleted",
            _ => "modified"
        };

    private async Task<GitCommandResult> RunGitAsync(string workingDirectory, IReadOnlyList<string> arguments, CancellationToken ct)
    {
        try
        {
            return await _commandRunner.RunAsync(workingDirectory, arguments, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return new GitCommandResult(ExitCode: -1, StandardOutput: string.Empty, StandardError: ex.Message);
        }
    }

    private static IReadOnlyList<string> BuildPathspecArguments(IReadOnlyList<string> baseArguments, string prefix)
    {
        if (string.IsNullOrEmpty(prefix))
            return baseArguments;

        return [.. baseArguments, prefix];
    }

    private static string NormalizeWorkspacePrefix(string workspacePrefix)
    {
        if (string.IsNullOrWhiteSpace(workspacePrefix))
            return string.Empty;

        return workspacePrefix.Replace('\\', '/').Trim('/');
    }

    private static string ToRefComponent(string baselineId)
    {
        var builder = new StringBuilder(baselineId.Length);
        foreach (var ch in baselineId)
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_')
                builder.Append(ch);
            else
                builder.Append('-');
        }

        var component = builder.ToString().Trim('-');
        return string.IsNullOrWhiteSpace(component) ? Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture) : component;
    }

    private static int? ParseNullableLineCount(string value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var count) ? count : null;

    private static string[] SplitLines(string output) =>
        output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

public interface IGitDiffCommandRunner
{
    Task<GitCommandResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments, CancellationToken ct);
}

public sealed class GitDiffProcessCommandRunner : IGitDiffCommandRunner
{
    /// <summary>A diff of a big change set takes seconds; a git that takes this long is stuck, and is stopped.</summary>
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(1);

    public async Task<GitCommandResult> RunAsync(string workingDirectory, IReadOnlyList<string> arguments, CancellationToken ct)
    {
        try
        {
            return await GitCommand.ExecAsync(workingDirectory, arguments, Timeout, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return new GitCommandResult(ExitCode: -1, StandardOutput: string.Empty, StandardError: ex.Message);
        }
        catch (GitCommandException ex)
        {
            return new GitCommandResult(ExitCode: -1, StandardOutput: string.Empty, StandardError: ex.Message);
        }
    }
}

public sealed record GitCommandResult(int ExitCode, string StandardOutput, string StandardError)
{
    public bool IsSuccess => ExitCode == 0;
}

/// <summary>A folder git won't read because of <c>safe.directory</c>, with the command git itself suggests.</summary>
public sealed record GitFolderRefusal(string Message, string FixCommand)
{
    private const string Marker = "detected dubious ownership in repository at '";

    /// <summary>The refusal git's error describes, or null when the error is something else (not a repository, say).</summary>
    public static GitFolderRefusal? FromGitError(string standardError, string directory)
    {
        if (string.IsNullOrEmpty(standardError) || !standardError.Contains("dubious ownership", StringComparison.OrdinalIgnoreCase))
            return null;

        var path = directory;
        var start = standardError.IndexOf(Marker, StringComparison.Ordinal);
        if (start >= 0)
        {
            start += Marker.Length;
            var end = standardError.IndexOf('\'', start);
            if (end > start)
                path = standardError[start..end];
        }

        var quoted = path.Contains(' ', StringComparison.Ordinal) ? $"'{path}'" : path;
        return new GitFolderRefusal(
            "Git won't read this folder because another user owns it.",
            $"git config --global --add safe.directory {quoted}");
    }
}

public sealed record GitBaselineCapture(string RefName, string RepoRoot);

public enum GitDiffBaseKind
{
    /// <summary>The baseline taken when the session started.</summary>
    SessionStart,

    /// <summary>Where the branch left the repository's main branch; <see cref="GitDiffBase.Ref"/> is that commit.</summary>
    Branch
}

public sealed record GitDiffBase(string Ref, GitDiffBaseKind Kind, string? MainBranch);

public sealed record GitDiffComputationResult(IReadOnlyList<FileDiffSummary> Diffs, bool Available)
{
    public static GitDiffComputationResult Unavailable { get; } = new([], Available: false);
}

public sealed record FileDiffSummary(
    string Path,
    int? AddedLines,
    int? DeletedLines,
    bool IsBinary,
    bool IsUntracked)
{
    public string? Status { get; init; }
}

/// <summary>A file's unified diff (<see cref="GitDiffService.ReadPatchAsync"/>); no text when it's binary, too big or gone.</summary>
public sealed record FilePatch(string? Text, bool Binary, bool TooBig)
{
    public static FilePatch BinaryFile { get; } = new(Text: null, Binary: true, TooBig: false);
    public static FilePatch TooBigFile { get; } = new(Text: null, Binary: false, TooBig: true);
    public static FilePatch Missing { get; } = new(Text: null, Binary: false, TooBig: false);
}

public sealed record FileDiffContent(
    string Path,
    string? Before,
    string? After,
    bool IsBinary,
    bool IsTruncated,
    int Additions,
    int Deletions,
    string Status);

internal enum FileContentReadState
{
    Available,
    Missing,
    Binary,
    Truncated
}

internal sealed record FileContentReadResult(FileContentReadState State, string? Content)
{
    public static FileContentReadResult Missing { get; } = new(FileContentReadState.Missing, Content: null);

    public static FileContentReadResult Binary { get; } = new(FileContentReadState.Binary, Content: null);

    public static FileContentReadResult Truncated { get; } = new(FileContentReadState.Truncated, Content: null);

    public static FileContentReadResult Available(string content) => new(FileContentReadState.Available, content);
}

/// <summary>A changed file that holds the searched text, and how many of its lines do (on the side with more).</summary>
public sealed record ChangeSearchMatch(string Path, int Count);
