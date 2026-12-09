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
}
