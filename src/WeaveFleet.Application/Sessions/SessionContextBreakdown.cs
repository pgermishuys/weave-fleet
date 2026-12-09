using System.Text.Json;
using WeaveFleet.Application.Sessions.History;
using WeaveFleet.Domain.Harnesses;

namespace WeaveFleet.Application.Sessions;

/// <summary>One part of what fills a session's context.</summary>
/// <param name="Key"><c>setup</c>, <c>user</c>, <c>agent</c>, <c>tools</c> or <c>summary</c>.</param>
/// <param name="Tokens">Its size in tokens.</param>
/// <param name="Estimated">Whether Fleet estimated it (true) or the harness gave it (false).</param>
public sealed record ContextBreakdownPart(string Key, int Tokens, bool Estimated);

/// <summary>
/// What fills a session's context, as <c>GET /api/sessions/{id}/context/breakdown</c> returns it. The parts add up to
/// <see cref="Used"/>, the harness's own total.
/// </summary>
public sealed record ContextBreakdown(
    string SessionId,
    int Used,
    int? Limit,
    int? CompactsAt,
    int? Free,
    IReadOnlyList<ContextBreakdownPart> Parts);

/// <summary>
/// Splits the harness's own context total into setup, the user's messages, the agent's replies, tool results and a
/// compaction summary. The transcript is estimated at about four characters a token, then scaled so the parts add up
/// to the total; setup is what the transcript doesn't account for.
/// </summary>
public static class SessionContextBreakdownEstimator
{
    public const string Setup = "setup";
    public const string User = "user";
    public const string Agent = "agent";
    public const string Tools = "tools";
    public const string Summary = "summary";

    private const double CharactersPerToken = 4;

    public static ContextBreakdown Estimate(string sessionId, int used, int? limit, int? compactsAt, IReadOnlyList<HarnessMessage> messages)
    {
        var characters = Measure(messages);
        var raw = characters.ToDictionary(pair => pair.Key, pair => pair.Value / CharactersPerToken);
        var seen = raw.Values.Sum();

        // The transcript can't be bigger than the whole context: scale it down, and setup is then nothing.
        var scale = seen > used && seen > 0 ? used / seen : 1;
        var parts = new List<ContextBreakdownPart>();
        var assigned = 0;
        foreach (var key in new[] { User, Agent, Tools, Summary })
        {
            var tokens = (int)Math.Round(raw[key] * scale);
            tokens = Math.Min(tokens, used - assigned);
            assigned += tokens;
            parts.Add(new ContextBreakdownPart(key, tokens, true));
        }

        parts.Insert(0, new ContextBreakdownPart(Setup, Math.Max(0, used - assigned), true));
        var free = limit is { } window ? Math.Max(0, window - used) : (int?)null;
        return new ContextBreakdown(sessionId, used, limit, compactsAt, free, parts);
    }

    /// <summary>The characters of each kind in what the model still reads: everything after the last compaction, and its summary.</summary>
    private static Dictionary<string, double> Measure(IReadOnlyList<HarnessMessage> messages)
    {
        var totals = new Dictionary<string, double> { [User] = 0, [Agent] = 0, [Tools] = 0, [Summary] = 0 };
        var lastCompaction = -1;
        for (var i = 0; i < messages.Count; i++)
            if (messages[i].Parts.Any(part => part is CompactionPart))
                lastCompaction = i;

        for (var i = Math.Max(0, lastCompaction); i < messages.Count; i++)
        {
            var message = messages[i];
            var isUser = string.Equals(message.Role, "user", StringComparison.OrdinalIgnoreCase);
            foreach (var part in message.Parts)
            {
                switch (part)
                {
                    case CompactionPart compaction:
                        totals[Summary] += compaction.Summary?.Length ?? 0;
                        break;
                    case TextPart text:
                        totals[isUser ? User : Agent] += text.Text.Length;
                        break;
                    case ToolUsePart tool:
                        totals[Tools] += tool.ToolName.Length + tool.Arguments.ToString().Length
                            + OutputLength(tool.Output) + (tool.Error?.Length ?? 0);
                        break;
                    case ToolResultPart result:
                        totals[Tools] += result.Content.Length;
                        break;
                }
            }
        }

        return totals;
    }

    private static int OutputLength(JsonElement? output) =>
        output is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } value
            ? value.ValueKind == JsonValueKind.String ? value.GetString()?.Length ?? 0 : value.GetRawText().Length
            : 0;
}

/// <summary>Reads a session's transcript and its context total and splits one by the other.</summary>
public sealed class SessionContextBreakdownReader(SessionContextService contexts, SessionHistory history)
{
    /// <summary>Pages of messages read at most; a session longer than this is estimated from its latest part.</summary>
    private const int MaxPages = 40;

    /// <summary>The breakdown, or null when the harness hasn't measured the context yet (no call, or just compacted).</summary>
    public async Task<ContextBreakdown?> GetAsync(string sessionId, CancellationToken ct = default)
    {
        if (await contexts.GetAsync(sessionId, ct).ConfigureAwait(false) is not { Used: { } used } context)
            return null;

        var pages = new List<IReadOnlyList<HarnessMessage>>();
        string? before = null;
        for (var i = 0; i < MaxPages; i++)
        {
            var result = await history.GetSessionMessagesAsync(sessionId, before is null ? null : new MessageQuery(null, before), ct)
                .ConfigureAwait(false);
            if (result.IsFailure)
                break;
            var page = result.Value;
            pages.Insert(0, page.Messages);
            if (!page.HasMore || page.Messages.Count == 0)
                break;
            before = page.Messages[0].Id;
        }

        return SessionContextBreakdownEstimator.Estimate(sessionId, used, context.Limit, context.CompactsAt, pages.SelectMany(p => p).ToList());
    }
}
