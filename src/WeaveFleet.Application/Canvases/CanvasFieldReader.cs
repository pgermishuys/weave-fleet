using System.Text.Json;
using System.Text.Json.Nodes;

namespace WeaveFleet.Application.Canvases;

/// <summary>Reads fields of one JSON object strictly, with errors that say where the problem is.</summary>
internal sealed class CanvasFieldReader(JsonObject obj, string where)
{
    public CanvasFormatException Error(string problem) => new($"{where}: {problem}");

    public void AllowOnly(params string[] names)
    {
        foreach (var (key, _) in obj)
        {
            if (key == "op" || names.Contains(key))
                continue;
            throw Error($"unknown field \"{key}\". Allowed: {string.Join(", ", names)}.");
        }
    }

    public string? OptionalNonEmptyText(string name)
    {
        var value = OptionalText(name);
        if (value is { Length: 0 })
            throw Error($"\"{name}\" can't be empty.");
        return value;
    }

    public string? OptionalText(string name) => ReadString(name, required: false)?.Trim();

    /// <summary>A browser page address. Empty is allowed here; the state validator decides when (a starting app).</summary>
    public string Page(string name) => ReadString(name, required: true)!.Trim();

    public double Number(string name)
    {
        var node = obj[name] ?? throw Error($"\"{name}\" is required.");
        if (node is JsonValue value && value.GetValueKind() == JsonValueKind.Number)
        {
            var number = value.GetValue<double>();
            if (double.IsFinite(number))
                return number;
        }
        throw Error($"\"{name}\" must be a number.");
    }

    public List<string> OptionalStrings(string name)
        => obj[name] is JsonArray array ? array.Select(item => item?.GetValue<string>() ?? string.Empty).ToList() : [];

    private string? ReadString(string name, bool required)
    {
        var node = obj[name];
        if (node is null)
            return required ? throw Error($"\"{name}\" is required.") : null;
        if (node is JsonValue value && value.GetValueKind() == JsonValueKind.String)
            return value.GetValue<string>();
        throw Error($"\"{name}\" must be a string.");
    }
}
