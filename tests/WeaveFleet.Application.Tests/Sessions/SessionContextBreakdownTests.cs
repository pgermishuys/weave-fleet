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

    private static ToolUsePart Call(string name, string argsJson, int outputCharacters, string callId, string? partId = null) =>
        new(callId, name, JsonDocument.Parse(argsJson).RootElement, ToolUseState.Completed)
        {
            PartId = partId,
            Output = JsonDocument.Parse(JsonSerializer.Serialize(new string('o', outputCharacters))).RootElement,
        };

    private static HarnessMessage MessageWithId(string id, params MessagePart[] parts) =>
        new() { Id = id, Role = "assistant", Parts = parts, Timestamp = DateTimeOffset.UnixEpoch };

    [Fact]
    public void The_biggest_items_are_ranked_and_a_call_that_came_back_is_one_item_with_a_count()
    {
        var messages = new[]
        {
            MessageWithId("m1", Call("Read", """{"path":"src/orders/ledger.ts"}""", 8_000, "c1")),
            MessageWithId("m2", Call("bash", """{"command":"bun test orders"}""", 2_000, "c2"), Call("grep", """{"pattern":"TODO"}""", 400, "c3")),
            MessageWithId("m3", Call("read", """{"path":"src/orders/ledger.ts"}""", 4_000, "c4")),
        };

        var breakdown = SessionContextBreakdownEstimator.Estimate("s1", 100_000, 200_000, null, messages);

        var items = breakdown.Items.ShouldNotBeNull();
        items.Select(i => i.Label).ShouldBe(["read src/orders/ledger.ts", "bash bun test orders", "grep TODO"]);
        items[0].Count.ShouldBe(2);
        items[0].Tokens.ShouldBeGreaterThan(items[1].Tokens);
        items[0].MessageId.ShouldBe("m1");
        items[0].ToolCallId.ShouldBe("c1");
        items.ShouldAllBe(i => i.Estimated);
        items.Sum(i => i.Tokens).ShouldBeLessThanOrEqualTo(Tokens(breakdown, "tools"));
    }

    [Fact]
    public void Only_five_items_are_listed_and_only_what_follows_the_last_compaction()
    {
        var messages = new List<HarnessMessage> { MessageWithId("old", Call("read", """{"path":"old.ts"}""", 90_000, "x")), MessageWithId("c", new CompactionPart(Summary: "s")) };
        for (var i = 0; i < 7; i++)
            messages.Add(MessageWithId($"m{i}", Call("read", $$"""{"path":"f{{i}}.ts"}""", 1_000 + i * 100, $"c{i}")));

        var breakdown = SessionContextBreakdownEstimator.Estimate("s1", 50_000, null, null, messages);

        breakdown.Items!.Count.ShouldBe(5);
        breakdown.Items.ShouldNotContain(i => i.Label.Contains("old.ts"));
        breakdown.Items[0].Label.ShouldBe("read f6.ts");
    }

    [Fact]
    public void An_item_the_harness_measured_is_exact_and_one_it_didnt_stays_about()
    {
        var messages = new[]
        {
            MessageWithId("m1", Call("read", """{"path":"a.ts"}""", 4_000, "c1", "prt_1"), Call("read", """{"path":"b.ts"}""", 4_000, "c2", "prt_2")),
        };
        var split = new ContextSplit
        {
            Parts = new Dictionary<string, int> { ["tools"] = 2_500 },
            Items = [new ContextSplitItem("m1", "prt_1", 1_800)],
        };

        var breakdown = SessionContextBreakdownEstimator.Estimate("s1", 5_000, null, null, messages, split);

        var exact = breakdown.Items.ShouldNotBeNull().Single(i => i.Label == "read a.ts");
        exact.Tokens.ShouldBe(1_800);
        exact.Estimated.ShouldBeFalse();
        breakdown.Items!.Single(i => i.Label == "read b.ts").Estimated.ShouldBeTrue();
    }

    [Fact]
    public void An_item_whose_ref_names_the_tool_call_id_is_exact_too()
    {
        // OpenCode 2.5.0's ref.partID is the call's id (call_…), not the part's own id (prt_…).
        var messages = new[] { MessageWithId("m1", Call("shell", """{"command":"seq 1 6000"}""", 9_000, "call_1", "prt_1")) };
        var split = new ContextSplit
        {
            Parts = new Dictionary<string, int> { ["tools"] = 2_300 },
            Items = [new ContextSplitItem("m1", "call_1", 2_300)],
        };

        var item = SessionContextBreakdownEstimator.Estimate("s1", 5_000, null, null, messages, split).Items.ShouldNotBeNull().Single();

        item.Tokens.ShouldBe(2_300);
        item.Estimated.ShouldBeFalse();
    }

    [Fact]
    public void A_session_without_tool_calls_has_no_items()
    {
        SessionContextBreakdownEstimator.Estimate("s1", 100, null, null, [Message("user", new TextPart("hi"))]).Items.ShouldBeEmpty();
    }

    [Fact]
    public void The_cache_answers_while_the_version_is_the_same_and_forgets_it_when_it_moves()
    {
        var cache = new SessionContextBreakdownCache();
        var breakdown = SessionContextBreakdownEstimator.Estimate("s1", 100, null, null, []);

        cache.Set("s1", "v1", breakdown);

        cache.TryGet("s1", "v1").ShouldBeSameAs(breakdown);
        cache.TryGet("s1", "v2").ShouldBeNull();
        cache.TryGet("other", "v1").ShouldBeNull();
    }
}
