using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using WeaveFleet.Application.FleetTools;
using WeaveFleet.Domain.Events;
using WeaveFleet.Domain.Harnesses;
using WeaveFleet.Domain.Identity;
using WeaveFleet.Infrastructure.Harnesses.Acp;

namespace WeaveFleet.Infrastructure.Harnesses.Copilot;

/// <summary>
/// What weave-copilot adds to ACP, on top of <see cref="AcpMapper"/>. Its <c>_fleet/fusion</c> notifications (HydraFusion
/// passes) become tool rows named <see cref="PassTool"/>, and a turn's workflow and credits one row named
/// <see cref="TurnTool"/> at its head; compactions and the user's shell commands become messages of their own. In
/// <c>_meta</c> it says a tool's real name, a view an MCP tool returned, a call's token split and a stable key for each
/// replayed message.
/// </summary>
internal sealed class CopilotMapper(string sessionId, Func<string, JsonElement, FleetToolCallRecord?>? fleetToolCall = null, Func<string?>? model = null)
    : AcpMapper(sessionId, CopilotHarness.Identity.ProviderId, fleetToolCall, model)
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

    // Whether the turn has its row yet, so a plain model's credits get one of their own.
    private bool _turnRow;
    // The id Fleet gave the shell command it just sent, for the "started" notification that comes back for it.
    private string? _nextShellId;
    private readonly Dictionary<string, ShellRun> _shells = [];

    /// <summary>A user's shell command: the message it shows as, and where that message sits in the history.</summary>
    private sealed record ShellRun(string MessageId, string Command, long At, int HistoryIndex, StringBuilder Output);

    /// <summary>The id Fleet gave the next shell command, which its <c>started</c> notification will show it under.</summary>
    internal void ExpectShell(string? messageId) { lock (_lock) _nextShellId = messageId; }

    /// <summary>Maps a <c>_fleet/shell_command</c> notification: a user's shell command started, printed, or ended.</summary>
    internal IReadOnlyList<HarnessEvent> ShellCommand(JsonElement p) { lock (_lock) return ShellCommandCore(p); }

    /// <summary>Maps a <c>_fleet/fusion</c> notification: a pass started, or finished with its time and credits.</summary>
    internal IReadOnlyList<HarnessEvent> Fusion(JsonElement p) { lock (_lock) return FusionCore(p); }

    /// <summary>
    /// Maps a <c>_fleet/compaction</c> notification. Its start and failure are Fleet's own context events; its end adds a
    /// divider, a message of its own after the turn's message when one is open (an automatic compaction can end while
    /// the turn's answer is still streaming, or after it).
    /// </summary>
    internal IReadOnlyList<HarnessEvent> Compaction(JsonElement p) { lock (_lock) return CompactionCore(p); }

    private protected override void TurnChanged() => _turnRow = false;

    /// <summary>A kind ACP has no word for ("other": an MCP tool) goes by the real name in <c>_meta.toolName</c>, so Fleet's tools read as such.</summary>
    internal override string ToolNameOf(JsonElement call)
    {
        var name = base.ToolNameOf(call);
        if (name == "tool" && call.TryGetProperty("_meta", out var meta) && meta.ValueKind == JsonValueKind.Object && Str(meta, "toolName") is { Length: > 0 } real)
            return real;
        return name;
    }

    /// <summary>The key a replayed user message carries (<c>_meta.fleetKey</c>: <c>id</c> and <c>at</c>), the same one the agent names when it forks.</summary>
    private protected override (long At, string Id)? ReplayKey(JsonElement userMessage)
        => userMessage.TryGetProperty("_meta", out var meta) && meta.ValueKind == JsonValueKind.Object
           && meta.TryGetProperty("fleetKey", out var key) && Str(key, "id") is { Length: > 0 } id
            ? (AtMillis(key), id)
            : null;

    /// <summary>The <c>at</c> an agent gave (ISO-8601), in Unix milliseconds; now when it gave none Fleet can read.</summary>
    internal static long AtMillis(JsonElement owner)
        => DateTimeOffset.TryParse(Str(owner, "at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            ? at.ToUnixTimeMilliseconds()
            : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    /// <summary>
    /// weave-copilot sends one <c>usage_update</c> before each model call with only the total, and one after each of the
    /// main agent's calls with the call's own split in <c>_meta.call</c> (input and output counting the cached and the
    /// reasoning, as Copilot counts them).
    /// </summary>
    private protected override ContextUsageReport? ReadContextUsage(JsonElement update)
    {
        ReadContextSplit(update);
        return base.ReadContextUsage(update) is { } report
            ? report with
            {
                Call = SplitCall(update) ?? report.Call,
                CompactsAt = report.Limit is { } window ? (int)(window * CompactsAtShare) : null,
            }
            : null;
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
    /// <summary>A view the MCP tool returned (views from MCP tools), which weave-copilot names in <c>_meta.uiResource</c>.</summary>
    private protected override JsonElement? ResultMetadata(JsonElement update, string? output) => McpAppMetadata(update, output);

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

        var index = Number(p, "index") is { } n ? (int)n : OpenCallCount;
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
                return [ContextEvents.Compaction(ContextCompactionPhases.Started, SessionId, trigger, fleetSessionId: SessionId)];
            case "failed":
                return [ContextEvents.Compaction(ContextCompactionPhases.Failed, SessionId, trigger, Str(p, "error") ?? "Copilot couldn't compact the session.", SessionId)];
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
        AddBeside(message);

        var at = message.Timestamp.ToUnixTimeMilliseconds();
        var part = Events.SessionSnapshotBuilder.CompactionEventPart(divider, SessionId, id, 0);
        return
        [
            ContextEvents.Compaction(ContextCompactionPhases.Ended, SessionId, trigger, fleetSessionId: SessionId),
            Event(EventTypes.MessageUpdated, JsonSerializer.SerializeToElement(
                new MessageLifecyclePayload
                {
                    Info = new MessageEventInfo { Id = id, Role = "assistant", SessionId = SessionId, Time = new MessageEventTime { Created = at, Completed = at } },
                    Parts = [part],
                },
                InfrastructureJsonContext.Default.MessageLifecyclePayload)),
            PartEvent(part),
        ];
    }
    /// <summary>A turn that cost credits and has no HydraFusion row yet (a plain model) gets the same row, with only its credits.</summary>
    private protected override List<HarnessEvent> UsageCore(JsonElement usage)
    {
        var events = new List<HarnessEvent>();
        var tokens = (Number(usage, "inputTokens") ?? 0) + (Number(usage, "outputTokens") ?? 0);
        if (tokens > 0 && !_turnRow && Number(usage, "credits") is > 0 and var credits)
            TurnRow(events, Json(new JsonObject { ["totalCredits"] = credits }), finished: true);
        events.AddRange(base.UsageCore(usage));
        return events;
    }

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
            LeaveMessage();
            TurnChanged();
            var at = AtMillis(p);
            if (IsReplaying)
                StartReplayKey(at, callId);
            var id = IsReplaying ? NextId() : _nextShellId ?? NextId();
            _nextShellId = null;
            var run = new ShellRun(id, Str(p, "command") ?? "", at, History.Count, new StringBuilder());
            _shells[callId] = run;
            History.Add(new HarnessMessage { Id = id, Role = ShellCommands.Role, Parts = [ShellPart(callId, run, null)], Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(at) });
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
        History[shell.HistoryIndex] = History[shell.HistoryIndex] with { Parts = [done] };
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
        return new ToolMessageEventPart { Id = ShellPartId(run), SessionId = SessionId, MessageId = run.MessageId, ToolName = "shell", CallId = callId, State = state };
    }

    private HarnessEvent ShellPartEvent(string callId, ShellRun run, (string Output, int? Exit)? ended) => PartEvent(ShellEventPart(callId, run, ended));
}
