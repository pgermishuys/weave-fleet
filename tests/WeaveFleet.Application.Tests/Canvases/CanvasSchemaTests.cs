using System.Text.Json.Nodes;
using WeaveFleet.Application.Canvases;

namespace WeaveFleet.Application.Tests.Canvases;

public sealed class CanvasSchemaTests
{
    private static readonly JsonNode Schema = JsonNode.Parse("""
        {"type":"object","additionalProperties":false,"required":["title","steps"],
         "properties":{"title":{"type":"string","minLength":1,"maxLength":5},
                       "kind":{"enum":["a","b"]},
                       "steps":{"type":"array","maxItems":2,"items":{"type":"object","required":["done"],
                           "properties":{"done":{"type":"boolean","default":false},"n":{"type":"integer","minimum":1}}}}}}
        """)!;

    private static string? Check(string json) => CanvasSchema.Validate(Schema, JsonNode.Parse(json));

    [Fact]
    public void A_fitting_value_passes() => Check("""{"title":"abc","steps":[{"done":true,"n":2}]}""").ShouldBeNull();

    [Theory]
    [InlineData("""{"steps":[]}""", "needs \"title\"")]
    [InlineData("""{"title":"","steps":[]}""", "/title needs at least 1 characters")]
    [InlineData("""{"title":"toolong","steps":[]}""", "/title takes at most 5")]
    [InlineData("""{"title":"a","steps":[],"extra":1}""", "has no \"extra\"")]
    [InlineData("""{"title":"a","kind":"c","steps":[]}""", "/kind must be one of")]
    [InlineData("""{"title":"a","steps":[{},{},{}]}""", "/steps takes at most 2 items")]
    [InlineData("""{"title":"a","steps":[{}]}""", "/steps/0 needs \"done\"")]
    [InlineData("""{"title":"a","steps":[{"done":"yes"}]}""", "/steps/0/done must be a boolean")]
    [InlineData("""{"title":"a","steps":[{"done":true,"n":0}]}""", "/steps/0/n must be at least 1")]
    [InlineData("""{"title":"a","steps":[{"done":true,"n":1.5}]}""", "/steps/0/n must be an integer")]
    [InlineData("""{"title":7,"steps":[]}""", "/title must be a string")]
    public void A_value_that_breaks_the_schema_says_where(string json, string expected)
        => Check(json).ShouldNotBeNull().ShouldContain(expected);

    [Fact]
    public void Defaults_fill_what_is_missing_deeply_without_touching_the_original()
    {
        var original = JsonNode.Parse("""{"title":"a","steps":[{"n":1},{"done":true}]}""")!;

        var filled = CanvasSchema.WithDefaults(Schema, original)!;

        filled["steps"]!.AsArray().Select(s => s!["done"]!.GetValue<bool>()).ShouldBe([false, true]);
        original["steps"]![0]!.AsObject().ContainsKey("done").ShouldBeFalse();
    }
}
