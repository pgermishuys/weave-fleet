using System.Text.Json.Nodes;
using WeaveFleet.Application.Browser;
using WeaveFleet.Application.Pages;
using WeaveFleet.Domain.Entities;

namespace WeaveFleet.Application.Canvases;

public sealed class BrowserCanvasKind : ICanvasKind
{
    public string Kind => CanvasKinds.Browser;
    public string AllowedOp => CanvasOpNames.SetPage;
    public bool AnnouncesSessionPages => false;

    public string EmptyState() => new BrowserState().ToJson();

    public CanvasOp OpFromState(JsonNode? state)
    {
        if (state is not JsonObject root)
            throw new CanvasFormatException("\"state\" must be an object with \"url\".");

        var reader = new CanvasFieldReader(root, "state");
        reader.AllowOnly("url", "appId");
        return new SetPageOp(reader.Page("url"), reader.OptionalText("appId"));
    }

    public IReadOnlyList<CanvasOp> Replace(string stateJson, CanvasChange target)
    {
        var page = BrowserState.Parse(target.StateJson);
        var shown = BrowserState.Parse(stateJson);
        // Moving an app's tab to another page keeps it tied to the app (its Stop/Restart strip). The page may sit on
        // another port (a proxy in front of the app), which Fleet can't tell from an unrelated site, so a move that
        // names no app keeps the tie. Open another canvas title to leave the app behind.
        if (page.AppId is null && shown.AppId is not null)
            page.AppId = shown.AppId;
        return shown.Url == page.Url && shown.AppId == page.AppId ? [] : [new SetPageOp(page.Url, page.AppId)];
    }

    public CanvasResult<CanvasChange> Apply(string stateJson, IReadOnlyList<CanvasOp> ops)
    {
        var state = new BrowserState();
        foreach (var op in ops)
        {
            if (op is SetPageOp set)
            {
                state.Url = set.Url;
                state.AppId = set.AppId;
            }
        }

        if (BrowserStateValidator.Validate(state) is { } invalid)
            return CanvasResult.Fail<CanvasChange>(invalid);

        return CanvasResult.Ok(new CanvasChange(state.ToJson(), ops, CanvasText.Summarize(ops)));
    }

    public string RenderBody(Canvas canvas)
    {
        var page = BrowserState.Parse(canvas.StateJson);
        var text = "\nurl " + page.Url;
        return page.AppId is not null ? text + "\napp " + page.AppId : text;
    }

    public string? AppId(Canvas canvas) => BrowserState.Parse(canvas.StateJson).AppId;

    public int? PreviewPort(Canvas canvas)
        => BrowserState.Parse(canvas.StateJson).Url is { Length: > 0 } shown && LoopbackUrl.TryParse(shown, out var page) ? page.Port : null;

    public string? FleetPagePath(Canvas canvas) => null;

    // The app strip's buttons, in the order it draws them. Start and Restart share a place: only one applies at a time.
    public IReadOnlyList<CanvasAction> Actions { get; } =
    [
        new("start", "Start", "Starts the app again; it isn't running.", "play", CanvasActionWhen.NotLive),
        new("restart", "Restart", "Restarts the app Fleet runs for this canvas.", "rotate-ccw", CanvasActionWhen.Live),
        new("stop", "Stop", "Stops the app and its whole process tree.", "square", CanvasActionWhen.Live),
        new("output", "Output", "Reads the app's recent output. In the app strip it shows or hides the output panel.", "scroll-text", CanvasActionWhen.Always, Toggle: true),
    ];

    public async Task<IReadOnlyList<CanvasAction>> AvailableAsync(Canvas canvas, string sessionId, CanvasActionContext context)
    {
        if (AppId(canvas) is not { } appId || await context.Apps.GetAsync(sessionId, appId) is not { } app)
            return [];
        var live = app.Status is AppRunStatus.Starting or AppRunStatus.Running;
        return [.. Actions.Where(action => action.When switch
        {
            CanvasActionWhen.Live => live,
            CanvasActionWhen.NotLive => !live,
            _ => true,
        })];
    }

    public async Task<CanvasResult<CanvasActionOutcome>> ActAsync(
        Canvas canvas, string sessionId, CanvasAction action, JsonNode? input, CanvasActor actor, CanvasActionContext context)
    {
        if (AppId(canvas) is not { } appId)
            return CanvasResult.Fail<CanvasActionOutcome>(CanvasErrorKind.Invalid, "This canvas has no app.");

        switch (action.Name)
        {
            case "start" or "restart":
                var started = await context.Apps.RestartAsync(sessionId, appId);
                return started.App is { } run
                    ? CanvasResult.Ok(new CanvasActionOutcome($"{(action.Name == "start" ? "Started" : "Restarted")} `{run.Command}`: {run.Status.ToString().ToLowerInvariant()}.", run))
                    : CanvasResult.Fail<CanvasActionOutcome>(
                        started.IsNotFound ? CanvasErrorKind.NotFound : CanvasErrorKind.Refused, started.Problem ?? "The app couldn't be started.");
            case "stop":
                if (!await context.Apps.StopAsync(sessionId, appId))
                    return CanvasResult.Fail<CanvasActionOutcome>(CanvasErrorKind.NotFound, $"App {appId} not found.");
                return CanvasResult.Ok(new CanvasActionOutcome($"Stopped app {appId}.", await context.Apps.GetAsync(sessionId, appId)));
            case "output":
                var lines = context.Apps.Logs(appId, OutputLines);
                return CanvasResult.Ok(new CanvasActionOutcome(lines.Count == 0 ? "No output yet." : string.Join('\n', lines)));
            default:
                return CanvasResult.Fail<CanvasActionOutcome>(CanvasErrorKind.Invalid, $"A browser canvas has no action \"{action.Name}\".");
        }
    }

    private const int OutputLines = 40;
}

public sealed class PageCanvasKind : ICanvasKind
{
    public string Kind => CanvasKinds.Page;
    public string AllowedOp => CanvasOpNames.ShowPage;
    public bool AnnouncesSessionPages => true;

    public string EmptyState() => new PageState().ToJson();

    public CanvasOp OpFromState(JsonNode? state)
    {
        if (state is not JsonObject root)
            throw new CanvasFormatException("\"state\" must be an object with \"pageId\", \"entry\" and \"source\".");

        var r = new CanvasFieldReader(root, "state");
        r.AllowOnly("pageId", "entry", "source", "files", "bytes", "shownAt", "warnings", "label");
        return new ShowPageOp(new PageState
        {
            PageId = r.Page("pageId"),
            Entry = r.Page("entry"),
            Source = r.Page("source"),
            Files = (int)r.Number("files"),
            Bytes = (long)r.Number("bytes"),
            ShownAt = r.Page("shownAt"),
            Warnings = r.OptionalStrings("warnings"),
            Label = r.OptionalNonEmptyText("label"),
        });
    }

    // Every show is a new version, even of the same copy: the user's tab reloads on it.
    public IReadOnlyList<CanvasOp> Replace(string stateJson, CanvasChange target) => [new ShowPageOp(PageState.Parse(target.StateJson))];

    public CanvasResult<CanvasChange> Apply(string stateJson, IReadOnlyList<CanvasOp> ops)
    {
        var state = new PageState();
        foreach (var op in ops)
        {
            if (op is ShowPageOp show)
                state = show.Page;
        }

        if (PageStateValidator.Validate(state) is { } invalid)
            return CanvasResult.Fail<CanvasChange>(invalid);

        var json = state.ToJson();
        if (CanvasValidators.CheckSize(json) is { } tooLarge)
            return CanvasResult.Fail<CanvasChange>(tooLarge);

        return CanvasResult.Ok(new CanvasChange(json, ops, CanvasText.Summarize(ops)));
    }

    public string RenderBody(Canvas canvas)
    {
        var shown = PageState.Parse(canvas.StateJson);
        var text = new System.Text.StringBuilder();
        text.Append("\nsource ").Append(shown.Source)
            .Append("\ncopied ").Append(CanvasText.PageSize(shown.Files, shown.Bytes)).Append(" at ").Append(shown.ShownAt);
        foreach (var warning in shown.Warnings)
            text.Append("\nwarning ").Append(warning);
        return text.ToString();
    }

    public string? AppId(Canvas canvas) => null;

    public int? PreviewPort(Canvas canvas) => null;

    public string? FleetPagePath(Canvas canvas)
        => PageState.Parse(canvas.StateJson).PageId is { Length: > 0 } pageId ? $"/pages/{pageId}/" : null;
}
