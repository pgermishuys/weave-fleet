using System.Text.Json.Nodes;
using WeaveFleet.Application.Configuration;
using WeaveFleet.Application.Machines;
using WeaveFleet.Application.Sessions;
using WeaveFleet.Domain.Entities;
using WeaveFleet.Domain.Harnesses;
using WeaveFleet.Domain.Repositories;

namespace WeaveFleet.Application.Canvases;

/// <summary>
/// Asks the user before an agent runs a canvas action that declares <see cref="CanvasAction.Asks"/>. The ask shows in the
/// conversation like a harness's permission ask, and the tool call waits for the answer the way a hand-off does
/// (<see cref="MachineHandoffAsks"/>): the plugin or <c>FleetToolCalls</c> calls again each round. The user's own click never comes here.
/// "Always" lets that action run unasked on that canvas for the rest of this Fleet's run.
/// </summary>
public sealed class CanvasActionGate(MachineHandoffAsks asks, ISessionRepository sessions, IUserPreferenceRepository preferences)
{
    /// <summary>Null when the call may run; otherwise what to hand back to the agent instead.</summary>
    public async Task<CanvasResult<CanvasToolOutput>?> AskFirstAsync(
        string sessionId, Canvas canvas, CanvasAction action, JsonNode? input, CancellationToken ct)
    {
        if (!action.Asks || asks.IsGranted(sessionId, GrantScope(canvas), action.Name))
            return null;

        var key = $"canvas-act:{canvas.Id}:{action.Name}:{input?.ToJsonString()}";
        var name = CanvasText.CanvasName(canvas);
        if (!asks.IsWaiting(sessionId, key))
        {
            if (await sessions.GetByIdAsync(sessionId).ConfigureAwait(false) is { } session
                && await SessionPermissions.IsUnattendedAsync(sessions, session).ConfigureAwait(false))
            {
                var setting = await preferences.GetAsync(SessionPermissions.UnattendedKey).ConfigureAwait(false);
                if (UnattendedPermissions.IsKnown(setting) && setting == UnattendedPermissions.Deny)
                    return Refused($"Fleet asks the user before {action.Name} on {name}, and this run has nobody watching it: its permission settings refuse anything that would need asking. Do without it, or stop and say what you needed.");
            }

            var ask = new PermissionAsk
            {
                Id = MachineHandoffAsks.CanvasActionIdPrefix + Guid.NewGuid().ToString("N"),
                SessionId = sessionId,
                Kind = PermissionKinds.Other,
                Tool = "fleet_canvas_act",
                Title = $"{action.Title} · {canvas.Title}",
                Detail = $"{action.Description}{(input is null ? "" : "\n\n" + input.ToJsonString())}",
            };
            if (!asks.Ask(key, "canvas", ask))
                return Refused($"Fleet couldn't ask the user about {action.Name} on {name}: nothing serves this session right now.");
        }

        return await asks.NextAsync(sessionId, key, MachineHandoffAsks.Round, ct).ConfigureAwait(false) switch
        {
            null => CanvasResult.Ok(new CanvasToolOutput("Waiting for the user", MachineHandoffBridge.StillWaitingMessage, Choice: PageChoiceOutput.StillWaiting)),
            PermissionReplies.Once => null,
            PermissionReplies.Always => Grant(sessionId, canvas, action),
            PermissionReplies.Reject => Refused($"The user said no to {action.Name} on {name}. Don't do it; carry on without it, or ask them what they'd like."),
            _ => Refused($"The user didn't answer about {action.Name} on {name}: the ask ended with the turn. Ask them in your reply."),
        };
    }

    private CanvasResult<CanvasToolOutput>? Grant(string sessionId, Canvas canvas, CanvasAction action)
    {
        asks.Grant(sessionId, GrantScope(canvas), action.Name);
        return null;
    }

    private static string GrantScope(Canvas canvas) => "canvas:" + canvas.Id;

    private static CanvasResult<CanvasToolOutput> Refused(string message)
        => CanvasResult.Fail<CanvasToolOutput>(CanvasErrorKind.Refused, message);
}
