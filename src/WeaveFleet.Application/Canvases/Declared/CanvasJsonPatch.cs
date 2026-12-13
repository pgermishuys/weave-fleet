using System.Text.Json;
using System.Text.Json.Nodes;

namespace WeaveFleet.Application.Canvases;

/// <summary>
/// JSON Patch (RFC 6902) for declared canvases: add, remove, replace, move, copy and test, over a copy of the state, so a
/// patch applies all or nothing. Fleet's own small subset: no array-index-out-of-range leniency, and "-" only on add.
/// </summary>
public static class CanvasJsonPatch
{
    public const int MaxOperations = 200;

    /// <summary>Applies <paramref name="patch"/> to a copy of <paramref name="state"/>; the error says which operation failed.</summary>
    public static CanvasResult<JsonNode> Apply(JsonNode? state, JsonArray patch)
    {
        if (patch.Count == 0 || patch.Count > MaxOperations)
            return Fail($"\"patch\" must hold 1-{MaxOperations} operations.");

        var root = state?.DeepClone();
        for (var i = 0; i < patch.Count; i++)
        {
            if (patch[i] is not JsonObject op || op["op"] is not JsonValue name || name.GetValueKind() != JsonValueKind.String)
                return Fail($"Operation {i} must be an object with an \"op\".");
            if (op["path"] is not JsonValue pathValue || pathValue.GetValueKind() != JsonValueKind.String)
                return Fail($"Operation {i} needs a \"path\", a JSON Pointer such as /steps/0/done.");

            var path = pathValue.GetValue<string>();
            var kind = name.GetValue<string>();
            try
            {
                root = kind switch
                {
                    "add" => Add(root, path, Value(op, i)),
                    "replace" => Replace(root, path, Value(op, i)),
                    "remove" => Remove(root, path, out _),
                    "move" => Move(root, From(op, i), path),
                    "copy" => Add(root, path, Get(root, From(op, i)).DeepClone()),
                    "test" => Test(root, path, Value(op, i)),
                    _ => throw new PatchException($"\"{kind}\" isn't an operation. Use add, replace, remove, move, copy or test."),
                };
            }
            catch (PatchException ex)
            {
                return Fail($"Operation {i} ({kind} {path}): {ex.Message}");
            }
        }

        return root is null ? Fail("The state can't become null.") : CanvasResult.Ok(root);
    }

    /// <summary>Whether a JSON Pointer is well formed ("" is the whole document).</summary>
    public static bool IsPointer(string path) => path.Length == 0 || path[0] == '/';

    /// <summary>The value a pointer names, or null when there is none.</summary>
    public static JsonNode? Find(JsonNode? root, string path)
    {
        try
        {
            return Get(root, path);
        }
        catch (PatchException)
        {
            return null;
        }
    }

    private static CanvasResult<JsonNode> Fail(string message) => CanvasResult.Fail<JsonNode>(CanvasErrorKind.Invalid, message);

    private static JsonNode? Value(JsonObject op, int index)
        => op.ContainsKey("value") ? op["value"]?.DeepClone() : throw new PatchException($"operation {index} needs a \"value\".");

    private static string From(JsonObject op, int index)
        => op["from"] is JsonValue from && from.GetValueKind() == JsonValueKind.String
            ? from.GetValue<string>()
            : throw new PatchException($"operation {index} needs a \"from\".");

    private static string[] Segments(string path)
    {
        if (path.Length == 0)
            return [];
        if (path[0] != '/')
            throw new PatchException("a path starts with / (a JSON Pointer).");
        return [.. path[1..].Split('/').Select(s => s.Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal))];
    }

    private static int Index(string segment, int count, bool allowEnd)
    {
        if (allowEnd && segment == "-")
            return count;
        if (!int.TryParse(segment, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var index)
            || (segment.Length > 1 && segment[0] == '0'))
            throw new PatchException($"\"{segment}\" isn't an array index.");
        if (index > count || (!allowEnd && index == count))
            throw new PatchException($"there's no item {index}; the list has {count}.");
        return index;
    }

    private static JsonNode Get(JsonNode? root, string path)
    {
        var node = root;
        foreach (var segment in Segments(path))
        {
            node = node switch
            {
                JsonObject obj when obj.TryGetPropertyValue(segment, out var child) => child,
                JsonArray array => array[Index(segment, array.Count, allowEnd: false)],
                _ => throw new PatchException($"there's nothing at {path}."),
            };
        }

        return node ?? throw new PatchException($"there's nothing at {path}.");
    }

    private static (JsonNode Parent, string Last) Parent(JsonNode? root, string[] segments)
    {
        var node = root ?? throw new PatchException("there's no document.");
        for (var i = 0; i < segments.Length - 1; i++)
        {
            node = node switch
            {
                JsonObject obj when obj.TryGetPropertyValue(segments[i], out var child) && child is not null => child,
                JsonArray array => array[Index(segments[i], array.Count, allowEnd: false)] ?? throw new PatchException("there's nothing there."),
                _ => throw new PatchException($"there's nothing at /{string.Join('/', segments[..(i + 1)])}."),
            };
        }

        return (node, segments[^1]);
    }

    private static JsonNode? Add(JsonNode? root, string path, JsonNode? value)
    {
        var segments = Segments(path);
        if (segments.Length == 0)
            return value;

        var (parent, last) = Parent(root, segments);
        switch (parent)
        {
            case JsonObject obj:
                obj[last] = value;
                break;
            case JsonArray array:
                array.Insert(Index(last, array.Count, allowEnd: true), value);
                break;
            default:
                throw new PatchException("the parent isn't an object or a list.");
        }

        return root;
    }

    private static JsonNode? Replace(JsonNode? root, string path, JsonNode? value)
    {
        var segments = Segments(path);
        if (segments.Length == 0)
            return value;

        var (parent, last) = Parent(root, segments);
        switch (parent)
        {
            case JsonObject obj when obj.ContainsKey(last):
                obj[last] = value;
                break;
            case JsonArray array:
                array[Index(last, array.Count, allowEnd: false)] = value;
                break;
            default:
                throw new PatchException($"there's nothing at {path} to replace; use add.");
        }

        return root;
    }

    private static JsonNode? Remove(JsonNode? root, string path, out JsonNode? removed)
    {
        var segments = Segments(path);
        if (segments.Length == 0)
            throw new PatchException("the whole document can't be removed.");

        var (parent, last) = Parent(root, segments);
        switch (parent)
        {
            case JsonObject obj when obj.ContainsKey(last):
                removed = obj[last];
                obj.Remove(last);
                break;
            case JsonArray array:
                var index = Index(last, array.Count, allowEnd: false);
                removed = array[index];
                array.RemoveAt(index);
                break;
            default:
                throw new PatchException($"there's nothing at {path} to remove.");
        }

        return root;
    }

    private static JsonNode? Move(JsonNode? root, string from, string path)
    {
        if (path.StartsWith(from + "/", StringComparison.Ordinal))
            throw new PatchException("a value can't move into itself.");
        root = Remove(root, from, out var moved);
        return Add(root, path, moved);
    }

    private static JsonNode? Test(JsonNode? root, string path, JsonNode? expected)
    {
        var actual = Get(root, path);
        if (!JsonNode.DeepEquals(actual, expected))
            throw new PatchException($"the value there is {Short(actual)}, not {Short(expected)}.");
        return root;
    }

    private static string Short(JsonNode? node)
    {
        var text = node?.ToJsonString() ?? "null";
        return text.Length <= 60 ? text : text[..59] + "…";
    }

    private sealed class PatchException(string message) : Exception(message);
}
