using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using WeaveFleet.Application.FleetTools;
using WeaveFleet.Domain.Events;
using WeaveFleet.Domain.Harnesses;
using WeaveFleet.Domain.Identity;

namespace WeaveFleet.Infrastructure.Harnesses.Acp;

/// <summary>
/// Turns an ACP agent's <c>session/update</c>s into Fleet's harness events, and keeps the conversation they build so the
/// session can show it again (<see cref="Messages"/>), including after <c>session/load</c> replays it. A turn is one
/// assistant message per step, as the other harnesses send them: text and thinking grow in place, each tool call is a part
/// that moves from running to done, and text or thinking after a call starts the next message (Fleet draws a message's
/// text above its calls, so a reply kept in the message of the calls it follows would show above them).
/// The agent's <c>_fleet/fusion</c> notifications (HydraFusion passes) become tool rows named <see cref="PassTool"/>, and a
/// turn's workflow and credits one row named <see cref="TurnTool"/> at its head. What a turn used comes as a step-finish
/// part (<see cref="Usage"/>), which is where Fleet reads the session's tokens from. Messages have ascending ids, as the
/// other harnesses' do, and a prompt keeps the id Fleet gave it: the client places a message by its id.
/// </summary>
/// <param name="fleetToolCall">
/// What Fleet's MCP server kept about one of its own tool calls (the card's title, and the canvas, screenshot or page it
/// made), by the tool's name and the arguments the agent called it with; null when it kept nothing.
/// </param>
/// <param name="model">The model the session runs on now, for its context reports.</param>
internal sealed class AcpMapper(string sessionId, Func<string, JsonElement, FleetToolCallRecord?>? fleetToolCall = null, Func<string?>? model = null)
{
    /// <summary>
    /// How full Copilot lets the context get before it compacts it in the background: the SDK's default
    /// (<c>InfiniteSessions.BackgroundCompactionThreshold</c>), which weave-copilot leaves as it is.
    /// </summary>
    internal const double CompactsAtShare = 0.80;

    /// <summary>The tool name a HydraFusion pass is shown under; the client draws it as a row of its own.</summary>
    internal const string PassTool = "hydrafusion_pass";

    /// <summary>The tool name of a turn's summary row: the workflow it ran (Single, Cascade, Critique) and the credits it cost.</summary>
    internal const string TurnTool = "copilot_turn";

    // A steer comes in on the request thread while the read loop is mapping updates.
    private readonly Lock _lock = new();
    private readonly List<HarnessMessage> _history = [];
    private readonly List<MessagePart> _parts = [];
    private readonly Dictionary<string, int> _tools = [];
    // The arguments each call to one of Fleet's tools was sent with, before Fleet adds a path or a description for the row.
    private readonly Dictionary<string, JsonElement> _arguments = [];
    private readonly HashSet<string> _closedCalls = [];
    // What each running edit call said it does to its files (its diff blocks), which an agent may send only when the call
    // starts (weave-copilot does): files.written carries them when the call completes.
    private readonly Dictionary<string, IReadOnlyList<FileChange>> _changes = [];
    // Calls a steer left running in the message it closed: message id and where that message sits in the history.
    private readonly Dictionary<string, (string MessageId, int HistoryIndex)> _detached = [];
    private IReadOnlyList<TodoEntry> _todos = [];
    private readonly StringBuilder _open = new();
    private string? _openKind;
    private string? _openPartId;
    private string? _assistantId;
    private DateTimeOffset _assistantAt;
    private string? _assistantModel;     // the session's model when the answer began (Copilot names none per message)
    // The Fleet prompt the running turn answers, which its replies name as their parent, so a session waiting on that
    // prompt (notifyWhenDone) knows which turn is its. Null for a turn Copilot goes on with by itself.
    private string? _promptId;
    private bool _userOpen;
    private int _partCount;
    private int _stepCount;
    private bool _turnRow;
    // Dividers that came while a turn's message is open: they go into the history after it, where their ids put them.
    private readonly List<HarnessMessage> _dividers = [];
    private bool _replaying;
    // While a conversation replays: the key of the user message or shell command the replay has reached, and how many
    // messages have taken an id from it so far.
    private (long At, string Id, int Count)? _key;
    // The id Fleet gave the shell command it just sent, for the "started" notification that comes back for it.
    private string? _nextShellId;
    private readonly Dictionary<string, ShellRun> _shells = [];

    /// <summary>A user's shell command: the message it shows as, and where that message sits in the history.</summary>
    private sealed record ShellRun(string MessageId, string Command, long At, int HistoryIndex, StringBuilder Output);

    /// <summary>
    /// Whether the agent is replaying a conversation it already has (<c>session/load</c>). A replayed message takes a stable id
    /// from the key the agent gave its user message (<c>_meta.fleetKey</c>), so it has the same id on every load, and the same
    /// as the one the agent named when it forked; a live message takes a fresh one.
    /// </summary>
    internal bool Replaying
    {
        set
        {
            lock (_lock)
            {
                _replaying = value;
                _key = null;
            }
        }
    }

    /// <summary>The id Fleet gave the next shell command, which its <c>started</c> notification will show it under.</summary>
    internal void ExpectShell(string? messageId) { lock (_lock) _nextShellId = messageId; }

    /// <summary>Maps a <c>_fleet/shell_command</c> notification: a user's shell command started, printed, or ended.</summary>
    internal IReadOnlyList<HarnessEvent> ShellCommand(JsonElement p) { lock (_lock) return ShellCommandCore(p); }

    /// <summary>The agent's todo list as last reported (<c>plan</c> updates), including while a loaded conversation replays.</summary>
    internal IReadOnlyList<TodoEntry> Todos() { lock (_lock) return _todos; }

    /// <summary>The conversation so far, oldest first, with the turn still running as its last message.</summary>
    internal IReadOnlyList<HarnessMessage> Messages() { lock (_lock) return [.. MessagesCore()]; }

    /// <summary>
    /// The user's prompt, which starts a turn, under the id Fleet gave it (<paramref name="messageId"/>); the turn's
    /// replies name it as their parent. Mid-turn (a <paramref name="steer"/>) it closes the message in progress: that
    /// message is completed and its calls still running are settled, so none of them reads as running forever. A steer
    /// joins the turn under way, whose replies still answer the prompt that started it.
    /// </summary>
    internal IReadOnlyList<HarnessEvent> UserPrompt(string text, IReadOnlyList<HarnessAttachment>? images = null, string? messageId = null, bool steer = false)
    {
        lock (_lock) return UserPromptCore(text, images, messageId, steer);
    }

    /// <summary>Maps one <c>session/update</c> body (<c>params.update</c>).</summary>
    internal IReadOnlyList<HarnessEvent> Update(JsonElement update) { lock (_lock) return UpdateCore(update); }

    /// <summary>Maps a <c>_fleet/fusion</c> notification: a pass started, or finished with its time and credits.</summary>
    internal IReadOnlyList<HarnessEvent> Fusion(JsonElement p) { lock (_lock) return FusionCore(p); }

    /// <summary>
    /// Maps a <c>_fleet/compaction</c> notification. Its start and failure are Fleet's own context events; its end adds a
    /// divider, a message of its own after the turn's message when one is open (an automatic compaction can end while
    /// the turn's answer is still streaming, or after it).
    /// </summary>
    internal IReadOnlyList<HarnessEvent> Compaction(JsonElement p) { lock (_lock) return CompactionCore(p); }

    /// <summary>What the finished turn used (the prompt result's <c>usage</c>): its tokens, and credits when Copilot reported them.</summary>
    internal IReadOnlyList<HarnessEvent> Usage(JsonElement usage) { lock (_lock) return UsageCore(usage); }

    /// <summary>The turn is over: its message is complete, and the session is idle.</summary>
    internal IReadOnlyList<HarnessEvent> EndTurn(string? stopReason) { lock (_lock) return EndTurnCore(stopReason); }

    /// <summary>The turn failed, in words the user can read: a failure card, then idle.</summary>
    internal IReadOnlyList<HarnessEvent> Fail(string message) { lock (_lock) return FailCore(message); }

    /// <summary>The conversation so far, oldest first, with the turn still running as its last message.</summary>
    private List<HarnessMessage> MessagesCore() => _assistantId is null ? _history : [.. _history, Assistant(), .. _dividers];

    private List<HarnessEvent> UserPromptCore(string text, IReadOnlyList<HarnessAttachment>? images, string? messageId, bool steer)
    {
        var events = new List<HarnessEvent>();
        // A call still running goes on running after a steer (Copilot moves a shell command to the background).
        CloseStep(events);
        _turnRow = false;
        if (!steer)
            _promptId = messageId;
        AddUser(text, images, messageId);
        _userOpen = false;
        return events;
    }

    /// <summary>
    /// Completes the message in progress and keeps it in the history. A call still running in it stays as it is and takes
    /// the result the agent reports later, in that message; the rest are finished.
    /// </summary>
    private void CloseStep(List<HarnessEvent> events)
    {
        if (_assistantId is not { } id)
            return;
        var historyIndex = _history.Count;
        foreach (var part in _parts.OfType<ToolUsePart>())
        {
            if (part.State is ToolUseState.Pending or ToolUseState.Running)
                _detached[part.ToolCallId] = (id, historyIndex);
            else
                _closedCalls.Add(part.ToolCallId);
        }

        events.Add(Event(EventTypes.MessageUpdated, Lifecycle(id, completed: true)));
        CommitAssistant();
    }

    /// <summary>Maps one <c>session/update</c> body (<c>params.update</c>).</summary>
    private List<HarnessEvent> UpdateCore(JsonElement update)
    {
        var events = new List<HarnessEvent>();
        switch (Str(update, "sessionUpdate"))
        {
            case "user_message_chunk":
                if (!_userOpen)
                {
                    CommitAssistant();
                    _turnRow = false;
                    SetKey(update);
                    AddUser("");
                    _userOpen = true;
                }

                AppendToUser(ChunkText(update));
                break;
            case "agent_message_chunk":
                Chunk(events, "text", ChunkText(update));
                break;
            case "agent_thought_chunk":
                Chunk(events, "reasoning", ChunkText(update));
                break;
            case "tool_call":
            case "tool_call_update":
                Tool(events, update);
                break;
            case "plan":
                Plan(events, update);
                break;
            case "usage_update" when ContextUsage(update) is { } usage:
                events.Add(usage);
                break;
        }

        return events;
    }

    /// <summary>
    /// A <c>usage_update</c>: the tokens in the context (<c>used</c>) and the model's window (<c>size</c>). weave-copilot sends
    /// one before each model call with only the total, so the whole count is the call's input, marked
    /// <see cref="ContextCall.TotalOnly"/>; and one after each of the main agent's calls with the call's own split in
    /// <c>_meta.call</c> (input and output counting the cached and the reasoning, as Copilot counts them).
    /// </summary>
    private HarnessEvent? ContextUsage(JsonElement update)
    {
        ReadContextSplit(update);
        var used = Number(update, "used");
        int? limit = Number(update, "size") is > 0 and var size ? (int)size : null;
        if (used is not >= 0 && limit is null)
            return null;
        return ContextEvents.Usage(new ContextUsageReport
        {
            Call = SplitCall(update) ?? (used is >= 0 and var tokens ? new ContextCall { Input = (int)tokens, TotalOnly = true } : null),
            Limit = limit,
            CompactsAt = limit is { } window ? (int)(window * CompactsAtShare) : null,
            ModelId = model?.Invoke(),
            ProviderId = "copilot",
        }, sessionId);
    }

    /// <summary>
    /// What the context was last said to be made of: a <c>usage_update</c> from a weave-copilot that passes the SDK's
    /// <c>systemTokens</c>, <c>toolDefinitionsTokens</c> and <c>conversationTokens</c>. Null until one does (an older
    /// weave-copilot never does, and the breakdown is then estimated).
    /// </summary>
    public ContextSplit? ContextSplit { get; private set; }

    private void ReadContextSplit(JsonElement update)
    {
        var system = Number(update, "systemTokens");
        var tools = Number(update, "toolDefinitionsTokens");
        var conversation = Number(update, "conversationTokens");
        if (system is null && tools is null && conversation is null)
            return;

        var setup = new List<ContextSetupRow>();
        if (system is > 0) setup.Add(new ContextSetupRow("System message", (int)system));
        if (tools is > 0) setup.Add(new ContextSetupRow("Tool definitions", (int)tools));
        // What the conversation grew by since (the last reply, a tool's result) is the conversation's too, and mostly the agent's.
        ContextSplit = new ContextSplit { Messages = (int)Math.Max(0, conversation ?? 0), Setup = setup, Remainder = "agent" };
    }

    /// <summary>
    /// The view an MCP tool returned, as the metadata Fleet's card reads (<c>mcpApp</c>: the server, its <c>ui://</c>
    /// resource and the result the view gets), from weave-copilot's <c>_meta.uiResource</c>; null for any other call.
    /// The view's HTML isn't kept here: the card reads it through the session (<c>_fleet/mcp_app/read</c>). The result the
    /// view gets is the tool's own (<c>_meta.mcpResult</c>) when the agent passes it, else its text.
    /// </summary>
    internal static JsonElement? McpAppMetadata(JsonElement update, string? output)
    {
        if (!update.TryGetProperty("_meta", out var meta) || meta.ValueKind != JsonValueKind.Object
            || !meta.TryGetProperty("uiResource", out var ui) || ui.ValueKind != JsonValueKind.Object
            || Str(ui, "server") is not { Length: > 0 } server || Str(ui, "uri") is not { } uri || !uri.StartsWith("ui://", StringComparison.Ordinal))
        {
            return null;
        }

        var app = new JsonObject { ["server"] = server, ["resourceUri"] = uri };
        // The tool's own result (MCP blocks, structuredContent, _meta), when the agent passes it (_meta.mcpResult).
        // A result too large to pass (omitted: "tooLarge") falls back to the text.
        if (meta.TryGetProperty("mcpResult", out var result) && result.ValueKind == JsonValueKind.Object && Str(result, "omitted") is null)
        {
            app["content"] = result.TryGetProperty("content", out var blocks) && blocks.ValueKind == JsonValueKind.Array
                ? JsonNode.Parse(blocks.GetRawText())
                : new JsonArray();
            if (result.TryGetProperty("structuredContent", out var structured) && structured.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                app["structuredContent"] = JsonNode.Parse(structured.GetRawText());
            if (result.TryGetProperty("_meta", out var resultMeta) && resultMeta.ValueKind == JsonValueKind.Object)
                app["meta"] = JsonNode.Parse(resultMeta.GetRawText());
            return Json(new JsonObject { ["mcpApp"] = app });
        }

        // Otherwise the result's text, which is what the model read.
        var text = update.TryGetProperty("rawOutput", out var raw) && raw.ValueKind == JsonValueKind.Object && Str(raw, "content") is { } content
            ? content
            : output;
        app["content"] = text is null ? new JsonArray() : new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text });
        return Json(new JsonObject { ["mcpApp"] = app });
    }

    /// <summary>The call's tokens in <c>_meta.call</c>, each counted once; null when the update has none.</summary>
    private static ContextCall? SplitCall(JsonElement update)
    {
        if (!update.TryGetProperty("_meta", out var meta) || meta.ValueKind != JsonValueKind.Object
            || !meta.TryGetProperty("call", out var call) || call.ValueKind != JsonValueKind.Object)
            return null;
        int Count(string name) => (int)Math.Max(0, Number(call, name) ?? 0);
        return new ContextCall
        {
            Input = Math.Max(0, Count("input") - Count("cacheRead") - Count("cacheWrite")),
            CacheRead = Count("cacheRead"),
            CacheWrite = Count("cacheWrite"),
            Output = Math.Max(0, Count("output") - Count("reasoning")),
            Reasoning = Count("reasoning"),
        };
    }

    /// <summary>
    /// Maps a <c>_fleet/fusion</c> notification: the route chosen or the turn finished (the turn row), or a pass started or
    /// finished with its time, credits and verdict (a pass row).
    /// </summary>
    private List<HarnessEvent> FusionCore(JsonElement p)
    {
        var kind = Str(p, "event");
        var events = new List<HarnessEvent>();
        if (kind is "resolved" or "completed")
        {
            TurnRow(events, p, finished: kind == "completed");
            return events;
        }

        if (kind is not ("phase_started" or "phase_completed"))
            return [];

        var done = kind == "phase_completed";
        var input = new JsonObject
        {
            ["pattern"] = Str(p, "pattern"),
            ["role"] = Str(p, "role") ?? Str(p, "phase"),
            ["model"] = Str(p, "model"),
        };
        if (done && Number(p, "durationMs") is { } millis)
            input["durationMs"] = (long)millis;
        if (done && Number(p, "credits") is { } spent)
            input["credits"] = Math.Round(spent, 2);
        if (Str(p, "verdict") is { } verdict)
            input["verdict"] = verdict;
        if (Str(p, "reason") is { } reason)
            input["reason"] = reason;

        var index = Number(p, "index") is { } n ? (int)n : _tools.Count;
        var failed = done && Str(p, "status") is { } status && status is not ("succeeded" or "completed" or "skipped");
        ToolInvocationState state = !done ? new ToolRunningState { Input = Json(input) }
            : failed ? new ToolErrorState { Input = Json(input), Error = Str(p, "reason") ?? Str(p, "status") }
            : new ToolCompletedState { Input = Json(input), Title = Str(p, "role") };
        UpsertTool(events, $"fusion-{index}", PassTool, input, state, done ? (failed ? ToolUseState.Error : ToolUseState.Completed) : ToolUseState.Running,
            failed ? Str(p, "reason") ?? Str(p, "status") : null);
        return events;
    }

    /// <summary>The turn's row: running once the route is chosen (workflow and models), finished with its credits and requests.</summary>
    private void TurnRow(List<HarnessEvent> events, JsonElement p, bool finished)
    {
        var input = new JsonObject { ["pattern"] = Str(p, "pattern"), ["model"] = Str(p, "model") };
        if (Str(p, "hint") is { } hint)
            input["hint"] = hint;
        if (finished)
        {
            if (Number(p, "totalCredits") is { } credits)
                input["credits"] = Math.Round(credits, 2);
            if (Number(p, "requests") is { } requests)
                input["requests"] = (long)requests;
            if (Number(p, "durationMs") is { } millis)
                input["durationMs"] = (long)millis;
            if (Str(p, "degradedReason") is { } degraded)
                input["degraded"] = degraded;
        }

        var failed = finished && Str(p, "status") is "failed" or "error";
        ToolInvocationState state = !finished ? new ToolRunningState { Input = Json(input) }
            : failed ? new ToolErrorState { Input = Json(input), Error = Str(p, "status") }
            : new ToolCompletedState { Input = Json(input), Title = Str(p, "pattern") };
        _turnRow = true;
        UpsertTool(events, "fusion-turn", TurnTool, input, state, !finished ? ToolUseState.Running : failed ? ToolUseState.Error : ToolUseState.Completed);
    }

    private List<HarnessEvent> CompactionCore(JsonElement p)
    {
        // Copilot says "auto" for any compaction it began itself.
        var trigger = Str(p, "trigger") switch
        {
            "manual" => ContextCompactionTriggers.Manual,
            "auto" => ContextCompactionTriggers.Auto,
            _ => null,
        };
        switch (Str(p, "phase"))
        {
            case "started":
                return [ContextEvents.Compaction(ContextCompactionPhases.Started, sessionId, trigger, fleetSessionId: sessionId)];
            case "failed":
                return [ContextEvents.Compaction(ContextCompactionPhases.Failed, sessionId, trigger, Str(p, "error") ?? "Copilot couldn't compact the session.", sessionId)];
            case "ended":
                break;
            default:
                return [];
        }

        // Replayed, it takes the next id from the key the replay has reached, so it stays in place among the stable ids.
        var id = NextId();
        var summary = Str(p, "summary")?.Trim();
        var divider = new CompactionPart(
            trigger, Number(p, "tokensBefore") is { } before ? (int)before : null, Number(p, "tokensAfter") is { } after ? (int)after : null,
            string.IsNullOrEmpty(summary) ? null : summary)
        {
            PartId = $"{id}-compaction",
        };
        var message = new HarnessMessage { Id = id, Role = "assistant", Parts = [divider], Timestamp = DateTimeOffset.UtcNow };
        // Behind the turn's message while it is open (the ids already say so); in place when nothing is open.
        (_assistantId is null ? _history : _dividers).Add(message);

        var at = message.Timestamp.ToUnixTimeMilliseconds();
        var part = Events.SessionSnapshotBuilder.CompactionEventPart(divider, sessionId, id, 0);
        return
        [
            ContextEvents.Compaction(ContextCompactionPhases.Ended, sessionId, trigger, fleetSessionId: sessionId),
            Event(EventTypes.MessageUpdated, JsonSerializer.SerializeToElement(
                new MessageLifecyclePayload
                {
                    Info = new MessageEventInfo { Id = id, Role = "assistant", SessionId = sessionId, Time = new MessageEventTime { Created = at, Completed = at } },
                    Parts = [part],
                },
                InfrastructureJsonContext.Default.MessageLifecyclePayload)),
            PartEvent(part),
        ];
    }

    /// <summary>
    /// A step-finish part with the turn's tokens, which the session's totals and the status bar add up. A turn that cost
    /// credits and has no HydraFusion row yet (a plain model) gets the same row, with only its credits.
    /// </summary>
    private List<HarnessEvent> UsageCore(JsonElement usage)
    {
        var events = new List<HarnessEvent>();
        var input = Number(usage, "inputTokens") ?? 0;
        var thought = Number(usage, "thoughtTokens") ?? 0;
        var output = Number(usage, "outputTokens") ?? 0;
        if (input + output <= 0)
            return events;

        if (!_turnRow && Number(usage, "credits") is > 0 and var credits)
            TurnRow(events, Json(new JsonObject { ["totalCredits"] = credits }), finished: true);

        EnsureAssistant(events);
        var index = _stepCount++;
        var part = new StepFinishPart(index, "stop", 0, input, Math.Max(0, output - thought), thought, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        _parts.Add(part);
        events.Add(PartEvent(new StepFinishedMessageEventPart
        {
            Id = $"{_assistantId}-step-finish-{index}", SessionId = sessionId, MessageId = _assistantId!, Index = index, Reason = part.Reason, Cost = 0,
            Tokens = new MessageTokenUsage { Input = part.TokensInput, Output = part.TokensOutput, Reasoning = part.TokensReasoning }, CompletedAt = part.CompletedAt,
        }));
        return events;
    }

    /// <summary>The turn is over: its message is complete, and the session is idle.</summary>
    private List<HarnessEvent> EndTurnCore(string? stopReason)
    {
        var events = new List<HarnessEvent>();
        var ended = stopReason == "cancelled" ? "Stopped before it finished." : "The turn ended before this call did.";
        SettleTools(events, ended);
        SettleDetached(events, ended);
        if (_assistantId is { } id)
        {
            events.Add(Event(EventTypes.MessageUpdated, Lifecycle(id, completed: true)));
            CommitAssistant();
        }

        _closedCalls.Clear();
        _changes.Clear();
        _turnRow = false;
        _promptId = null;
        events.Add(Status(ActivityStatuses.Idle));
        return events;
    }

    /// <summary>The turn failed, in words the user can read: a failure card, then idle.</summary>
    private List<HarnessEvent> FailCore(string message)
    {
        var events = new List<HarnessEvent>();
        SettleTools(events, message);
        SettleDetached(events, message);
        events.Add(Event(EventTypes.SessionError, JsonSerializer.SerializeToElement(
            new TurnFailedPayload { SessionId = sessionId, MessageId = _assistantId, Error = new TurnError { Name = "AcpError", Message = message } },
            InfrastructureJsonContext.Default.TurnFailedPayload)));
        if (_assistantId is { } id)
        {
            events.Add(Event(EventTypes.MessageUpdated, Lifecycle(id, completed: true)));
            CommitAssistant();
        }

        _turnRow = false;
        _promptId = null;
        events.Add(Status(ActivityStatuses.Idle));
        return events;
    }

    internal HarnessEvent Status(string status) => Event(EventTypes.SessionStatus, JsonSerializer.SerializeToElement(
        new SessionStatusEventPayload { Status = new SessionStatusEventKind { Type = status } },
        InfrastructureJsonContext.Default.SessionStatusEventPayload));

    private void Chunk(List<HarnessEvent> events, string kind, string text)
    {
        _userOpen = false;
        if (text.Length == 0)
            return;

        if (_parts.Count > 0 && _parts[^1] is ToolUsePart)
            CloseStep(events);
        EnsureAssistant(events);
        if (_openKind == kind && _openPartId is { } open && PartIndex(open) >= 0)
        {
            _open.Append(text);
            _parts[PartIndex(open)] = Part(kind, _open.ToString(), open);
            events.Add(Event(EventTypes.MessagePartDelta, JsonSerializer.SerializeToElement(
                new MessagePartDeltaStreamedPayload { SessionId = sessionId, MessageId = _assistantId!, PartId = open, Field = "text", Delta = text },
                InfrastructureJsonContext.Default.MessagePartDeltaStreamedPayload)));
            return;
        }

        _openKind = kind;
        _openPartId = NextPartId();
        _open.Clear().Append(text);
        _parts.Add(Part(kind, text, _openPartId));
        events.Add(PartEvent(kind == "text"
            ? new TextMessageEventPart { Id = _openPartId, SessionId = sessionId, MessageId = _assistantId!, Text = text }
            : new ReasoningMessageEventPart { Id = _openPartId, SessionId = sessionId, MessageId = _assistantId!, Text = text }));
    }

    /// <summary>An ACP <c>plan</c> update carries the whole todo list each time; an empty one clears it.</summary>
    private void Plan(List<HarnessEvent> events, JsonElement update)
    {
        List<TodoEntry> items = [];
        if (update.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in entries.EnumerateArray())
            {
                if (Str(entry, "content") is not { Length: > 0 } content)
                    continue;
                items.Add(new TodoEntry { Content = content, Status = TodoStatuses.Normalize(Str(entry, "status")), Priority = Str(entry, "priority") });
            }
        }

        _todos = items;
        events.Add(Event(EventTypes.TodosReported, JsonSerializer.SerializeToElement(
            new TodosReportedPayload { SessionId = sessionId, Items = items }, InfrastructureJsonContext.Default.TodosReportedPayload)));
    }

    /// <summary>
    /// What an ask for tool call <paramref name="callId"/> should show first: the command it runs, from the request's own
    /// <c>rawInput</c> or else the call's earlier update (an ask can carry only the call's id), never the agent's title,
    /// which describes the command and can understate it. Null when the call isn't a command.
    /// </summary>
    internal string? CommandOf(JsonElement call, string? callId)
    {
        if (call.TryGetProperty("rawInput", out var raw) && Str(raw, "command") is { } own)
            return own;
        if (callId is null)
            return null;
        lock (_lock)
            return _tools.TryGetValue(callId, out var at) && _parts[at] is ToolUsePart { Arguments: { ValueKind: JsonValueKind.Object } known } ? Str(known, "command") : null;
    }

    private void Tool(List<HarnessEvent> events, JsonElement update)
    {
        _userOpen = false;
        var callId = Str(update, "toolCallId");
        if (callId is null || _closedCalls.Contains(callId))
            return;
        if (_detached.TryGetValue(callId, out var detached))
        {
            LateTool(events, update, callId, detached);
            return;
        }

        var prior = _tools.TryGetValue(callId, out var at) ? _parts[at] as ToolUsePart : null;
        var kind = Str(update, "kind");
        var name = kind is not null ? ToolNameOf(update) : prior?.ToolName ?? "tool";
        var input = prior?.Arguments ?? default;
        var hasRaw = update.TryGetProperty("rawInput", out var raw) && raw.ValueKind == JsonValueKind.Object;
        var fleetTool = FleetToolCatalog.Find(name) is not null;
        if (hasRaw && fleetTool)
            _arguments[callId] = raw.Clone();
        var node = hasRaw
            ? JsonNode.Parse(raw.GetRawText())!.AsObject()
            : input.ValueKind == JsonValueKind.Object ? JsonNode.Parse(input.GetRawText())!.AsObject() : new JsonObject();
        if (node["path"] is null && node["filePath"] is null && FirstPath(update) is { } path)
            node["path"] = path;
        if (node["description"] is null && Str(update, "title") is { } title)
            node["description"] = title;

        var status = Str(update, "status") ?? (prior is not null ? "in_progress" : "pending");
        if (Changes(update) is { Count: > 0 } said)
            _changes[callId] = said;
        var output = ToolOutput(update);
        // One of Fleet's own tools: its card's title and what it made, which Fleet's MCP server kept for it, since the
        // result the agent reports carries only what the model reads.
        var fleet = status == "completed" && fleetTool
            ? fleetToolCall?.Invoke(name, _arguments.GetValueOrDefault(callId))
            : null;
        if (status is "completed" or "failed")
            _arguments.Remove(callId);
        // A view the MCP tool returned (views from MCP tools): weave-copilot names it in _meta.uiResource.
        var metadata = fleet?.Metadata ?? (status == "completed" ? McpAppMetadata(update, output) : null);
        ToolInvocationState state = status switch
        {
            "completed" => new ToolCompletedState
            {
                Input = Json(node), Output = output is null ? null : Json(output), Title = fleet?.Title ?? Str(update, "title"), Metadata = metadata,
            },
            "failed" => new ToolErrorState { Input = Json(node), Output = output is null ? null : Json(output), Error = output ?? "The tool call failed." },
            "pending" => new ToolPendingState { Input = Json(node) },
            _ => new ToolRunningState { Input = Json(node) },
        };
        var useState = status switch { "completed" => ToolUseState.Completed, "failed" => ToolUseState.Error, "pending" => ToolUseState.Pending, _ => ToolUseState.Running };
        UpsertTool(events, callId, name, node, state, useState, output, fleet, metadata);

        var changes = status is "completed" or "failed" && _changes.Remove(callId, out var made) ? made : [];
        if (status == "completed" && name == "edit" && (FirstPath(update) ?? node["path"]?.GetValue<string>()) is { } written)
        {
            events.Add(Event(EventTypes.FilesWritten, JsonSerializer.SerializeToElement(
                new FilesWrittenPayload { SessionId = sessionId, MessageId = _assistantId, Paths = [written], Changes = [.. changes.Where(change => change.Path == written)] },
                InfrastructureJsonContext.Default.FilesWrittenPayload)));
            // The Changes panel on an open page refreshes on files.changed (OpenCode's file watcher says it), not on files.written.
            events.Add(Event(EventTypes.FileWatcherUpdated, Json(new JsonObject { ["file"] = written, ["event"] = "change" })));
        }
    }

    private void UpsertTool(
        List<HarnessEvent> events, string callId, string name, JsonNode input, ToolInvocationState state, ToolUseState useState, string? output = null,
        FleetToolCallRecord? fleet = null, JsonElement? metadata = null)
    {
        if (_detached.TryGetValue(callId, out var detached))
        {
            LateRow(events, callId, detached, input, state, useState, output);
            return;
        }

        EnsureAssistant(events);
        _openKind = null;
        _openPartId = null;
        var existing = _tools.TryGetValue(callId, out var index);
        var partId = existing && _parts[index] is ToolUsePart { PartId: { } id } ? id : NextPartId();
        var part = new ToolUsePart(callId, name, Json(input), useState)
        {
            PartId = partId,
            Output = output is null ? null : Json(output),
            Error = useState == ToolUseState.Error ? output : null,
            Title = fleet?.Title,
            Metadata = metadata ?? fleet?.Metadata,
        };
        if (existing)
        {
            _parts[index] = part;
        }
        else
        {
            _tools[callId] = _parts.Count;
            _parts.Add(part);
        }

        events.Add(PartEvent(new ToolMessageEventPart { Id = partId, SessionId = sessionId, MessageId = _assistantId!, ToolName = name, CallId = callId, State = state }));
    }

    /// <summary>What the agent reports about a call a steer left running: the row in the closed message takes the real result.</summary>
    private void LateTool(List<HarnessEvent> events, JsonElement update, string callId, (string MessageId, int HistoryIndex) at)
    {
        var message = _history[at.HistoryIndex];
        var slot = message.Parts.ToList().FindIndex(p => p is ToolUsePart t && t.ToolCallId == callId);
        if (slot < 0 || message.Parts[slot] is not ToolUsePart prior)
            return;

        var status = Str(update, "status") ?? "in_progress";
        var output = ToolOutput(update);
        ToolInvocationState state = status switch
        {
            "completed" => new ToolCompletedState { Input = prior.Arguments, Output = output is null ? null : Json(output), Title = Str(update, "title") },
            "failed" => new ToolErrorState { Input = prior.Arguments, Output = output is null ? null : Json(output), Error = output ?? "The tool call failed." },
            _ => new ToolRunningState { Input = prior.Arguments },
        };
        var useState = status switch { "completed" => ToolUseState.Completed, "failed" => ToolUseState.Error, _ => ToolUseState.Running };
        ReplacePart(message, at.HistoryIndex, slot, prior with { State = useState, Output = output is null ? prior.Output : Json(output), Error = useState == ToolUseState.Error ? output : null });
        events.Add(PartEvent(new ToolMessageEventPart { Id = prior.PartId!, SessionId = sessionId, MessageId = at.MessageId, ToolName = prior.ToolName, CallId = callId, State = state }));
        if (useState != ToolUseState.Running)
        {
            _detached.Remove(callId);
            _closedCalls.Add(callId);
        }
    }

    /// <summary>A HydraFusion row left running in a message that's closed (the answer streams below it) finishes there.</summary>
    private void LateRow(List<HarnessEvent> events, string callId, (string MessageId, int HistoryIndex) at, JsonNode input, ToolInvocationState state, ToolUseState useState, string? output)
    {
        var message = _history[at.HistoryIndex];
        var slot = message.Parts.ToList().FindIndex(p => p is ToolUsePart t && t.ToolCallId == callId);
        if (slot < 0 || message.Parts[slot] is not ToolUsePart prior)
            return;

        ReplacePart(message, at.HistoryIndex, slot, prior with
        {
            Arguments = Json(input), State = useState, Output = output is null ? null : Json(output), Error = useState == ToolUseState.Error ? output : null,
        });
        events.Add(PartEvent(new ToolMessageEventPart { Id = prior.PartId!, SessionId = sessionId, MessageId = at.MessageId, ToolName = prior.ToolName, CallId = callId, State = state }));
        if (useState is not (ToolUseState.Pending or ToolUseState.Running))
            _detached.Remove(callId);
    }

    private void ReplacePart(HarnessMessage message, int historyIndex, int slot, MessagePart part)
    {
        var parts = message.Parts.ToList();
        parts[slot] = part;
        _history[historyIndex] = message with { Parts = parts };
    }

    /// <summary>Calls a steer left running that the turn ends on: they didn't finish, and say so.</summary>
    private void SettleDetached(List<HarnessEvent> events, string reason)
    {
        foreach (var (callId, at) in _detached.ToList())
        {
            var message = _history[at.HistoryIndex];
            var slot = message.Parts.ToList().FindIndex(p => p is ToolUsePart t && t.ToolCallId == callId);
            if (slot < 0 || message.Parts[slot] is not ToolUsePart tool)
                continue;
            ReplacePart(message, at.HistoryIndex, slot, tool with { State = ToolUseState.Error, Error = reason });
            events.Add(PartEvent(new ToolMessageEventPart
            {
                Id = tool.PartId!, SessionId = sessionId, MessageId = at.MessageId, ToolName = tool.ToolName, CallId = callId,
                State = new ToolErrorState { Input = tool.Arguments, Error = reason },
            }));
        }

        _detached.Clear();
    }

    /// <summary>A call the turn left open (stopped, or failed) would read as running forever.</summary>
    private void SettleTools(List<HarnessEvent> events, string reason)
    {
        foreach (var (callId, index) in _tools.ToList())
        {
            if (_parts[index] is not ToolUsePart { State: ToolUseState.Pending or ToolUseState.Running } tool)
                continue;
            _parts[index] = tool with { State = ToolUseState.Error, Error = reason };
            events.Add(PartEvent(new ToolMessageEventPart
            {
                Id = tool.PartId!, SessionId = sessionId, MessageId = _assistantId!, ToolName = tool.ToolName, CallId = callId,
                State = new ToolErrorState { Input = tool.Arguments, Error = reason },
            }));
        }
    }

    private void EnsureAssistant(List<HarnessEvent> events)
    {
        if (_assistantId is not null)
            return;
        _assistantId = NextId();
        _assistantAt = DateTimeOffset.UtcNow;
        _assistantModel = model?.Invoke();
        events.Add(Event(EventTypes.MessageCreated, Lifecycle(_assistantId, completed: false)));
    }

    private void CommitAssistant()
    {
        if (_assistantId is null)
            return;
        if (_parts.Count > 0)
            _history.Add(Assistant());
        _history.AddRange(_dividers);
        _dividers.Clear();
        _assistantId = null;
        _parts.Clear();
        _tools.Clear();
        _open.Clear();
        _openKind = _openPartId = null;
    }

    private HarnessMessage Assistant() => new() { Id = _assistantId!, Role = "assistant", Parts = [.. _parts], Timestamp = _assistantAt, ModelId = _assistantModel };

    /// <summary>The user's message: the text, then each attached image as a file part, as the other harnesses show them.</summary>
    private void AddUser(string text, IReadOnlyList<HarnessAttachment>? images = null, string? messageId = null)
    {
        var id = messageId ?? NextId();
        List<MessagePart> parts = [new TextPart(text)];
        parts.AddRange((images ?? []).Select((image, index) => new FilePart($"{id}-file-{index}", image.Mime, $"data:{image.Mime};base64,{image.Data}", image.Filename)));
        _history.Add(new HarnessMessage { Id = id, Role = "user", Parts = parts, Timestamp = DateTimeOffset.UtcNow });
    }

    private void AppendToUser(string text)
    {
        var last = _history[^1];
        _history[^1] = last with { Parts = [new TextPart(last.TextContent + text)] };
    }

    private JsonElement Lifecycle(string messageId, bool completed)
        => Lifecycle(messageId, "assistant", _assistantAt.ToUnixTimeMilliseconds(), completed, EventParts(messageId, _parts), _promptId);

    private JsonElement Lifecycle(string messageId, string role, long created, bool completed, List<MessageEventPart> parts, string? parentId = null) => JsonSerializer.SerializeToElement(
        new MessageLifecyclePayload
        {
            Info = new MessageEventInfo
            {
                Id = messageId,
                Role = role,
                SessionId = sessionId,
                ModelId = _assistantModel,
                ParentId = parentId,
                Time = new MessageEventTime
                {
                    Created = created,
                    Completed = completed ? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() : null,
                },
            },
            // The event replaces the message's parts: without them the finished message would empty itself.
            Parts = parts,
        },
        InfrastructureJsonContext.Default.MessageLifecyclePayload);

    private List<MessageEventPart> EventParts(string messageId, List<MessagePart> source)
    {
        var parts = new List<MessageEventPart>(source.Count);
        foreach (var part in source)
        {
            switch (part)
            {
                case TextPart { PartId: { } id } text:
                    parts.Add(new TextMessageEventPart { Id = id, SessionId = sessionId, MessageId = messageId, Text = text.Text });
                    break;
                case ReasoningPart { PartId: { } id } reasoning:
                    parts.Add(new ReasoningMessageEventPart { Id = id, SessionId = sessionId, MessageId = messageId, Text = reasoning.Text });
                    break;
                case StepFinishPart step:
                    parts.Add(new StepFinishedMessageEventPart
                    {
                        Id = $"{messageId}-step-finish-{step.Index}", SessionId = sessionId, MessageId = messageId, Index = step.Index, Reason = step.Reason, Cost = step.Cost,
                        Tokens = new MessageTokenUsage { Input = step.TokensInput, Output = step.TokensOutput, Reasoning = step.TokensReasoning }, CompletedAt = step.CompletedAt,
                    });
                    break;
                case ToolUsePart { PartId: { } id } tool:
                    ToolInvocationState state = tool.State switch
                    {
                        ToolUseState.Completed => new ToolCompletedState { Input = tool.Arguments, Output = tool.Output, Title = tool.Title, Metadata = tool.Metadata },
                        ToolUseState.Error => new ToolErrorState { Input = tool.Arguments, Error = tool.Error },
                        ToolUseState.Running => new ToolRunningState { Input = tool.Arguments },
                        _ => new ToolPendingState { Input = tool.Arguments },
                    };
                    parts.Add(new ToolMessageEventPart { Id = id, SessionId = sessionId, MessageId = messageId, ToolName = tool.ToolName, CallId = tool.ToolCallId, State = state });
                    break;
            }
        }

        return parts;
    }

    private HarnessEvent PartEvent(MessageEventPart part) => Event(EventTypes.MessagePartUpdated, JsonSerializer.SerializeToElement(
        new MessagePartUpdatedPayload { SessionId = sessionId, Part = part }, InfrastructureJsonContext.Default.MessagePartUpdatedPayload));

    private HarnessEvent Event(string type, JsonElement payload) => new()
    {
        Type = type, SessionId = sessionId, Timestamp = DateTimeOffset.UtcNow, Payload = payload,
    };

    /// <summary>
    /// A new message's id: a fresh one, or while a conversation replays the next stable one from the key the replay has
    /// reached (the user message is 0, its reply 1, a divider after it 2, …). Without a key (an agent that sends none) it's fresh.
    /// </summary>
    private string NextId()
    {
        if (!_replaying || _key is not { } key)
            return AscendingMessageId.New();
        _key = key with { Count = key.Count + 1 };
        return AscendingMessageId.Stable(key.At, key.Count, key.Id);
    }

    /// <summary>Reads the key a replayed user message carries (<c>_meta.fleetKey</c>: <c>id</c> and <c>at</c>); none clears the last one.</summary>
    private void SetKey(JsonElement update)
    {
        _key = null;
        if (!_replaying || !update.TryGetProperty("_meta", out var meta) || meta.ValueKind != JsonValueKind.Object
            || !meta.TryGetProperty("fleetKey", out var key) || Str(key, "id") is not { Length: > 0 } id)
            return;
        _key = (AtMillis(key), id, 0);
    }

    /// <summary>The <c>at</c> an agent gave (ISO-8601), in Unix milliseconds; now when it gave none Fleet can read.</summary>
    internal static long AtMillis(JsonElement owner)
        => DateTimeOffset.TryParse(Str(owner, "at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            ? at.ToUnixTimeMilliseconds()
            : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>
    /// A user's shell command as Fleet shows it (<see cref="ShellCommands"/>): a message of its own, role shell, holding one
    /// tool part named <c>shell</c> whose input is the command, whose output is what it printed, and whose metadata says
    /// how it ended: the same as OpenCode 2's. It runs while the agent says <c>started</c> and <c>output</c>, and is
    /// complete on <c>ended</c>. Live it has the id Fleet gave the command; replayed, a stable one from the call's id.
    /// </summary>
    private List<HarnessEvent> ShellCommandCore(JsonElement p)
    {
        var events = new List<HarnessEvent>();
        var callId = Str(p, "toolCallId");
        if (callId is null)
            return events;

        var phase = Str(p, "phase");
        // An "ended" with no "started" before it (the agent sends the pair on replay, but a live one can be missed) starts it too.
        if (phase is "started" or "ended" && !_shells.ContainsKey(callId))
        {
            CommitAssistant();
            _userOpen = false;
            _turnRow = false;
            var at = AtMillis(p);
            if (_replaying)
                _key = (at, callId, 0);
            var id = _replaying ? NextId() : _nextShellId ?? NextId();
            _nextShellId = null;
            var run = new ShellRun(id, Str(p, "command") ?? "", at, _history.Count, new StringBuilder());
            _shells[callId] = run;
            _history.Add(new HarnessMessage { Id = id, Role = ShellCommands.Role, Parts = [ShellPart(callId, run, null)], Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(at) });
            events.Add(Event(EventTypes.MessageCreated, Lifecycle(id, ShellCommands.Role, at, completed: false, [ShellEventPart(callId, run, null)])));
            events.Add(ShellPartEvent(callId, run, null));
        }

        if (!_shells.TryGetValue(callId, out var shell))
            return events;
        if (phase == "output" && Str(p, "text") is { } chunk)
        {
            shell.Output.Append(chunk);
            return events;
        }

        if (phase != "ended")
            return events;

        _shells.Remove(callId);
        var output = Str(p, "output") ?? shell.Output.ToString();
        var exit = Number(p, "exitCode") is { } code ? (int)code : (int?)null;
        var done = ShellPart(callId, shell, (output, exit));
        _history[shell.HistoryIndex] = _history[shell.HistoryIndex] with { Parts = [done] };
        events.Add(Event(EventTypes.MessageUpdated, Lifecycle(shell.MessageId, ShellCommands.Role, shell.At, completed: true, [ShellEventPart(callId, shell, (output, exit))])));
        events.Add(ShellPartEvent(callId, shell, (output, exit)));
        return events;
    }

    private static string ShellPartId(ShellRun run) => $"{run.MessageId}-p1";

    private static ToolUsePart ShellPart(string callId, ShellRun run, (string Output, int? Exit)? ended)
    {
        var input = Json(new JsonObject { ["command"] = run.Command });
        if (ended is not { } end)
            return new ToolUsePart(callId, "shell", input, ToolUseState.Running) { PartId = ShellPartId(run) };
        return new ToolUsePart(callId, "shell", input, ToolUseState.Completed)
        {
            PartId = ShellPartId(run),
            Output = Json(end.Output),
            Metadata = Json(new JsonObject { [ShellCommands.ExitMetadata] = end.Exit }),
        };
    }

    private ToolMessageEventPart ShellEventPart(string callId, ShellRun run, (string Output, int? Exit)? ended)
    {
        var part = ShellPart(callId, run, ended);
        ToolInvocationState state = ended is null
            ? new ToolRunningState { Input = part.Arguments }
            : new ToolCompletedState { Input = part.Arguments, Output = part.Output, Metadata = part.Metadata };
        return new ToolMessageEventPart { Id = ShellPartId(run), SessionId = sessionId, MessageId = run.MessageId, ToolName = "shell", CallId = callId, State = state };
    }

    private HarnessEvent ShellPartEvent(string callId, ShellRun run, (string Output, int? Exit)? ended) => PartEvent(ShellEventPart(callId, run, ended));

    private string NextPartId() => $"{_assistantId}-p{++_partCount}";

    private int PartIndex(string partId) => _parts.FindIndex(p => p is TextPart { PartId: var t } && t == partId || p is ReasoningPart { PartId: var r } && r == partId);

    private static MessagePart Part(string kind, string text, string partId)
        => kind == "text" ? new TextPart(text) { PartId = partId } : new ReasoningPart(text) { PartId = partId };

    /// <summary>
    /// The tool's name for a call or an ask: its ACP kind's name, or, for a kind ACP has no word for ("other": an MCP
    /// tool), the real name an agent gives in <c>_meta.toolName</c> (weave-copilot does), so Fleet's tools read as such.
    /// </summary>
    internal static string ToolNameOf(JsonElement call)
    {
        var name = ToolName(Str(call, "kind"));
        if (name == "tool" && call.TryGetProperty("_meta", out var meta) && meta.ValueKind == JsonValueKind.Object && Str(meta, "toolName") is { Length: > 0 } real)
            return real;
        return name;
    }

    /// <summary>ACP's tool kinds under the names Fleet already treats (and asks about) the same way.</summary>
    internal static string ToolName(string? kind) => kind switch
    {
        "read" => "read",
        "edit" => "edit",
        "delete" => "edit",
        "move" => "move",
        "search" => "grep",
        "execute" => "bash",
        "fetch" => "webfetch",
        "think" => "task",
        _ => "tool",
    };

    /// <summary>
    /// What a call's ACP <c>diff</c> blocks say it does to each file: a block with no <c>oldText</c> writes the whole file
    /// (<c>newText</c>); one with text replaces it once. ACP says a diff's texts are the whole file, but agents send the
    /// replaced text only (weave-copilot sends Copilot's <c>old_str</c>/<c>new_str</c>); replacing it once is right
    /// either way, and when the text isn't where Fleet expects it Fleet reads the file instead. An empty
    /// <c>oldText</c> says nothing Fleet can apply (a new file, or text inserted somewhere), so it's left out.
    /// </summary>
    internal static IReadOnlyList<FileChange> Changes(JsonElement update)
    {
        if (!update.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
            return [];

        var changes = new List<FileChange>();
        foreach (var item in content.EnumerateArray())
        {
            if (Str(item, "type") != "diff" || Str(item, "path") is not { Length: > 0 } path || Str(item, "newText") is not { } newText)
                continue;
            var hasOld = item.TryGetProperty("oldText", out var old) && old.ValueKind != JsonValueKind.Null;
            if (!hasOld)
                changes.Add(new FileChange { Path = path, Content = newText });
            else if (old.ValueKind == JsonValueKind.String && old.GetString() is { Length: > 0 } oldText)
                changes.Add(new FileChange { Path = path, OldString = oldText, NewString = newText });
        }

        return changes;
    }

    private static string? FirstPath(JsonElement update)
        => update.TryGetProperty("locations", out var locations) && locations.ValueKind == JsonValueKind.Array && locations.GetArrayLength() > 0
            ? Str(locations[0], "path")
            : null;

    /// <summary>What the call returned: its text, or a note about the diff it made, else its raw output.</summary>
    private static string? ToolOutput(JsonElement update)
    {
        if (update.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            var text = new StringBuilder();
            foreach (var item in content.EnumerateArray())
            {
                if (Str(item, "type") == "diff")
                    text.Append("Edited ").Append(Str(item, "path")).Append('\n');
                else if (item.TryGetProperty("content", out var inner) && Str(inner, "text") is { } t)
                    text.Append(t).Append('\n');
            }

            if (text.Length > 0)
                return text.ToString().TrimEnd();
        }

        return update.TryGetProperty("rawOutput", out var raw) && raw.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
            ? raw.ValueKind == JsonValueKind.String ? raw.GetString() : Str(raw, "message") ?? raw.GetRawText()
            : null;
    }

    private static string ChunkText(JsonElement update)
        => update.TryGetProperty("content", out var content) && Str(content, "text") is { } text ? text : "";

    internal static string? Str(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static double? Number(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) ? number : null;

    private static JsonElement Json(JsonNode node) => JsonDocument.Parse(node.ToJsonString()).RootElement.Clone();

    private static JsonElement Json(string text) => JsonDocument.Parse(JsonValue.Create(text).ToJsonString()).RootElement.Clone();

    internal static string Seconds(long millis) => (millis / 1000.0).ToString("0.0", CultureInfo.InvariantCulture);
}
