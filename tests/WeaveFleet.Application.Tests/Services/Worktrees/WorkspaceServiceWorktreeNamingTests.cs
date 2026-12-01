using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using WeaveFleet.Application.Configuration;
using WeaveFleet.Application.Workspaces;
using WeaveFleet.Application.Workspaces.Worktrees;
using WeaveFleet.Domain.Common;
using WeaveFleet.Testing.Fakes.Repositories;
using WeaveFleet.Testing.Fixtures;

namespace WeaveFleet.Application.Tests.Services.Worktrees;

/// <summary>
/// Worktree naming end to end against real git: the templates decide the branch and the folder,
/// and the server does the naming, so a session started without a branch is named from its message.
/// </summary>
public sealed class WorkspaceServiceWorktreeNamingTests
{
    private readonly InMemoryUserPreferenceRepository _preferences = new();
    private readonly InMemoryWorkspaceRepository _workspaces = new();

    private WorkspaceService Service() => new(
        _workspaces,
        new TestUserContext(),
        new FleetOptions(),
        NullLogger<WorkspaceService>.Instance,
        new WorktreeNamingService(_preferences, NullLogger<WorktreeNamingService>.Instance));

    [Fact]
    public async Task WithNoBranchChosen_TheMessageNamesTheBranch()
    {
        using var repository = new RealGitRepository();

        var result = await Service().CreateWorkspaceAsync(
            repository.Path, "worktree", branch: null, provenance: null,
            message: "Add rate limiting to the session create endpoint");

        result.IsSuccess.ShouldBeTrue(ErrorOf(result));
        result.Value.Branch.ShouldBe("fleet/add-rate-limiting-session-create");
        Path.GetFileName(result.Value.Directory).ShouldBe("fleet-add-rate-limiting-session-create");
    }

    [Fact]
    public async Task APrefixOfYourOwn_NamesTheBranchAndTheFolder()
    {
        using var repository = new RealGitRepository();
        await SaveUserNamingAsync(new WorktreeNamingOverride
        {
            Branch = "{prefix}/{slug}",
            Prefix = "pg",
        });

        var result = await Service().CreateWorkspaceAsync(
            repository.Path, "worktree", branch: null, provenance: null,
            message: "Add rate limiting");

        result.IsSuccess.ShouldBeTrue(ErrorOf(result));
        result.Value.Branch.ShouldBe("pg/add-rate-limiting");
        Path.GetFileName(result.Value.Directory).ShouldBe("pg-add-rate-limiting");
    }

    [Fact]
    public async Task TheRepositorysOwnConvention_BeatsTheUsers()
    {
        using var repository = new RealGitRepository();
        await SaveUserNamingAsync(new WorktreeNamingOverride { Branch = "{prefix}/{slug}", Prefix = "pg" });
        await WriteProjectConfigAsync(repository.Path, """
            {
              // Everyone on this repository names branches the same way.
              "worktrees": {
                "branch": "feature/{ticket}-{slug}",
                "capture": { "ticket": "[A-Z]{2,}-\\d+" }
              }
            }
            """);

        var result = await Service().CreateWorkspaceAsync(
            repository.Path, "worktree", branch: null, provenance: null,
            message: "PLAT-1841 add rate limiting");

        result.IsSuccess.ShouldBeTrue(ErrorOf(result));
        result.Value.Branch.ShouldBe("feature/PLAT-1841-add-rate-limiting");
    }

    [Fact]
    public async Task ARepositoryConventionThatCannotName_IsIgnored()
    {
        using var repository = new RealGitRepository();
        await WriteProjectConfigAsync(repository.Path, """
            { "worktrees": { "branch": "feature/{nope}" } }
            """);

        var result = await Service().CreateWorkspaceAsync(
            repository.Path, "worktree", branch: null, provenance: null,
            message: "Add rate limiting");

        result.IsSuccess.ShouldBeTrue(ErrorOf(result));
        result.Value.Branch.ShouldBe("fleet/add-rate-limiting");
    }

    [Fact]
    public async Task AMessageWithNoSlugInIt_IsNamedByTheTemplateWithTheSessionId()
    {
        using var repository = new RealGitRepository();
        await SaveUserNamingAsync(new WorktreeNamingOverride { Branch = "{prefix}/{slug}", Prefix = "pg" });

        var result = await Service().CreateWorkspaceAsync(
            repository.Path, "worktree", branch: null, provenance: null, message: "🚀🚀🚀");

        result.IsSuccess.ShouldBeTrue(ErrorOf(result));
        // Not "pg", which is what the template would have collapsed to with an empty slug.
        result.Value.Branch!.ShouldMatch("^pg/session-[0-9a-f]{8}$");
        Path.GetFileName(result.Value.Directory).ShouldBe(result.Value.Branch!.Replace('/', '-'));
    }

    [Fact]
    public async Task NoMessage_StillHonoursTheTemplate()
    {
        using var repository = new RealGitRepository();
        await SaveUserNamingAsync(new WorktreeNamingOverride { Branch = "{prefix}/{slug}", Prefix = "pg" });

        var result = await Service().CreateWorkspaceAsync(
            repository.Path, "worktree", branch: null, provenance: null, message: null);

        result.IsSuccess.ShouldBeTrue(ErrorOf(result));
        result.Value.Branch!.ShouldMatch("^pg/session-[0-9a-f]{8}$");
    }

    [Fact]
    public async Task ATypedBranch_StillWinsOverTheTemplate()
    {
        using var repository = new RealGitRepository();
        await SaveUserNamingAsync(new WorktreeNamingOverride { Branch = "{prefix}/{slug}", Prefix = "pg" });

        var result = await Service().CreateWorkspaceAsync(
            repository.Path, "worktree", branch: "hotfix/urgent", provenance: null,
            message: "Add rate limiting");

        result.IsSuccess.ShouldBeTrue(ErrorOf(result));
        result.Value.Branch.ShouldBe("hotfix/urgent");
        Path.GetFileName(result.Value.Directory).ShouldBe("hotfix-urgent");
    }

    [Fact]
    public async Task ARootTemplate_PutsTheWorktreeSomewhereElse()
    {
        using var repository = new RealGitRepository();
        await SaveUserNamingAsync(new WorktreeNamingOverride
        {
            Root = "{repoParent}/all-worktrees/{repo}",
            Folder = "{slug}",
        });

        var result = await Service().CreateWorkspaceAsync(
            repository.Path, "worktree", branch: null, provenance: null,
            message: "Add rate limiting");

        result.IsSuccess.ShouldBeTrue(ErrorOf(result));
        result.Value.Directory.ShouldBe(
            Path.Combine(repository.ParentPath, "all-worktrees", "repo", "add-rate-limiting"));
        Directory.Exists(result.Value.Directory).ShouldBeTrue();
    }

    [Fact]
    public async Task CleaningUpTheLastWorktree_RemovesACustomRootToo()
    {
        using var repository = new RealGitRepository();
        await SaveUserNamingAsync(new WorktreeNamingOverride
        {
            Root = "{repoParent}/all-worktrees/{repo}",
            Folder = "{slug}",
        });
        var service = Service();
        var created = await service.CreateWorkspaceAsync(
            repository.Path, "worktree", branch: null, provenance: null,
            message: "Add rate limiting");
        created.IsSuccess.ShouldBeTrue(ErrorOf(created));

        var cleanup = await service.CleanupWorkspaceAsync(created.Value.Id);

        cleanup.IsSuccess.ShouldBeTrue();
        Directory.Exists(Path.Combine(repository.ParentPath, "all-worktrees", "repo")).ShouldBeFalse();
    }

    [Fact]
    public async Task CleaningUp_KeepsAWorktreeWithUncommittedWork()
    {
        using var repository = new RealGitRepository();
        var service = Service();
        var created = await service.CreateWorkspaceAsync(
            repository.Path, "worktree", branch: null, provenance: null, message: "Add rate limiting");
        created.IsSuccess.ShouldBeTrue(ErrorOf(created));
        var note = Path.Combine(created.Value.Directory!, "unsaved-note.txt");
        await File.WriteAllTextAsync(note, "work in progress");

        var cleanup = await service.CleanupWorkspaceAsync(created.Value.Id);

        cleanup.IsSuccess.ShouldBeTrue();
        File.Exists(note).ShouldBeTrue("deleting a session must not discard uncommitted work");
    }

    [Fact]
    public async Task CleaningUp_RemovesACleanWorktree()
    {
        using var repository = new RealGitRepository();
        var service = Service();
        var created = await service.CreateWorkspaceAsync(
            repository.Path, "worktree", branch: null, provenance: null, message: "Add rate limiting");
        created.IsSuccess.ShouldBeTrue(ErrorOf(created));

        (await service.CleanupWorkspaceAsync(created.Value.Id)).IsSuccess.ShouldBeTrue();

        Directory.Exists(created.Value.Directory).ShouldBeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CleaningUp_AWorktreeGitHasLocked_LeavesNoWorktreeEntryAndFreesItsBranch(bool folderStillThere)
    {
        using var repository = new RealGitRepository();
        var service = Service();
        var created = await service.CreateWorkspaceAsync(
            repository.Path, "worktree", branch: null, provenance: null, message: "Add rate limiting");
        created.IsSuccess.ShouldBeTrue(ErrorOf(created));
        var directory = created.Value.Directory!;
        // What a killed `git worktree add` leaves behind: an entry locked "initializing".
        repository.Git("worktree", "lock", "--reason", "initializing", directory);
        if (!folderStillThere)
            Directory.Delete(directory, recursive: true);

        (await service.CleanupWorkspaceAsync(created.Value.Id)).IsSuccess.ShouldBeTrue();

        repository.Git("worktree", "list", "--porcelain").ShouldNotContain(created.Value.Branch!);
        Directory.Exists(directory).ShouldBeFalse();

        var again = await service.CreateWorkspaceAsync(
            repository.Path, "worktree", branch: created.Value.Branch, provenance: null, message: null);
        again.IsSuccess.ShouldBeTrue(ErrorOf(again));
        again.Value.Branch.ShouldBe(created.Value.Branch);
    }

    [Fact]
    public async Task CleaningUp_AWorktreeWithAReadOnlyIgnoredFolder_RemovesTheFolder()
    {
        if (OperatingSystem.IsWindows())
            return;
        using var repository = new RealGitRepository();
        await File.WriteAllTextAsync(Path.Combine(repository.Path, ".gitignore"), "cache/\n");
        repository.Git("add", ".gitignore");
        repository.Git("commit", "-m", "ignore cache");
        var service = Service();
        var created = await service.CreateWorkspaceAsync(
            repository.Path, "worktree", branch: null, provenance: null, message: "Add rate limiting");
        created.IsSuccess.ShouldBeTrue(ErrorOf(created));
        var directory = created.Value.Directory!;
        // What a Go module cache or a build tool leaves: an ignored folder with no write permission.
        var cache = Path.Combine(directory, "cache", "mod");
        Directory.CreateDirectory(cache);
        await File.WriteAllTextAsync(Path.Combine(cache, "a.txt"), "x");
        foreach (var dir in new[] { cache, Path.Combine(directory, "cache") })
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            (await service.CleanupWorkspaceAsync(created.Value.Id)).IsSuccess.ShouldBeTrue();

            Directory.Exists(directory).ShouldBeFalse("a read-only folder must not keep the deleted session's worktree on disk");
        }
        finally
        {
            var open = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            foreach (var dir in new[] { Path.Combine(directory, "cache"), cache })
                if (Directory.Exists(dir))
                    File.SetUnixFileMode(dir, open);
        }
    }

    [Fact]
    public async Task CreatingAWorktree_KeepsTheRegistrationOfAnotherWhoseFolderIsMissingForNow()
    {
        using var repository = new RealGitRepository();
        var service = Service();
        var first = await service.CreateWorkspaceAsync(
            repository.Path, "worktree", branch: null, provenance: null, message: "Add rate limiting");
        first.IsSuccess.ShouldBeTrue(ErrorOf(first));
        // A drive that isn't mounted right now: the folder is missing, but the worktree still exists.
        var away = first.Value.Directory! + "-unmounted";
        Directory.Move(first.Value.Directory!, away);

        var second = await service.CreateWorkspaceAsync(
            repository.Path, "worktree", branch: null, provenance: null, message: "Fix login");
        second.IsSuccess.ShouldBeTrue(ErrorOf(second));

        repository.Git("worktree", "list", "--porcelain").ShouldContain(first.Value.Directory!,
            customMessage: "making a new worktree must not forget one whose folder is away for now");
        Directory.Move(away, first.Value.Directory!);
        repository.Git("-C", first.Value.Directory!, "status", "--porcelain").ShouldBe(string.Empty);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreatingAgain_AtAPathWhoseFolderWasDeletedByHand_Succeeds(bool detached)
    {
        using var repository = new RealGitRepository();
        var service = Service();
        var first = await service.CreateWorkspaceAsync(
            repository.Path, "worktree", branch: null, provenance: null, message: "Add rate limiting");
        first.IsSuccess.ShouldBeTrue(ErrorOf(first));
        var directory = first.Value.Directory!;
        if (detached)
            repository.Git("-C", directory, "checkout", "--detach");
        // The user deletes the folder by hand; git still lists it, at the path the same name will pick again.
        Directory.Delete(directory, recursive: true);

        var again = await service.CreateWorkspaceAsync(
            repository.Path, "worktree", branch: null, provenance: null, message: "Add rate limiting");

        again.IsSuccess.ShouldBeTrue(ErrorOf(again));
        again.Value.Directory.ShouldBe(directory);
        Directory.Exists(directory).ShouldBeTrue();
    }

    private async Task SaveUserNamingAsync(WorktreeNamingOverride layer)
    {
        var naming = new WorktreeNamingService(_preferences, NullLogger<WorktreeNamingService>.Instance);
        var saved = await naming.SaveUserAsync(layer);
        saved.IsSuccess.ShouldBeTrue(saved.IsFailure ? saved.Error.Description : null);
    }

    private static Task WriteProjectConfigAsync(string repositoryPath, string json)
        => File.WriteAllTextAsync(
            Path.Combine(repositoryPath, WorktreeNamingService.ProjectConfigFileName), json);

    private static string? ErrorOf<T>(Result<T> result)
        => result.IsFailure ? result.Error.Description : null;
}
