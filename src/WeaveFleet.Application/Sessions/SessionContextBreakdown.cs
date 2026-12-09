using System.Text.Json;
using WeaveFleet.Application.Sessions.History;
using WeaveFleet.Domain.Harnesses;

namespace WeaveFleet.Application.Sessions;

/// <summary>One part of what fills a session's context.</summary>
/// <param name="Key"><c>setup</c>, <c>user</c>, <c>agent</c>, <c>tools</c> or <c>summary</c>.</param>
/// <param name="Tokens">Its size in tokens.</param>
/// <param name="Estimated">Whether Fleet estimated it (true) or the harness gave it (false).</param>
/// <param name="Rows">What the part is made of, when the harness names it (the setup's system prompt, tools, skills…); null when it doesn't.</param>
public sealed record ContextBreakdownPart(string Key, int Tokens, bool Estimated, IReadOnlyList<ContextBreakdownRow>? Rows = null);

/// <summary>One named piece of a part, such as "MCP tools" in the setup.</summary>
public sealed record ContextBreakdownRow(string Name, int Tokens);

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

    /// <summary>
    /// The breakdown of <paramref name="used"/> tokens. Without a <paramref name="split"/> everything is estimated from the
    /// transcript; with one, what the harness measured is used as it gave it, and only what it left out is estimated.
    /// </summary>
    public static ContextBreakdown Estimate(string sessionId, int used, int? limit, int? compactsAt, IReadOnlyList<HarnessMessage> messages, ContextSplit? split = null)
    {
        var characters = Measure(messages);
        var free = limit is { } window ? Math.Max(0, window - used) : (int?)null;
        return split is null
            ? new ContextBreakdown(sessionId, used, limit, compactsAt, free, FromTranscript(used, characters))
            : new ContextBreakdown(sessionId, used, limit, compactsAt, free, FromSplit(used, characters, split));
    }

    private static List<ContextBreakdownPart> FromTranscript(int used, Dictionary<string, double> characters)
    {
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
        return parts;
    }

    /// <summary>
    /// The harness's figures as given, then added up to <paramref name="used"/>: a messages lump is divided by the
    /// transcript (and is about so much), a total bigger than the context is scaled down, a smaller one leaves the rest to
    /// <see cref="ContextSplit.Remainder"/>.
    /// </summary>
    private static List<ContextBreakdownPart> FromSplit(int used, Dictionary<string, double> characters, ContextSplit split)
    {
        var keys = new[] { User, Agent, Tools, Summary };
        var tokens = keys.ToDictionary(key => key, key => (double)split.Parts.GetValueOrDefault(key));
        var estimated = keys.ToDictionary(key => key, _ => false);
        var setup = split.Setup.Where(row => row.Tokens > 0).Select(row => (row.Name, Tokens: (double)row.Tokens)).ToList();

        if (split.Messages is > 0 and var lump)
        {
            // The harness says how much the conversation takes, not whose it is: the transcript says.
            var seen = characters.Values.Sum();
            foreach (var key in keys)
            {
                tokens[key] += seen > 0 ? lump * characters[key] / seen : key == Agent ? lump : 0;
                estimated[key] = true;
            }
        }
        else if (split.Messages is not null)
        {
            foreach (var key in keys)
                estimated[key] = true;
        }

        var total = tokens.Values.Sum() + setup.Sum(row => row.Tokens);
        if (total > used && total > 0)
        {
            var scale = used / total;
            foreach (var key in keys)
                tokens[key] *= scale;
            setup = setup.Select(row => (row.Name, row.Tokens * scale)).ToList();
            total = used;
        }

        var rest = used - total;
        var parts = new List<ContextBreakdownPart>();
        var assigned = 0;
        foreach (var key in keys)
        {
            var share = tokens[key] + (split.Remainder == key ? rest : 0);
            var rounded = Math.Min((int)Math.Round(share), used - assigned);
            assigned += rounded;
            parts.Add(new ContextBreakdownPart(key, rounded, estimated[key]));
        }

        var rows = new List<ContextBreakdownRow>();
        var rowsTotal = 0;
        foreach (var (name, rowTokens) in setup)
        {
            var rounded = Math.Min((int)Math.Round(rowTokens), used - assigned - rowsTotal);
            if (rounded <= 0)
                continue;
            rows.Add(new ContextBreakdownRow(name, rounded));
            rowsTotal += rounded;
        }

        // What nothing above names (the setup's share of the context, when the harness's own total is a little more) is the setup's too.
        var setupTokens = Math.Max(0, used - assigned);
        if (setupTokens > rowsTotal && rows.Count > 0)
            rows.Add(new ContextBreakdownRow("Everything else", setupTokens - rowsTotal));
        parts.Insert(0, new ContextBreakdownPart(Setup, setupTokens, false, rows.Count > 0 ? rows : null));
        return parts;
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
public sealed class SessionContextBreakdownReader(SessionContextService contexts, SessionHistory history, ISessionActivator activator)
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

        var split = await ReadSplitAsync(sessionId, ct).ConfigureAwait(false);
        return SessionContextBreakdownEstimator.Estimate(sessionId, used, context.Limit, context.CompactsAt, pages.SelectMany(p => p).ToList(), split);
    }

    /// <summary>What the session's harness says fills the context, or null when it can't or isn't running (Fleet estimates then).</summary>
    private async Task<ContextSplit?> ReadSplitAsync(string sessionId, CancellationToken ct)
    {
        try
        {
            var instance = await activator.ActivateToReadAsync(sessionId, ct).ConfigureAwait(false);
            return instance.IsSuccess ? await instance.Value.GetContextSplitAsync(ct).ConfigureAwait(false) : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            // The estimate is a good answer; a harness that fails to say more doesn't take it away.
            return null;
        }
    }
}
