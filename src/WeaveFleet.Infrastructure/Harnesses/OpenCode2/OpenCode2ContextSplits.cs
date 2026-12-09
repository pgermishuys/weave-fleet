using System.Text.Json;
using WeaveFleet.Application.Sessions;
using WeaveFleet.Domain.Harnesses;

namespace WeaveFleet.Infrastructure.Harnesses.OpenCode2;

/// <summary>
/// Reads OpenCode 2's <c>context/usage</c> (and <c>context/raw</c>) as a <see cref="ContextSplit"/>. V2 sorts what the
/// model reads into buckets and calibrates them to the provider's own count of the last call.
/// </summary>
internal static class OpenCode2ContextSplits
{
    /// <summary>What V2's buckets are, in Fleet's parts. <c>chat</c> is the user's and the agent's text; it is split by the raw parts.</summary>
    private static readonly Dictionary<string, string> PartOf = new(StringComparer.Ordinal)
    {
        ["files"] = SessionContextBreakdownEstimator.Tools,
        ["shell"] = SessionContextBreakdownEstimator.Tools,
        ["agents"] = SessionContextBreakdownEstimator.Tools,
        ["codemode"] = SessionContextBreakdownEstimator.Tools,
        ["media"] = SessionContextBreakdownEstimator.Tools,
        ["reasoning"] = SessionContextBreakdownEstimator.Agent,
        ["compaction"] = SessionContextBreakdownEstimator.Summary,
    };

    /// <summary>The names of what V2 counts as setup.</summary>
    private static readonly Dictionary<string, string> SetupNames = new(StringComparer.Ordinal)
    {
        ["baseline"] = "System prompt and tools",
        ["mcp"] = "MCP servers",
        ["skills"] = "Skills",
        ["agents_global"] = "Your AGENTS.md files",
        ["agents_local"] = "Project AGENTS.md files",
        ["cm_catalog"] = "Code Mode tools",
        ["notices"] = "Notices",
    };

    /// <summary>The split in <paramref name="usage"/> (the <c>data</c> of the route's answer, or the answer), or null when it isn't one.</summary>
    public static ContextSplit? From(JsonElement usage, JsonElement? raw)
    {
        if (usage.ValueKind == JsonValueKind.Object && usage.TryGetProperty("data", out var data))
            usage = data;
        if (usage.ValueKind != JsonValueKind.Object || !usage.TryGetProperty("buckets", out var buckets) || buckets.ValueKind != JsonValueKind.Array)
            return null;

        var parts = new Dictionary<string, int>(StringComparer.Ordinal);
        var setup = new List<ContextSetupRow>();
        var chat = 0;
        var items = new List<ContextSplitItem>();
        foreach (var bucket in buckets.EnumerateArray())
        {
            if (!bucket.TryGetProperty("id", out var idElement) || idElement.GetString() is not { } id
                || !bucket.TryGetProperty("tokens", out var tokensElement) || !tokensElement.TryGetInt32(out var tokens) || tokens <= 0)
                continue;

            if (id != "chat" && PartOf.ContainsKey(id))
                items.AddRange(ItemsOf(bucket));

            if (id == "chat")
                chat += tokens;
            else if (PartOf.TryGetValue(id, out var key))
                parts[key] = parts.GetValueOrDefault(key) + tokens;
            else
                setup.Add(new ContextSetupRow(SetupNames.GetValueOrDefault(id, id), tokens));
        }

        // The chat is the user's text and the agent's: the raw parts say whose each is.
        var userChat = UserChat(raw);
        if (chat > 0 && userChat is null)
            return null;
        var user = Math.Min(userChat ?? 0, chat);
        if (user > 0)
            parts[SessionContextBreakdownEstimator.User] = parts.GetValueOrDefault(SessionContextBreakdownEstimator.User) + user;
        if (chat - user > 0)
            parts[SessionContextBreakdownEstimator.Agent] = parts.GetValueOrDefault(SessionContextBreakdownEstimator.Agent) + chat - user;

        // What the last call wrote isn't in the next call's prompt yet: it's the agent's.
        return new ContextSplit { Parts = parts, Setup = setup, Remainder = SessionContextBreakdownEstimator.Agent, Items = items };
    }

    /// <summary>A bucket's biggest items that name the message part they are (<c>ref.messageID</c>, <c>ref.partID</c>); others are left out.</summary>
    private static IEnumerable<ContextSplitItem> ItemsOf(JsonElement bucket)
    {
        if (!bucket.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            yield break;

        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("tokens", out var tokens) || !tokens.TryGetInt32(out var count) || count <= 0
                || !item.TryGetProperty("ref", out var reference) || reference.ValueKind != JsonValueKind.Object)
                continue;
            var messageId = reference.TryGetProperty("messageID", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
            var partId = reference.TryGetProperty("partID", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            if (messageId is not null || partId is not null)
                yield return new ContextSplitItem(messageId, partId, count);
        }
    }

    /// <summary>The tokens of the user's chat text, or null when the raw parts aren't there.</summary>
    private static int? UserChat(JsonElement? raw)
    {
        if (raw is not { ValueKind: JsonValueKind.Object } root)
            return null;
        if (root.TryGetProperty("data", out var data))
            root = data;
        if (!root.TryGetProperty("parts", out var parts) || parts.ValueKind != JsonValueKind.Array)
            return null;

        var user = 0;
        foreach (var part in parts.EnumerateArray())
        {
            if (part.TryGetProperty("category", out var category) && category.GetString() == "chat"
                && part.TryGetProperty("role", out var role) && role.GetString() == "user"
                && part.TryGetProperty("tokens", out var tokens) && tokens.TryGetInt32(out var count))
                user += count;
        }

        return user;
    }
}
