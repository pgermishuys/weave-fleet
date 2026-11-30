using System.ComponentModel;
using System.Net;
using System.Net.Http.Json;
using Dapper;
using Microsoft.Extensions.DependencyInjection;
using WeaveFleet.Api.Tests.Infrastructure;
using WeaveFleet.Application.Data;
using WeaveFleet.Application.Harnesses;
using WeaveFleet.Domain.Harnesses;
using WeaveFleet.Testing.Fixtures;

namespace WeaveFleet.Api.Tests.Endpoints;

/// <summary>
/// A new session that fails to start (its harness's program won't run, the harness throws, the start is cancelled)
/// takes back the worktree or clone Fleet made for it, and the branch it made, and nothing that was there before: a
/// branch the user picked, the repository itself.
/// </summary>
#pragma warning disable CA1001 // Type owns disposable fields — disposal handled by IAsyncLifetime.DisposeAsync
public sealed class FailedCreateCleanupEndpointTests : IAsyncLifetime
#pragma warning restore CA1001
{
    private const string Owner = "local-user";
    private const string Wording = "Tidy up the changelog wording";

    private readonly RealGitRepository _repo = new();
    private readonly FakeHarnessRuntime _runtime = new("copilot");
    private ApiWebApplicationFactory _factory = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        File.WriteAllText(Path.Combine(_repo.Path, "CHANGELOG.md"), "# Changelog\n");
        _repo.Git("add", ".");
        _repo.Git("commit", "-m", "Changelog");

        var registry = new FakeHarnessRegistry();
        registry.Register(new FakeHarness("copilot", "GitHub Copilot"));
        registry.Register(_runtime);
        _factory = new ApiWebApplicationFactory(
            authEnabled: false,
            configureTestServices: services =>
            {
                var existing = services.FirstOrDefault(d => d.ServiceType == typeof(IHarnessRegistry));
                if (existing is not null) services.Remove(existing);
                services.AddSingleton<IHarnessRegistry>(registry);
            });
        _client = _factory.CreateClient();

        using var scope = _factory.Services.CreateScope();
        using var connection = scope.ServiceProvider.GetRequiredService<IDbConnectionFactory>().CreateConnection();
        await connection.ExecuteAsync(
            "INSERT INTO workspace_roots (id, path, user_id) VALUES ('root-1', @Path, @Owner)",
            new { Path = _repo.ParentPath, Owner });
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
        _repo.Dispose();
    }

    public static TheoryData<string> Failures => new() { "program-gone", "harness-throws", "cancelled" };

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task A_worktree_session_that_fails_to_start_leaves_no_worktree_branch_or_workspace(string failure)
    {
        FailSpawn(failure);

        var response = await CreateAsync(new { directory = _repo.Path, isolationStrategy = "worktree", harnessType = "copilot", initialPrompt = Wording });

        response.IsSuccessStatusCode.ShouldBeFalse(await response.Content.ReadAsStringAsync());
        _runtime.SpawnCalls.Count.ShouldBe(1);
        WorktreesOf(_repo).ShouldBe([_repo.Path]);
        Branches(_repo).ShouldBe(["refs/heads/main"]);
        Directory.Exists(Path.Combine(_repo.ParentPath, "repo-worktrees")).ShouldBeFalse();
        (await WorkspaceCountAsync()).ShouldBe(0);
        File.Exists(Path.Combine(_repo.Path, "CHANGELOG.md")).ShouldBeTrue();
    }

    [Fact]
    public async Task A_program_that_is_gone_still_says_fleet_could_not_start_it()
    {
        FailSpawn("program-gone");

        var response = await CreateAsync(new { directory = _repo.Path, isolationStrategy = "worktree", harnessType = "copilot", initialPrompt = Wording });

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_branch_the_user_picked_stays_when_its_session_fails_to_start()
    {
        _repo.Git("branch", "fix/changelog-wording");
        _repo.Git("commit", "--allow-empty", "-m", "Main moves on");
        var picked = _repo.CommitOf("fix/changelog-wording");
        FailSpawn("program-gone");

        var response = await CreateAsync(new { directory = _repo.Path, isolationStrategy = "worktree", branch = "fix/changelog-wording", harnessType = "copilot", initialPrompt = Wording });

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict, await response.Content.ReadAsStringAsync());
        _runtime.SpawnCalls.Single().Branch.ShouldBe("fix/changelog-wording");
        WorktreesOf(_repo).ShouldBe([_repo.Path]);
        Branches(_repo).ShouldBe(["refs/heads/fix/changelog-wording", "refs/heads/main"]);
        _repo.CommitOf("fix/changelog-wording").ShouldBe(picked);
    }

    [Fact]
    public async Task A_clone_session_that_fails_to_start_leaves_no_clone()
    {
        FailSpawn("program-gone");

        var response = await CreateAsync(new { directory = _repo.Path, isolationStrategy = "clone", harnessType = "copilot", initialPrompt = Wording });

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict, await response.Content.ReadAsStringAsync());
        _runtime.SpawnCalls.Single().WorkingDirectory.ShouldNotBe(_repo.Path);
        Directory.GetFileSystemEntries(_repo.ParentPath).Select(Path.GetFileName).ShouldBe(["repo"]);
        (await WorkspaceCountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task A_session_in_the_folder_itself_that_fails_to_start_leaves_the_folder_as_it_was()
    {
        FailSpawn("program-gone");

        var response = await CreateAsync(new { directory = _repo.Path, isolationStrategy = "existing", harnessType = "copilot", initialPrompt = Wording });

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict, await response.Content.ReadAsStringAsync());
        File.Exists(Path.Combine(_repo.Path, "CHANGELOG.md")).ShouldBeTrue();
        WorktreesOf(_repo).ShouldBe([_repo.Path]);
        Branches(_repo).ShouldBe(["refs/heads/main"]);
        (await WorkspaceCountAsync()).ShouldBe(0);
    }

    private void FailSpawn(string failure) => _runtime.SpawnBehavior = (_, _) => failure switch
    {
        // What the operating system says when the harness's program isn't there.
        "program-gone" => Task.FromException<IHarnessSession>(new Win32Exception(2, "No such file or directory")),
        "harness-throws" => Task.FromException<IHarnessSession>(new InvalidOperationException("The harness gave up.")),
        "cancelled" => Task.FromException<IHarnessSession>(new OperationCanceledException()),
        _ => throw new ArgumentOutOfRangeException(nameof(failure)),
    };

    private Task<HttpResponseMessage> CreateAsync(object body) => _client.PostAsJsonAsync("/api/sessions", body);

    private async Task<long> WorkspaceCountAsync()
    {
        using var scope = _factory.Services.CreateScope();
        using var connection = scope.ServiceProvider.GetRequiredService<IDbConnectionFactory>().CreateConnection();
        return await connection.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM workspaces");
    }

    private static string[] WorktreesOf(RealGitRepository repo)
        => [.. Lines(repo.Git("worktree", "list", "--porcelain"))
            .Where(l => l.StartsWith("worktree ", StringComparison.Ordinal))
            .Select(l => Path.GetFullPath(l["worktree ".Length..]))];

    /// <summary>Its branches and Fleet's own refs (a new session's baseline), so a ref the failed create made shows.</summary>
    private static string[] Branches(RealGitRepository repo)
        => [.. Lines(repo.Git("for-each-ref", "--format=%(refname)", "refs/heads", "refs/fleet")).Order(StringComparer.Ordinal)];

    private static string[] Lines(string output)
        => output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
