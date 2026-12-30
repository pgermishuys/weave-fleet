using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using WeaveFleet.Application.Analytics;
using WeaveFleet.Domain.Events;
using WeaveFleet.Domain.Harnesses;
using WeaveFleet.Infrastructure.Harnesses.Acp;
using WeaveFleet.Infrastructure.Harnesses.Copilot;
using Base = WeaveFleet.Infrastructure.Harnesses.Acp.AcpHarnessSession;

namespace WeaveFleet.Infrastructure.Tests.Harnesses.Acp;

/// <summary>The base on its own, as an agent Fleet knows nothing about: only standard ACP goes out, and Copilot's name appears nowhere.</summary>
public sealed class AcpBaseSessionTests
{
    private static readonly AcpAgentIdentity Harbor = new("acp:harbor", "harbor", "Harbor");

    private sealed class Tokens : IAnalyticsCollector
    {
        public List<TokenEventData> Events { get; } = [];
        public void AcceptTokenEvent(TokenEventData data) => Events.Add(data);
        public void AcceptSessionSnapshot(SessionSnapshotData data) { }
    }

    private static Base NewSession(FakeAcpAgent agent, IAnalyticsCollector? analytics = null)
        => new(Harbor, "harbor-1", "fleet-1", "acp-1", "/work", agent, NullLogger.Instance, analytics);

    private static async Task<List<HarnessEvent>> UntilIdleAsync(Base session)
    {
        var seen = new List<HarnessEvent>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await foreach (var evt in session.SubscribeAsync(timeout.Token))
        {
            seen.Add(evt);
            if (evt.Type == EventTypes.SessionStatus && evt.Payload!.Value.GetProperty("status").GetProperty("type").GetString() == "idle")
                break;
        }

        return seen;
    }

    [Fact]
    public async Task a_turn_goes_under_the_agents_own_harness_type_provider_and_name()
    {
        await using var agent = new FakeAcpAgent();
        agent.Handle = (method, _) =>
        {
            if (method == "session/prompt")
                agent.Update("acp-1", new JsonObject { ["sessionUpdate"] = "usage_update", ["used"] = 1200, ["size"] = 100_000 });
            return Task.FromResult<JsonNode?>(new JsonObject
            {
                ["stopReason"] = "end_turn",
                ["usage"] = new JsonObject { ["inputTokens"] = 1000, ["outputTokens"] = 50, ["credits"] = 0.4 },
            });
        };
        var tokens = new Tokens();
        await using var session = NewSession(agent, tokens);
        using var created = JsonDocument.Parse("""{"models":{"availableModels":[{"modelId":"tide-1","name":"Tide 1"}],"currentModelId":"tide-1"}}""");
        session.ReadModels(created.RootElement);

        await session.SendPromptAsync("hello", null, CancellationToken.None);
        var events = await UntilIdleAsync(session);

        session.HarnessType.ShouldBe("acp:harbor");
        var provider = (await session.GetProvidersAsync(CancellationToken.None)).Single();
        (provider.Id, provider.Name, provider.Models.Single().Name).ShouldBe(("harbor", "Harbor", "Tide 1"));
        tokens.Events.Single().ProviderId.ShouldBe("harbor");
        var said = string.Join('\n', events.Select(e => e.Payload?.GetRawText()));
        said.ShouldContain("\"harbor\"");
        said.ShouldNotContain("copilot", Case.Insensitive);
        (await Should.ThrowAsync<NotSupportedException>(() => session.AnswerQuestionAsync("q", [], CancellationToken.None))).Message.ShouldStartWith("Harbor ");
        agent.Die();
        (await session.CheckHealthAsync(CancellationToken.None)).Message.ShouldBe("The Harbor process is not running.");
    }

    [Fact]
    public async Task a_message_during_a_turn_is_busy_so_fleet_queues_it()
    {
        await using var agent = new FakeAcpAgent();
        var over = new TaskCompletionSource();
        agent.Handle = async (method, _) =>
        {
            if (method == "session/prompt")
                await over.Task;
            return new JsonObject { ["stopReason"] = "end_turn" };
        };
        await using var session = NewSession(agent);
        await session.SendPromptAsync("hello", null, CancellationToken.None);

        await Should.ThrowAsync<HarnessBusyException>(() => session.SendPromptAsync("and this", new PromptOptions { Delivery = PromptDelivery.Steer }, CancellationToken.None));

        over.SetResult();
        await UntilIdleAsync(session);
        agent.Received.Select(r => r.Method).ShouldBe(["session/prompt"]);
    }

    [Fact]
    public async Task a_steer_the_copilot_layer_delivers_isnt_sent_as_a_prompt_too()
    {
        await using var agent = new FakeAcpAgent();
        var over = new TaskCompletionSource();
        agent.Handle = async (method, _) =>
        {
            if (method == "session/prompt")
                await over.Task;
            return new JsonObject { ["stopReason"] = "end_turn" };
        };
        await using var session = new CopilotHarnessSession("copilot", "copilot-1", "fleet-1", "acp-1", "/work", agent, NullLogger.Instance);
        await session.SendPromptAsync("hello", null, CancellationToken.None);

        await session.SendPromptAsync("and this", new PromptOptions { Delivery = PromptDelivery.Steer }, CancellationToken.None);

        // Answered, so anything sent before it has arrived too.
        await session.AskOffTheRecordAsync("why?", CancellationToken.None);
        over.SetResult();
        await UntilIdleAsync(session);
        agent.Received.Select(r => r.Method).ShouldBe(["session/prompt", "_fleet/steer", "_fleet/ask"]);
    }

    [Fact]
    public async Task nothing_but_standard_acp_goes_to_the_agent()
    {
        await using var agent = new FakeAcpAgent();
        agent.Handle = (_, _) => Task.FromResult<JsonNode?>(new JsonObject { ["stopReason"] = "end_turn" });
        await using var session = NewSession(agent);
        IHarnessSession fleet = session;

        await session.LoadAsync(null, CancellationToken.None);
        await fleet.SendPromptAsync("hello", new PromptOptions { ModelId = "harbor/tide-1", Agent = "reviewer", ModelNotes = ["a note"], Skills = ["a-skill"] }, CancellationToken.None);
        await UntilIdleAsync(session);
        (await fleet.GetAgentsAsync(CancellationToken.None)).ShouldBeEmpty();
        (await fleet.GetCommandsAsync(CancellationToken.None)).ShouldBeEmpty();
        (await fleet.AskOffTheRecordAsync("why?", CancellationToken.None)).ShouldBeNull();
        (await fleet.StartOffTheRecordAsync(CancellationToken.None)).ShouldBeNull();
        (await fleet.ForkConversationAsync(CancellationToken.None)).ShouldBeNull();
        (await fleet.GetContextSplitAsync(CancellationToken.None)).ShouldBeNull();
        (await fleet.GetRunningWorkAsync(CancellationToken.None)).ShouldBeNull();
        await Should.ThrowAsync<NotSupportedException>(() => fleet.CompactAsync(new CompactOptions(), CancellationToken.None));
        await Should.ThrowAsync<NotSupportedException>(() => fleet.StopWorkAsync("w", CancellationToken.None));
        await fleet.AbortAsync(CancellationToken.None);
        // Answered, so the cancel before it has arrived too.
        await session.LoadAsync(null, CancellationToken.None);

        agent.Received.Select(r => r.Method).ShouldBe(["session/load", "session/set_model", "session/prompt", "session/cancel", "session/load"]);
        agent.Received.Where(r => r.Params.TryGetProperty("_meta", out var _)).ShouldBeEmpty();
    }

    [Fact]
    public void what_only_the_copilot_layer_has_is_what_fleet_reaches_through_the_interface()
    {
        // The base leaves IHarnessSession's defaults alone, so the layer must take their place itself: a default would
        // answer "can't fork" for Copilot without anything failing.
        var map = typeof(CopilotHarnessSession).GetInterfaceMap(typeof(IHarnessSession));

        map.TargetMethods.Where(m => m.DeclaringType == typeof(IHarnessSession)).ShouldBeEmpty();
    }
}
