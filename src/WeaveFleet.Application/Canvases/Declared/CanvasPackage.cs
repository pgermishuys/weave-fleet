using System.Reflection;
using System.Text.Json.Nodes;

namespace WeaveFleet.Application.Canvases;

/// <summary>
/// A declared canvas kind: what its <c>canvas.json</c> says. Fleet ships Plan as an embedded package; the agent reads
/// <see cref="Description"/>, <see cref="Input"/> and <see cref="Key"/> through <c>fleet_canvas_kinds</c>.
/// </summary>
/// <param name="Key">A JSON Pointer into the input (and the state): opening a canvas with the same key in a session returns the one that's open.</param>
/// <param name="StateInitial">The state of a canvas with nothing in it; an input fills it in.</param>
/// <param name="Frame">The page the client shows the state in, relative to the package's folder.</param>
public sealed record CanvasPackage(
    string Id,
    int Version,
    string Title,
    string Icon,
    string Description,
    JsonObject Input,
    string Key,
    JsonObject StateSchema,
    JsonObject StateInitial,
    int MaxBytes,
    string Frame)
{
    private const string ResourcePrefix = "canvas-packages/";

    private static readonly string[] ShippedIds = ["plan"];

    /// <summary>The packages Fleet ships.</summary>
    public static IReadOnlyList<CanvasPackage> Shipped { get; } = [.. ShippedIds.Select(LoadShipped)];

    /// <summary>One file of a shipped package, or null when it has none by that name.</summary>
    public static byte[]? ReadShippedFile(string id, string file)
    {
        var name = $"{ResourcePrefix}{id}/{file.TrimStart('.', '/')}";
        var assembly = typeof(CanvasPackage).Assembly;
        using var stream = assembly.GetManifestResourceStream(name);
        if (stream is null)
            return null;
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    /// <summary>Reads a manifest; throws <see cref="InvalidDataException"/> saying what's wrong with it.</summary>
    public static CanvasPackage Parse(string json)
    {
        if (JsonNode.Parse(json) is not JsonObject root)
            throw new InvalidDataException("canvas.json must be an object.");

        string Text(string name) => root[name] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0
            ? s
            : throw new InvalidDataException($"canvas.json needs a \"{name}\".");

        var state = root["state"] as JsonObject ?? throw new InvalidDataException("canvas.json needs a \"state\".");
        var key = Text("key");
        if (!CanvasJsonPatch.IsPointer(key) || key.Length == 0)
            throw new InvalidDataException("\"key\" must be a JSON Pointer such as /title.");

        return new CanvasPackage(
            Text("id"),
            root["version"]?.GetValue<int>() ?? 1,
            Text("title"),
            Text("icon"),
            Text("description"),
            root["input"] as JsonObject ?? throw new InvalidDataException("canvas.json needs an \"input\" schema."),
            key,
            state["schema"] as JsonObject ?? throw new InvalidDataException("\"state\" needs a \"schema\"."),
            state["initial"] as JsonObject ?? throw new InvalidDataException("\"state\" needs an \"initial\" state."),
            state["maxBytes"]?.GetValue<int>() ?? CanvasLimits.MaxStateBytes,
            (root["view"] as JsonObject)?["frame"]?.GetValue<string>() ?? "./index.html");
    }

    private static CanvasPackage LoadShipped(string id)
    {
        var bytes = ReadShippedFile(id, "canvas.json")
            ?? throw new InvalidOperationException($"The {id} canvas package isn't embedded in Fleet.");
        return Parse(System.Text.Encoding.UTF8.GetString(bytes));
    }
}
