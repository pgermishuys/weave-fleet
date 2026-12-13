using System.Text.Json.Nodes;
using WeaveFleet.Application.Canvases;
using WeaveFleet.Domain.Entities;

namespace WeaveFleet.E2E.Infrastructure;

/// <summary>
/// A canvas kind whose one action asks the user first, so a test can see the ask in the real app: no kind Fleet ships has
/// an action that asks yet. It has no tab; a test stores a canvas of it and the scripted agent acts on that.
/// </summary>
internal sealed class E2EAskingKind : ICanvasKind
{
    public const string Id = "e2e-asking";

    /// <summary>The actions that ran, in order.</summary>
    public static List<string> Ran { get; } = [];

    public string Kind => Id;
    public string AllowedOp => "none";
    public bool AnnouncesSessionPages => false;
    public string EmptyState() => "{}";
    public CanvasOp OpFromState(JsonNode? state) => throw new NotSupportedException();
    public IReadOnlyList<CanvasOp> Replace(string stateJson, CanvasChange target) => throw new NotSupportedException();
    public CanvasResult<CanvasChange> Apply(string stateJson, IReadOnlyList<CanvasOp> ops) => throw new NotSupportedException();
    public string RenderBody(Canvas canvas) => "";
    public string? AppId(Canvas canvas) => null;
    public int? PreviewPort(Canvas canvas) => null;
    public string? FleetPagePath(Canvas canvas) => null;

    public IReadOnlyList<CanvasAction> Actions { get; } = [new("deploy", "Deploy to staging", "Deploys the current build to the staging site.", "play", Asks: true)];

    public Task<IReadOnlyList<CanvasAction>> AvailableAsync(Canvas canvas, string sessionId, CanvasActionContext context) => Task.FromResult(Actions);

    public Task<CanvasResult<CanvasActionOutcome>> ActAsync(
        Canvas canvas, string sessionId, CanvasAction action, JsonNode? input, CanvasActor actor, CanvasActionContext context)
    {
        Ran.Add(action.Name);
        return Task.FromResult(CanvasResult.Ok(new CanvasActionOutcome("Deployed build 41 to staging.")));
    }
}
