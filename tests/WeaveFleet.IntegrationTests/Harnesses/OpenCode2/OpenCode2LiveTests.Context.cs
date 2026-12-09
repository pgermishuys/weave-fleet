extern alias FakeLlm;

using FakeLlm::FakeLlmServer;
using Microsoft.Extensions.DependencyInjection;
using WeaveFleet.Application.Sessions;
using WeaveFleet.Infrastructure.Users;
using WeaveFleet.Domain.Entities;
using WeaveFleet.Domain.Repositories;

namespace WeaveFleet.IntegrationTests.Harnesses.OpenCode2;

/// <summary>
/// How full the context is on a real V2: a step's tokens reach Fleet's record with the model's window from V2's model
/// list, and Compact now has V2 compact the session. This fails if a future V2 renames its step usage, its model
/// limits, its compact route or its compaction events.
/// </summary>
public sealed partial class OpenCode2LiveTests
{
    [OpenCode2Fact]
    public async Task A_step_fills_the_context_and_compact_now_empties_it()
    {
        const string ask = "Where is the login page? (context)";
        fleet.Answer(request => LlmRequest.Starts(request, ask)
            ? new ScriptedLlmResponse { Text = "In client/src/pages/login.vue.", InputTokens = 40_000, OutputTokens = 20 }
            // V2 keeps a summary only when it fills in V2's template, headings and all.
            : IsCompactionRequest(request) && request.Contains("(context)", StringComparison.Ordinal)
                ? new ScriptedLlmResponse { Text = "## Objective\n- Find the login page.\n\n## Next Move\n1. (none)" }
                : null);

        using var cts = new CancellationTokenSource(Timeout);
        var id = await fleet.CreateSessionAsync(fleet.NewFolder("context"), "Context", cts.Token);
        var events = fleet.Watch(cts.Token, id);
        await PromptAsync(id, ask, options: null, cts.Token);

        // The step's tokens, and then the window V2's model list gives the model.
        var filled = (SessionContext)await WaitForAsync(events, async () =>
            await ContextOf(id) is { Used: > 0, Limit: not null, Turns.Count: 1 } context ? context : null, cts.Token);
        filled.Used.ShouldBe(40_020);
        filled.Limit.ShouldBe(300_000);
        filled.ModelId.ShouldBe("fake-model");

        // Compact now: V2 takes it into the session's inbox and says when it's done.
        (await fleet.WithOrchestratorAsync(o => o.CompactAsync(id, cts.Token))).IsSuccess.ShouldBeTrue();
        var compacted = (SessionContext)await WaitForAsync(events, async () =>
            await ContextOf(id) is { } context && (context.CompactedAt is not null || context.CompactionError is not null) ? context : null, cts.Token);
        compacted.CompactionError.ShouldBeNull();
        compacted.CompactedAt.ShouldNotBeNull();
        compacted.Used.ShouldBeNull();
        compacted.Compacting.ShouldBeFalse();
    }

    [OpenCode2Fact]
    public async Task What_fills_the_context_comes_from_V2_itself_and_adds_up_to_the_total()
    {
        const string ask = "Where is the logout page? (context breakdown)";
        fleet.Answer(request => LlmRequest.Starts(request, ask)
            ? new ScriptedLlmResponse { Text = "In client/src/pages/logout.vue.", InputTokens = 40_000, OutputTokens = 20 }
            : null);

        using var cts = new CancellationTokenSource(Timeout);
        var id = await fleet.CreateSessionAsync(fleet.NewFolder("context-breakdown"), "Context breakdown", cts.Token);
        var events = fleet.Watch(cts.Token, id);
        await PromptAsync(id, ask, options: null, cts.Token);
        await WaitForAsync(events, async () => await ContextOf(id) is { Used: > 0 } context ? context : null, cts.Token);

        // V2 2.5.0's experimental context/usage and context/raw: named setup, and the chat split by who wrote it.
        var harness = await fleet.HarnessSessionAsync(id, cts.Token);
        var split = (await harness.GetContextSplitAsync(cts.Token)).ShouldNotBeNull();
        split.Setup.ShouldNotBeEmpty();
        split.Setup.ShouldContain(row => row.Name == "System prompt and tools" && row.Tokens > 0);
        split.Parts.GetValueOrDefault("user").ShouldBeGreaterThan(0);

        // What the popover gets: no part is Fleet's estimate, and they add up to the total V2's step reported.
        using var user = BackgroundUserContext.BeginScope(OpenCode2LiveFleet.Owner);
        using var scope = fleet.Services.CreateScope();
        var breakdown = (await scope.ServiceProvider.GetRequiredService<SessionContextBreakdownReader>().GetAsync(id, cts.Token)).ShouldNotBeNull();
        breakdown.Used.ShouldBe(40_020);
        breakdown.Parts.Sum(part => part.Tokens).ShouldBe(40_020);
        breakdown.Parts.ShouldAllBe(part => !part.Estimated);
        // The reply of the step isn't in V2's buckets until the next prompt: the tokens they leave are the agent's.
        breakdown.Parts.Single(part => part.Key == "agent").Tokens.ShouldBeGreaterThan(0);
        breakdown.Parts.Single(part => part.Key == "setup").Rows.ShouldNotBeNull().ShouldNotBeEmpty();
    }

    /// <summary>V2 asks for a compaction's summary with its template.</summary>
    private static bool IsCompactionRequest(string request)
        => request.Contains("You MUST use this format for your response", StringComparison.Ordinal);

    private async Task<SessionContext?> ContextOf(string sessionId)
    {
        using var scope = fleet.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ISessionContextRepository>().GetForOwnerAsync(sessionId, OpenCode2LiveFleet.Owner, CancellationToken.None);
    }
}
