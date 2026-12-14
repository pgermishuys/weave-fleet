using System.Reflection;
using System.Text.Json.Nodes;

namespace WeaveFleet.Application.Canvases;

/// <summary>
/// A declared canvas kind: what its <c>canvas.json</c> says. Fleet ships Plan as an embedded package; the agent reads
/// <see cref="Description"/>, <see cref="Input"/> and <see cref="Key"/> through <c>fleet_canvas_kinds</c>.
/// </summary>
/// <param name="Key">A JSON Pointer into the input (and the state): opening a canvas with the same key in a session returns the one that's open.</param>
/// <param name="StateInitial">The state of a canvas with nothing in it; an input fills it in.</param>
/// <param name="Frame">The page the client shows the state in, relative to the package's folder; null when a mod's Pane hook draws it.</param>
/// <param name="Actions">What a person or an agent can do to the canvas besides change its state (<c>actions</c>); a mod runs them.</param>
/// <param name="Owner">The mod that declares the kind; null for a kind Fleet ships.</param>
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
    string? Frame,
    IReadOnlyList<CanvasAction>? Actions = null,
    ModCanvasOwner? Owner = null)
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
        var view = root["view"] as JsonObject;
        var frame = view?["pane"]?.GetValue<bool>() == true ? null : view?["frame"]?.GetValue<string>() ?? "./index.html";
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
            frame,
            ParseActions(root["actions"]));
    }

    /// <summary>The mod-local id, without the <c>mod:{mod}:</c> a mod's kind is namespaced with.</summary>
    public string LocalId => Owner is null ? Id : Id[(ModCanvasOwner.IdPrefix.Length + Owner.Mod.Length + 1)..];

    private static List<CanvasAction> ParseActions(JsonNode? node)
    {
        if (node is null)
            return [];
        if (node is not JsonArray list)
            throw new InvalidDataException("\"actions\" must be a list.");
        if (list.Count > MaxActions)
            throw new InvalidDataException($"\"actions\" lists {list.Count} actions: the limit is {MaxActions}.");

        var actions = new List<CanvasAction>();
        foreach (var (item, i) in list.Select((item, i) => (item, i)))
        {
            string Field(string name) => item is JsonObject o && o[name] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0
                ? s
                : throw new InvalidDataException($"actions[{i}] needs a \"{name}\".");

            var name = Field("name");
            if (!ActionName.IsMatch(name))
                throw new InvalidDataException($"actions[{i}].name must be letters, digits, \"_\" or \"-\", 1 to 64.");
            if (actions.Any(a => a.Name == name))
                throw new InvalidDataException($"actions[{i}].name \"{name}\" is declared twice.");

            var o = (JsonObject)item!;
            actions.Add(new CanvasAction(
                name, Field("title"), Field("description"), o["icon"]?.GetValue<string>() ?? "play",
                Asks: o["asks"]?.GetValue<bool>() ?? false, InputSchema: o["input"] as JsonObject));
        }

        return actions;
    }

    private const int MaxActions = 8;

    private static readonly System.Text.RegularExpressions.Regex ActionName = new("^[A-Za-z0-9_-]{1,64}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static CanvasPackage LoadShipped(string id)
    {
        var bytes = ReadShippedFile(id, "canvas.json")
            ?? throw new InvalidOperationException($"The {id} canvas package isn't embedded in Fleet.");
        return Parse(System.Text.Encoding.UTF8.GetString(bytes));
    }
}

/// <summary>The mod behind a canvas kind it declares: its name, the session that wrote it when it's a draft, and the folder its frame's files are in.</summary>
public sealed record ModCanvasOwner(string Mod, string? DraftSessionId, string Folder)
{
    /// <summary>A mod's kinds are <c>mod:{mod}:{id}</c>, so two mods may use the same id, as they may for panes.</summary>
    public const string IdPrefix = "mod:";

    public static string KindId(string mod, string id) => $"{IdPrefix}{mod}:{id}";

    /// <summary>The mod a kind id belongs to, or null for a kind Fleet ships.</summary>
    public static string? ModOf(string kind)
        => kind.StartsWith(IdPrefix, StringComparison.Ordinal) && kind.IndexOf(':', IdPrefix.Length) is var at and > 0 ? kind[IdPrefix.Length..at] : null;
}
