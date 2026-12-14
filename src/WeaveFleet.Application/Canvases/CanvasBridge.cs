using System.Text.Json.Nodes;
using WeaveFleet.Application.Browser;
using WeaveFleet.Application.Users;
using WeaveFleet.Domain.Entities;

namespace WeaveFleet.Application.Canvases;

/// <summary>
/// A file a tool hands back with its text, for harnesses that can show the model more than words. Fleet's
/// screenshots come back this way; the harness adapter decides how to carry it (OpenCode takes a data URL).
/// </summary>
public sealed record CanvasToolAttachment(string Mime, string FileName, byte[] Content);

/// <summary>
/// What a canvas tool hands back to the agent: a title for the tool card, the text the model reads, the
/// canvas it was about, if any, and any file that goes with it. <see cref="Screenshot"/> is Fleet's own copy
/// of a screenshot, and <see cref="Page"/> a page shown in the conversation: the conversation shows either under the call.
/// </summary>
public sealed record CanvasToolOutput(
    string Title,
    string Output,
    string? CanvasId = null,
    int? Version = null,
    IReadOnlyList<CanvasToolAttachment>? Attachments = null,
    ScreenshotReference? Screenshot = null,
    Pages.PageReference? Page = null,
    PageChoiceOutput? Choice = null);

/// <summary>
/// A page's wait for the user's pick, for the plugin: <see cref="Waiting"/> while it should ask again, then the answer.
/// </summary>
public sealed record PageChoiceOutput(bool Waiting, Pages.PageChoiceAnswer? Answer = null)
{
    public static readonly PageChoiceOutput StillWaiting = new(true);
}

/// <summary>
/// The agent's canvas tools (<c>fleet_canvas_*</c>) for calls that arrive from a harness process. Each call
/// finds its Fleet session through the harnesses' <see cref="IHarnessCanvasCallerResolver"/>s, runs as the session's owner,
/// and returns short text for the model.
/// </summary>
public sealed class CanvasBridge(
    IEnumerable<IHarnessCanvasCallerResolver> callers,
    IBackgroundUserScope userScope,
    ICanvasService canvases,
    AppRunService apps,
    CanvasKindsFeature kinds,
    CanvasActionService? actions = null,
    CanvasActionGate? gate = null)
{
    /// <summary>The one answer for every call Fleet can't place: unknown token, unknown session, or another process's session.</summary>
    public const string UnknownCallerMessage = "Fleet couldn't match this call to one of its sessions.";

    private const int BrowserLogLines = 40;

    public Task<CanvasResult<CanvasToolOutput>> ListAsync(string? bridgeToken, string? harnessSessionId, CancellationToken ct = default)
        => RunAsync(bridgeToken, harnessSessionId, async sessionId =>
        {
            var items = await canvases.ListAsync(sessionId, ct);
            var output = items.Count == 0
                ? "No open canvases."
                : string.Join('\n', items.Select(item => CanvasText.RenderListLine(item.Canvas)));
            return CanvasResult.Ok(new CanvasToolOutput(items.Count == 1 ? "1 canvas" : $"{items.Count} canvases", output));
        }, ct);

    public Task<CanvasResult<CanvasToolOutput>> ReadAsync(
        string? bridgeToken,
        string? harnessSessionId,
        string? canvasId,
        CancellationToken ct = default)
        => RunAsync(bridgeToken, harnessSessionId, async sessionId =>
        {
            if (string.IsNullOrWhiteSpace(canvasId))
                return MissingCanvasId();

            var read = await canvases.ReadAsync(sessionId, canvasId, ct);
            if (!read.IsSuccess)
                return CanvasResult.Fail<CanvasToolOutput>(read.Error);

            var canvas = await canvases.GetAsync(sessionId, canvasId, ct);
            var text = read.Value;
            // What the agent can do to it, when it has fleet_canvas_act.
            if (canvas is not null && actions is not null && await kinds.IsEnabledAsync())
                text += CanvasText.RenderActions(await actions.AvailableAsync(sessionId, canvas));
            if (canvas is not null
                && CanvasKindRegistry.Default.Find(canvas.Kind)?.AppId(canvas) is { } appId
                && await apps.GetAsync(sessionId, appId) is { } app)
            {
                text += "\n" + BrowserBridge.RenderApp(app, apps.Logs(appId, BrowserLogLines));
            }

            return CanvasResult.Ok(canvas is null
                ? new CanvasToolOutput(canvasId, text, canvasId)
                : new CanvasToolOutput($"{canvas.Title} · v{canvas.Version}", text, canvas.Id, canvas.Version));
        }, ct);

    public Task<CanvasResult<CanvasToolOutput>> FocusAsync(
        string? bridgeToken,
        string? harnessSessionId,
        string? canvasId,
        CancellationToken ct = default)
        => RunAsync(bridgeToken, harnessSessionId, async sessionId =>
        {
            if (string.IsNullOrWhiteSpace(canvasId))
                return MissingCanvasId();

            var focused = await canvases.FocusAsync(sessionId, canvasId, ct);
            if (!focused.IsSuccess)
                return CanvasResult.Fail<CanvasToolOutput>(focused.Error);

            var canvas = focused.Value;
            return CanvasResult.Ok(new CanvasToolOutput(
                $"{canvas.Title} · v{canvas.Version}",
                $"Showing {CanvasText.CanvasName(canvas)} at v{canvas.Version}.",
                canvas.Id,
                canvas.Version));
        }, ct);

    /// <summary><c>fleet_canvas_kinds</c>: each declared kind's description, input, key and state schema.</summary>
    public Task<CanvasResult<CanvasToolOutput>> KindsAsync(string? bridgeToken, string? harnessSessionId, CancellationToken ct = default)
        => RunKindsAsync(bridgeToken, harnessSessionId, sessionId =>
        {
            var declared = CanvasKindRegistry.Default.DeclaredFor(sessionId);
            var text = string.Join("\n\n", declared.Select(kind => CanvasText.RenderKind(kind.Package)));
            return Task.FromResult(CanvasResult.Ok(new CanvasToolOutput(declared.Count == 1 ? "1 kind" : $"{declared.Count} kinds", text)));
        }, ct);

    /// <summary><c>fleet_canvas_open</c>: opens a canvas of a declared kind, or finds the open one with the same key.</summary>
    public Task<CanvasResult<CanvasToolOutput>> OpenAsync(
        string? bridgeToken, string? harnessSessionId, string? kind, JsonNode? input, string? title, CancellationToken ct = default)
        => RunKindsAsync(bridgeToken, harnessSessionId, async sessionId =>
        {
            if (string.IsNullOrWhiteSpace(kind))
                return CanvasResult.Fail<CanvasToolOutput>(CanvasErrorKind.Invalid, "\"kind\" is required. Call fleet_canvas_kinds to see the kinds you can open.");

            var opened = await canvases.OpenDeclaredAsync(sessionId, kind, input, title, ct);
            if (!opened.IsSuccess)
                return CanvasResult.Fail<CanvasToolOutput>(opened.Error);

            var canvas = opened.Value.Canvas;
            var lead = opened.Value.Created ? "Opened" : "Already open:";
            // The read an agent would make next: what's on the canvas, and what changed since it last looked.
            var read = await canvases.ReadAsync(sessionId, canvas.Id, ct);
            return CanvasResult.Ok(new CanvasToolOutput(
                $"{canvas.Title} · v{canvas.Version}", $"{lead} {(read.IsSuccess ? read.Value : CanvasText.RenderFull(canvas))}", canvas.Id, canvas.Version));
        }, ct);

    /// <summary><c>fleet_canvas_write</c>: changes a declared canvas with a JSON Patch, if it's still at <paramref name="ifVersion"/>.</summary>
    public Task<CanvasResult<CanvasToolOutput>> WriteAsync(
        string? bridgeToken, string? harnessSessionId, string? canvasId, JsonNode? patch, int? ifVersion, CancellationToken ct = default)
        => RunKindsAsync(bridgeToken, harnessSessionId, async sessionId =>
        {
            if (string.IsNullOrWhiteSpace(canvasId))
                return MissingCanvasId();
            if (ifVersion is not { } version)
                return CanvasResult.Fail<CanvasToolOutput>(CanvasErrorKind.Invalid, "\"ifVersion\" is required: the canvas's version when you last read it. Call fleet_canvas_read.");

            var written = await canvases.WriteAsync(sessionId, canvasId, patch, version, CanvasActor.Agent, ct);
            if (!written.IsSuccess)
                return CanvasResult.Fail<CanvasToolOutput>(written.Error);

            var canvas = written.Value.Canvas;
            return CanvasResult.Ok(new CanvasToolOutput(
                $"{canvas.Title} · v{canvas.Version}",
                $"Wrote version {canvas.Version} of {CanvasText.CanvasName(canvas)} ({written.Value.Summary}).",
                canvas.Id,
                canvas.Version));
        }, ct);

    /// <summary>
    /// <c>fleet_canvas_act</c>: does one of the canvas's declared actions (the app's Restart, Stop, Output), as the agent. An action
    /// that declares <c>asks</c> first waits for the user's answer (<see cref="CanvasActionGate"/>).
    /// </summary>
    public Task<CanvasResult<CanvasToolOutput>> ActAsync(
        string? bridgeToken, string? harnessSessionId, string? canvasId, string? action, JsonNode? input, CancellationToken ct = default)
        => RunKindsAsync(bridgeToken, harnessSessionId, async sessionId =>
        {
            if (string.IsNullOrWhiteSpace(canvasId))
                return MissingCanvasId();
            if (actions is null)
                return CanvasResult.Fail<CanvasToolOutput>(CanvasErrorKind.NotFound, CanvasKindsFeature.TurnedOffMessage);

            var found = await actions.FindAsync(sessionId, canvasId, action);
            if (!found.IsSuccess)
                return CanvasResult.Fail<CanvasToolOutput>(found.Error);

            var (canvas, declared) = (found.Value.Canvas, found.Value.Action);
            if (gate is not null && await gate.AskFirstAsync(sessionId, canvas, declared, input, ct) is { } answer)
                return answer;

            var done = await actions.RunAsync(sessionId, canvas, declared, input, CanvasActor.Agent);
            if (!done.IsSuccess)
                return CanvasResult.Fail<CanvasToolOutput>(done.Error);

            return CanvasResult.Ok(new CanvasToolOutput($"{declared.Title} · {canvas.Title}", done.Value.Summary, canvas.Id, canvas.Version));
        }, ct);

    /// <summary>A canvas-kinds call: it runs only while Labs → Canvas kinds is on, as if the tools didn't exist.</summary>
    private Task<CanvasResult<CanvasToolOutput>> RunKindsAsync(
        string? bridgeToken, string? harnessSessionId, Func<string, Task<CanvasResult<CanvasToolOutput>>> call, CancellationToken ct)
        => RunAsync(bridgeToken, harnessSessionId, async sessionId => await kinds.IsEnabledAsync()
            ? await call(sessionId)
            : CanvasResult.Fail<CanvasToolOutput>(CanvasErrorKind.NotFound, CanvasKindsFeature.TurnedOffMessage), ct);

    private async Task<CanvasResult<CanvasToolOutput>> RunAsync(
        string? bridgeToken,
        string? harnessSessionId,
        Func<string, Task<CanvasResult<CanvasToolOutput>>> call,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(bridgeToken) || string.IsNullOrWhiteSpace(harnessSessionId))
            return UnknownCaller();

        var caller = await callers.ResolveAsync(bridgeToken, harnessSessionId, ct);
        if (caller is null)
            return UnknownCaller();

        using (userScope.Begin(caller.UserId))
            return await call(caller.FleetSessionId);
    }

    private static CanvasResult<CanvasToolOutput> UnknownCaller()
        => CanvasResult.Fail<CanvasToolOutput>(CanvasErrorKind.NotFound, UnknownCallerMessage);

    private static CanvasResult<CanvasToolOutput> MissingCanvasId()
        => CanvasResult.Fail<CanvasToolOutput>(CanvasErrorKind.Invalid, "\"canvasId\" is required. Call fleet_canvas_list to see the open canvases.");
}
