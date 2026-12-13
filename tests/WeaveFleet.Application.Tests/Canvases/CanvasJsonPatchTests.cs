using System.Text.Json.Nodes;
using WeaveFleet.Application.Canvases;

namespace WeaveFleet.Application.Tests.Canvases;

public sealed class CanvasJsonPatchTests
{
    private static JsonNode State() => JsonNode.Parse("""{"title":"T","steps":[{"text":"a","done":false},{"text":"b","done":false}]}""")!;

    private static CanvasResult<JsonNode> Run(string patch, JsonNode? state = null)
        => CanvasJsonPatch.Apply(state ?? State(), JsonNode.Parse(patch)!.AsArray());

    [Fact]
    public void Replace_changes_a_value_and_leaves_the_original_alone()
    {
        var original = State();

        var result = CanvasJsonPatch.Apply(original, JsonNode.Parse("""[{"op":"replace","path":"/steps/1/done","value":true}]""")!.AsArray());

        result.IsSuccess.ShouldBeTrue(result.Error?.Message);
        result.Value!["steps"]![1]!["done"]!.GetValue<bool>().ShouldBeTrue();
        original["steps"]![1]!["done"]!.GetValue<bool>().ShouldBeFalse();
    }

    [Fact]
    public void Add_inserts_into_a_list_and_appends_with_a_dash()
    {
        var result = Run("""[{"op":"add","path":"/steps/0","value":{"text":"first","done":false}},{"op":"add","path":"/steps/-","value":{"text":"last","done":false}}]""");

        result.IsSuccess.ShouldBeTrue(result.Error?.Message);
        result.Value!["steps"]!.AsArray().Select(s => s!["text"]!.GetValue<string>()).ShouldBe(["first", "a", "b", "last"]);
    }

    [Fact]
    public void Remove_move_copy_and_test_work()
    {
        var result = Run("""
            [{"op":"test","path":"/steps/0/text","value":"a"},
             {"op":"move","from":"/steps/0","path":"/steps/1"},
             {"op":"copy","from":"/title","path":"/copy"},
             {"op":"remove","path":"/title"}]
            """);

        result.IsSuccess.ShouldBeTrue(result.Error?.Message);
        result.Value!["steps"]!.AsArray().Select(s => s!["text"]!.GetValue<string>()).ShouldBe(["b", "a"]);
        result.Value!["copy"]!.GetValue<string>().ShouldBe("T");
        result.Value!.AsObject().ContainsKey("title").ShouldBeFalse();
    }

    [Fact]
    public void A_pointer_unescapes_slash_and_tilde()
    {
        var result = Run("""[{"op":"add","path":"/a~1b~0c","value":1}]""");

        result.Value!.AsObject().ContainsKey("a/b~c").ShouldBeTrue();
    }

    [Theory]
    [InlineData("""[{"op":"test","path":"/title","value":"other"}]""", "the value there is \"T\"")]
    [InlineData("""[{"op":"replace","path":"/steps/5/done","value":true}]""", "there's no item 5")]
    [InlineData("""[{"op":"replace","path":"/nothing","value":1}]""", "to replace")]
    [InlineData("""[{"op":"remove","path":"/steps/x"}]""", "isn't an array index")]
    [InlineData("""[{"op":"nope","path":"/title"}]""", "isn't an operation")]
    [InlineData("""[{"op":"add","path":"title","value":1}]""", "starts with /")]
    [InlineData("""[{"op":"add","path":"/title"}]""", "needs a \"value\"")]
    [InlineData("""[{"op":"move","from":"/steps","path":"/steps/0/x"}]""", "into itself")]
    [InlineData("[]", "1-200 operations")]
    public void A_bad_operation_fails_and_says_which(string patch, string expected)
    {
        var result = Run(patch);

        result.IsSuccess.ShouldBeFalse();
        result.Error!.Message.ShouldContain(expected);
    }

    [Fact]
    public void A_failing_operation_in_the_middle_applies_nothing()
    {
        var original = State();

        var result = CanvasJsonPatch.Apply(original, JsonNode.Parse("""[{"op":"replace","path":"/title","value":"changed"},{"op":"remove","path":"/missing"}]""")!.AsArray());

        result.IsSuccess.ShouldBeFalse();
        result.Error!.Message.ShouldStartWith("Operation 1");
        original["title"]!.GetValue<string>().ShouldBe("T");
    }
}
