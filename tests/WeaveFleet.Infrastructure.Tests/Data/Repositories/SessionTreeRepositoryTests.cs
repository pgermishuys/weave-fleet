using Dapper;
using Microsoft.Data.Sqlite;
using WeaveFleet.Application.Data;
using WeaveFleet.Domain.Entities;
using WeaveFleet.Infrastructure.Data.Repositories;

namespace WeaveFleet.Infrastructure.Tests.Data.Repositories;

/// <summary>The session tree's reads and writes on <c>sessions</c>: the light read, rows by id, and last activity.</summary>
public sealed class SessionTreeRepositoryTests : IAsyncLifetime
{
    private SqliteConnection _keeper = null!;
    private IDbConnectionFactory _factory = null!;
    private SessionRepository _repo = null!;
    private string _workspaceId = "";
    private string _instanceId = "";

    public async Task InitializeAsync()
    {
        (_keeper, _factory) = await TestDbHelper.CreateSharedDbAsync();
        _repo = new SessionRepository(_factory, new TestUserContext());
        var user = new TestUserContext();
        var workspace = new Workspace
        {
            Id = "ws-1", Directory = "/tmp/ws", IsolationStrategy = "existing",
            CreatedAt = DateTime.UtcNow.ToString("O"), UserId = TestUserContext.DefaultUserId,
        };
        var instance = new Instance
        {
            Id = "inst-1", Port = 9000, Directory = "/tmp/ws", Url = "http://localhost:9000", Status = "running",
            CreatedAt = DateTime.UtcNow.ToString("O"), UserId = TestUserContext.DefaultUserId,
        };
        await new WorkspaceRepository(_factory, user).InsertAsync(workspace);
        await new InstanceRepository(_factory, user).InsertAsync(instance);
        _workspaceId = workspace.Id;
        _instanceId = instance.Id;
    }

    public Task DisposeAsync()
    {
        _keeper.Dispose();
        return Task.CompletedTask;
    }

    private Session Make(string id, string createdAt = "2026-12-11T14:38:29.7858500Z") => new()
    {
        Id = id,
        WorkspaceId = _workspaceId,
        InstanceId = _instanceId,
        OpencodeSessionId = $"oc-{id}",
        Title = $"Title {id}",
        Status = "idle",
        Directory = "/tmp/ws",
        CreatedAt = createdAt,
        UserId = TestUserContext.DefaultUserId,
    };

    [Fact]
    public async Task A_new_session_starts_with_its_creation_as_last_activity()
    {
        await _repo.InsertAsync(Make("a"));

        var node = (await _repo.ListTreeNodesAsync(null)).ShouldHaveSingleItem();
        node.LastActivityAt.ShouldBe("2026-12-11T14:38:29.785Z");
    }

    [Fact]
    public async Task The_light_read_has_listed_sessions_only_with_their_lineage_and_the_retention_asked_for()
    {
        var started = Make("started");
        started.SpawnedBySessionId = "root";
        started.SpawnKind = "api";
        var sub = Make("sub");
        sub.ParentSessionId = "root";
        var side = Make("side");
        side.SideOfSessionId = "root";
        await _repo.InsertAsync(Make("root"));
        await _repo.InsertAsync(started);
        await _repo.InsertAsync(sub);
        await _repo.InsertAsync(side);
        await _repo.InsertAsync(Make("old"));
        await _repo.ArchiveAsync("old", DateTime.UtcNow.ToString("O"));
        await _repo.UpdatePinOrderAsync("root", 2.5);
        await _repo.UpdateLineageDetachedAsync("started", "2026-12-11T15:00:00Z");

        var active = await _repo.ListTreeNodesAsync(["active"]);
        active.Select(n => n.Id).OrderBy(id => id, StringComparer.Ordinal).ShouldBe(["root", "started"]);
        var node = active.Single(n => n.Id == "started");
        node.SpawnedBySessionId.ShouldBe("root");
        node.SpawnKind.ShouldBe("api");
        node.LineageDetachedAt.ShouldBe("2026-12-11T15:00:00Z");
        node.Title.ShouldBe("Title started");
        node.Status.ShouldBe("idle");
        active.Single(n => n.Id == "root").PinOrder.ShouldBe(2.5);

        (await _repo.ListTreeNodesAsync(null)).Select(n => n.Id).ShouldContain("old");
    }

    [Fact]
    public async Task Another_users_sessions_are_left_out_of_the_tree_and_of_rows_by_id()
    {
        await _repo.InsertAsync(Make("mine"));
        await _repo.InsertAsync(Make("theirs"));
        using (var conn = _factory.CreateConnection())
            await conn.ExecuteAsync("UPDATE sessions SET user_id = 'someone-else' WHERE id = 'theirs'");

        (await _repo.ListTreeNodesAsync(null)).Select(n => n.Id).ShouldBe(["mine"]);
        (await _repo.GetByIdsAsync(["mine", "theirs", "missing"])).Select(s => s.Id).ShouldBe(["mine"]);
    }

    [Fact]
    public async Task Last_activity_only_moves_forward()
    {
        await _repo.InsertAsync(Make("a"));

        await _repo.UpdateLastActivityAsync("a", "2026-12-11T16:00:00.000Z");
        await _repo.UpdateLastActivityAsync("a", "2026-12-11T15:00:00.000Z");

        (await _repo.ListTreeNodesAsync(null)).ShouldHaveSingleItem().LastActivityAt.ShouldBe("2026-12-11T16:00:00.000Z");
        using var conn = _factory.CreateConnection();
        (await conn.ExecuteScalarAsync<string>("SELECT last_activity_at FROM sessions WHERE id = 'a'")).ShouldBe("2026-12-11T16:00:00.000Z");
    }
}
