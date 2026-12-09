using System.Text.Json;
using WeaveFleet.Infrastructure.Harnesses.OpenCode2;

namespace WeaveFleet.Infrastructure.Tests.Harnesses.OpenCode2;

/// <summary>OpenCode 2's <c>context/usage</c> buckets, as Fleet's parts and named setup rows.</summary>
public sealed class OpenCode2ContextSplitsTests
{
    private const string Usage = """
        {"data":{"sessionID":"ses_1","estimatedTotal":9000,"buckets":[
          {"id":"files","tokens":4000,"count":2,"items":[]},
          {"id":"baseline","tokens":2000,"count":2,"items":[]},
          {"id":"chat","tokens":1500,"count":3,"items":[]},
          {"id":"shell","tokens":600,"count":1,"items":[]},
          {"id":"mcp","tokens":500,"count":1,"items":[]},
          {"id":"reasoning","tokens":300,"count":1,"items":[]},
          {"id":"compaction","tokens":100,"count":1,"items":[]}
        ]}}
        """;

    private const string Raw = """
        {"data":{"parts":[
          {"category":"chat","role":"user","tokens":400},
          {"category":"chat","role":"assistant","tokens":1100},
          {"category":"files","role":"tool","tokens":4000}
        ]}}
        """;

    private static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();

    [Fact]
    public void Buckets_become_the_parts_and_what_isnt_conversation_becomes_named_setup_rows()
    {
        var split = OpenCode2ContextSplits.From(Json(Usage), Json(Raw)).ShouldNotBeNull();

        split.Parts["tools"].ShouldBe(4_600);
        split.Parts["user"].ShouldBe(400);
        split.Parts["agent"].ShouldBe(1_100 + 300);
        split.Parts["summary"].ShouldBe(100);
        split.Setup.Select(r => (r.Name, r.Tokens)).ShouldBe([("System prompt and tools", 2_000), ("MCP servers", 500)]);
        split.Remainder.ShouldBe("agent");
    }

    [Fact]
    public void Items_that_name_their_message_part_are_kept_with_their_exact_size()
    {
        const string usage = """
            {"data":{"buckets":[
              {"id":"files","tokens":4000,"count":2,"items":[
                {"label":"read src/a.ts","tokens":3000,"ref":{"kind":"part","messageID":"msg_1","partID":"prt_1","toolName":"read"}},
                {"label":"no ref","tokens":500},
                {"label":"empty","tokens":0,"ref":{"messageID":"msg_2","partID":"prt_2"}}]},
              {"id":"baseline","tokens":2000,"count":1,"items":[{"label":"x","tokens":900,"ref":{"messageID":"msg_9","partID":"prt_9"}}]}
            ]}}
            """;

        var split = OpenCode2ContextSplits.From(Json(usage), null).ShouldNotBeNull();

        split.Items.ShouldBe([new Domain.Harnesses.ContextSplitItem("msg_1", "prt_1", 3_000)]);
    }

    [Fact]
    public void Without_the_raw_parts_a_chat_cant_be_told_apart_so_the_split_is_left_to_the_estimate()
    {
        OpenCode2ContextSplits.From(Json(Usage), null).ShouldBeNull();
    }

    [Fact]
    public void A_session_without_chat_needs_no_raw_parts()
    {
        var split = OpenCode2ContextSplits.From(Json("""{"data":{"buckets":[{"id":"baseline","tokens":267,"count":1,"items":[]}]}}"""), null).ShouldNotBeNull();

        split.Setup.Single().Tokens.ShouldBe(267);
        split.Parts.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("""{"_tag":"SomethingElse"}""")]
    [InlineData("""{"data":{"buckets":"no"}}""")]
    [InlineData("[]")]
    public void An_answer_that_isnt_a_usage_is_no_split(string body)
    {
        OpenCode2ContextSplits.From(Json(body), null).ShouldBeNull();
    }
}
