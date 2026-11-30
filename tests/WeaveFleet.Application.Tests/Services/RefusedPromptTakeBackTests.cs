using Shouldly;
using WeaveFleet.Application.Sessions;
using WeaveFleet.Domain.Entities;
using WeaveFleet.Domain.Harnesses;
using WeaveFleet.Testing.Builders;
using WeaveFleet.Testing.Fakes;

namespace WeaveFleet.Application.Tests.Services;

/// <summary>
/// A prompt is shown in every open conversation when it comes in, before the harness has it. When the harness then
/// refuses it, the message is taken back: otherwise it stays beside the error until a refresh, and sending it again
/// shows it twice.
/// </summary>
public sealed class RefusedPromptTakeBackTests : IAsyncDisposable
{
    private readonly SessionOrchestratorBuilder _builder = new SessionOrchestratorBuilder().WithUserContext(new TestUserContext("user-1"));
    private readonly FakeHarnessSession _harness = new("inst-1");

    public RefusedPromptTakeBackTests()
    {
        _builder.SessionRepository.Seed(new Session
        {
            Id = "s1",
            InstanceId = "inst-1",
            Title = "Changelog tidy",
            Status = "active",
            Directory = "/tmp",
            CreatedAt = "2026-01-01",
            RetentionStatus = "active",
        });
        _builder.InstanceRepository.GetByIdBehavior = id => Task.FromResult<Instance?>(new Instance
        {
            Id = id,
            Port = 0,
            Directory = "/tmp",
            Url = string.Empty,
            Status = "running",
            CreatedAt = DateTime.UtcNow.ToString("O"),
        });
        _builder.InstanceTracker.Register("inst-1", _harness);
        _builder.Build();
    }

    public ValueTask DisposeAsync() => _harness.DisposeAsync();

    public static TheoryData<string> Refusals => ["invalid", "timeout", "busy", "unexpected"];

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task a_prompt_the_harness_refused_is_taken_back_from_every_open_conversation(string refusal)
    {
        _harness.SendPromptBehavior = (_, _, _) => Task.FromException(Refusal(refusal));

        var result = await _builder.Prompting.PromptSessionWithReceiptAsync(
            "s1", "Can you tidy up the changelog wording?", options: null, userMessageId: null, correlationId: null, CancellationToken.None);

        result.IsFailure.ShouldBeTrue();
        var shownId = ShownMessageId();
        var removed = _builder.EventBroadcaster.Broadcasts
            .Where(b => b.Topic == "session:s1" && b.Type == EventTypes.MessageRemoved)
            .ToList();
        removed.Count.ShouldBe(1, $"Broadcasts: {string.Join(", ", _builder.EventBroadcaster.Broadcasts.Select(b => b.Type))}");
        removed[0].Payload.GetProperty("messageID").GetString().ShouldBe(shownId);
        removed[0].Payload.GetProperty("sessionID").GetString().ShouldBe("s1");
    }

    [Fact]
    public async Task a_refused_prompt_a_harness_saved_before_sending_is_not_kept_for_the_next_load()
    {
        // Claude Code saves the prompt under the id Fleet showed it with before it starts claude; when claude can't
        // start, that copy came back on every refresh.
        _harness.SendPromptBehavior = async (text, options, _) =>
        {
            await _builder.MessageRepository.UpsertAsync(MessagePersistenceService.ToPersistedMessage(
                "s1", MessagePersistenceService.CreateUserPromptMessage(text, DateTimeOffset.UtcNow, null, options!.MessageId!)));
            throw new InvalidOperationException("Claude Code exited before it took the prompt.");
        };

        var result = await _builder.Prompting.PromptSessionWithReceiptAsync(
            "s1", "Can you tidy up the changelog wording?", options: null, userMessageId: null, correlationId: null, CancellationToken.None);

        result.IsFailure.ShouldBeTrue();
        (await _builder.MessageRepository.GetByIdAsync(ShownMessageId(), "s1")).ShouldBeNull();
    }

    [Fact]
    public async Task a_prompt_the_harness_has_but_did_not_answer_for_stays()
    {
        _harness.SendPromptBehavior = (_, _, _) =>
            Task.FromException(new PromptUnconfirmedException("No answer yet.", new TimeoutException()));

        var result = await _builder.Prompting.PromptSessionWithReceiptAsync(
            "s1", "Can you tidy up the changelog wording?", options: null, userMessageId: null, correlationId: null, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        _builder.EventBroadcaster.Broadcasts.ShouldNotContain(b => b.Type == EventTypes.MessageRemoved);
    }

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task a_command_the_harness_refused_is_taken_back_and_says_why(string refusal)
    {
        _harness.SendCommandBehavior = (_, _) => Task.FromException(Refusal(refusal));

        var result = await _builder.Prompting.CommandSessionAsync("s1", new CommandOptions { Command = "review" }, CancellationToken.None);

        // The same error a refused prompt gets, so the composer can say so and put "/review" back.
        var prompt = await PromptRefusedWith(refusal);
        result.IsFailure.ShouldBeTrue();
        result.Error.Code.ShouldBe(prompt.Code);
        result.Error.Description.ShouldBe(prompt.Description);
        var removed = _builder.EventBroadcaster.Broadcasts.Where(b => b.Type == EventTypes.MessageRemoved).ToList();
        removed.Count.ShouldBe(2);
        removed[0].Payload.GetProperty("messageID").GetString().ShouldBe(ShownMessageIds()[0]);
    }

    [Fact]
    public async Task a_command_the_harness_has_but_did_not_answer_for_stays()
    {
        _harness.SendCommandBehavior = (_, _) =>
            Task.FromException(new PromptUnconfirmedException("No answer yet.", new TimeoutException()));

        var result = await _builder.Prompting.CommandSessionAsync("s1", new CommandOptions { Command = "review" }, CancellationToken.None);

        result.IsSuccess.ShouldBeTrue();
        _builder.EventBroadcaster.Broadcasts.ShouldNotContain(b => b.Type == EventTypes.MessageRemoved);
    }

    private async Task<Domain.Common.FleetError> PromptRefusedWith(string refusal)
    {
        _harness.SendPromptBehavior = (_, _, _) => Task.FromException(Refusal(refusal));
        var result = await _builder.Prompting.PromptSessionWithReceiptAsync(
            "s1", "Can you tidy up the changelog wording?", options: null, userMessageId: null, correlationId: null, CancellationToken.None);
        return result.Error;
    }

    private List<string> ShownMessageIds() => _builder.EventBroadcaster.Broadcasts
        .Where(b => b.Topic == "session:s1" && b.Type == EventTypes.MessageUpdated)
        .Select(b => b.Payload.GetProperty("info").GetProperty("id").GetString()!)
        .ToList();

    private string ShownMessageId()
    {
        var shown = _builder.EventBroadcaster.Broadcasts
            .Single(b => b.Topic == "session:s1" && b.Type == EventTypes.MessageUpdated);
        return shown.Payload.GetProperty("info").GetProperty("id").GetString()!;
    }

    private static Exception Refusal(string kind) => kind switch
    {
        "invalid" => new InvalidOperationException("Claude Code exited before it took the prompt."),
        "timeout" => new TimeoutException("The harness didn't answer."),
        "busy" => new HarnessBusyException("Busy."),
        _ => new System.ComponentModel.Win32Exception(2, "No such file or directory"),
    };
}
