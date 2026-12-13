using System.Text.Json;
using System.Text.Json.Nodes;

namespace WeaveFleet.Application.Canvases;

/// <summary>
/// The part of JSON Schema a canvas package may use to describe its input and state: type, enum, properties, required,
/// additionalProperties: false, items, minLength, maxLength, minItems, maxItems, minimum, maximum and default. Anything
/// else in a schema is ignored, so a package can't ask for a check Fleet doesn't make.
/// </summary>
public static class CanvasSchema
{
    /// <summary>The first way <paramref name="value"/> breaks <paramref name="schema"/>, as "/steps/0/text: …", or null when it fits.</summary>
    public static string? Validate(JsonNode? schema, JsonNode? value) => Check(schema as JsonObject, value, "");

    /// <summary>Fills in each missing property that has a <c>default</c>, deeply, and returns the filled copy.</summary>
    public static JsonNode? WithDefaults(JsonNode? schema, JsonNode? value)
    {
        var copy = value?.DeepClone();
        Fill(schema as JsonObject, copy);
        return copy;
    }

    private static void Fill(JsonObject? schema, JsonNode? value)
    {
        if (schema is null)
            return;

        if (value is JsonObject obj && schema["properties"] is JsonObject properties)
        {
            foreach (var (name, property) in properties)
            {
                if (property is not JsonObject propertySchema)
                    continue;
                if (!obj.ContainsKey(name) && propertySchema["default"] is { } fallback)
                    obj[name] = fallback.DeepClone();
                if (obj[name] is { } child)
                    Fill(propertySchema, child);
            }
        }
        else if (value is JsonArray array && schema["items"] is JsonObject itemSchema)
        {
            foreach (var item in array)
                Fill(itemSchema, item);
        }
    }

    private static string? Check(JsonObject? schema, JsonNode? value, string path)
    {
        if (schema is null)
            return null;

        if (schema["type"] is JsonValue typeValue && typeValue.TryGetValue<string>(out var type) && !IsType(type, value))
            return At(path, $"must be {Article(type)}, not {Describe(value)}.");

        if (schema["enum"] is JsonArray allowed && !allowed.Any(option => JsonNode.DeepEquals(option, value)))
            return At(path, $"must be one of {string.Join(", ", allowed.Select(option => option?.ToJsonString()))}.");

        switch (value)
        {
            case JsonObject obj:
                if (schema["required"] is JsonArray required)
                {
                    foreach (var name in required.Select(n => n?.GetValue<string>()).OfType<string>())
                    {
                        if (!obj.ContainsKey(name))
                            return At(path, $"needs \"{name}\".");
                    }
                }

                var properties = schema["properties"] as JsonObject;
                foreach (var (name, child) in obj)
                {
                    if (properties is not null && properties[name] is JsonObject propertySchema)
                    {
                        if (Check(propertySchema, child, $"{path}/{name}") is { } problem)
                            return problem;
                    }
                    else if (schema["additionalProperties"] is JsonValue extra && extra.TryGetValue<bool>(out var allow) && !allow)
                    {
                        return At(path, $"has no \"{name}\" property.");
                    }
                }

                break;
            case JsonArray array:
                if (Bound(schema, "minItems") is { } minItems && array.Count < minItems)
                    return At(path, $"needs at least {minItems} items.");
                if (Bound(schema, "maxItems") is { } maxItems && array.Count > maxItems)
                    return At(path, $"takes at most {maxItems} items.");
                if (schema["items"] is JsonObject itemSchema)
                {
                    for (var i = 0; i < array.Count; i++)
                    {
                        if (Check(itemSchema, array[i], $"{path}/{i}") is { } problem)
                            return problem;
                    }
                }

                break;
            case JsonValue scalar when scalar.TryGetValue<string>(out var text):
                if (Bound(schema, "minLength") is { } minLength && text.Length < minLength)
                    return At(path, $"needs at least {minLength} characters.");
                if (Bound(schema, "maxLength") is { } maxLength && text.Length > maxLength)
                    return At(path, $"takes at most {maxLength} characters.");
                break;
            case JsonValue number when number.TryGetValue<double>(out var amount):
                if (Bound(schema, "minimum") is { } minimum && amount < minimum)
                    return At(path, $"must be at least {minimum}.");
                if (Bound(schema, "maximum") is { } maximum && amount > maximum)
                    return At(path, $"must be at most {maximum}.");
                break;
        }

        return null;
    }

    private static double? Bound(JsonObject schema, string name)
        => schema[name] is JsonValue v && v.TryGetValue<double>(out var number) ? number : null;

    private static string At(string path, string problem) => $"{(path.Length == 0 ? "the value" : path)} {problem}";

    private static bool IsType(string type, JsonNode? value) => type switch
    {
        "object" => value is JsonObject,
        "array" => value is JsonArray,
        "string" => value is JsonValue s && s.GetValueKind() == JsonValueKind.String,
        "boolean" => value is JsonValue b && b.GetValueKind() is JsonValueKind.True or JsonValueKind.False,
        "number" => value is JsonValue n && n.GetValueKind() == JsonValueKind.Number,
        "integer" => value is JsonValue i && i.GetValueKind() == JsonValueKind.Number && i.TryGetValue<long>(out _),
        "null" => value is null,
        _ => true,
    };

    private static string Article(string type) => type is "object" or "array" or "integer" ? $"an {type}" : $"a {type}";

    private static string Describe(JsonNode? value) => value switch
    {
        null => "null",
        JsonObject => "an object",
        JsonArray => "an array",
        JsonValue v => v.GetValueKind() switch
        {
            JsonValueKind.String => "a string",
            JsonValueKind.Number => "a number",
            _ => "a boolean",
        },
        _ => "something else",
    };
}
