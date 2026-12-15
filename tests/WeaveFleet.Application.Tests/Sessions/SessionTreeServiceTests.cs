using Shouldly;
using WeaveFleet.Application.Sessions;
using WeaveFleet.Application.Sessions.Tree;
using WeaveFleet.Domain.Entities;
using WeaveFleet.Domain.Harnesses;
using WeaveFleet.Testing.Fakes.Repositories;

namespace WeaveFleet.Application.Tests.Sessions;

/// <summary>The session tree's reads over the repository and live activity.</summary>
public sealed class SessionTreeServiceTests
{
    private readonly InMemorySessionRepository _sessions = new();
    private readonly SessionActivityTracker _activity = new();
    private readonly InMemoryDelegationRepository _work = new();
    private readonly SessionTreeService _sut;

    public SessionTreeServiceTests()
    {
        _sut = new SessionTreeService(_sessions, _activity, _work);
        _sessions.Seed(
            Make("root", 0),
            Make("kid", 1, startedBy: "root"),
            Make("grandkid", 2, startedBy: "kid"),
            Make("sub", 3, parent: "root"),
            Make("archived", 4, retention: "archived"),
            Make("stopped", 5, startedBy: "root", status: "stopped"));
    }

    private static Session Make(string id, int minute, string? startedBy = null, string? parent = null, string retention = "active", string status = "active") => new()
    {
        Id = id,
        WorkspaceId = "w1",
        InstanceId = "i1",
        OpencodeSessionId = $"oc-{id}",
        Title = id,
        Status = status,
        RetentionStatus = retention,
        Directory = "/tmp",
        ProjectId = "p1",
        SpawnedBySessionId = startedBy,
        SpawnKind = startedBy is null ? null : "api",
        ParentSessionId = parent,
        CreatedAt = new DateTimeOffset(2026, 12, 1, 10, minute, 0, TimeSpan.Zero).ToString("O"),
    };

    [Fact]
    public async Task Working_and_waiting_come_from_the_activity_tracker_and_a_stopped_session_is_neither()
    {
        _activity.Update("grandkid", ActivityStatuses.Busy, "user-1");
        _activity.Update("kid", ActivityStatuses.WaitingInput, "user-1");
        _activity.Update("stopped", ActivityStatuses.Busy, "user-1");

        var page = (await _sut.RootsAsync("p1", null, null, null)).Value;

        page.Entries.Select(e => e.Session.Id).ShouldBe(["root", "kid", "grandkid"]);
        var root = page.Entries[0];
        root.TreeParentId.ShouldBeNull();
        root.Rollup.ChildCount.ShouldBe(2);
        root.Rollup.LiveCount.ShouldBe(1);
        root.Rollup.WaitingCount.ShouldBe(1);
        page.Entries[2].TreeParentId.ShouldBe("kid");

        var projects = await _sut.ProjectRollupsAsync();
        projects["p1"].LiveCount.ShouldBe(1);
        projects["p1"].WaitingCount.ShouldBe(1);
        projects["p1"].RootCount.ShouldBe(1);
    }

    [Fact]
    public async Task A_session_with_running_work_counts_as_live_even_between_turns()
    {
        _work.Seed(
            new Delegation { Id = "d1", ParentSessionId = "grandkid", Status = "running", Kind = "shell" },
            new Delegation { Id = "d2", ParentSessionId = "kid", Status = "completed", Kind = "shell" },
            new Delegation { Id = "d3", ParentSessionId = "stopped", Status = "running", Kind = "shell" });

        var page = (await _sut.RootsAsync("p1", null, null, null)).Value;

        page.Entries[0].Rollup.LiveCount.ShouldBe(1);
        (await _sut.ProjectRollupsAsync())["p1"].LiveCount.ShouldBe(1);
    }

    [Fact]
    public async Task Running_work_in_a_session_that_is_also_busy_counts_once()
    {
        _activity.Update("grandkid", ActivityStatuses.Busy, "user-1");
        _work.Seed(new Delegation { Id = "d1", ParentSessionId = "grandkid", Status = "running", Kind = "shell" });

        (await _sut.ProjectRollupsAsync())["p1"].LiveCount.ShouldBe(1);
    }

    [Fact]
    public async Task Rows_by_id_skip_sessions_that_arent_in_the_tree_and_keep_the_order_asked()
    {
        var slice = await _sut.ByIdsAsync(["grandkid", "sub", "archived", "missing", "root", "grandkid"], null);

        slice.Entries.Select(e => e.Session.Id).ShouldBe(["grandkid", "root"]);
        slice.Entries[0].TreeParentId.ShouldBe("kid");
        slice.NextBefore.ShouldBeNull();

        (await _sut.ByIdsAsync(["archived"], "archived")).Entries.Select(e => e.Session.Id).ShouldBe(["archived"]);
    }

    [Fact]
    public async Task Children_are_every_tree_child_and_never_a_subagents_session()
    {
        var slice = await _sut.ChildrenAsync("root", null);

        slice.Entries.Select(e => e.Session.Id).ShouldBe(["stopped", "kid"]);
        slice.Entries.ShouldAllBe(e => e.TreeParentId == "root");
    }

    [Fact]
    public async Task A_bad_cursor_is_a_validation_error()
    {
        var result = await _sut.RootsAsync("p1", null, "garbage", null);

        result.IsFailure.ShouldBeTrue();
        result.Error.Code.ShouldStartWith("Validation");
    }
}
