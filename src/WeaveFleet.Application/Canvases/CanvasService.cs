using System.Text.Json;
using System.Text.Json.Nodes;
using WeaveFleet.Application.Events;
using WeaveFleet.Application.Users;
using WeaveFleet.Domain.Entities;
using WeaveFleet.Domain.Events;
using WeaveFleet.Domain.Repositories;

namespace WeaveFleet.Application.Canvases;

/// <summary>
/// The <c>session.pages</c> event on the sessions topic: the session's open pages after one was shown, reopened or
/// closed, so its row in the session list stays current. Same fields as the list item's.
/// </summary>
public sealed record SessionPagesChanged(
    string SessionId,
    int PageCount,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)] string? LastPageShownAt);

public sealed class CanvasService(
    ICanvasRepository canvasRepository,
    IEventBroadcaster eventBroadcaster,
    IUserContext userContext,
    CanvasKindRegistry? kindRegistry = null) : ICanvasService
{
    private readonly CanvasKindRegistry _kinds = kindRegistry ?? CanvasKindRegistry.Default;

    // Writers only collide when the user and the agent change the same canvas at the same moment.
    private const int MaxWriteAttempts = 5;
    private const string ReopenedSummary = "reopened";

    /// <summary>The event carrying a session's open pages after they changed (<see cref="SessionPagesChanged"/>).</summary>
    public const string PagesChangedEvent = "session.pages";

    public async Task<IReadOnlyList<CanvasListItem>> ListAsync(string sessionId, CancellationToken ct = default)
    {
        var canvases = await canvasRepository.ListBySessionIdAsync(sessionId);
        // Diagram and sequence canvases were retired; migration 064 deletes them, and this keeps any that slip through off the panel.
        return canvases.Where(canvas => CanvasKinds.IsKnown(canvas.Kind)).Select(canvas => new CanvasListItem(canvas)).ToList();
    }

    public async Task<Canvas?> GetAsync(string sessionId, string canvasId, CancellationToken ct = default)
        => await canvasRepository.GetByIdAsync(sessionId, canvasId) is { } canvas && (_kinds.IsKnown(canvas.Kind) || ModCanvasOwner.ModOf(canvas.Kind) is not null) ? canvas : null;

    public async Task<CanvasResult<CanvasOutcome>> OpenAsync(
        string sessionId,
        string kind,
        string title,
        JsonNode? state,
        CancellationToken ct = default)
    {
        return await OpenWithTitleAsync(sessionId, kind, title, state, ct);
    }

    private async Task<CanvasResult<CanvasOutcome>> OpenWithTitleAsync(
        string sessionId,
        string kind,
        string title,
        JsonNode? state,
        CancellationToken ct)
    {
        title = title.Trim();
        if (title.Length == 0 || title.Length > CanvasLimits.MaxTitleLength)
            return CanvasResult.Fail<CanvasOutcome>(CanvasErrorKind.Invalid, $"\"title\" must be 1-{CanvasLimits.MaxTitleLength} characters.");

        for (var attempt = 0; attempt < MaxWriteAttempts; attempt++)
        {
            var existing = await canvasRepository.GetByTitleAsync(sessionId, title);
            if (existing is null)
                return await CreateAsync(sessionId, kind, title, state, ct);

            if (existing.Kind != kind)
            {
                return CanvasResult.Fail<CanvasOutcome>(
                    CanvasErrorKind.Invalid,
                    $"{CanvasText.CanvasName(existing)} is already a {existing.Kind} canvas. Use another title.");
            }

            var ops = CanvasOps.Replace(kind, existing.StateJson, state);
            if (!ops.IsSuccess)
                return CanvasResult.Fail<CanvasOutcome>(ops.Error);

            var wasClosed = existing.ClosedAt is not null;
            if (ops.Value.Count == 0)
            {
                if (wasClosed)
                    await canvasRepository.SetClosedAtAsync(sessionId, existing.Id, null);
                await canvasRepository.MarkAgentSeenAsync(sessionId, existing.Id, existing.Version);
                var current = await canvasRepository.GetByIdAsync(sessionId, existing.Id) ?? existing;
                if (wasClosed)
                {
                    await BroadcastUpdatedAsync(current, CanvasActor.Agent, ReopenedSummary, ct);
                    await BroadcastPagesAsync(current, ct);
                }
                await BroadcastFocusedAsync(current, ct);
                return CanvasResult.Ok(new CanvasOutcome(current, "no changes", Created: false));
            }

            var change = CanvasOps.Apply(kind, existing.StateJson, ops.Value);
            if (!change.IsSuccess)
                return CanvasResult.Fail<CanvasOutcome>(change.Error);

            var updated = await TryWriteAsync(existing, change.Value, CanvasActor.Agent, agentSeenVersion: existing.Version + 1);
            if (updated is null)
                continue;

            if (wasClosed)
            {
                await canvasRepository.SetClosedAtAsync(sessionId, existing.Id, null);
                updated.ClosedAt = null;
            }

            await BroadcastUpdatedAsync(updated, CanvasActor.Agent, change.Value.Summary, ct);
            await BroadcastPagesAsync(updated, ct);
            await BroadcastFocusedAsync(updated, ct);
            return CanvasResult.Ok(new CanvasOutcome(updated, change.Value.Summary, Created: false));
        }

        throw new InvalidOperationException($"Canvas \"{title}\" kept changing while it was being opened.");
    }

    public async Task<CanvasResult<CanvasOutcome>> OpenDeclaredAsync(
        string sessionId,
        string kind,
        JsonNode? input,
        string? title,
        CancellationToken ct = default)
    {
        if (CanvasKindRegistry.Default.Find(kind) is not DeclaredCanvasKind declared
            || declared.Package.Owner?.DraftSessionId is { } draft && draft != sessionId)
            return CanvasResult.Fail<CanvasOutcome>(CanvasErrorKind.Invalid, UnknownDeclaredKind(kind, sessionId));

        input = CanvasOps.Unwrap(input);
        if (CanvasOps.Open(kind, input) is { IsSuccess: false } invalid)
            return CanvasResult.Fail<CanvasOutcome>(invalid.Error);

        var key = declared.KeyOf(input);
        if (key is not null)
        {
            var open = (await canvasRepository.ListBySessionIdAsync(sessionId, includeClosed: true))
                .FirstOrDefault(canvas => canvas.Kind == kind && declared.KeyOf(JsonNode.Parse(canvas.StateJson)) == key);
            if (open is not null)
            {
                var wasClosed = open.ClosedAt is not null;
                if (wasClosed)
                {
                    await canvasRepository.SetClosedAtAsync(sessionId, open.Id, null);
                    open.ClosedAt = null;
                    await BroadcastUpdatedAsync(open, CanvasActor.Agent, ReopenedSummary, ct);
                }

                await BroadcastFocusedAsync(open, ct);
                return CanvasResult.Ok(new CanvasOutcome(open, "already open", Created: false));
            }
        }

        var name = title?.Trim() is { Length: > 0 } given ? given : key ?? declared.Package.Title;
        return await OpenWithTitleAsync(sessionId, kind, name, input, ct);
    }

    public async Task<CanvasResult<CanvasOutcome>> WriteAsync(
        string sessionId,
        string canvasId,
        JsonNode? patch,
        int ifVersion,
        CanvasActor actor,
        CancellationToken ct = default)
    {
        var canvas = await GetAsync(sessionId, canvasId, ct);
        if (canvas is null)
            return CanvasResult.Fail<CanvasOutcome>(NotFound(canvasId));
        if (CanvasKindRegistry.Default.Find(canvas.Kind) is null && ModCanvasOwner.ModOf(canvas.Kind) is { } mod)
            return CanvasResult.Fail<CanvasOutcome>(CanvasErrorKind.Invalid, $"{CanvasText.CanvasName(canvas)} belongs to the {mod} mod, which is off. Its state is kept; the user can turn the mod on in Settings → Mods.");
        if (CanvasKindRegistry.Default.Find(canvas.Kind) is not DeclaredCanvasKind)
        {
            return CanvasResult.Fail<CanvasOutcome>(
                CanvasErrorKind.Invalid,
                $"{CanvasText.CanvasName(canvas)} is a {canvas.Kind} canvas. fleet_canvas_write changes canvases of a declared kind such as plan.");
        }

        if (CanvasOps.Unwrap(patch) is not JsonArray operations)
            return CanvasResult.Fail<CanvasOutcome>(CanvasErrorKind.Invalid, "\"patch\" must be a JSON Patch (RFC 6902): a list such as [{\"op\":\"replace\",\"path\":\"/steps/0/done\",\"value\":true}].");

        // A write names the version it was made against; one against a version the canvas has left changes nothing.
        if (canvas.Version != ifVersion)
            return Stale(canvas, ifVersion);

        var change = CanvasOps.Apply(canvas.Kind, canvas.StateJson, [new PatchOp(operations)]);
        if (!change.IsSuccess)
            return CanvasResult.Fail<CanvasOutcome>(change.Error);

        var updated = await TryWriteAsync(
            canvas, change.Value, actor, actor == CanvasActor.Agent ? canvas.Version + 1 : canvas.AgentSeenVersion);
        if (updated is null)
        {
            // Another writer got in between: the same refusal, against what's stored now.
            var current = await GetAsync(sessionId, canvasId, ct) ?? canvas;
            return Stale(current, ifVersion);
        }

        await BroadcastUpdatedAsync(updated, actor, change.Value.Summary, ct);
        return CanvasResult.Ok(new CanvasOutcome(updated, change.Value.Summary, Created: false));
    }

    private static CanvasResult<CanvasOutcome> Stale(Canvas canvas, int ifVersion)
        => CanvasResult.Fail<CanvasOutcome>(new CanvasError(
            CanvasErrorKind.Stale,
            $"Refused, nothing changed: {CanvasText.CanvasName(canvas)} is at version {canvas.Version}, not {ifVersion}. "
            + $"Call fleet_canvas_read to see what changed since you last read, then write again with ifVersion {canvas.Version}.",
            canvas));

    private static string UnknownDeclaredKind(string kind, string sessionId)
        => $"No canvas kind \"{kind}\". Call fleet_canvas_kinds to see the kinds you can open: {string.Join(", ", CanvasKindRegistry.Default.DeclaredFor(sessionId).Select(k => k.Kind))}.";

    public async Task<CanvasResult<Canvas>> UpdatePageAsync(string sessionId, string canvasId, Func<PageState, PageState?> change, CancellationToken ct = default)
    {
        for (var attempt = 0; attempt < MaxWriteAttempts; attempt++)
        {
            var existing = await canvasRepository.GetByIdAsync(sessionId, canvasId);
            if (existing is not { Kind: CanvasKinds.Page }) // pages only: fleet_page_show
                return CanvasResult.Fail<Canvas>(CanvasErrorKind.NotFound, $"There's no page canvas {canvasId} in this session.");
            if (change(PageState.Parse(existing.StateJson)) is not { } page)
                return CanvasResult.Ok(existing);

            var applied = CanvasOps.Apply(CanvasKinds.Page, existing.StateJson, [new ShowPageOp(page)]);
            if (!applied.IsSuccess)
                return CanvasResult.Fail<Canvas>(applied.Error);

            var updated = await TryWriteAsync(existing, applied.Value, CanvasActor.Agent, existing.AgentSeenVersion);
            if (updated is null)
                continue;

            await BroadcastUpdatedAsync(updated, CanvasActor.Agent, applied.Value.Summary, ct);
            return CanvasResult.Ok(updated);
        }

        throw new InvalidOperationException($"Canvas {canvasId} kept changing while Fleet updated its page.");
    }

    public async Task<CanvasResult<string>> ReadAsync(string sessionId, string canvasId, CancellationToken ct = default)
    {
        var canvas = await GetAsync(sessionId, canvasId, ct);
        if (canvas is null)
            return CanvasResult.Fail<string>(NotFound(canvasId));

        // What changed since the agent last looked, taken before this read counts as a look.
        var since = CanvasKindRegistry.Default.Find(canvas.Kind) is DeclaredCanvasKind && canvas.AgentSeenVersion < canvas.Version
            ? CanvasText.RenderSince(await canvasRepository.ListRevisionsAsync(canvasId, canvas.AgentSeenVersion))
            : "";
        await canvasRepository.MarkAgentSeenAsync(sessionId, canvasId, canvas.Version);
        return CanvasResult.Ok(CanvasText.RenderFull(canvas) + since);
    }

    public async Task<CanvasResult<Canvas>> FocusAsync(string sessionId, string canvasId, CancellationToken ct = default)
    {
        var canvas = await canvasRepository.GetByIdAsync(sessionId, canvasId);
        if (canvas is null)
            return CanvasResult.Fail<Canvas>(NotFound(canvasId));

        if (canvas.ClosedAt is not null)
        {
            await canvasRepository.SetClosedAtAsync(sessionId, canvasId, null);
            canvas.ClosedAt = null;
            await BroadcastUpdatedAsync(canvas, CanvasActor.Agent, ReopenedSummary, ct);
            await BroadcastPagesAsync(canvas, ct);
        }

        await BroadcastFocusedAsync(canvas, ct);
        return CanvasResult.Ok(canvas);
    }

    public async Task<CanvasResult<Canvas>> CloseAsync(string sessionId, string canvasId, CancellationToken ct = default)
    {
        var canvas = await canvasRepository.GetByIdAsync(sessionId, canvasId);
        if (canvas is null)
            return CanvasResult.Fail<Canvas>(NotFound(canvasId));
        if (canvas.ClosedAt is not null)
            return CanvasResult.Ok(canvas);

        canvas.ClosedAt = DateTime.UtcNow.ToString("O");
        await canvasRepository.SetClosedAtAsync(sessionId, canvasId, canvas.ClosedAt);
        await BroadcastClosedAsync(canvas, ct);
        await BroadcastPagesAsync(canvas, ct);
        return CanvasResult.Ok(canvas);
    }

    private async Task<CanvasResult<CanvasOutcome>> CreateAsync(
        string sessionId,
        string kind,
        string title,
        JsonNode? state,
        CancellationToken ct)
    {
        var change = CanvasOps.Open(kind, state);
        if (!change.IsSuccess)
            return CanvasResult.Fail<CanvasOutcome>(change.Error);

        var now = DateTime.UtcNow.ToString("O");
        var canvas = new Canvas
        {
            Id = "cv_" + Ulid.NewUlid(),
            SessionId = sessionId,
            UserId = userContext.UserId,
            Kind = kind,
            Title = title,
            StateJson = change.Value.StateJson,
            Version = 1,
            AgentSeenVersion = 1,
            CreatedAt = now,
            UpdatedAt = now,
        };
        var revision = new CanvasRevision
        {
            CanvasId = canvas.Id,
            Version = 1,
            Actor = CanvasRevision.AgentActor,
            OpsJson = CanvasOps.ToJson(change.Value.Ops),
            CreatedAt = now,
        };

        if (!await canvasRepository.InsertAsync(canvas, revision))
            return CanvasResult.Fail<CanvasOutcome>(CanvasErrorKind.NotFound, $"No session {sessionId}.");

        await BroadcastUpdatedAsync(canvas, CanvasActor.Agent, change.Value.Summary, ct);
        await BroadcastPagesAsync(canvas, ct);
        await BroadcastFocusedAsync(canvas, ct);
        return CanvasResult.Ok(new CanvasOutcome(canvas, change.Value.Summary, Created: true));
    }

    /// <summary>Writes the next version, or returns <c>null</c> if another writer got there first.</summary>
    private async Task<Canvas?> TryWriteAsync(Canvas current, CanvasChange change, CanvasActor actor, int agentSeenVersion)
    {
        var now = DateTime.UtcNow.ToString("O");
        var next = new Canvas
        {
            Id = current.Id,
            SessionId = current.SessionId,
            UserId = current.UserId,
            Kind = current.Kind,
            Title = current.Title,
            StateJson = change.StateJson,
            Version = current.Version + 1,
            AgentSeenVersion = Math.Max(current.AgentSeenVersion, agentSeenVersion),
            CreatedAt = current.CreatedAt,
            UpdatedAt = now,
            ClosedAt = current.ClosedAt,
        };
        var revision = new CanvasRevision
        {
            CanvasId = current.Id,
            Version = next.Version,
            Actor = actor.ToRevisionActor(),
            OpsJson = CanvasOps.ToJson(change.Ops),
            CreatedAt = now,
        };

        return await canvasRepository.TryUpdateAsync(next, current.Version, revision) ? next : null;
    }

    private Task BroadcastUpdatedAsync(Canvas canvas, CanvasActor actor, string summary, CancellationToken ct)
    {
        using var state = JsonDocument.Parse(canvas.StateJson);
        var domainEvent = new CanvasUpdated
        {
            Payload = new CanvasUpdatedPayload
            {
                SessionId = canvas.SessionId,
                CanvasId = canvas.Id,
                Kind = canvas.Kind,
                Title = canvas.Title,
                Version = canvas.Version,
                Actor = actor.ToRevisionActor(),
                State = state.RootElement.Clone(),
                Summary = summary,
            },
        };

        return eventBroadcaster.BroadcastAsync(
            Topic(canvas.SessionId),
            "canvas.updated",
            JsonSerializer.SerializeToElement(domainEvent.Payload, ApplicationJsonContext.Default.CanvasUpdatedPayload),
            domainEvent,
            canvas.UserId,
            ct);
    }

    /// <summary>A page was shown, reopened or closed: the session's row in the list hears its pages now.</summary>
    private async Task BroadcastPagesAsync(Canvas canvas, CancellationToken ct)
    {
        if (CanvasKindRegistry.Default.Find(canvas.Kind) is not { AnnouncesSessionPages: true })
            return;

        var pages = (await canvasRepository.SummarizePagesAsync(canvas.SessionId)).GetValueOrDefault(canvas.SessionId);
        var payload = JsonSerializer.SerializeToElement(
            new SessionPagesChanged(canvas.SessionId, pages?.Count ?? 0, pages?.LastShownAt),
            ApplicationJsonContext.Default.SessionPagesChanged);
        await eventBroadcaster.BroadcastAsync("sessions", PagesChangedEvent, payload, canvas.UserId, ct);
    }

    private Task BroadcastFocusedAsync(Canvas canvas, CancellationToken ct)
    {
        var payload = RefPayload(canvas);
        return BroadcastRefAsync(canvas.UserId, "canvas.focused", payload, new CanvasFocused { Payload = payload }, ct);
    }

    private Task BroadcastClosedAsync(Canvas canvas, CancellationToken ct)
    {
        var payload = RefPayload(canvas);
        return BroadcastRefAsync(canvas.UserId, "canvas.closed", payload, new CanvasClosed { Payload = payload }, ct);
    }

    private Task BroadcastRefAsync(string userId, string type, CanvasRefPayload payload, DomainEvent domainEvent, CancellationToken ct)
        => eventBroadcaster.BroadcastAsync(
            Topic(payload.SessionId),
            type,
            JsonSerializer.SerializeToElement(payload, ApplicationJsonContext.Default.CanvasRefPayload),
            domainEvent,
            userId,
            ct);

    private static CanvasRefPayload RefPayload(Canvas canvas) => new() { SessionId = canvas.SessionId, CanvasId = canvas.Id };

    private static CanvasError NotFound(string canvasId)
        => new(CanvasErrorKind.NotFound, $"No canvas {canvasId} in this session. Call fleet_canvas_list to see the open canvases.");

    private static string Topic(string sessionId) => $"session:{sessionId}";
}
