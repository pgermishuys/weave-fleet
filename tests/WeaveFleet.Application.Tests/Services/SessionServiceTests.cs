using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using WeaveFleet.Application.Configuration;
using WeaveFleet.Application.Sessions;
using WeaveFleet.Application.SessionSources;
using WeaveFleet.Domain.Entities;
using WeaveFleet.Testing.Builders;
using WeaveFleet.Testing.Fakes;
using WeaveFleet.Testing.Fakes.Repositories;

namespace WeaveFleet.Application.Tests.Services;

public sealed class SessionServiceTests
{
    private readonly SessionOrchestratorBuilder _builder;
    private readonly SessionService _sut;

    public SessionServiceTests()
    {
        _builder = new SessionOrchestratorBuilder()
            .WithUserContext(new TestUserContext("user-1"));

        _builder.WorkspaceRootRepository.Seed(
            new WorkspaceRoot { Id = "root-1", Path = Path.GetTempPath(), CreatedAt = DateTime.UtcNow.ToString("O") }
        );

        // Dynamic instance lookup: return a running instance for any id
        _builder.InstanceRepository.GetByIdBehavior = id => Task.FromResult<Instance?>(new Instance
        {
            Id = id,
            Port = 0,
            Directory = "/tmp",
            Url = string.Empty,
            Status = "running",
            CreatedAt = DateTime.UtcNow.ToString("O")
        });

        _builder.Build();
        _sut = new SessionService(_builder.SessionRepository, _builder.ProjectRepository, _builder.Retention, _builder.ActivityTracker, _builder.EventBroadcaster, _builder.UserContext);
    }

    [Fact]
    public async Task GetSessionAsync_WhenExists_ReturnsSession()
    {
        _builder.SessionRepository.Seed(MakeSession("s1"));

        var result = await _sut.GetSessionAsync("s1");

        result.IsSuccess.ShouldBeTrue();
        result.Value.Id.ShouldBe("s1");
    }

    [Fact]
    public async Task GetSessionAsync_WhenMissing_ReturnsFailure()
    {
        var result = await _sut.GetSessionAsync("missing");

        result.IsFailure.ShouldBeTrue();
        result.Error.Code.ShouldContain("NotFound");
    }

    [Fact]
    public async Task DeleteSessionAsync_WhenExists_ReturnsTrue()
    {
        _builder.SessionRepository.Seed(MakeSession("s1"));

        var result = await _sut.DeleteSessionAsync("s1");

        result.IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task UpdateRetentionAsync_WhenArchived_ArchivesSession()
    {
        _builder.SessionRepository.Seed(new Session
        {
            Id = "s1",
            WorkspaceId = "w1",
            InstanceId = "i1",
            OpencodeSessionId = "oc-s1",
            Title = "Test",
            Status = "stopped",
            RetentionStatus = "active",
            Directory = "/tmp",
            CreatedAt = "2026-01-01T00:00:00.0000000Z"
        });

        var result = await _sut.UpdateRetentionAsync("s1", "archived");

        result.IsSuccess.ShouldBeTrue();
        _builder.SessionRepository.ArchiveCalls.Count.ShouldBe(1);
        _builder.SessionRepository.ArchiveCalls[0].Id.ShouldBe("s1");
    }

    [Fact]
    public async Task UpdateRetentionAsync_WhenActive_RestoresArchivedSession()
    {
        _builder.SessionRepository.Seed(new Session
        {
            Id = "s1",
            WorkspaceId = "w1",
            InstanceId = "i1",
            OpencodeSessionId = "oc-s1",
            Title = "Test",
            Status = "stopped",
            RetentionStatus = "archived",
            Directory = "/tmp",
            CreatedAt = "2026-01-01T00:00:00.0000000Z"
        });

        var result = await _sut.UpdateRetentionAsync("s1", "active");

        result.IsSuccess.ShouldBeTrue();
        _builder.SessionRepository.UnarchiveCalls.ShouldBe(["s1"]);
    }

    [Fact]
    public async Task UpdateRetentionAsync_WhenUnsupportedStatus_ReturnsValidationFailure()
    {
        var result = await _sut.UpdateRetentionAsync("s1", "deleted");

        result.IsFailure.ShouldBeTrue();
        result.Error.Code.ShouldBe("Validation.Session.RetentionStatus");
    }

    [Fact]
    public async Task ListSessionsAsync_WhenRetentionFilterMissing_DefaultsToActive()
    {
        _builder.SessionRepository.Seed(MakeSession("s1"));

        var result = await _sut.ListSessionsAsync(10, 5, null, null, null);

        result.IsSuccess.ShouldBeTrue();
        _builder.SessionRepository.ListAsyncCalls.Count.ShouldBe(1);
        var call = _builder.SessionRepository.ListAsyncCalls[0];
        call.Limit.ShouldBe(10);
        call.Offset.ShouldBe(5);
        call.Statuses.ShouldBeNull();
        call.ProjectId.ShouldBeNull();
        call.RetentionStatuses.ShouldNotBeNull();
        call.RetentionStatuses!.Count.ShouldBe(1);
        call.RetentionStatuses![0].ShouldBe("active");
    }

    [Fact]
    public async Task ListSessionsAsync_WhenRetentionFilterAll_OmitsRetentionConstraint()
    {
        _builder.SessionRepository.Seed(MakeSession("s1"));

        var result = await _sut.ListSessionsAsync(10, 0, null, null, "all");

        result.IsSuccess.ShouldBeTrue();
        _builder.SessionRepository.ListAsyncCalls.Count.ShouldBe(1);
        var call = _builder.SessionRepository.ListAsyncCalls[0];
        call.Limit.ShouldBe(10);
        call.Offset.ShouldBe(0);
        call.Statuses.ShouldBeNull();
        call.ProjectId.ShouldBeNull();
        call.RetentionStatuses.ShouldBeNull();
    }

    [Fact]
    public async Task DeleteSessionAsync_WhenMissing_ReturnsFailure()
    {
        var result = await _sut.DeleteSessionAsync("missing");

        result.IsFailure.ShouldBeTrue();
    }

    [Fact]
    public async Task MoveSessionToProjectAsync_ValidProject_ReturnsSuccess()
    {
        _builder.SessionRepository.Seed(MakeSession("s1"));
        _builder.ProjectRepository.Seed(new Project
        {
            Id = "p1", Name = "P1", Type = "user", Position = 1,
            CreatedAt = "2026-01-01", UpdatedAt = "2026-01-01"
        });

        var result = await _sut.MoveSessionToProjectAsync("s1", "p1");

        result.IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task Moving_a_step_of_a_workflow_run_moves_the_whole_run()
    {
        // The run's steps show as one group in the Sessions list, so moving one step must not split it.
        static Session Step(string id, string runId)
        {
            var step = MakeSession(id);
            step.WorkflowRunId = runId;
            return step;
        }

        _builder.SessionRepository.Seed(Step("plan", "run-1"));
        _builder.SessionRepository.Seed(Step("implement", "run-1"));
        _builder.SessionRepository.Seed(Step("other-run", "run-2"));
        _builder.SessionRepository.Seed(MakeSession("plain"));
        _builder.ProjectRepository.Seed(new Project
        {
            Id = "p1", Name = "P1", Type = "user", Position = 1,
            CreatedAt = "2026-01-01", UpdatedAt = "2026-01-01"
        });

        var result = await _sut.MoveSessionToProjectAsync("implement", "p1");

        result.IsSuccess.ShouldBeTrue();
        (await _builder.SessionRepository.GetByIdAsync("plan"))!.ProjectId.ShouldBe("p1");
        (await _builder.SessionRepository.GetByIdAsync("implement"))!.ProjectId.ShouldBe("p1");
        (await _builder.SessionRepository.GetByIdAsync("other-run"))!.ProjectId.ShouldBeNull();
        (await _builder.SessionRepository.GetByIdAsync("plain"))!.ProjectId.ShouldBeNull();
    }

    [Fact]
    public async Task GetFleetSummaryAsync_ReturnsAggregatedData()
    {
        // Seed 4 active sessions: 3 busy + 1 idle, with tokens/cost totalling 1000 / $0.50
        for (var i = 1; i <= 3; i++)
        {
            var sessionId = $"active-{i}";
            _builder.SessionRepository.Seed(new Session
            {
                Id = sessionId, WorkspaceId = "w1", InstanceId = "i1",
                OpencodeSessionId = $"oc-active-{i}", Title = "Active", Status = "active",
                Directory = "/tmp", CreatedAt = "2026-01-01",
                TotalTokens = 300, TotalCost = 0.15
            });
            // Mark as busy in the activity tracker
            _builder.ActivityTracker.Update(sessionId, "busy", "user-1");
        }
        _builder.SessionRepository.Seed(new Session
        {
            Id = "idle-1", WorkspaceId = "w1", InstanceId = "i1",
            OpencodeSessionId = "oc-idle-1", Title = "Idle", Status = "active", // Must be "active" to be returned by ListActiveAsync
            Directory = "/tmp", CreatedAt = "2026-01-01",
            TotalTokens = 100, TotalCost = 0.05
        });
        // idle-1 will fall back to "idle" since no tracker entry

        var result = await _sut.GetFleetSummaryAsync();

        result.IsSuccess.ShouldBeTrue();
        result.Value.ActiveSessions.ShouldBe(3);
        result.Value.IdleSessions.ShouldBe(1);
        result.Value.TotalTokens.ShouldBe(1000);
        result.Value.TotalCost.ShouldBe(0.50, 0.00001);
    }

    [Fact]
    public async Task GetFleetSummaryAsync_counts_the_sessions_home_lists_not_their_subagents()
    {
        // A busy parent with two busy subagent child sessions (hidden, under it), and a busy fork (a session of its own).
        _builder.SessionRepository.Seed(MakeSession("parent"));
        foreach (var child in new[] { "child-oc2", "child-claude" })
        {
            var session = MakeSession(child);
            session.ParentSessionId = "parent";
            session.IsHidden = true;
            _builder.SessionRepository.Seed(session);
        }
        var fork = MakeSession("fork");
        fork.ForkedFromSessionId = "parent";
        fork.SpawnKind = SpawnKinds.Fork;
        _builder.SessionRepository.Seed(fork);
        foreach (var id in new[] { "parent", "child-oc2", "child-claude", "fork" })
            _builder.ActivityTracker.Update(id, "busy", "user-1");

        var result = await _sut.GetFleetSummaryAsync();

        result.IsSuccess.ShouldBeTrue();
        result.Value.ActiveSessions.ShouldBe(2);
        result.Value.IdleSessions.ShouldBe(0);
    }

    [Fact]
    public async Task Each_change_the_session_tree_shows_tells_the_sessions_topic()
    {
        var parent = MakeSession("parent");
        var child = MakeSession("child");
        child.SpawnedBySessionId = "parent";
        _builder.SessionRepository.Seed(parent, child);
        _builder.ProjectRepository.Seed(new Project
        {
            Id = "p1", Name = "P1", Type = "user", Position = 1,
            CreatedAt = "2026-01-01", UpdatedAt = "2026-01-01"
        });
        _builder.EventBroadcaster.Broadcasts.Clear();

        (await _sut.UpdateSessionTitleAsync("child", "Renamed")).IsSuccess.ShouldBeTrue();
        (await _sut.MoveSessionToProjectAsync("child", "p1")).IsSuccess.ShouldBeTrue();
        (await _sut.PinSessionAsync("child", null)).IsSuccess.ShouldBeTrue();
        (await _sut.UnpinSessionAsync("child")).IsSuccess.ShouldBeTrue();
        (await _sut.SetLineageDetachedAsync("child", true)).IsSuccess.ShouldBeTrue();
        (await _sut.UpdateSessionTagsAsync("child", ["x"])).IsSuccess.ShouldBeTrue();
        // Nothing changed: no event.
        (await _sut.UnpinSessionAsync("child")).IsSuccess.ShouldBeTrue();

        var changed = _builder.EventBroadcaster.Broadcasts.Where(b => b.Type == "session_changed").ToList();
        changed.Count.ShouldBe(6);
        changed.ShouldAllBe(b => b.Topic == "sessions" && b.UserId == "user-1");
        changed.Select(b => b.Payload.GetProperty("sessionId").GetString()).ShouldAllBe(id => id == "child");
        changed[0].Payload.GetProperty("projectId").ValueKind.ShouldBe(System.Text.Json.JsonValueKind.Null);
        changed[1].Payload.GetProperty("projectId").GetString().ShouldBe("p1");
    }

    private static Session MakeSession(string id) => new()
    {
        Id = id,
        WorkspaceId = "w1",
        InstanceId = "i1",
        OpencodeSessionId = $"oc-{id}",
        Title = "Test",
        Status = "active",
        RetentionStatus = "active",
        Directory = "/tmp",
        CreatedAt = "2026-01-01T00:00:00.0000000Z"
    };
}
