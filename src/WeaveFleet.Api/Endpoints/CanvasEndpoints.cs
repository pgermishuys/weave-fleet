using WeaveFleet.Domain.Common;
using System.Text.Json;
using WeaveFleet.Application.Canvases;
using WeaveFleet.Application.Pages;
using WeaveFleet.Application.Sessions;
using WeaveFleet.Domain.Entities;

namespace WeaveFleet.Api.Endpoints;

#pragma warning disable IL2026 // RDG intercepts MapX calls in Web SDK projects making them trim-safe

/// <summary>
/// Canvases in a session's right panel. The agent opens and changes them; the user can list and close them.
/// Live changes arrive on <c>session:{id}</c> as <c>canvas.updated</c>, <c>canvas.closed</c> and <c>canvas.focused</c>.
/// </summary>
public static class CanvasEndpoints
{
    public static IEndpointRouteBuilder MapCanvasEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/sessions").WithTags("Canvases");

        // GET /api/sessions/{id}/canvases — the session's open canvases, oldest first, with their full state
        group.MapGet("/{id}/canvases", async (
            string id,
            SessionService sessionService,
            ICanvasService canvasService,
            CancellationToken ct) =>
        {
            var session = await sessionService.GetSessionAsync(id);
            if (session.IsFailure)
                return session.Error.ToSessionApiResult();

            var canvases = await canvasService.ListAsync(id, ct);
            return Results.Ok(canvases.Select(item => ToResponse(item.Canvas)).ToList());
        })
        .Produces<List<CanvasResponse>>(200)
        .Produces(404)
        .WithName("GetSessionCanvases");

        // POST /api/sessions/{id}/canvases — the user opens a canvas of a declared kind from the + menu (what fleet_canvas_open does for the agent)
        group.MapPost("/{id}/canvases", async (
            string id,
            OpenCanvasRequest request,
            SessionService sessionService,
            ICanvasService canvasService,
            CanvasKindsFeature kinds,
            CancellationToken ct) =>
        {
            var session = await sessionService.GetSessionAsync(id);
            if (session.IsFailure)
                return session.Error.ToSessionApiResult();
            if (!await kinds.IsEnabledAsync())
                return Results.Conflict(new ErrorResponse(CanvasKindsFeature.TurnedOffMessage));

            var input = request.Input is { ValueKind: not (System.Text.Json.JsonValueKind.Null or System.Text.Json.JsonValueKind.Undefined) } element
                ? System.Text.Json.Nodes.JsonNode.Parse(element.GetRawText())
                : new System.Text.Json.Nodes.JsonObject();
            var opened = await canvasService.OpenDeclaredAsync(id, request.Kind, input, null, ct);
            return opened.IsSuccess
                ? Results.Ok(ToResponse(opened.Value.Canvas))
                : Results.UnprocessableEntity(new ErrorResponse(opened.Error.Message));
        })
        .Produces<CanvasResponse>(200)
        .Produces(404)
        .Produces(409)
        .Produces(422)
        .WithName("OpenSessionCanvas");

        // DELETE /api/sessions/{id}/canvases/{canvasId} — close a canvas; the agent can open it again by title
        group.MapDelete("/{id}/canvases/{canvasId}", async (
            string id,
            string canvasId,
            SessionService sessionService,
            ICanvasService canvasService,
            CancellationToken ct) =>
        {
            var session = await sessionService.GetSessionAsync(id);
            if (session.IsFailure)
                return session.Error.ToSessionApiResult();

            var closed = await canvasService.CloseAsync(id, canvasId, ct);
            return closed.IsSuccess
                ? Results.NoContent()
                : Results.NotFound(new ErrorResponse($"Canvas {canvasId} not found."));
        })
        .Produces(204)
        .Produces(404)
        .WithName("CloseSessionCanvas");

        // POST /api/sessions/{id}/canvases/{canvasId}/focus — bring a canvas forward, reopening it if it was closed
        // (a tool card's "Show")
        group.MapPost("/{id}/canvases/{canvasId}/focus", async (
            string id,
            string canvasId,
            SessionService sessionService,
            ICanvasService canvasService,
            CancellationToken ct) =>
        {
            var session = await sessionService.GetSessionAsync(id);
            if (session.IsFailure)
                return session.Error.ToSessionApiResult();

            var focused = await canvasService.FocusAsync(id, canvasId, ct);
            return focused.IsSuccess
                ? Results.Ok(ToResponse(focused.Value))
                : Results.NotFound(new ErrorResponse($"Canvas {canvasId} not found."));
        })
        .Produces<CanvasResponse>(200)
        .Produces(404)
        .WithName("FocusSessionCanvas");

        // PATCH /api/sessions/{id}/canvases/{canvasId}/state — the user changes a declared canvas (ticks a Plan step). A write
        // against a version the canvas has left changes nothing and answers 409 with the canvas as it is.
        group.MapMethods("/{id}/canvases/{canvasId}/state", ["PATCH"], async (
            string id,
            string canvasId,
            CanvasPatchRequest request,
            HttpContext http,
            SessionService sessionService,
            ICanvasService canvasService,
            CanvasKindsFeature kinds,
            CancellationToken ct) =>
        {
            if (!await kinds.IsEnabledAsync())
                return Results.NotFound(new ErrorResponse(CanvasKindsFeature.TurnedOffMessage));
            if (http.IsAgentRequest())
                return Results.Json(new ErrorResponse("Only the user edits a canvas this way."), ApiJsonContext.Default.ErrorResponse, statusCode: StatusCodes.Status403Forbidden);

            var session = await sessionService.GetSessionAsync(id);
            if (session.IsFailure)
                return session.Error.ToSessionApiResult();

            var written = await canvasService.WriteAsync(
                id, canvasId, System.Text.Json.Nodes.JsonNode.Parse(request.Patch.GetRawText()), request.IfVersion, CanvasActor.User, ct);
            if (written.IsSuccess)
                return Results.Ok(ToResponse(written.Value.Canvas));

            var error = written.Error;
            if (error.Kind == CanvasErrorKind.Stale && error.Current is { } current)
            {
                using var state = JsonDocument.Parse(current.StateJson);
                return Results.Json(
                    new CanvasConflictResponse(error.Message, current.Id, current.Version, state.RootElement.Clone()),
                    ApiJsonContext.Default.CanvasConflictResponse,
                    statusCode: StatusCodes.Status409Conflict);
            }

            return error.Kind == CanvasErrorKind.NotFound
                ? Results.NotFound(new ErrorResponse(error.Message))
                : Results.UnprocessableEntity(new ErrorResponse(error.Message));
        })
        .Produces<CanvasResponse>(200)
        .Produces<CanvasConflictResponse>(409)
        .Produces(404)
        .WithName("PatchSessionCanvasState");

        // GET /api/canvas-actions — what each kind lets a person or an agent do to a canvas: the app strip's buttons. Always
        // answers, with Labs → Canvas kinds off too (only fleet_canvas_act, the agent's way in, is Labs).
        app.MapGet("/api/canvas-actions", (CanvasActionService actions) =>
            Results.Ok(actions.Declared().Select(pair => new CanvasKindActionsResponse(
                pair.Key,
                [.. pair.Value.Select(action => new CanvasActionResponse(action.Name, action.Title, action.Description, action.Icon, action.When, action.Toggle, action.Asks))])).ToList()))
        .Produces<List<CanvasKindActionsResponse>>(200)
        .WithName("GetCanvasActions");

        // POST /api/sessions/{id}/canvases/{canvasId}/actions/{action} — the user's click on one of a canvas's actions. The agent
        // comes through fleet_canvas_act, which can ask first; this never asks.
        group.MapPost("/{id}/canvases/{canvasId}/actions/{action}", async (
            string id,
            string canvasId,
            string action,
            CanvasActRequest? request,
            HttpContext http,
            SessionService sessionService,
            CanvasActionService actions,
            WeaveFleet.Application.Browser.AppRunService apps) =>
        {
            if (http.IsAgentRequest())
                return Results.Json(new ErrorResponse("Only the user clicks a canvas action. Call fleet_canvas_act."), ApiJsonContext.Default.ErrorResponse, statusCode: StatusCodes.Status403Forbidden);

            var session = await sessionService.GetSessionAsync(id);
            if (session.IsFailure)
                return session.Error.ToSessionApiResult();

            var done = await actions.ActAsUserAsync(id, canvasId, action, request?.Input is { } input ? System.Text.Json.Nodes.JsonNode.Parse(input.GetRawText()) : null);
            if (!done.IsSuccess)
            {
                return done.Error.Kind switch
                {
                    CanvasErrorKind.NotFound => Results.NotFound(new ErrorResponse(done.Error.Message)),
                    CanvasErrorKind.Refused => Results.Conflict(new ErrorResponse(done.Error.Message)),
                    _ => Results.UnprocessableEntity(new ErrorResponse(done.Error.Message)),
                };
            }

            return Results.Ok(new CanvasActResponse(
                done.Value.Summary,
                done.Value.App is { } run ? BrowserEndpoints.ToResponse(run, apps.Logs(run.Id, BrowserEndpoints.LogLines)) : null));
        })
        .Produces<CanvasActResponse>(200)
        .Produces(404)
        .Produces(409)
        .Produces(422)
        .WithName("ActOnSessionCanvas");

        // GET /api/canvas-kinds — the kinds packages declare. Empty while Labs → Canvas kinds is off.
        // A mod's kinds (Mods on, mod loaded) are in it with the mod's name; ?sessionId= adds the kinds of that session's drafts.
        app.MapGet("/api/canvas-kinds", async (CanvasKindsFeature kinds, CanvasKindRegistry registry, string? sessionId) =>
            Results.Ok(!await kinds.IsEnabledAsync()
                ? []
                : registry.DeclaredFor(sessionId).Select(kind => new CanvasKindResponse(
                    kind.Package.Id, kind.Package.Version, kind.Package.Title, kind.Package.Icon, kind.Package.Description,
                    kind.Package.Owner?.Mod, kind.Package.Frame is null ? "pane" : "frame", kind.Package.Owner?.DraftSessionId is not null,
                    kind.Package.LocalId)).ToList()))
        .Produces<List<CanvasKindResponse>>(200)
        .WithName("GetCanvasKinds");

        // POST /api/sessions/{id}/page-choices/{callId}/send — the user sends the pick they made on a waiting page, from
        // Fleet's bar under it. POST …/skip ends the wait without one. Only the user: an agent can't answer its own page.
        group.MapPost("/{id}/page-choices/{callId}/send", (string id, string callId, PageChoiceSendRequest request, HttpContext http, SessionService sessionService, PageChoices choices, PageBridge pages)
            => request.Value?.Trim() is not { Length: > 0 and <= MaxChoiceValue } value
                ? Task.FromResult(Results.BadRequest(new ErrorResponse($"\"value\" must be 1-{MaxChoiceValue} characters.")))
                : EndChoiceAsync(id, callId, http, sessionService, choices, pages,
                    PageChoiceAnswer.Picked(value, request.Summary?.Trim() is { Length: > 0 } summary ? Shorten(summary) : Shorten(value))))
        .WithName("SendPageChoice");

        group.MapPost("/{id}/page-choices/{callId}/skip", (string id, string callId, HttpContext http, SessionService sessionService, PageChoices choices, PageBridge pages)
            => EndChoiceAsync(id, callId, http, sessionService, choices, pages, PageChoiceAnswer.NotAnswered(PageChoiceReasons.Skipped)))
        .WithName("SkipPageChoice");

        return app;
    }

    // Room for a page of many questions sending every answer at once (client page-bridge.ts MAX_CHOICE_LENGTH).
    private const int MaxChoiceValue = 16_000;

    private static string Shorten(string summary) => summary.Length <= 200 ? summary : TextCut.Head(summary, 200);

    private static async Task<IResult> EndChoiceAsync(
        string id, string callId, HttpContext http, SessionService sessionService, PageChoices choices, PageBridge pages, PageChoiceAnswer answer)
    {
        if (http.IsAgentRequest())
            return Results.Json(new ErrorResponse("Only the user answers a page."), ApiJsonContext.Default.ErrorResponse, statusCode: StatusCodes.Status403Forbidden);

        var session = await sessionService.GetSessionAsync(id);
        if (session.IsFailure)
            return session.Error.ToSessionApiResult();

        if (!choices.End(id, callId, answer))
            return Results.NotFound(new ErrorResponse("This page isn't waiting for a pick anymore."));

        await pages.AcknowledgeChoiceAsync(id, callId, answer);
        return Results.NoContent();
    }

    private static CanvasResponse ToResponse(Canvas canvas)
    {
        using var state = JsonDocument.Parse(canvas.StateJson);
        return new CanvasResponse(canvas.Id, canvas.Kind, canvas.Title, canvas.Version, state.RootElement.Clone());
    }
}
#pragma warning restore IL2026
