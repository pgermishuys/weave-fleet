using WeaveFleet.Application.Canvases;
using Xunit;
using Shouldly;

namespace WeaveFleet.Application.Tests.Canvases;

public class CanvasKindRegistryTests
{
    [Theory]
    [InlineData("browser")]
    [InlineData("page")]
    public void EachShippedKindIsRegistered(string kind)
    {
        CanvasKindRegistry.Default.IsKnown(kind).ShouldBeTrue();
        CanvasKindRegistry.Default.Find(kind)!.Kind.ShouldBe(kind);
    }

    [Fact]
    public void UnknownKindIsRefusedWithTheUsualMessage()
    {
        CanvasKindRegistry.Default.Find("diagram").ShouldBeNull();
        CanvasKindRegistry.Default.UnknownKindMessage("diagram").ShouldBe("Unknown canvas kind \"diagram\". Use browser or page.");
        CanvasOps.Open("diagram", null).Error!.Message.ShouldBe("Unknown canvas kind \"diagram\". Use browser or page.");
    }
}
