using System.Text.Json;
using WeaveFleet.Application.Machines;
using WeaveFleet.Application.Sessions;
using WeaveFleet.Domain.Entities;
using WeaveFleet.Domain.Harnesses;
using WeaveFleet.Domain.Repositories;

namespace WeaveFleet.Application.McpViews;

/// <summary>
/// A view's tool call asks the user the first time in a session, whatever the session's permission level. At Ask and
/// Edits the harness asks already (an MCP tool is "anything else"), with the card naming the view; at Allow everything
/// it wouldn't, so Fleet asks itself, in the conversation, the way a canvas action asks (<see cref="MachineHandoffAsks"/>).
/// "Always" saves a rule in the session's Allowed list, so that tool of that view runs unasked from then on.
/// </summary>
public sealed class McpViewGate(
    MachineHandoffAsks asks,
    IUserPreferenceRepository preferences,
    ISessionRepository sessions,
    SessionPermissionRules rules,
    SessionActivityTracker activity)
{
    /// <summary>The tool name of the Allowed-list rule "Always" saves; its one pattern is <c>server:tool</c>.</summary>
    public const string RuleTool = "mcp_view";

    /// <summary>Null when the call may go to the harness; otherwise why not, which goes back to the view.</summary>
    public async Task<string?> AskFirstAsync(Session session, string server, string tool, JsonElement? arguments, CancellationToken ct)
    {
        var policy = await SessionPermissions.ResolveAsync(preferences, sessions, session).ConfigureAwait(false);
        if (policy.ReadOnly)
            return "This session only reads: a view can't call its server here.";
        // The user is there: it's their click in the view. At Ask and Edits the harness asks them itself.
        if (policy.Level != PermissionLevels.All)
            return null;

        var pattern = $"{server}:{tool}";
        if ((await rules.ListAsync(session.Id).ConfigureAwait(false)).Any(rule => rule.Tool == RuleTool && rule.Patterns.Contains(pattern)))
            return null;

        var input = arguments is { ValueKind: JsonValueKind.Object } args && args.EnumerateObject().Any() ? args.GetRawText() : null;
        var key = $"mcp-view:{server}:{tool}:{input}";
        if (!asks.IsWaiting(session.Id, key))
        {
            var ask = new PermissionAsk
            {
                Id = MachineHandoffAsks.McpViewIdPrefix + Guid.NewGuid().ToString("N"),
                SessionId = session.Id,
                Kind = PermissionKinds.Other,
                Tool = $"{server} · {tool}",
                Title = input,
                View = server,
                Always = [pattern],
            };
            // A view's call can come between turns: answered, the session goes back to what it was doing.
            var afterwards = activity.Get(session.Id)?.ActivityStatus is null or ActivityStatuses.Idle ? ActivityStatuses.Idle : ActivityStatuses.Busy;
            if (!asks.Ask(key, "mcp-view", ask, afterwards))
                return "Fleet couldn't ask you about this call: nothing serves the session right now.";
        }

        string? reply;
        while ((reply = await asks.NextAsync(session.Id, key, MachineHandoffAsks.Round, ct).ConfigureAwait(false)) is null)
        {
            // Still waiting: the view's request stays open until the user answers, the turn stops or the view goes.
        }

        switch (reply)
        {
            case PermissionReplies.Once:
                return null;
            case PermissionReplies.Always:
                await rules.AddAsync(session.Id, RuleTool, [pattern], ct).ConfigureAwait(false);
                return null;
            case PermissionReplies.Reject:
                return "The user said no to this call.";
            default:
                return "The ask ended before the user answered.";
        }
    }
}
