using System.Text.Json.Nodes;
using WeaveFleet.Domain.Entities;

namespace WeaveFleet.Application.Canvases;

/// <summary>
/// What differs between kinds of canvas: the state a kind starts from, the ops it takes, how it's validated, and how
/// the agent reads it. One implementation per kind, found through <see cref="CanvasKindRegistry"/>.
/// </summary>
public interface ICanvasKind
{
    /// <summary>The id stored in <c>canvases.kind</c> and sent over the wire.</summary>
    string Kind { get; }

    /// <summary>The state JSON of a canvas with nothing in it.</summary>
    string EmptyState();

    /// <summary>The op that builds a canvas from the state Fleet is given (<c>fleet_canvas_open</c> and the open paths). Throws <see cref="CanvasFormatException"/> for a bad state.</summary>
    CanvasOp OpFromState(JsonNode? state);

    /// <summary>The ops that turn <paramref name="stateJson"/> into <paramref name="target"/>'s state; empty when nothing changes.</summary>
    IReadOnlyList<CanvasOp> Replace(string stateJson, CanvasChange target);

    /// <summary>The only op name this kind takes.</summary>
    string AllowedOp { get; }

    /// <summary>Builds the new state from ops that are all <see cref="AllowedOp"/> (to <paramref name="stateJson"/>, for a kind whose ops change it) and validates it.</summary>
    CanvasResult<CanvasChange> Apply(string stateJson, IReadOnlyList<CanvasOp> ops);

    /// <summary>The kind's lines of <c>fleet_canvas_read</c>, after the header line (each starting with a newline), or empty.</summary>
    string RenderBody(Canvas canvas);

    /// <summary>The Fleet-run app the canvas shows, if the kind has apps.</summary>
    string? AppId(Canvas canvas);

    /// <summary>The port of a page on this machine the canvas shows, for the browser tools' allow-list.</summary>
    int? PreviewPort(Canvas canvas);

    /// <summary>The path on Fleet's own origin the canvas shows, for the browser tools' allow-list.</summary>
    string? FleetPagePath(Canvas canvas);

    /// <summary>Whether showing, reopening or closing a canvas of this kind changes the session's <c>session.pages</c>.</summary>
    bool AnnouncesSessionPages { get; }

    /// <summary>What a person or an agent can do to a canvas of this kind besides change its state, in the order the app strip draws them.</summary>
    IReadOnlyList<CanvasAction> Actions => [];

    /// <summary>The <see cref="Actions"/> that apply to <paramref name="canvas"/> right now (no app, no app actions).</summary>
    Task<IReadOnlyList<CanvasAction>> AvailableAsync(Canvas canvas, string sessionId, CanvasActionContext context) => Task.FromResult<IReadOnlyList<CanvasAction>>([]);

    /// <summary>Does <paramref name="action"/>, which <see cref="AvailableAsync"/> listed, for <paramref name="actor"/>.</summary>
    Task<CanvasResult<CanvasActionOutcome>> ActAsync(
        Canvas canvas, string sessionId, CanvasAction action, JsonNode? input, CanvasActor actor, CanvasActionContext context)
        => Task.FromResult(CanvasResult.Fail<CanvasActionOutcome>(CanvasErrorKind.Invalid, $"A {Kind} canvas has no actions."));
}

/// <summary>A state Fleet was given couldn't be read; the message says where.</summary>
public sealed class CanvasFormatException(string message) : Exception(message);

public sealed class CanvasKindRegistry
{
    /// <summary>The kinds Fleet ships with. Static code (<see cref="CanvasOps"/>, <see cref="CanvasKinds.IsKnown"/>) reads from here; the registry in DI is this one.</summary>
    public static CanvasKindRegistry Default { get; } = new([new BrowserCanvasKind(), new PageCanvasKind(), .. CanvasPackage.Shipped.Select(package => new DeclaredCanvasKind(package))]);

    private readonly Dictionary<string, ICanvasKind> _kinds;
    private readonly string[] _ids;

    public CanvasKindRegistry(IEnumerable<ICanvasKind> kinds)
    {
        _kinds = kinds.ToDictionary(kind => kind.Kind, StringComparer.Ordinal);
        // The message names the kinds fleet_browser_open and fleet_page_show make; declared kinds open with fleet_canvas_open.
        _ids = [.. _kinds.Where(pair => pair.Value is not DeclaredCanvasKind).Select(pair => pair.Key)];
    }

    /// <summary>Every kind, in the order Fleet registered them.</summary>
    public IEnumerable<ICanvasKind> All => _kinds.Values;

    public bool IsKnown(string kind) => _kinds.ContainsKey(kind);

    public ICanvasKind? Find(string kind) => _kinds.GetValueOrDefault(kind);

    /// <summary>The kinds packages declare, in the order Fleet registered them.</summary>
    public IReadOnlyList<DeclaredCanvasKind> Declared => [.. _kinds.Values.OfType<DeclaredCanvasKind>()];

    public string UnknownKindMessage(string kind) => $"Unknown canvas kind \"{kind}\". Use {string.Join(" or ", _ids)}.";
}
