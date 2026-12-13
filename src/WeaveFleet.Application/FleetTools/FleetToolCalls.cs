using System.Buffers;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using WeaveFleet.Application.Browser;
using WeaveFleet.Application.Canvases;
using WeaveFleet.Application.Machines;
using WeaveFleet.Application.Memory;
using WeaveFleet.Application.Memory.Dreaming;
using WeaveFleet.Domain.Harnesses;
using WeaveFleet.Application.Mods;
using WeaveFleet.Application.Pages;
using WeaveFleet.Application.Sessions;
using WeaveFleet.Application.Walkthroughs;
using WeaveFleet.Application.Workflows;

namespace WeaveFleet.Application.FleetTools;

/// <summary>What one of Fleet's tools gave back, as an MCP result carries it: the text the model reads, and any images.</summary>
public sealed record FleetToolResult(string Text, IReadOnlyList<CanvasToolAttachment> Images, bool IsError);

/// <summary>
/// Fleet's tools for a harness that takes them over MCP (<see cref="FleetToolCatalog"/>). Each call runs in process on the
/// same bridges as the plugins' calls to <c>/api/bridge/*</c>, with the arguments read the way the plugin reads them, so a
/// tool behaves the same on every harness. A session lists and calls only the tools its switches give it
/// (<see cref="FleetToolSettings"/>).
/// </summary>
public sealed class FleetToolCalls(
    IEnumerable<IHarnessMcpCalls> harnesses,
    IEnumerable<IHarnessCanvasCallerResolver> callers,
    FleetToolSettings settings,
    FleetToolCallRecords records,
    CanvasBridge canvases,
    BrowserBridge browser,
    AgentBrowserBridge agentBrowser,
    PageBridge pages,
    WalkthroughBridge walkthroughs,
    SessionReadBridge sessionRead,
    SessionMessageBridge messages,
    MachineHandoffBridge handoff,
    AgentMemoryBridge memory,
    WorkflowStepBridge steps,
    ModBridge mods,
    ReadOnlyRunGuard readOnlyGuard)
{
    /// <summary>The tools the process with <paramref name="bridgeToken"/> has; null when Fleet can't place it.</summary>
    public async Task<IReadOnlyList<FleetToolDefinition>?> ListAsync(string bridgeToken, JsonElement meta = default, CancellationToken ct = default)
    {
        var call = await PlaceAsync(bridgeToken, meta, ct).ConfigureAwait(false);
        var caller = call is null ? null : await callers.ResolveAsync(bridgeToken, call.HarnessSessionId, ct).ConfigureAwait(false);
        if (caller is null)
            return null;

        // A harness that cuts a held call isn't offered a page that waits for a pick.
        var switches = await settings.ForSessionAsync(caller.UserId, caller.FleetSessionId).ConfigureAwait(false);
        var offered = FleetToolCatalog.For(call!.CantWait is null ? switches : switches with { PageChoice = false });
        // A dreaming session is offered fleet_session_read alone.
        return await readOnlyGuard.RefusesAsync(bridgeToken, call.HarnessSessionId, "", ct).ConfigureAwait(false)
            ? [.. offered.Where(t => t.Name == PermissionPolicy.ReadOnlyFleetTool)]
            : offered;
    }

    /// <summary>
    /// Runs <paramref name="name"/>. Null when the session has no tool by that name: Fleet has none, or its switch is off.
    /// A call Fleet can't place, or one its tool refuses, comes back as an error the model reads.
    /// </summary>
    /// <param name="meta">The request's <c>params._meta</c>, which says to the harness who made the call.</param>
    public async Task<FleetToolResult?> CallAsync(string bridgeToken, string? name, JsonElement arguments, JsonElement meta, CancellationToken ct = default)
    {
        if (FleetToolCatalog.Find(name) is not { } tool)
            return null;

        var call = await PlaceAsync(bridgeToken, meta, ct).ConfigureAwait(false);
        var caller = call is null ? null : await callers.ResolveAsync(bridgeToken, call.HarnessSessionId, ct).ConfigureAwait(false);
        if (call is null || caller is null)
            return Failed(CanvasBridge.UnknownCallerMessage);
        if (!(await settings.ForSessionAsync(caller.UserId, caller.FleetSessionId).ConfigureAwait(false)).Allows(tool.Requires))
            return null;

        if (await readOnlyGuard.RefusesAsync(bridgeToken, call.HarnessSessionId, tool.Name, ct).ConfigureAwait(false))
            return Failed(ReadOnlyRunGuard.Refusal);

        var args = arguments.ValueKind == JsonValueKind.Object ? arguments : default;
        var result = await RunAsync(tool.Name, bridgeToken, call, args, ct).ConfigureAwait(false);
        if (!result.IsSuccess)
            return Failed(result.Error.Message);

        var output = result.Value;
        var record = new FleetToolCallRecord(output.Title, Metadata(output));
        if (call.CallId is { } callId)
            records.Record(callId, record);
        else
            records.Record(caller.FleetSessionId, tool.Name, args, record);
        return new FleetToolResult(output.Output, output.Attachments ?? [], IsError: false);
    }

    private async Task<HarnessMcpCall?> PlaceAsync(string bridgeToken, JsonElement meta, CancellationToken ct)
    {
        foreach (var harness in harnesses)
        {
            if (await harness.PlaceAsync(bridgeToken, meta, ct).ConfigureAwait(false) is { } call)
                return call;
        }

        return null;
    }

    /// <summary>Calls the tool's bridge as the plugin does: an empty string the plugin turns into null is null here too.</summary>
    private Task<CanvasResult<CanvasToolOutput>> RunAsync(string name, string token, HarnessMcpCall call, JsonElement args, CancellationToken ct)
    {
        var session = call.HarnessSessionId;
        return name switch
        {
            "fleet_canvas_list" => canvases.ListAsync(token, session, ct),
            "fleet_canvas_read" => canvases.ReadAsync(token, session, String(args, "canvasId"), ct),
            "fleet_canvas_focus" => canvases.FocusAsync(token, session, String(args, "canvasId"), ct),
            "fleet_canvas_kinds" => canvases.KindsAsync(token, session, ct),
            "fleet_canvas_open" => canvases.OpenAsync(token, session, String(args, "kind"), Node(args, "input"), NonEmpty(args, "title"), ct),
            "fleet_canvas_write" => canvases.WriteAsync(token, session, String(args, "canvasId"), Node(args, "patch"), Whole(args, "ifVersion"), ct),
            "fleet_canvas_act" => UntilAnsweredAsync(call, () => canvases.ActAsync(token, session, String(args, "canvasId"), NonEmpty(args, "action"), Node(args, "input"), ct)),
            "fleet_page_show" => ShowPageAsync(token, call, args, ct),
            "fleet_walkthrough_show" => walkthroughs.ShowAsync(token, session, String(args, "title"), Element(args, "guide"), ct),
            "fleet_app_start" => browser.AppStartAsync(token, session, String(args, "command"), String(args, "title"), ct),
            "fleet_browser_open" => browser.BrowserOpenAsync(token, session, String(args, "url"), String(args, "title"), ct),
            "fleet_browser_screenshot" => browser.ScreenshotAsync(token, session, String(args, "canvasId"), String(args, "path"), String(args, "viewport"), ct),
            "fleet_browser_read" => agentBrowser.ReadAsync(token, new AgentBrowserToolRequest(
                session, What: String(args, "what"), Text: NonEmpty(args, "text"), CallId: call.CallId), ct),
            "fleet_browser_act" => agentBrowser.ActAsync(token, new AgentBrowserToolRequest(
                session,
                Action: String(args, "action"),
                Ref: NonEmpty(args, "ref"),
                Text: NonEmpty(args, "text"),
                Url: NonEmpty(args, "url"),
                Read: Boolean(args, "read"),
                CallId: call.CallId), ct),
            "fleet_session_read" => sessionRead.ReadAsync(token, session, String(args, "sessionId"), NonEmpty(args, "before"), Limit(args), NonEmpty(args, "machine"), ct),
            "fleet_message" => UntilAnsweredAsync(call, () => messages.SendAsync(
                token, session, String(args, "sessionId"), String(args, "text"), Boolean(args, "notifyWhenDone"), NonEmpty(args, "machine"), ct)),
            "fleet_machine_list" => handoff.ListAsync(token, session, ct),
            "fleet_session_start" => UntilAnsweredAsync(call, () => handoff.StartAsync(
                token,
                session,
                String(args, "machine"),
                String(args, "folder"),
                String(args, "title"),
                String(args, "task"),
                NonEmpty(args, "branch"),
                NonEmpty(args, "harness"),
                Boolean(args, "notifyWhenDone"),
                ct)),
            "fleet_memory_save" => memory.SaveAsync(token, session, String(args, "list"), String(args, "text"), String(args, "kind"), String(args, "replaces"), String(args, "how"), ct),
            "fleet_memory_search" => memory.SearchAsync(token, session, String(args, "query"), String(args, "list"), ct),
            "fleet_memory_forget" => memory.ForgetAsync(token, session, String(args, "id"), ct),
            "fleet_step_done" => steps.DoneAsync(token, session, String(args, "outcome"), String(args, "summary"), ct),
            "fleet_mod_write" => mods.WriteAsync(token, session, String(args, "name"), ModBridge.ReadFiles(Element(args, "files")), ct),
            "fleet_mod_check" => mods.CheckAsync(token, session, String(args, "name"), ct),
            "fleet_mod_reload" => mods.ReloadAsync(token, session, String(args, "name"), ct),
            "fleet_mod_keep" => mods.KeepAsync(token, session, String(args, "name"), NonEmpty(args, "note"), ct),
            _ => Task.FromResult(CanvasResult.Fail<CanvasToolOutput>(CanvasErrorKind.Invalid, $"Fleet has no tool {name}.")),
        };
    }

    /// <summary>
    /// <c>fleet_page_show</c>. A page that waits for the user's pick holds this call until they pick: there's no plugin to
    /// ask again, so Fleet takes the rounds itself, and the harness is set up not to cut the call (Claude Code's
    /// <c>timeout</c> on Fleet's server). What the page's show said comes first, then the pick, as the plugins put it.
    /// </summary>
    private async Task<CanvasResult<CanvasToolOutput>> ShowPageAsync(string token, HarnessMcpCall call, JsonElement args, CancellationToken ct)
    {
        var shown = await pages.ShowAsync(
            token, call.HarnessSessionId, String(args, "path"), String(args, "title"), NonEmpty(args, "placement"),
            Boolean(args, "waitForChoice"), call.CallId, call.CantWait, ct).ConfigureAwait(false);
        if (!shown.IsSuccess || shown.Value.Choice is not { Waiting: true } || shown.Value.CanvasId is not { } canvasId)
            return shown;

        var round = shown;
        while (round.IsSuccess && round.Value.Choice is { Waiting: true })
            round = await pages.WaitForChoiceAsync(token, call.HarnessSessionId, call.CallId, canvasId, ct).ConfigureAwait(false);
        return round.IsSuccess ? CanvasResult.Ok(round.Value with { Output = shown.Value.Output + "\n\n" + round.Value.Output }) : round;
    }

    /// <summary>
    /// A hand-off call that Fleet may first put to the user: made again, round after round, until they answer, as the
    /// plugins do. A harness that cuts a held call gets "still waiting" before it would, and the model calls again.
    /// </summary>
    private static async Task<CanvasResult<CanvasToolOutput>> UntilAnsweredAsync(HarnessMcpCall call, Func<Task<CanvasResult<CanvasToolOutput>>> run)
    {
        var started = DateTimeOffset.UtcNow;
        var round = await run().ConfigureAwait(false);
        while (round.IsSuccess && round.Value.Choice is { Waiting: true } && (call.CantWait is null || DateTimeOffset.UtcNow - started < CutCallsAfter))
            round = await run().ConfigureAwait(false);
        return round;
    }

    /// <summary>How long a call may wait in a harness that cuts a held call (GitHub Copilot cuts one at three minutes).</summary>
    private static readonly TimeSpan CutCallsAfter = TimeSpan.FromMinutes(1.5);

    private static FleetToolResult Failed(string message) => new(message, [], IsError: true);

    private static string? String(JsonElement args, string name)
        => args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
                _ => null,
            }
            : null;

    private static string? NonEmpty(JsonElement args, string name) => String(args, name) is { Length: > 0 } text ? text : null;

    /// <summary>A true argument, which models sometimes send as the string "true".</summary>
    private static bool Boolean(JsonElement args, string name)
        => args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var value)
           && (value.ValueKind == JsonValueKind.True || (value.ValueKind == JsonValueKind.String && value.GetString() == "true"));

    /// <summary>The page size, from a number or a number sent as a string; none (Fleet's default) for anything else or 0.</summary>
    private static int? Limit(JsonElement args)
        => double.TryParse(String(args, "limit"), NumberStyles.Float, CultureInfo.InvariantCulture, out var limit) && limit is >= 1 and <= int.MaxValue
            ? (int)limit
            : null;

    /// <summary>An object or list argument as the bridge takes it; a model that sent it as JSON text gets it read.</summary>
    private static JsonElement Element(JsonElement args, string name)
        => args.ValueKind == JsonValueKind.Object && args.TryGetProperty(name, out var value) ? value : default;

    /// <summary>An object or list argument as a node, or null when the call left it out.</summary>
    private static JsonNode? Node(JsonElement args, string name)
        => Element(args, name) is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } value ? JsonNode.Parse(value.GetRawText()) : null;

    /// <summary>A whole number argument, sent as a number or as a string; null when it's missing or not one.</summary>
    private static int? Whole(JsonElement args, string name)
        => double.TryParse(String(args, name), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && number is >= 0 and <= int.MaxValue && number == Math.Floor(number)
            ? (int)number
            : null;

    /// <summary>The metadata the OpenCode plugins keep with the call: <c>{canvasId, version, screenshot?, page?, choice?}</c>.</summary>
    private static JsonElement Metadata(CanvasToolOutput output)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            if (output.CanvasId is { } canvasId)
                json.WriteString("canvasId", canvasId);
            else
                json.WriteNull("canvasId");
            if (output.Version is { } version)
                json.WriteNumber("version", version);
            else
                json.WriteNull("version");
            if (output.Screenshot is { } shot)
            {
                json.WriteStartObject("screenshot");
                json.WriteString("sessionId", shot.SessionId);
                json.WriteString("id", shot.Id);
                json.WriteNumber("width", shot.Width);
                json.WriteNumber("height", shot.Height);
                json.WriteEndObject();
            }

            if (output.Page is { } page)
            {
                json.WriteStartObject("page");
                json.WriteString("id", page.Id);
                json.WriteString("entry", page.Entry);
                json.WriteEndObject();
            }

            // How a page's wait for a pick ended, which the call's row says.
            if (output.Choice?.Answer is { } answer)
            {
                json.WriteStartObject("choice");
                json.WriteBoolean("answered", answer.Answered);
                foreach (var (key, value) in new[] { ("value", answer.Value), ("summary", answer.Summary), ("reason", answer.Reason) })
                {
                    if (value is not null)
                        json.WriteString(key, value);
                }

                json.WriteEndObject();
            }

            json.WriteEndObject();
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }
}
