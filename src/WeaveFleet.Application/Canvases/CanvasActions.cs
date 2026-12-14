using System.Text.Json.Nodes;
using WeaveFleet.Application.Browser;
using WeaveFleet.Domain.Entities;

namespace WeaveFleet.Application.Canvases;

/// <summary>When an action applies, against the app a canvas shows.</summary>
public static class CanvasActionWhen
{
    public const string Always = "always";

    /// <summary>The app is starting or running.</summary>
    public const string Live = "live";

    /// <summary>The app isn't running (stopped, exited).</summary>
    public const string NotLive = "notLive";
}

/// <summary>
/// One thing a kind lets a person or an agent do to a canvas besides changing its state. The app strip draws these as its
/// buttons; <c>fleet_canvas_act</c> calls them by <see cref="Name"/>. <see cref="Toggle"/> marks one that only shows or hides
/// something in the strip itself. <see cref="Asks"/> makes Fleet ask the user before an agent's call runs; the user's own click never asks.
/// </summary>
public sealed record CanvasAction(
    string Name,
    string Title,
    string Description,
    string Icon,
    string When = CanvasActionWhen.Always,
    bool Toggle = false,
    bool Asks = false,
    JsonObject? InputSchema = null);

/// <summary>What the actions of a kind can use.</summary>
public sealed record CanvasActionContext(AppRunService Apps);

/// <summary>A canvas and the action of it that applies now.</summary>
public sealed record FoundCanvasAction(Canvas Canvas, CanvasAction Action);

/// <summary>What an action did: a line (or the lines) for the agent, and the app it changed, if any.</summary>
public sealed record CanvasActionOutcome(string Summary, AppRunSnapshot? App = null);

/// <summary>
/// The one path to a canvas's actions, for the app strip (the user) and <c>fleet_canvas_act</c> (the agent): finds the kind's
/// action, refuses one that doesn't apply now, and runs it.
/// </summary>
public sealed class CanvasActionService(ICanvasService canvases, CanvasKindRegistry registry, AppRunService apps)
{
    private CanvasActionContext Context => new(apps);

    /// <summary>The actions of every kind that has some, for a client that draws them.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<CanvasAction>> Declared()
        => registry.All.Where(kind => kind.Actions.Count > 0).ToDictionary(kind => kind.Kind, kind => kind.Actions, StringComparer.Ordinal);

    public async Task<IReadOnlyList<CanvasAction>> AvailableAsync(string sessionId, Canvas canvas)
        => registry.Find(canvas.Kind) is { } kind ? await kind.AvailableAsync(canvas, sessionId, Context) : [];

    /// <summary>Finds the action to run; a failure says what's available so the agent can pick again.</summary>
    public async Task<CanvasResult<FoundCanvasAction>> FindAsync(string sessionId, string canvasId, string? name)
    {
        if (await canvases.GetAsync(sessionId, canvasId) is not { } canvas)
            return CanvasResult.Fail<FoundCanvasAction>(CanvasErrorKind.NotFound, $"No canvas {canvasId}. Call fleet_canvas_list to see the open canvases.");

        if (registry.Find(canvas.Kind) is null && ModCanvasOwner.ModOf(canvas.Kind) is { } mod)
            return CanvasResult.Fail<FoundCanvasAction>(CanvasErrorKind.Invalid, $"{CanvasText.CanvasName(canvas)} belongs to the {mod} mod, which is off. Its state is kept; the user can turn the mod on in Settings → Mods.");

        var available = await AvailableAsync(sessionId, canvas);
        if (string.IsNullOrWhiteSpace(name) || available.FirstOrDefault(action => action.Name == name) is not { } found)
        {
            var named = registry.Find(canvas.Kind)?.Actions.FirstOrDefault(action => action.Name == name);
            var why = named is null ? $"has no action \"{name}\"" : $"can't {named.Name} now";
            return CanvasResult.Fail<FoundCanvasAction>(CanvasErrorKind.Invalid,
                $"{CanvasText.CanvasName(canvas)} {why}. "
                + (available.Count == 0 ? "It has no actions: a browser canvas has them only while it shows an app Fleet runs." : "Available: " + string.Join(", ", available.Select(action => action.Name)) + "."));
        }

        return CanvasResult.Ok(new FoundCanvasAction(canvas, found));
    }

    public async Task<CanvasResult<CanvasActionOutcome>> RunAsync(string sessionId, Canvas canvas, CanvasAction action, JsonNode? input, CanvasActor actor)
        => await registry.Find(canvas.Kind)!.ActAsync(canvas, sessionId, action, input, actor, Context);

    /// <summary>Finds and runs the action without asking anyone: the user's click.</summary>
    public async Task<CanvasResult<CanvasActionOutcome>> ActAsUserAsync(string sessionId, string canvasId, string? name, JsonNode? input)
    {
        var found = await FindAsync(sessionId, canvasId, name);
        return found.IsSuccess
            ? await RunAsync(sessionId, found.Value.Canvas, found.Value.Action, input, CanvasActor.User)
            : CanvasResult.Fail<CanvasActionOutcome>(found.Error);
    }
}
