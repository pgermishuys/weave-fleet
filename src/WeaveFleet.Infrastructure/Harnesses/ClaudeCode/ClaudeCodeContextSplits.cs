using System.Text.Json;
using WeaveFleet.Domain.Harnesses;

namespace WeaveFleet.Infrastructure.Harnesses.ClaudeCode;

/// <summary>Reads Claude Code's <c>get_context_usage</c> answer (what <c>/context</c> shows) as a <see cref="ContextSplit"/>.</summary>
internal static class ClaudeCodeContextSplits
{
    /// <summary>
    /// Every category that fills the window is a named setup row, except the messages, which Claude Code gives as one lump.
    /// The compaction buffer, the free space and the deferred tool schemas don't fill it. Null when the answer has no
    /// categories, which is how a Claude Code that doesn't know the request answers.
    /// </summary>
    public static ContextSplit? From(JsonElement usage)
    {
        if (usage.ValueKind != JsonValueKind.Object || !usage.TryGetProperty("categories", out var categories) || categories.ValueKind != JsonValueKind.Array)
            return null;

        var setup = new List<ContextSetupRow>();
        int? messages = null;
        foreach (var category in categories.EnumerateArray())
        {
            if (!category.TryGetProperty("tokens", out var tokensElement) || !tokensElement.TryGetInt32(out var tokens) || tokens <= 0
                || !category.TryGetProperty("kind", out var kind) || kind.GetString() != "used")
                continue;

            var id = category.TryGetProperty("id", out var idElement) ? idElement.GetString() : null;
            var name = category.TryGetProperty("name", out var nameElement) ? nameElement.GetString() : null;
            if (id == "messages" || (id is null && name == "Messages"))
                messages = (messages ?? 0) + tokens;
            else if (!string.IsNullOrWhiteSpace(name))
                setup.Add(new ContextSetupRow(name, tokens));
        }

        return new ContextSplit { Messages = messages ?? 0, Setup = setup, Remainder = "setup" };
    }
}
