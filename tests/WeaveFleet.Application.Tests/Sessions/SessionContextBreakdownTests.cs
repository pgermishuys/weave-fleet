using System.Text.Json;
using Shouldly;
using WeaveFleet.Application.Sessions;
using WeaveFleet.Domain.Harnesses;

namespace WeaveFleet.Application.Tests.Sessions;

/// <summary>The context breakdown always adds up to the harness's own total, and says what it can't see as setup.</summary>
public sealed class SessionContextBreakdownTests
{
    private static HarnessMessage Message(string role, params MessagePart[] parts) =>
        new() { Id = Guid.NewGuid().ToString("N"), Role = role, Parts = parts, Timestamp = DateTimeOffset.UnixEpoch };

    private static ToolUsePart Tool(string name, string output) =>
        new("call", name, JsonDocument.Parse("""{"path":"src/a.ts"}""").RootElement, ToolUseState.Completed)
        { Output = JsonDocument.Parse(JsonSerializer.Serialize(output)).RootElement };

    private static int Tokens(ContextBreakdown breakdown, string key) => breakdown.Parts.Single(p => p.Key == key).Tokens;

    [Fact]
    public void Parts_add_up_to_the_harness_total_and_setup_is_the_rest()
    {
        var messages = new[]
        {
            Message("user", new TextPart(new string('a', 400))),
            Message("assistant", new TextPart(new string('b', 800)), Tool("read", new string('c', 1600))),
        };

        var breakdown = SessionContextBreakdownEstimator.Estimate("s1", 5_000, 200_000, 160_000, messages);

        breakdown.Parts.Sum(p => p.Tokens).ShouldBe(5_000);
        Tokens(breakdown, "user").ShouldBe(100);
        Tokens(breakdown, "agent").ShouldBe(200);
        Tokens(breakdown, "tools").ShouldBeGreaterThan(400);
        Tokens(breakdown, "setup").ShouldBeGreaterThan(0);
        breakdown.Free.ShouldBe(195_000);
        breakdown.Parts.ShouldAllBe(p => p.Estimated);
    }

    [Fact]
    public void A_transcript_bigger_than_the_total_is_scaled_down_and_setup_is_nothing()
    {
        var messages = new[] { Message("user", new TextPart(new string('a', 4_000))), Message("assistant", new TextPart(new string('b', 4_000))) };

        var breakdown = SessionContextBreakdownEstimator.Estimate("s1", 1_000, 10_000, null, messages);

        breakdown.Parts.Sum(p => p.Tokens).ShouldBe(1_000);
        Tokens(breakdown, "setup").ShouldBe(0);
        Tokens(breakdown, "user").ShouldBe(500);
    }

    [Fact]
    public void Only_what_follows_the_last_compaction_counts_beside_its_summary()
    {
        var messages = new[]
        {
            Message("user", new TextPart(new string('x', 40_000))),
            Message("assistant", new CompactionPart(Summary: new string('s', 800))),
            Message("user", new TextPart(new string('a', 400))),
        };

        var breakdown = SessionContextBreakdownEstimator.Estimate("s1", 2_000, null, null, messages);

        Tokens(breakdown, "summary").ShouldBe(200);
        Tokens(breakdown, "user").ShouldBe(100);
        Tokens(breakdown, "setup").ShouldBe(1_700);
        breakdown.Free.ShouldBeNull();
    }

    [Fact]
    public void An_empty_session_is_all_setup()
    {
        var breakdown = SessionContextBreakdownEstimator.Estimate("s1", 3_000, 100_000, null, []);

        Tokens(breakdown, "setup").ShouldBe(3_000);
        breakdown.Parts.Sum(p => p.Tokens).ShouldBe(3_000);
    }

    private static ContextBreakdownPart Part(ContextBreakdown breakdown, string key) => breakdown.Parts.Single(p => p.Key == key);

    [Fact]
    public void A_split_the_harness_gave_is_used_as_given_and_not_marked_estimated()
    {
        var split = new ContextSplit
        {
            Parts = new Dictionary<string, int> { ["user"] = 900, ["agent"] = 2_200, ["tools"] = 7_800, ["summary"] = 0 },
            Setup = [new ContextSetupRow("System prompt and tools", 2_000), new ContextSetupRow("Skills", 400)],
            Remainder = "agent",
        };

        var breakdown = SessionContextBreakdownEstimator.Estimate("s1", 13_500, 200_000, null, [], split);

        breakdown.Parts.ShouldAllBe(p => !p.Estimated);
        Tokens(breakdown, "user").ShouldBe(900);
        Tokens(breakdown, "tools").ShouldBe(7_800);
        // The last reply isn't in V2's buckets yet: the 200 tokens the parts leave are the agent's.
        Tokens(breakdown, "agent").ShouldBe(2_400);
        Tokens(breakdown, "setup").ShouldBe(2_400);
        Part(breakdown, "setup").Rows!.Select(r => (r.Name, r.Tokens)).ShouldBe([("System prompt and tools", 2_000), ("Skills", 400)]);
        breakdown.Parts.Sum(p => p.Tokens).ShouldBe(13_500);
    }

    [Fact]
    public void A_messages_lump_is_divided_by_the_transcript_and_marked_estimated_while_setup_stays_exact()
    {
        var messages = new[]
        {
            Message("user", new TextPart(new string('a', 400))),
            Message("assistant", new TextPart(new string('b', 400)), Tool("read", new string('c', 1200))),
        };
        var split = new ContextSplit
        {
            Messages = 1_000,
            Setup = [new ContextSetupRow("System prompt", 2_000), new ContextSetupRow("MCP tools", 1_000)],
        };

        var breakdown = SessionContextBreakdownEstimator.Estimate("s1", 4_000, null, null, messages, split);

        Part(breakdown, "setup").Estimated.ShouldBeFalse();
        Part(breakdown, "setup").Rows!.Count.ShouldBe(2);
        foreach (var key in new[] { "user", "agent", "tools", "summary" })
            Part(breakdown, key).Estimated.ShouldBeTrue();
        // About a fifth of the characters are the user's, a fifth the agent's text, the rest the tool's (and its call).
        Tokens(breakdown, "user").ShouldBeInRange(195, 205);
        Tokens(breakdown, "agent").ShouldBeInRange(195, 205);
        Tokens(breakdown, "tools").ShouldBeInRange(588, 612);
        breakdown.Parts.Sum(p => p.Tokens).ShouldBe(4_000);
    }

    [Fact]
    public void What_the_setup_rows_leave_of_the_setup_is_named_everything_else()
    {
        var split = new ContextSplit { Messages = 100, Setup = [new ContextSetupRow("System prompt", 1_000)] };

        var breakdown = SessionContextBreakdownEstimator.Estimate("s1", 1_500, null, null, [], split);

        Tokens(breakdown, "setup").ShouldBe(1_400);
        Part(breakdown, "setup").Rows!.Select(r => r.Name).ShouldBe(["System prompt", "Everything else"]);
        Part(breakdown, "setup").Rows!.Sum(r => r.Tokens).ShouldBe(1_400);
    }

    [Fact]
    public void A_split_bigger_than_the_context_is_scaled_down_to_fit()
    {
        var split = new ContextSplit
        {
            Parts = new Dictionary<string, int> { ["tools"] = 3_000 },
            Setup = [new ContextSetupRow("System prompt", 1_000)],
        };

        var breakdown = SessionContextBreakdownEstimator.Estimate("s1", 2_000, null, null, [], split);

        breakdown.Parts.Sum(p => p.Tokens).ShouldBe(2_000);
        Tokens(breakdown, "tools").ShouldBe(1_500);
        Tokens(breakdown, "setup").ShouldBe(500);
    }

    [Fact]
    public void A_part_without_rows_serialises_without_them()
    {
        var breakdown = SessionContextBreakdownEstimator.Estimate("s1", 100, null, null, []);

        Part(breakdown, "setup").Rows.ShouldBeNull();
    }
}
