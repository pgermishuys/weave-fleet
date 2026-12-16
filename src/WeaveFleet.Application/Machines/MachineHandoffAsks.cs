using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using WeaveFleet.Application.Sessions;
using WeaveFleet.Domain.Harnesses;

namespace WeaveFleet.Application.Machines;

/// <summary>
/// The hand-offs waiting for the user's answer: an agent sends work to a machine set to Ask, and Fleet asks in the
/// conversation, the way a harness's permission ask shows (<c>permission.asked</c>, with <see cref="PermissionAsk.Handoff"/>
/// set). The tool call waits for the answer. Each wait is keyed by the call's own arguments, so the plugin asking again
/// every <see cref="Round"/> (OpenCode cuts a request held for about five minutes), or the agent calling again, finds the
/// same ask instead of raising a second. While one waits, the session waits on the user (<c>waiting_input</c>).
/// A wait ends when the user answers, the turn stops, the harness process goes away or Fleet shuts down.
/// </summary>
public sealed class MachineHandoffAsks
{
    /// <summary>What every ask Fleet raises for a hand-off starts with, so its answer comes here and not to a harness.</summary>
    public const string IdPrefix = "fleet-handoff-";

    /// <summary>What every ask Fleet raises for a canvas action starts with (<c>fleet_canvas_act</c> on an action that asks).</summary>
    public const string CanvasActionIdPrefix = "fleet-canvas-act-";

    /// <summary>What every ask Fleet raises for a view's tool call starts with (views from MCP tools, <c>McpViewService</c>).</summary>
    public const string McpViewIdPrefix = "fleet-mcp-view-";

    public static readonly TimeSpan Round = TimeSpan.FromSeconds(50);

    public static readonly TimeSpan Cap = TimeSpan.FromHours(24);

    private sealed record Wait(PermissionAsk Ask, string MachineId, DateTimeOffset Expires, string Afterwards = ActivityStatuses.Busy)
    {
        public TaskCompletionSource<string> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly ConcurrentDictionary<(string Session, string Key), Wait> _waits = new();

    // The sessions on other machines each session here started or messaged: messaging them again doesn't ask. In memory
    // only, so after a restart the first message asks again.
    private readonly ConcurrentDictionary<(string Caller, string Machine, string Session), byte> _granted = new();
    private readonly FleetSessionEvents _events;
    private readonly SessionActivityTracker _activity;
    private readonly TimeProvider _clock;

    public MachineHandoffAsks(FleetSessionEvents events, SessionActivityTracker activity, TimeProvider clock, IHostApplicationLifetime? lifetime = null)
    {
        _events = events;
        _activity = activity;
        _clock = clock;
        lifetime?.ApplicationStopping.Register(() =>
        {
            foreach (var wait in _waits.Values)
                End(wait, PermissionReplies.Gone);
        });
    }

    /// <summary>The machine setting an answer saves: Always for "Always for it", Never for "Not it"; null for once.</summary>
    public static string? SettingFor(string reply) => reply switch
    {
        PermissionReplies.Always => Domain.Entities.MachineAgentWork.Always,
        PermissionReplies.Reject => Domain.Entities.MachineAgentWork.Never,
        _ => null,
    };

    /// <summary>Whether <paramref name="askId"/> is an ask Fleet raised itself (for a hand-off or a canvas action), not a harness.</summary>
    public static bool Owns(string? askId) => askId?.StartsWith(IdPrefix, StringComparison.Ordinal) == true || IsCanvasAction(askId) || IsMcpView(askId);

    /// <summary>Whether <paramref name="askId"/> is an ask for a view's tool call: Always means "for this session", and saves no machine setting.</summary>
    public static bool IsMcpView(string? askId) => askId?.StartsWith(McpViewIdPrefix, StringComparison.Ordinal) == true;

    /// <summary>Whether <paramref name="askId"/> is an ask for a canvas action: Always means "for this session", and saves no machine setting.</summary>
    public static bool IsCanvasAction(string? askId) => askId?.StartsWith(CanvasActionIdPrefix, StringComparison.Ordinal) == true;

    /// <summary>Remembers that session <paramref name="caller"/> started or messaged <paramref name="sessionId"/> on the machine.</summary>
    public void Grant(string caller, string machineId, string sessionId) => _granted.TryAdd((caller, machineId, sessionId), 0);

    /// <summary>Remembers that session <paramref name="fromSessionId"/> on machine <paramref name="machineId"/> messaged <paramref name="receiver"/> here.</summary>
    public void Messaged(string receiver, string machineId, string fromSessionId) => _messagedBy.TryAdd((receiver, machineId, fromSessionId), 0);

    /// <summary>Whether session <paramref name="fromSessionId"/> on the machine messaged <paramref name="receiver"/> here: answering it is a reply, not new work.</summary>
    public bool HasMessaged(string receiver, string machineId, string fromSessionId) => _messagedBy.ContainsKey((receiver, machineId, fromSessionId));

    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string, string, string), byte> _messagedBy = new();

    /// <summary>Whether session <paramref name="caller"/> started or messaged <paramref name="sessionId"/> on the machine.</summary>
    public bool IsGranted(string caller, string machineId, string sessionId) => _granted.ContainsKey((caller, machineId, sessionId));

    /// <summary>Whether the call keyed <paramref name="key"/> already waits in the session.</summary>
    public bool IsWaiting(string sessionId, string key) => _waits.ContainsKey((sessionId, key));

    /// <summary>
    /// Shows <paramref name="ask"/> in its session and starts the wait for its answer. False when nothing serves the
    /// session, so nobody could see it.
    /// </summary>
    /// <param name="afterwards">The status the session goes back to once it's answered: busy for an agent's call that
    /// waits, or idle for an ask no turn waits on (a view's call between turns).</param>
    public bool Ask(string key, string machineId, PermissionAsk ask, string afterwards = ActivityStatuses.Busy)
    {
        var wait = new Wait(ask, machineId, _clock.GetUtcNow() + Cap, afterwards);
        if (!_waits.TryAdd((ask.SessionId, key), wait))
            return true;
        if (!_events.RaisePermissionAsked(ask))
        {
            _waits.TryRemove((ask.SessionId, key), out _);
            return false;
        }

        _events.RaiseStatus(ask.SessionId, ActivityStatuses.WaitingInput);
        return true;
    }

    /// <summary>
    /// The answer (<see cref="PermissionReplies"/>) when it comes within <paramref name="round"/>, or null when the call
    /// still waits. An answer ends the wait. A call that goes away ends it too, as <see cref="PermissionReplies.Gone"/>:
    /// the turn stopped, and the card goes with it.
    /// </summary>
    public async Task<string?> NextAsync(string sessionId, string key, TimeSpan round, CancellationToken ct)
    {
        if (!_waits.TryGetValue((sessionId, key), out var wait))
            return PermissionReplies.Gone;

        var left = wait.Expires - _clock.GetUtcNow();
        try
        {
            if (left > TimeSpan.Zero)
                await Task.WhenAny(wait.Answer.Task, Task.Delay(left < round ? left : round, _clock, ct)).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException)
        {
            End(wait, PermissionReplies.Gone);
            _waits.TryRemove((sessionId, key), out _);
            throw;
        }

        if (_clock.GetUtcNow() >= wait.Expires)
            End(wait, PermissionReplies.Gone);
        if (!wait.Answer.Task.IsCompleted)
            return null;

        _waits.TryRemove((sessionId, key), out _);
        return await wait.Answer.Task.ConfigureAwait(false);
    }

    /// <summary>
    /// The user's answer to ask <paramref name="askId"/> in session <paramref name="sessionId"/>: the machine it's about,
    /// or null when no such ask waits (answered already, or gone).
    /// </summary>
    public (string MachineId, string Name)? Answer(string sessionId, string askId, string reply)
    {
        var wait = _waits.Values.FirstOrDefault(wait => wait.Ask.SessionId == sessionId && wait.Ask.Id == askId);
        return wait is not null && End(wait, reply) ? (wait.MachineId, wait.Ask.Handoff?.Machine ?? wait.MachineId) : null;
    }

    /// <summary>Ends every wait in the session: the user stopped the turn, or its harness process went away.</summary>
    public void EndAll(string sessionId)
    {
        foreach (var (key, wait) in _waits.Where(pair => pair.Key.Session == sessionId).ToList())
        {
            End(wait, PermissionReplies.Gone);
            _waits.TryRemove(key, out _);
        }
    }

    /// <summary>
    /// Settles the wait with <paramref name="reply"/>, once: its card goes, and the session works again unless another
    /// ask still waits there.
    /// </summary>
    private bool End(Wait wait, string reply)
    {
        if (!wait.Answer.TrySetResult(reply))
            return false;

        var session = wait.Ask.SessionId;
        _events.RaisePermissionReplied(wait.Ask, reply);
        // Only over Fleet's own status: whatever the harness said since is newer.
        if (!_waits.Values.Any(other => other != wait && other.Ask.SessionId == session && !other.Answer.Task.IsCompleted)
            && _activity.Get(session)?.ActivityStatus == ActivityStatuses.WaitingInput)
        {
            _events.RaiseStatus(session, wait.Afterwards);
        }

        return true;
    }
}
