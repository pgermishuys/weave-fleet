using System.ComponentModel;
using System.Diagnostics;
using Shouldly;
using WeaveFleet.Application.Sessions;
using WeaveFleet.Application.Sessions.Creation;
using WeaveFleet.Domain.Entities;
using WeaveFleet.Domain.Harnesses;
using WeaveFleet.Testing.Builders;
using WeaveFleet.Testing.Fakes;

namespace WeaveFleet.Application.Tests.Services;

/// <summary>
/// A harness's program gone when Fleet starts it: removed after Fleet's availability check, or partway through an update.
/// Whether that's when a message starts it (Claude Code), when a message wakes the session (OpenCode 2's server, Copilot's
/// weave-copilot) or when a session is created (Pi), the user reads which harness Fleet couldn't start and where to
/// reinstall it, not "An unexpected error occurred."
/// </summary>
public sealed class HarnessProgramGoneTests : IAsyncDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"fleet-program-gone-{Guid.NewGuid():N}");
    private readonly SessionOrchestratorBuilder _builder = new SessionOrchestratorBuilder().WithUserContext(new TestUserContext("user-1"));
    private readonly FakeHarnessSession _live = new("inst-live");

    public HarnessProgramGoneTests()
    {
        Directory.CreateDirectory(_folder);
        _builder.WorkspaceRepository.Seed(new Workspace
        {
            Id = "ws-1", Directory = _folder, IsolationStrategy = "existing", CreatedAt = "2026-11-30", UserId = "user-1",
        });
        _builder.WorkspaceRootRepository.Seed(new WorkspaceRoot { Id = "root-1", Path = Path.GetTempPath(), CreatedAt = "2026-11-30" });
        _builder.ProjectRepository.Seed(new Project
        {
            Id = "scratch-1", Name = "Scratch", Type = "scratch", Position = 0, CreatedAt = "2026-11-30", UpdatedAt = "2026-11-30",
        });
    }

    public async ValueTask DisposeAsync()
    {
        await _live.DisposeAsync();
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public async Task a_message_that_starts_a_harness_program_that_is_gone_names_the_harness_and_where_to_reinstall_it()
    {
        _builder.RegisterHarness("claude-code", "Claude Code");
        SeedSession("claude-code", instanceId: "inst-live");
        _builder.InstanceTracker.Register("inst-live", _live);
        _live.SendPromptBehavior = (_, _, _) => Task.FromException(StartMissingProgram());
        _builder.Build();

        var result = await _builder.Prompting.PromptSessionWithReceiptAsync(
            "s1", "Can you tidy up the changelog wording?", options: null, userMessageId: null, correlationId: null, CancellationToken.None);

        result.IsFailure.ShouldBeTrue();
        result.Error.Code.ShouldBe("Harness.StartFailed");
        result.Error.Description.ShouldBe(
            "Fleet couldn't start Claude Code: it isn't installed, or isn't where Fleet found it. Reinstall it from Settings → Harnesses, then try again.");
        // Not sent, so not left in the conversation either.
        _builder.EventBroadcaster.Broadcasts.ShouldContain(b => b.Type == EventTypes.MessageRemoved);
    }

    [Theory]
    [InlineData("opencode2", "OpenCode 2")]
    [InlineData("copilot", "GitHub Copilot")]
    public async Task a_message_that_wakes_a_session_whose_harness_program_is_gone_names_the_harness(string type, string name)
    {
        var runtime = _builder.RegisterHarness(type, name, new HarnessCapabilities { SupportsResume = true });
        runtime.ResumeBehavior = (_, _) => throw StartMissingProgram();
        SeedSession(type, instanceId: "inst-asleep", resumeToken: "token-saved");
        _builder.Build();

        var result = await _builder.Prompting.PromptSessionWithReceiptAsync(
            "s1", "Can you tidy up the changelog wording?", options: null, userMessageId: null, correlationId: null, CancellationToken.None);

        result.IsFailure.ShouldBeTrue();
        result.Error.Code.ShouldBe("Harness.StartFailed");
        result.Error.Description.ShouldBe(
            $"Fleet couldn't start {name}: it isn't installed, or isn't where Fleet found it. Reinstall it from Settings → Harnesses, then try again.");
    }

    [Fact]
    public async Task a_session_whose_harness_program_is_gone_stays_asleep_and_wakes_on_the_next_message_once_it_is_back()
    {
        // OpenCode 2 looks for its program before it starts its server, and says when there's none.
        var runtime = _builder.RegisterHarness("opencode2", "OpenCode 2", new HarnessCapabilities { SupportsResume = true });
        runtime.ResumeBehavior = (_, _) => throw new HarnessProgramMissingException("OpenCode 2 isn't installed. Set it up in Settings → Harnesses.");
        SeedSession("opencode2", instanceId: "inst-asleep", resumeToken: "token-saved");
        _builder.Build();

        var refused = await _builder.Prompting.PromptSessionWithReceiptAsync(
            "s1", "Can you tidy up the changelog wording?", options: null, userMessageId: null, correlationId: null, CancellationToken.None);

        refused.Error.Code.ShouldBe("Harness.StartFailed");
        refused.Error.Description.ShouldStartWith("Fleet couldn't start OpenCode 2:");
        // Not in error: that would turn its composer off, and the user couldn't try again once they'd reinstalled it.
        (await _builder.SessionRepository.GetByIdAsync("s1"))!.Status.ShouldBe("active");
        _builder.EventBroadcaster.Broadcasts.ShouldNotContain(b => b.Type == "session.status");

        runtime.ResumeBehavior = null;
        runtime.DefaultSession = _live;
        var sent = await _builder.Prompting.PromptSessionWithReceiptAsync(
            "s1", "Can you tidy up the changelog wording?", options: null, userMessageId: null, correlationId: null, CancellationToken.None);

        sent.IsSuccess.ShouldBeTrue();
    }

    [Fact]
    public async Task a_new_session_whose_harness_program_is_gone_names_the_harness()
    {
        var runtime = _builder.RegisterHarness("pi", "Pi");
        runtime.SpawnBehavior = (_, _) => throw StartMissingProgram();
        var sut = _builder.Build();

        var result = await sut.CreateSessionAsync(new CreateSessionRequest { Directory = _folder, Title = "Changelog tidy", HarnessType = "pi" });

        result.IsFailure.ShouldBeTrue();
        result.Error.Code.ShouldBe("Harness.StartFailed");
        result.Error.Description.ShouldBe(
            "Fleet couldn't start Pi: it isn't installed, or isn't where Fleet found it. Reinstall it from Settings → Harnesses, then try again.");
    }

    private void SeedSession(string harnessType, string instanceId, string? resumeToken = null) => _builder.SessionRepository.Seed(new Session
    {
        Id = "s1",
        WorkspaceId = "ws-1",
        InstanceId = instanceId,
        Title = "Changelog tidy",
        Status = "active",
        Directory = _folder,
        CreatedAt = "2026-11-30",
        RetentionStatus = "active",
        HarnessType = harnessType,
        HarnessResumeToken = resumeToken,
        UserId = "user-1",
    });

    /// <summary>What starting a program that isn't there throws, as the harnesses' process managers do.</summary>
    private Win32Exception StartMissingProgram()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(Path.Combine(_folder, "bin", "harness")) { UseShellExecute = false, WorkingDirectory = _folder });
        }
        catch (Win32Exception ex)
        {
            return ex;
        }

        throw new InvalidOperationException("A program that isn't there started.");
    }
}
