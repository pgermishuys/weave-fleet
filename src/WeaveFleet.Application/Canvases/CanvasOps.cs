using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WeaveFleet.Application.Canvases;

public static class CanvasOpNames
{
    public const string SetPage = "setPage";
    public const string ShowPage = "showPage";
    public const string Patch = "patch";
}

/// <summary>
/// One change to a canvas, recorded as a revision.
/// </summary>
public abstract record CanvasOp
{
    public abstract string Name { get; }
}

/// <summary>Points a browser canvas at a page. <see cref="AppId"/> is the Fleet-run app serving it, if any.</summary>
public sealed record SetPageOp(string Url, string? AppId) : CanvasOp
{
    public override string Name => CanvasOpNames.SetPage;
}

/// <summary>Points a page canvas at a copy Fleet made of a page the agent wrote. The whole state, every time.</summary>
public sealed record ShowPageOp(PageState Page) : CanvasOp
{
    public override string Name => CanvasOpNames.ShowPage;
}

/// <summary>A declared kind's change: a JSON Patch (RFC 6902) over its state, applied whole or not at all.</summary>
public sealed record PatchOp(System.Text.Json.Nodes.JsonArray Patch) : CanvasOp
{
    public override string Name => CanvasOpNames.Patch;
}

/// <summary>
/// An accepted change: the new state JSON, the ops as they were applied (to store as the revision),
/// and a short summary for tool cards.
/// </summary>
public sealed record CanvasChange(string StateJson, IReadOnlyList<CanvasOp> Ops, string Summary);

/// <summary>
/// Builds, applies and serializes canvas change ops. A batch applies all-or-nothing, and the
/// resulting state is validated before it's accepted.
/// </summary>
public static class CanvasOps
{
    public static string EmptyState(string kind)
        => CanvasKindRegistry.Default.Find(kind)?.EmptyState() ?? throw new ArgumentException($"Unknown canvas kind \"{kind}\".", nameof(kind));

    /// <summary>
    /// Builds a new canvas from the state Fleet gives it. The state becomes ops applied to an empty canvas,
    /// so it's validated like any other change and the first revision records how it was built.
    /// </summary>
    public static CanvasResult<CanvasChange> Open(string kind, JsonNode? state)
    {
        if (CanvasKindRegistry.Default.Find(kind) is not { } canvasKind)
            return CanvasResult.Fail<CanvasChange>(CanvasErrorKind.Invalid, CanvasKindRegistry.Default.UnknownKindMessage(kind));

        CanvasOp op;
        try
        {
            op = canvasKind.OpFromState(Unwrap(state));
        }
        catch (CanvasFormatException ex)
        {
            return CanvasResult.Fail<CanvasChange>(CanvasErrorKind.Invalid, ex.Message);
        }

        return Apply(kind, EmptyState(kind), [op]);
    }

    /// <summary>
    /// Works out the ops that turn <paramref name="stateJson"/> into <paramref name="state"/>, for opening a
    /// title that already exists. The list is empty when nothing changes.
    /// </summary>
    public static CanvasResult<IReadOnlyList<CanvasOp>> Replace(string kind, string stateJson, JsonNode? state)
    {
        var target = Open(kind, state);
        if (!target.IsSuccess)
            return CanvasResult.Fail<IReadOnlyList<CanvasOp>>(target.Error);

        return CanvasResult.Ok(CanvasKindRegistry.Default.Find(kind)!.Replace(stateJson, target.Value));
    }

    /// <summary>
    /// Applies <paramref name="ops"/> to the canvas. Nothing is applied unless every op is one the kind
    /// takes and the resulting state is valid. Both kinds that remain take the whole state in every op.
    /// </summary>
    public static CanvasResult<CanvasChange> Apply(string kind, string stateJson, IReadOnlyList<CanvasOp> ops)
    {
        if (CanvasKindRegistry.Default.Find(kind) is not { } canvasKind)
            return CanvasResult.Fail<CanvasChange>(CanvasErrorKind.Invalid, CanvasKindRegistry.Default.UnknownKindMessage(kind));
        if (ops.Count == 0)
            return CanvasResult.Fail<CanvasChange>(CanvasErrorKind.Invalid, "No changes given.");

        var allowed = canvasKind.AllowedOp;
        foreach (var op in ops)
        {
            if (op.Name != allowed)
                return CanvasResult.Fail<CanvasChange>(CanvasErrorKind.Invalid, $"{op.Name} doesn't apply to a {kind} canvas.");
        }

        return canvasKind.Apply(stateJson, ops);
    }

    /// <summary>Serializes applied ops for <c>canvas_revisions.ops_json</c>.</summary>
    public static string ToJson(IReadOnlyList<CanvasOp> ops)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer, CanvasJson.WriterOptions))
        {
            writer.WriteStartArray();
            foreach (var op in ops)
            {
                writer.WriteStartObject();
                writer.WriteString("op", op.Name);
                switch (op)
                {
                    case SetPageOp page:
                        writer.WriteString("url", page.Url);
                        WriteOptional(writer, "appId", page.AppId);
                        break;
                    case PatchOp patch:
                        writer.WritePropertyName("patch");
                        patch.Patch.WriteTo(writer);
                        break;
                    case ShowPageOp show:
                        writer.WriteString("pageId", show.Page.PageId);
                        writer.WriteString("entry", show.Page.Entry);
                        writer.WriteString("source", show.Page.Source);
                        writer.WriteNumber("files", show.Page.Files);
                        writer.WriteNumber("bytes", show.Page.Bytes);
                        writer.WriteString("shownAt", show.Page.ShownAt);
                        writer.WriteStartArray("warnings");
                        foreach (var warning in show.Page.Warnings)
                            writer.WriteStringValue(warning);
                        writer.WriteEndArray();
                        break;
                }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    /// <summary>Unwraps a JSON object or array that was sent as a string.</summary>
    internal static JsonNode? Unwrap(JsonNode? node)
    {
        if (node is not JsonValue value || value.GetValueKind() != JsonValueKind.String)
            return node;

        var text = value.GetValue<string>().Trim();
        if (!text.StartsWith('{') && !text.StartsWith('['))
            return node;

        try
        {
            return JsonNode.Parse(text) ?? node;
        }
        catch (JsonException)
        {
            return node;
        }
    }

    private static void WriteOptional(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is not null)
            writer.WriteString(name, value);
    }
}
