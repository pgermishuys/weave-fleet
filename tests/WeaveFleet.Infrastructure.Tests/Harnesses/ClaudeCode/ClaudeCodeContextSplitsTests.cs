using System.Text.Json;
using WeaveFleet.Infrastructure.Harnesses.ClaudeCode;

namespace WeaveFleet.Infrastructure.Tests.Harnesses.ClaudeCode;

/// <summary>Claude Code's <c>get_context_usage</c> answer (the shape Claude Code 2.1.330 gives), as Fleet's split.</summary>
public sealed class ClaudeCodeContextSplitsTests
{
    private const string Answer = """
        {"totalTokens":17930,"categories":[
          {"id":"system_prompt","name":"System prompt","tokens":2941,"kind":"used"},
          {"id":"system_tools","name":"System tools","tokens":8850,"kind":"used"},
          {"id":"system_tools_deferred","name":"System tools (deferred)","tokens":13128,"isDeferred":true,"kind":"deferred"},
          {"id":"skills","name":"Skills","tokens":2464,"kind":"used"},
          {"id":"memory_files","name":"Memory files","tokens":0,"kind":"used"},
          {"id":"messages","name":"Messages","tokens":3675,"kind":"used"},
          {"id":"autocompact_buffer","name":"Autocompact buffer","tokens":33000,"kind":"buffer"},
          {"id":"free_space","name":"Free space","tokens":949070,"kind":"free"}
        ]}
        """;

    [Fact]
    public void What_fills_the_window_is_named_setup_rows_and_the_messages_are_one_lump()
    {
        var split = ClaudeCodeContextSplits.From(JsonDocument.Parse(Answer).RootElement).ShouldNotBeNull();

        split.Messages.ShouldBe(3_675);
        split.Setup.Select(r => (r.Name, r.Tokens)).ShouldBe([("System prompt", 2_941), ("System tools", 8_850), ("Skills", 2_464)]);
        split.Parts.ShouldBeEmpty();
        split.Remainder.ShouldBe("setup");
    }

    [Fact]
    public void An_answer_without_messages_has_an_empty_lump()
    {
        var split = ClaudeCodeContextSplits.From(JsonDocument.Parse("""{"categories":[{"id":"system_prompt","name":"System prompt","tokens":10,"kind":"used"}]}""").RootElement)
            .ShouldNotBeNull();

        split.Messages.ShouldBe(0);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"categories":"x"}""")]
    [InlineData("[]")]
    public void An_answer_with_no_categories_is_no_split(string body)
    {
        ClaudeCodeContextSplits.From(JsonDocument.Parse(body).RootElement).ShouldBeNull();
    }
}
