using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using WeaveFleet.Api;
using WeaveFleet.Application.Browser;
using WeaveFleet.Application.Canvases;
using WeaveFleet.Application.DTOs;
using WeaveFleet.Application.Git;
using WeaveFleet.Application.Machines;
using WeaveFleet.Application.Mods;
using WeaveFleet.Application.Progress;
using WeaveFleet.Application.Pages;
using WeaveFleet.Application.Sessions;
using WeaveFleet.Application.Updates;
using WeaveFleet.Application.Sessions.Asks;
using WeaveFleet.Application.Sessions.Catalog;
using WeaveFleet.Application.Sessions.Compaction;
using WeaveFleet.Application.Sessions.Creation;
using WeaveFleet.Application.Sessions.Files;
using WeaveFleet.Application.Sessions.Forking;
using WeaveFleet.Application.Sessions.History;
using WeaveFleet.Application.Sessions.Prompting;
using WeaveFleet.Application.Workspaces;
using WeaveFleet.Application.Sessions.Shell;
using WeaveFleet.Application.Sessions.Side;
using WeaveFleet.Application.Sessions.Work;
using WeaveFleet.Application.SessionSources;
using WeaveFleet.Application.Users;
using WeaveFleet.Domain.Entities;
using WeaveFleet.Domain.Harnesses;
using WeaveFleet.Domain.Repositories;

namespace WeaveFleet.Api.Endpoints;

#pragma warning disable IL2026 // RDG intercepts MapX calls in Web SDK projects making them trim-safe

public static class SessionEndpoints
{
    /// <summary>
    /// How long a slash command's request waits for the harness to take it. Every harness takes one well inside this;
    /// OpenCode 1 answers only when the command's turn ends, so it gets 202 after this and its turn goes on.
    /// </summary>
    internal static readonly TimeSpan CommandAnswerWait = TimeSpan.FromSeconds(60);

    public static IEndpointRouteBuilder MapSessionEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/sessions").WithTags("Sessions");

        // GET /api/sessions?limit=&offset=&status=&projectId=&tags=
        group.MapGet("/", async (
            SessionService sessionService,
            ISessionRepository sessionRepository,
            ISessionSourceUsageRepository sessionSourceUsageRepository,
            IProjectRepository projectRepository,
            IWorkspaceRepository workspaceRepository,
            SessionActivityTracker activityTracker,
            SessionCapabilitiesResolver capabilitiesResolver,
            SessionProgressReader progressReader,
            IDelegationRepository delegationRepository,
            ICanvasRepository canvasRepository,
            IScheduledRetryRepository scheduledRetries,
            SessionInterruptions restartInterruptions,
            ISessionInterruptionRepository interruptionRepository,
            WeaveFleet.Application.TerminalSessions.TerminalSessionPresence terminalPresence,
            CancellationToken ct,
            int limit = 100,
            int offset = 0,
            string? status = null,
            string? retentionStatus = null,
            string? projectId = null,
            string? tags = null) =>
        {
            IReadOnlyList<string>? statuses = status is not null
                ? [status]
                : null;

            IReadOnlyList<string>? tagsList = tags is not null
                ? tags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                : null;

            var result = await sessionService.ListSessionsAsync(limit, offset, statuses, projectId, retentionStatus, tagsList);
            return await result.Match<Task<IResult>>(async sessions =>
                {
                    var projectNamesById = (await projectRepository.ListAsync())
                        .ToDictionary(project => project.Id, project => project.Name, StringComparer.Ordinal);

                    // Get child-to-parent mapping for all active children
                    var childToParent = await sessionRepository.GetActiveChildToParentMappingAsync();

                    // Filter to only include parents whose children are actually busy according to the activity tracker.
                    // A child working in the background isn't its parent's work: the parent is free until it's told.
                    var parentIdsWithBusyChildren = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var (childId, parentId) in childToParent)
                    {
                        if (activityTracker.IsChildInBackground(childId))
                            continue;

                        var childActivityStatus = activityTracker.GetEffectiveActivityStatus(childId);
                        if (SessionActivityTracker.IsWorking(childActivityStatus))
                        {
                            parentIdsWithBusyChildren.Add(parentId);
                        }
                    }

                    var originsBySessionId = await sessionSourceUsageRepository.GetPrimaryBySessionIdsAsync(
                        sessions.Select(session => session.Id).ToArray());

                    var workspacesById = (await workspaceRepository.ListAsync())
                        .ToDictionary(workspace => workspace.Id, StringComparer.Ordinal);

                    var progressBySessionId = await progressReader.GetSummariesAsync(
                        sessions.Select(session => session.Id).ToArray(), ct);

                    var runningWorkBySessionId = await delegationRepository.CountRunningAsync(
                        sessions.Select(session => session.Id).ToArray());

                    var pagesBySessionId = await canvasRepository.SummarizePagesAsync();

                    var retriesBySessionId = (await scheduledRetries.ListForUserAsync())
                        .ToDictionary(retry => retry.SessionId, ScheduledRetryView.From, StringComparer.Ordinal);

                    var interruptedBySessionId = restartInterruptions.Enabled
                        ? (await interruptionRepository.ListForUserAsync())
                            .ToDictionary(item => item.SessionId, item => SessionInterruptionView.From(item, restartInterruptions.WillContinueByItself(item.SessionId)), StringComparer.Ordinal)
                        : new Dictionary<string, SessionInterruptionView>(StringComparer.Ordinal);

                    var failedBySessionId = (await interruptionRepository.ListFailuresForUserAsync())
                        .ToDictionary(item => item.Key, item => SessionFailureView.From(item.Value), StringComparer.Ordinal);

                    return Results.Ok(sessions.Select(session => ToListResponse(session, parentIdsWithBusyChildren, projectNamesById, originsBySessionId, activityTracker, capabilitiesResolver, workspacesById) with
                    {
                        Progress = progressBySessionId.GetValueOrDefault(session.Id),
                        RunningWorkCount = runningWorkBySessionId.GetValueOrDefault(session.Id),
                        PageCount = pagesBySessionId.GetValueOrDefault(session.Id)?.Count ?? 0,
                        LastPageShownAt = pagesBySessionId.GetValueOrDefault(session.Id)?.LastShownAt,
                        ScheduledRetry = retriesBySessionId.GetValueOrDefault(session.Id),
                        Interrupted = interruptedBySessionId.GetValueOrDefault(session.Id),
                        Failed = failedBySessionId.GetValueOrDefault(session.Id),
                        InTerminal = session.SpawnKind == SpawnKinds.Terminal && session.HarnessResumeToken is { } resumeToken && terminalPresence.IsOpen(resumeToken),
                    }).ToList());
                },
                error => Task.FromResult(Results.Problem(error.Description) as IResult));
        })
        .Produces<List<SessionListResponse>>(200)
        .WithName("GetSessions");

        // GET /api/sessions/now — what each of the user's sessions is doing this second, by session id: mission control's
        // "now" lines. The first call starts the bookkeeping, so it answers empty until agents do something next.
        group.MapGet("/now", (SessionNowTracker nowTracker, IUserContext user) =>
        {
            nowTracker.Activate();
            return Results.Ok(nowTracker.GetFor(user.UserId));
        })
        .Produces<IReadOnlyDictionary<string, SessionNow>>(200)
        .WithName("GetSessionsNow");

        // GET /api/sessions/{id}
        group.MapGet("/{id}", async (
            string id,
            SessionService sessionService,
            IWorkspaceRepository workspaceRepository,
            IProjectRepository projectRepository,
            ISessionSourceUsageRepository sessionSourceUsageRepository,
            SessionActivityTracker activityTracker,
            SessionCapabilitiesResolver capabilitiesResolver,
            IHarnessProfileRepository harnessProfiles) =>
        {
            var result = await sessionService.GetSessionAsync(id);
            return await result.Match<Task<IResult>>(
                async session =>
                {
                    var workspace = await workspaceRepository.GetByIdAsync(session.WorkspaceId);
                    var project = session.ProjectId is not null ? await projectRepository.GetByIdAsync(session.ProjectId) : null;
                    var profile = session.HarnessProfileId is not null ? await harnessProfiles.GetByIdAsync(session.HarnessProfileId) : null;
                    var primaryOrigin = await sessionSourceUsageRepository.GetPrimaryBySessionIdAsync(session.Id);
                    var activityStatus = activityTracker.GetEffectiveActivityStatus(session.Id) ?? "idle";
                    // A page opened while the harness waits to retry still says which attempt, why and when.
                    var retry = activityStatus == ActivityStatuses.Retry ? activityTracker.Get(session.Id) : null;

                    return Results.Ok(new GetSessionResponse(
                        Id: session.Id,
                        InstanceId: session.InstanceId,
                        ParentSessionId: session.ParentSessionId,
                        WorkspaceId: session.WorkspaceId,
                        WorkspaceDirectory: workspace?.Directory ?? session.Directory,
                        WorkspaceDisplayName: workspace?.DisplayName,
                        SourceDirectory: workspace?.SourceDirectory,
                        IsolationStrategy: workspace?.IsolationStrategy ?? "existing",
                        Branch: workspace?.Branch,
                        Title: session.Title,
                        CreatedAt: session.CreatedAt,
                        StoppedAt: session.StoppedAt,
                        ActivityStatus: activityStatus,
                        LifecycleStatus: session.LifecycleStatus,
                        RetentionStatus: session.RetentionStatus,
                        ArchivedAt: session.ArchivedAt,
                        TotalTokens: session.TotalTokens > 0 ? session.TotalTokens : null,
                        TotalCost: session.TotalCost > 0 ? session.TotalCost : null,
                        HarnessType: session.HarnessType,
                        ProjectId: session.ProjectId,
                        ProjectName: project?.Name,
                        Origin: primaryOrigin is not null ? ToOriginDto(primaryOrigin) : null,
                        Capabilities: capabilitiesResolver.Resolve(session),
                        HarnessProfileId: session.HarnessProfileId,
                        HarnessProfileName: profile?.Name)
                    {
                        CheckoutRemovedAt = workspace is { IsolationStrategy: "worktree" } ? workspace.CleanedUpAt : null,
                        ForkedFromSessionId = session.ForkedFromSessionId,
                        SpawnedBySessionId = session.SpawnedBySessionId,
                        SpawnKind = session.SpawnKind,
                        LineageDetachedAt = session.LineageDetachedAt,
                        PinOrder = session.PinOrder,
                        RetryAttempt = retry?.RetryAttempt,
                        RetryMaxAttempts = retry?.RetryMax,
                        RetryMessage = retry?.RetryMessage,
                        RetryNext = retry?.RetryNext?.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                    });
                },
                error => Task.FromResult(error.ToSessionApiResult()));
        })
        .WithName("GetSession");

        // GET /api/sessions/{id}/origin
        group.MapGet("/{id}/origin", async (
            string id,
            SessionService sessionService,
            ISessionSourceUsageRepository sessionSourceUsageRepository) =>
        {
            var sessionResult = await sessionService.GetSessionAsync(id);
            return await sessionResult.Match<Task<IResult>>(
                async _ =>
                {
                    var usages = await sessionSourceUsageRepository.ListBySessionIdAsync(id);
                    var provenance = usages
                        .OrderBy(usage => TryParseUnixMs(usage.CreatedAt))
                        .Select(ToOriginRecordDto)
                        .ToList();

                    return Results.Ok(provenance);
                },
                error => Task.FromResult(error.ToSessionApiResult()));
        })
        .Produces<IReadOnlyList<SessionOriginRecordDto>>(200)
        .Produces(404)
        .WithName("GetSessionOrigin");

        // GET /api/sessions/{id}/delegations
        group.MapGet("/{id}/delegations", async (
            string id,
            SessionService sessionService,
            DelegationService delegationService) =>
        {
            var sessionResult = await sessionService.GetSessionAsync(id);
            return await sessionResult.Match<Task<IResult>>(
                async _ => Results.Ok(await delegationService.GetDelegationsAsync(id)),
                error => Task.FromResult(error.ToSessionApiResult()));
        })
        .Produces<IReadOnlyList<DelegationDto>>(200)
        .Produces(404)
        .WithName("GetSessionDelegations");

        // GET /api/sessions/{id}/work?all= — the work the session's agent left running, and what ended in the last few
        // minutes with its result; everything it ever ran with all=true.
        group.MapGet("/{id}/work", async (
            string id,
            SessionService sessionService,
            DelegationService work,
            bool all = false) =>
        {
            var sessionResult = await sessionService.GetSessionAsync(id);
            return await sessionResult.Match<Task<IResult>>(
                async _ => Results.Ok(await work.GetWorkAsync(id, all)),
                error => Task.FromResult(error.ToSessionApiResult()));
        })
        .Produces<IReadOnlyList<WeaveFleet.Domain.Events.RunningWorkItem>>(200)
        .Produces(404)
        .WithName("GetSessionWork");

        // POST /api/sessions/{id}/work/{workId}/stop — stops one piece of running work; workId is the item's id.
        group.MapPost("/{id}/work/{workId}/stop", async (string id, string workId, SessionWork sessionWork, CancellationToken ct) =>
        {
            var result = await sessionWork.StopWorkAsync(id, workId, ct);
            return result.Match(Results.Ok, error => error.ToSessionApiResult());
        })
        .Produces<WeaveFleet.Domain.Events.RunningWorkItem>(200)
        .Produces(400)
        .Produces(404)
        .Produces(409)
        .WithName("StopSessionWork");

        // GET /api/sessions/{id}/work/{workId}/output?offset= — a page of its output from byte offset.
        group.MapGet("/{id}/work/{workId}/output", async (string id, string workId, SessionWork sessionWork, CancellationToken ct, long offset = 0) =>
        {
            var result = await sessionWork.ReadWorkOutputAsync(id, workId, offset, ct);
            return result.Match(
                output => Results.Ok(new WorkOutputResponse(output.Text, output.NextOffset, output.Size, output.Truncated)),
                error => error.ToSessionApiResult());
        })
        .Produces<WorkOutputResponse>(200)
        .Produces(400)
        .Produces(404)
        .Produces(409)
        .WithName("GetSessionWorkOutput");

        // POST /api/sessions — create session (SessionCreation)
        group.MapPost("/", async (
            CreateSessionApiRequest req,
            SessionCreation sessionCreation,
            HttpContext http,
            SessionMessagesFeature sessionMessages,
            IUserContext userContext) =>
        {
            // With messages on, an agent gives a new session its task through fleet_message, which says who sent it.
            if (!string.IsNullOrWhiteSpace(req.InitialPrompt) && http.IsAgentRequest() && await sessionMessages.IsEnabledAsync())
                return Results.Conflict(new ErrorResponse("Start the session without an initialPrompt, then use the fleet_message tool to give it the task."));

            // The session doesn't exist yet, so the model can't be checked against its harness; a wrong one
            // shows up as the first reply's error, as it would for any prompt.
            if (req.Model is not null
                && (req.Model.LegacyValue is not null || string.IsNullOrWhiteSpace(req.Model.ProviderId) || string.IsNullOrWhiteSpace(req.Model.ModelId)))
            {
                return Results.BadRequest(new ErrorResponse("Model must include both providerID and modelID."));
            }

            var result = await sessionCreation.CreateSessionAsync(new CreateSessionRequest
            {
                Directory = req.Directory,
                Title = req.Title,
                IsolationStrategy = req.IsolationStrategy,
                Branch = req.Branch,
                HarnessType = req.HarnessType,
                HarnessProfileId = req.HarnessProfileId,
                InitialPrompt = req.InitialPrompt,
                InitialAttachments = req.Attachments?.Select(a => new HarnessAttachment(a.Mime, a.Filename ?? "image.png", a.Data)).ToList(),
                SessionReferences = ToSessionReferences(req.SessionReferences),
                Source = req.Source,
                OnCompleteTargetSessionId = req.OnComplete?.NotifySessionId,
                OnCompleteTargetInstanceId = req.OnComplete?.NotifyInstanceId,
                ProjectId = req.ProjectId,
                Tags = req.Tags,
                Agent = req.Agent,
                ProviderId = req.Model?.ProviderId,
                ModelId = req.Model?.ModelId,
                SpawnedBySessionId = await CallingSessionAsync(http, userContext),
            });
            return result.Match(
                r => Results.Ok(new CreateSessionApiResponse(
                    r.InstanceId,
                    r.WorkspaceId,
                    r.Session,
                    r.Branch)),
                err => err.ToSessionApiResult());
        })
        .WithName("CreateSession");

        group.MapPost("/{id}/source-preview", async (string id, PreviewSessionSourceApiRequest req, SessionPrompting sessionPrompting) =>
        {
            var result = await sessionPrompting.PreviewAddSourceToSessionAsync(id, req.Source);
            return result.Match(
                envelope => Results.Ok(new PreviewSessionResponse(
                    new SessionPreviewEnvelope(
                        envelope.OriginLabel,
                        envelope.Content,
                        envelope.IsTruncated,
                        envelope.CharacterCount))),
                err => err.ToSessionApiResult());
        })
        .WithName("PreviewSessionSource");

        group.MapPost("/{id}/sources", async (string id, AddSessionSourceApiRequest req, SessionPrompting sessionPrompting) =>
        {
            var result = await sessionPrompting.AddSourceToSessionAsync(id, req.Source, req.Confirm);
            return result.Match(_ => Results.Ok(), err => err.ToSessionApiResult());
        })
        .WithName("AddSessionSource");

        // POST /api/sessions/{id}/prompt
        group.MapPost("/{id}/prompt", async (string id, SendPromptApiRequest req, SessionPrompting sessionPrompting, SessionService sessionService, InstanceTracker tracker, HttpContext http, SessionMessagesFeature sessionMessages, SessionReferenceExpander references, ModFollowUps modFollowUps, PageChoices pageChoices, UpdateRestartGate restartGate, SessionFocusTracker focusTracker, CancellationToken ct) =>
        {
            // Restarting into an update: a turn started now would be cut off a moment later.
            if (restartGate.IsRestarting)
                return Results.Json(new ErrorResponse("Fleet is restarting to update. Try again in a moment."), ApiJsonContext.Default.ErrorResponse, statusCode: StatusCodes.Status503ServiceUnavailable);

            // With messages on, agents message sessions through fleet_message, which says who sent it; this path
            // would make the text look like the user's.
            if (http.IsAgentRequest() && await sessionMessages.IsEnabledAsync())
                return Results.Conflict(new ErrorResponse(SessionMessages.UseTheToolMessage));

            // The user speaking starts mods' count of follow-ups over, and ends a page's wait for their pick, before the
            // text reaches the harness: a turn held on the page can't take a steer or reach the queue's turn end.
            modFollowUps.UserSpoke(id);
            if (!http.IsAgentRequest())
                pageChoices.EndAll(id, PageChoiceAnswer.NotAnswered(PageChoiceReasons.WroteInstead));

            var modelResolution = await ResolveSessionModelAsync(id, req.Model, sessionService, tracker, ct);
            if (modelResolution.ErrorResult is not null)
                return modelResolution.ErrorResult;

            if (!TryReadDelivery(req.Delivery, out var delivery))
                return Results.BadRequest(new ErrorResponse("delivery must be \"queue\" or \"steer\"."));

            // Sessions picked from the @ list go to the agent as a block after the text (SessionReferences).
            var text = await references.ExpandAsync(id, req.Text, ToSessionReferences(req.SessionReferences), ct);
            if (text.IsFailure)
                return text.Error.ToSessionApiResult();

            // Skills named with $ in the text; each harness sends them its own way (SkillMentions).
            var skills = SkillMentions.Validate(req.Text, req.Skills);
            if (skills.IsFailure)
                return skills.Error.ToSessionApiResult();

            var attachments = req.Attachments?.Select(a => new HarnessAttachment(a.Mime, a.Filename ?? "image.png", a.Data)).ToList();
            var options = new PromptOptions { Agent = req.Agent, Skills = skills.Value, ProviderId = modelResolution.ProviderId, ModelId = modelResolution.ModelId, Attachments = attachments, Effort = req.Effort, Delivery = delivery };
            var result = await sessionPrompting.PromptSessionWithReceiptAsync(id, text.Value, options, req.UserMessageId, req.CorrelationId, ct);
            // The user prompted it: what Fleet told them before is old news, so the next "finished" is news again.
            if (result.IsSuccess && !http.IsAgentRequest())
                focusTracker.Touch(id);
            return result.Match(r => Results.Ok(new SendPromptApiResponse(r.EventId, r.CorrelationId, r.MessageId)), err => err.ToSessionApiResult());
        })
        .WithName("PromptSession");

        // GET /api/sessions/{id}/queue — the messages the user queued while the agent works, first to go first.
        group.MapGet("/{id}/queue", async (string id, PromptQueueService queue) =>
        {
            var result = await queue.ListAsync(id);
            return result.Match(
                items => Results.Json(items.Select(QueuedPromptView.From).ToList(), ApiJsonContext.Default.ListQueuedPromptView),
                err => err.ToSessionApiResult());
        })
        .WithName("ListSessionQueue");

        // POST /api/sessions/{id}/queue — queue a message, a slash command or a shell command. Fleet sends it when the
        // turn ends (at once, when the session turns out to be idle); the queue is Fleet's, so leaving the session or
        // closing the browser doesn't lose it. Gated as a prompt is.
        group.MapPost("/{id}/queue", async (string id, QueuePromptApiRequest req, PromptQueueService queue, SessionService sessionService, InstanceTracker tracker, HttpContext http, SessionReferenceExpander references, ModFollowUps modFollowUps, PageChoices pageChoices, SessionFocusTracker focusTracker, CancellationToken ct) =>
        {
            // The queue is the user's composer; agents message sessions with their own tool.
            if (http.IsAgentRequest())
                return Results.Json(new ErrorResponse("Agents message sessions with their own tool."), ApiJsonContext.Default.ErrorResponse, statusCode: StatusCodes.Status403Forbidden);

            modFollowUps.UserSpoke(id);
            pageChoices.EndAll(id, PageChoiceAnswer.NotAnswered(PageChoiceReasons.WroteInstead));

            var modelResolution = await ResolveSessionModelAsync(id, req.Model, sessionService, tracker, ct);
            if (modelResolution.ErrorResult is not null)
                return modelResolution.ErrorResult;

            // A queued message keeps its references as the block it goes with, written now (SessionReferences).
            var text = req.Text;
            if (req.Kind is null or "prompt")
            {
                var expanded = await references.ExpandAsync(id, req.Text, ToSessionReferences(req.SessionReferences), ct);
                if (expanded.IsFailure)
                    return expanded.Error.ToSessionApiResult();
                text = expanded.Value;
            }

            var skills = SkillMentions.Validate(req.Text, req.Skills);
            if (skills.IsFailure)
                return skills.Error.ToSessionApiResult();

            var result = await queue.EnqueueAsync(
                id,
                new QueuePromptRequest(text, req.Kind, req.Command, req.Arguments, req.Agent, modelResolution.ProviderId, modelResolution.ModelId, req.Effort, Skills: skills.Value),
                ct);
            if (result.IsSuccess && !http.IsAgentRequest())
                focusTracker.Touch(id);
            return result.Match(
                item => Results.Json(QueuedPromptView.From(item), ApiJsonContext.Default.QueuedPromptView, statusCode: StatusCodes.Status201Created),
                err => err.ToSessionApiResult());
        })
        .WithName("QueueSessionPrompt");

        // DELETE /api/sessions/{id}/queue/{itemId} — take a queued message back.
        group.MapDelete("/{id}/queue/{itemId}", async (string id, string itemId, PromptQueueService queue, CancellationToken ct) =>
        {
            var result = await queue.RemoveAsync(id, itemId, ct);
            return result.Match(_ => Results.NoContent(), err => err.ToSessionApiResult());
        })
        .WithName("RemoveQueuedPrompt");

        // POST /api/sessions/{id}/queue/{itemId}/send — send a queued message now: into the running turn where the
        // harness can take it (a steer), or as usual when the session is idle.
        group.MapPost("/{id}/queue/{itemId}/send", async (string id, string itemId, PromptQueueService queue, PageChoices pageChoices, CancellationToken ct) =>
        {
            pageChoices.EndAll(id, PageChoiceAnswer.NotAnswered(PageChoiceReasons.WroteInstead));
            var result = await queue.SendNowAsync(id, itemId, ct);
            return result.Match(_ => Results.Accepted(), err => err.ToSessionApiResult());
        })
        .WithName("SendQueuedPromptNow");

        // GET /api/sessions/{id}/retry — when Fleet tries a turn a model provider's limit stopped again; 204 when it won't.
        group.MapGet("/{id}/retry", async (string id, TurnRetryService retries) =>
        {
            var result = await retries.GetAsync(id);
            return result.Match(
                retry => retry is null
                    ? Results.NoContent()
                    : Results.Json(ScheduledRetryView.From(retry), ApiJsonContext.Default.ScheduledRetryView),
                err => err.ToSessionApiResult());
        })
        .WithName("GetSessionRetry");

        // DELETE /api/sessions/{id}/retry — don't retry: the user takes it from here, and what they queued goes now.
        group.MapDelete("/{id}/retry", async (string id, TurnRetryService retries, CancellationToken ct) =>
        {
            var result = await retries.CancelAsync(id, ct);
            return result.Match(_ => Results.NoContent(), err => err.ToSessionApiResult());
        })
        .WithName("CancelSessionRetry");

        // POST /api/sessions/{id}/retry/send — try again now rather than when the limit resets.
        group.MapPost("/{id}/retry/send", async (string id, TurnRetryService retries, CancellationToken ct) =>
        {
            var result = await retries.SendNowAsync(id, ct);
            return result.Match(_ => Results.Accepted(), err => err.ToSessionApiResult());
        })
        .WithName("SendSessionRetryNow");

        // GET /api/sessions/{id}/interruption — that a Fleet restart cut the session's turn off; 204 when it didn't.
        group.MapGet("/{id}/interruption", async (string id, SessionInterruptions interruptions) =>
        {
            var result = await interruptions.GetAsync(id);
            return result.Match(
                item => item is null
                    ? Results.NoContent()
                    : Results.Json(SessionInterruptionView.From(item, interruptions.WillContinueByItself(id)), ApiJsonContext.Default.SessionInterruptionView),
                err => err.ToSessionApiResult());
        })
        .WithName("GetSessionInterruption");

        // POST /api/sessions/{id}/interruption/continue — sends "Continue where you left off." as the user's message.
        group.MapPost("/{id}/interruption/continue", async (string id, SessionInterruptions interruptions, CancellationToken ct) =>
        {
            var result = await interruptions.ContinueAsync(id, ct: ct);
            return result.Match(_ => Results.Accepted(), err => err.ToSessionApiResult());
        })
        .WithName("ContinueInterruptedSession");

        // POST /api/sessions/interruptions/stop-automatic — Stop all: what Fleet was going to continue by itself waits for the user.
        group.MapPost("/interruptions/stop-automatic", async (SessionInterruptions interruptions, IUserContext userContext, CancellationToken ct) =>
        {
            await interruptions.StopAutomaticAsync(userContext.UserId, ct);
            return Results.NoContent();
        })
        .WithName("StopAutomaticInterruptionContinue");

        // DELETE /api/sessions/{id}/interruption — dismiss: the user takes it from here.
        group.MapDelete("/{id}/interruption", async (string id, SessionInterruptions interruptions, CancellationToken ct) =>
        {
            var result = await interruptions.DismissAsync(id, ct);
            return result.Match(_ => Results.NoContent(), err => err.ToSessionApiResult());
        })
        .WithName("DismissSessionInterruption");

        // POST /api/sessions/{id}/abort
        group.MapPost("/{id}/abort", async (string id, SessionPrompting sessionPrompting, PageChoices pageChoices, MachineHandoffAsks handoffAsks) =>
        {
            // A plugin that can't see the stop (OpenCode 1) would otherwise ask again for a pick nobody waits for.
            pageChoices.EndAll(id, PageChoiceAnswer.NotAnswered(PageChoiceReasons.Stopped));
            handoffAsks.EndAll(id);
            var result = await sessionPrompting.AbortSessionAsync(id);
            return result.Match(_ => Results.Ok(), err => err.ToSessionApiResult());
        })
        .WithName("AbortSession");

        // POST /api/sessions/{id}/questions/{requestId}/answer
        group.MapPost("/{id}/questions/{requestId}/answer", async (
            string id,
            string requestId,
            QuestionAnswerApiRequest request,
            SessionAsks sessionAsks) =>
        {
            var result = await sessionAsks.AnswerQuestionAsync(id, requestId, request.Answers);
            return result.Match(_ => Results.Ok(), err => err.ToSessionApiResult());
        })
        .WithName("AnswerQuestion");

        // POST /api/sessions/{id}/questions/{requestId}/reject
        group.MapPost("/{id}/questions/{requestId}/reject", async (
            string id,
            string requestId,
            SessionAsks sessionAsks) =>
        {
            var result = await sessionAsks.RejectQuestionAsync(id, requestId);
            return result.Match(_ => Results.Ok(), err => err.ToSessionApiResult());
        })
        .WithName("RejectQuestion");

        // GET /api/sessions/{id}/permissions — the agent's asks waiting on the user in this session, a subagent's
        // included, oldest first. Live changes come as permission.asked / permission.replied on the session's topic.
        group.MapGet("/{id}/permissions", (string id, IPendingPermissions permissions) =>
            Results.Json(permissions.WaitingIn(id).ToList(), ApiJsonContext.Default.ListPermissionAsk))
        .WithName("ListSessionPermissions");

        // POST /api/sessions/{id}/permissions/{requestId} — answer an ask: once, always (for the rest of the session) or
        // reject, with words for the agent. {id} is the session whose harness asked (the ask's sessionId).
        group.MapPost("/{id}/permissions/{requestId}", async (
            string id,
            string requestId,
            PermissionReplyApiRequest request,
            SessionAsks sessionAsks,
            MachineHandoffAsks handoffAsks,
            RemoteMachineService machines,
            HttpContext http,
            CancellationToken ct) =>
        {
            // The user answers a permission ask, never the agent that raised it.
            if (http.RefuseAgent("a permission ask") is { } refused)
                return refused;

            // Fleet's own ask about sending work to another machine: Always and Reject save that machine's setting.
            if (MachineHandoffAsks.Owns(requestId))
            {
                if (!PermissionReplies.IsAnswer(request.Reply))
                    return Results.BadRequest(new ErrorResponse("Answer once, always or reject."));
                if (handoffAsks.Answer(id, requestId, request.Reply) is not { } machine)
                    return Results.NotFound(new ErrorResponse("That ask doesn't wait any more."));
                if (MachineHandoffAsks.SettingFor(request.Reply) is { } setting)
                    await machines.UpdateAsync(machine.MachineId, null, null, null, ct, setting);
                return Results.NoContent();
            }

            var result = await sessionAsks.ReplyToPermissionAsync(id, requestId, request.Reply, request.Message, ct);
            return result.Match(_ => Results.NoContent(), err => err.ToSessionApiResult());
        })
        .WithName("ReplyToPermission");

        // GET /api/sessions/{id}/permission-rules — what "Don't ask again" allowed in this session, oldest first. Live
        // changes come as session.permission-rules on the session's topic.
        group.MapGet("/{id}/permission-rules", async (string id, ISessionRepository sessionRepository, SessionPermissionRules rules) =>
        {
            if (await sessionRepository.GetByIdAsync(id) is null)
                return Results.NotFound();
            var items = (await rules.ListAsync(id)).Select(PermissionRuleView.From).ToList();
            return Results.Json(items, ApiJsonContext.Default.ListPermissionRuleView);
        })
        .WithName("ListSessionPermissionRules");

        // DELETE /api/sessions/{id}/permission-rules/{ruleId} — asks again about what that rule allowed, from the next ask.
        group.MapDelete("/{id}/permission-rules/{ruleId}", async (
            string id,
            string ruleId,
            ISessionRepository sessionRepository,
            SessionPermissionRules rules,
            HttpContext http,
            CancellationToken ct) =>
        {
            // The user decides what is allowed, never the agent.
            if (http.RefuseAgent("a permission rule") is { } refused)
                return refused;
            if (await sessionRepository.GetByIdAsync(id) is null)
                return Results.NotFound();
            return await rules.RemoveAsync(id, ruleId, ct) ? Results.NoContent() : Results.NotFound();
        })
        .WithName("DeleteSessionPermissionRule");

        // DELETE /api/sessions/{id}/permission-rules — removes every rule of the session.
        group.MapDelete("/{id}/permission-rules", async (
            string id,
            ISessionRepository sessionRepository,
            SessionPermissionRules rules,
            HttpContext http,
            CancellationToken ct) =>
        {
            if (http.RefuseAgent("a permission rule") is { } refused)
                return refused;
            if (await sessionRepository.GetByIdAsync(id) is null)
                return Results.NotFound();
            await rules.ClearAsync(id, ct);
            return Results.NoContent();
        })
        .WithName("ClearSessionPermissionRules");

        // POST /api/sessions/{id}/fork
        group.MapPost("/{id}/fork", async (string id, ForkSessionApiRequest req, SessionForking sessionForking) =>
        {
            var result = await sessionForking.ForkSessionAsync(id, req.Title);
            return result.Match(
                r => Results.Ok(new ForkSessionApiResponse(
                    r.InstanceId,
                    r.WorkspaceId,
                    r.Session,
                    id)),
                err => err.ToSessionApiResult());
        })
        .WithName("ForkSession");

        // POST /api/sessions/{id}/new-in-folder — a new, empty session in its folder, on the same harness and profile
        group.MapPost("/{id}/new-in-folder", async (string id, SessionCreation sessionCreation, CancellationToken ct) =>
        {
            var result = await sessionCreation.StartSessionInFolderOfAsync(id, ct);
            return result.Match(
                r => Results.Ok(new CreateSessionApiResponse(r.InstanceId, r.WorkspaceId, r.Session, r.Branch)),
                err => err.ToSessionApiResult());
        })
        .WithName("StartSessionInFolder");

        // GET /api/sessions/{id}/messages?limit=N&before=CURSOR
        group.MapGet("/{id}/messages", async (string id, int? limit, string? before, SessionHistory sessionHistory) =>
        {
            var query = (limit is not null || before is not null)
                ? new MessageQuery(limit, before)
                : null;
            var result = await sessionHistory.GetSessionMessagesAsync(id, query);
            return result.Match(
                page =>
                {
                    var oldest = page.Messages.Count > 0 ? page.Messages[0].Id : null;
                    return Results.Ok(new GetSessionMessagesApiResponse(
                        page.Messages,
                        new SessionMessagesPagination(
                            page.HasMore,
                            oldest,
                            page.Messages.Count)));
                },
                err => err.ToSessionApiResult());
        })
        .WithName("GetSessionMessages");

        // GET /api/sessions/{id}/diffs — the changed files and their line counts, without contents. A session can
        // change hundreds of files, and this is fetched again whenever the agent edits one.
        group.MapGet("/{id}/diffs", async (
            string id,
            SessionService sessionService,
            GitDiffService gitDiffService,
            CancellationToken ct) =>
        {
            var result = await sessionService.GetSessionAsync(id);
            return await result.Match<Task<IResult>>(
                async session =>
                {
                    if (await SessionDiffScope.ResolveAsync(session, gitDiffService, ct) is not { } scope)
                        return Results.Ok(new GetSessionDiffsResponse(
                            [],
                            Available: false,
                            Base: null,
                            Refusal: await gitDiffService.FindRefusalAsync(session.Directory, ct)));

                    var diffAvailability = await gitDiffService.ComputeDiffsWithAvailabilityAsync(
                        scope.RepoRoot,
                        scope.Base.Ref,
                        scope.WorkspacePrefix,
                        ct);

                    return Results.Ok(new GetSessionDiffsResponse(
                        diffAvailability.Diffs.Select(diff => ToFileDiffSummary(diff, scope)).ToList(),
                        diffAvailability.Available,
                        diffAvailability.Available ? ToSessionDiffBase(scope.Base) : null));
                },
                error => Task.FromResult(error.ToSessionApiResult()));
        })
        .WithName("GetSessionDiffs");

        // GET /api/sessions/{id}/turn-stats — the changed files and line counts as each turn ended, so a turn's card
        // shows what its whole-file writes changed after later turns change the same files, in any browser or machine.
        group.MapGet("/{id}/turn-stats", async (
            string id,
            SessionService sessionService,
            ITurnFileStatsRepository turnStats) =>
        {
            var result = await sessionService.GetSessionAsync(id);
            return await result.Match<Task<IResult>>(
                async _ =>
                {
                    var snapshots = await turnStats.ListAsync(id);
                    return Results.Ok(new GetSessionTurnStatsResponse(
                        [.. snapshots.Select(snapshot => new TurnFileStatsSnapshot(
                            snapshot.EndedAt.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                            [.. snapshot.Files.Select(file => new TurnFileStatResponse(file.File, file.Additions, file.Deletions))]))]));
                },
                error => Task.FromResult(error.ToSessionApiResult()));
        })
        .WithName("GetSessionTurnStats");

        // GET /api/sessions/{id}/diffs/file?path= — one changed file with its baseline and current contents
        group.MapGet("/{id}/diffs/file", async (
            string id,
            [FromQuery] string? path,
            SessionService sessionService,
            GitDiffService gitDiffService,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(path))
                return Results.BadRequest(new { error = "path is required" });

            var result = await sessionService.GetSessionAsync(id);
            return await result.Match<Task<IResult>>(
                async session =>
                {
                    if (await SessionDiffScope.ResolveAsync(session, gitDiffService, ct) is not { } scope)
                        return Results.NotFound();

                    var diff = await gitDiffService.ComputeFileDiffWithContentAsync(
                        scope.RepoRoot,
                        scope.Base.Ref,
                        scope.WorkspacePrefix,
                        scope.ToRepoPath(path),
                        ct);

                    return diff is null ? Results.NotFound() : Results.Ok(ToFileDiffSummary(diff, scope));
                },
                error => Task.FromResult(error.ToSessionApiResult()));
        })
        .WithName("GetSessionFileDiff");

        // GET /api/sessions/{id}/diffs/search?q= — the changed files whose text (before or after) holds q, any case. Find
        // in Changes asks this first and loads only those files, instead of every file of the change set.
        group.MapGet("/{id}/diffs/search", async (
            string id,
            [FromQuery] string? q,
            SessionService sessionService,
            GitDiffService gitDiffService,
            CancellationToken ct) =>
        {
            if (string.IsNullOrEmpty(q) || q.Length > 200 || q.Contains('\n') || q.Contains('\r'))
                return Results.BadRequest(new { error = "q is required: one line, at most 200 characters" });

            var result = await sessionService.GetSessionAsync(id);
            return await result.Match<Task<IResult>>(
                async session =>
                {
                    if (await SessionDiffScope.ResolveAsync(session, gitDiffService, ct) is not { } scope)
                        return Results.Ok(new SearchSessionChangesResponse([]));

                    var matches = await gitDiffService.SearchChangesAsync(scope.RepoRoot, scope.Base.Ref, scope.WorkspacePrefix, q, ct);
                    return matches is null
                        ? Results.Problem("git couldn't search the changes", statusCode: StatusCodes.Status502BadGateway)
                        : Results.Ok(new SearchSessionChangesResponse(
                            [.. matches.Select(match => new ChangeSearchFile(scope.ToSessionPath(match.Path), match.Count))]));
                },
                error => Task.FromResult(error.ToSessionApiResult()));
        })
        .WithName("SearchSessionChanges");

        // GET /api/sessions/{id}/screenshots/{screenshotId} — a screenshot an agent took, for its tool row in the conversation
        group.MapGet("/{id}/screenshots/{screenshotId}", async (
            string id,
            string screenshotId,
            SessionService sessionService,
            ISessionScreenshotStore screenshots,
            HttpContext http,
            CancellationToken ct) =>
        {
            var result = await sessionService.GetSessionAsync(id);
            return await result.Match<Task<IResult>>(
                async _ =>
                {
                    if (await screenshots.ReadAsync(id, screenshotId, ct) is not { } png)
                        return Results.NotFound();

                    // A shot never changes under its id, so the browser can keep it for as long as it likes.
                    http.Response.Headers.CacheControl = "private, max-age=31536000, immutable";
                    return Results.File(png, "image/png");
                },
                error => Task.FromResult(error.ToSessionApiResult()));
        })
        .WithName("GetSessionScreenshot");

        // GET /api/sessions/{id}/progress — the session's todo list and counts; 204 when there's nothing to show
        group.MapGet("/{id}/progress", async (string id, SessionService sessionService, SessionProgressReader progressReader, CancellationToken ct) =>
        {
            var result = await sessionService.GetSessionAsync(id);
            return await result.Match<Task<IResult>>(
                async session => await progressReader.GetAsync(session, ct) is { } progress
                    ? Results.Ok(progress)
                    : Results.NoContent(),
                error => Task.FromResult(error.ToSessionApiResult()));
        })
        .WithName("GetSessionProgress");

        // GET /api/sessions/{id}/status
        group.MapGet("/{id}/status", async (string id, SessionService sessionService, SessionActivityTracker activityTracker) =>
        {
            var result = await sessionService.GetSessionAsync(id);
            return result.Match(
                session => Results.Ok(new GetSessionStatusResponse(
                    session.Status,
                    activityTracker.GetEffectiveActivityStatus(session.Id) ?? "idle",
                    session.LifecycleStatus ?? "running",
                    session.RetentionStatus,
                    session.ArchivedAt)),
                err => err.Code switch
                {
                    var c when c.EndsWith(".NotFound", StringComparison.Ordinal) => Results.NotFound(new ErrorResponse(err.Description)),
                    _ => Results.Problem(err.Description)
                });
        })
        .WithName("GetSessionStatus");

        // POST /api/sessions/{id}/command
        group.MapPost("/{id}/command", async (string id, SendCommandApiRequest req, SessionPrompting sessionPrompting, SessionService sessionService, InstanceTracker tracker, CancellationToken ct) =>
        {
            var modelResolution = await ResolveSessionModelAsync(id, req.Model, sessionService, tracker, ct);
            if (modelResolution.ErrorResult is not null)
                return modelResolution.ErrorResult;

            var options = new CommandOptions
            {
                Command = req.Command,
                Arguments = req.Arguments,
                Agent = req.Agent,
                ProviderId = modelResolution.ProviderId,
                ModelId = modelResolution.ModelId,
            };

            var validationError = options.Validate();
            if (validationError is not null)
                return Results.BadRequest(new ErrorResponse(validationError));

            // Answered once the harness has the command, not when its turn ends, so a refusal (a harness that won't start,
            // a busy one, a timeout before it had it) reaches the composer as a refused prompt's does. A client that goes
            // away doesn't stop it. A harness whose command call lasts the whole turn (OpenCode 1) gets 202 after a while.
            var sending = sessionPrompting.CommandSessionAsync(id, options, CancellationToken.None);
            try
            {
                var result = await sending.WaitAsync(CommandAnswerWait, ct);
                return result.Match(_ => Results.Accepted(), err => err.ToSessionApiResult());
            }
            catch (Exception) when (!sending.IsFaulted && !sending.IsCanceled)
            {
                // Still sending after the wait, or the client went away: it goes on without them.
                return Results.Accepted();
            }
        })
        .WithName("SendSessionCommand");

        // POST /api/sessions/{id}/shell — run a shell command the user typed (!git status) in the session's folder.
        // Gated as a prompt is (sign-in, the caller's own session, not archived); SessionShellCommands checks the rest.
        // 202 once the harness has taken it: the command and its output arrive in the conversation as events.
        group.MapPost("/{id}/shell", async (string id, RunShellCommandApiRequest req, SessionShellCommands sessionShellCommands, HttpContext http, CancellationToken ct) =>
        {
            // The block reads as the user's; an agent runs commands with its own shell tool.
            if (http.IsAgentRequest())
                return Results.Json(new ErrorResponse("Agents run commands with their own shell tool."), ApiJsonContext.Default.ErrorResponse, statusCode: StatusCodes.Status403Forbidden);

            var result = await sessionShellCommands.RunShellCommandAsync(id, req.Command, ct);
            return result.Match(_ => Results.Accepted(), err => err.ToSessionApiResult());
        })
        .WithName("RunSessionShellCommand");

        // GET /api/sessions/{id}/context — how full the session's context window is, or 204 when its harness hasn't
        // said yet. Live changes arrive as context.updated on the session's topic.
        group.MapGet("/{id}/context", async Task<IResult> (string id, SessionService sessionService, SessionContextService contexts, CancellationToken ct) =>
        {
            var result = await sessionService.GetSessionAsync(id);
            if (result.IsFailure)
                return result.Error.ToSessionApiResult();

            return await contexts.GetAsync(id, ct) is { } context
                ? Results.Json(context, ApiJsonContext.Default.SessionContextUsage)
                : Results.NoContent();
        })
        .Produces<WeaveFleet.Domain.Events.SessionContextUsage>(200)
        .WithName("GetSessionContext");

        // GET /api/sessions/{id}/context/breakdown — what fills the context: setup, the user's messages, the agent's
        // replies, tool results and a summary, estimated from the transcript and scaled to the harness's own total.
        // 204 when the harness hasn't measured the context yet. Fetched only while the ring's popover is open.
        group.MapGet("/{id}/context/breakdown", async Task<IResult> (string id, SessionService sessionService, SessionContextBreakdownReader breakdowns, CancellationToken ct) =>
        {
            var result = await sessionService.GetSessionAsync(id);
            if (result.IsFailure)
                return result.Error.ToSessionApiResult();

            return await breakdowns.GetAsync(id, ct) is { } breakdown
                ? Results.Json(breakdown, ApiJsonContext.Default.ContextBreakdown)
                : Results.NoContent();
        })
        .Produces<ContextBreakdown>(200)
        .WithName("GetSessionContextBreakdown");

        // POST /api/sessions/{id}/compact — Compact now: the harness summarises the conversation so far. 202 once the
        // harness has taken it; the compaction's progress and end arrive as context.updated.
        group.MapPost("/{id}/compact", async (string id, SessionCompaction sessionCompaction, HttpContext http, CancellationToken ct) =>
        {
            // The user's choice: an agent can't throw away its own conversation from under itself.
            if (http.IsAgentRequest())
                return Results.Json(new ErrorResponse("Agents can't compact a session's context."), ApiJsonContext.Default.ErrorResponse, statusCode: StatusCodes.Status403Forbidden);

            var result = await sessionCompaction.CompactAsync(id, ct);
            return result.Match(_ => Results.Accepted(), err => err.ToSessionApiResult());
        })
        .WithName("CompactSession");

        // GET /api/sessions/{id}/side — the side conversation open on the session (/btw), or 204 when there is none.
        group.MapGet("/{id}/side", async (string id, SessionSideConversations sideConversations) =>
        {
            var result = await sideConversations.GetSideConversationAsync(id);
            return result.Match(
                side => side is null ? Results.NoContent() : Results.Ok(SideConversationResponse.Of(side)),
                err => err.ToSessionApiResult());
        })
        .Produces<SideConversationResponse>(200)
        .WithName("GetSideConversation");

        // POST /api/sessions/{id}/side — ask a side question (/btw): in the open side conversation, or a new fork of the
        // session at its last finished turn. The session itself isn't prompted. The answer arrives as the side
        // conversation's events (topic session:{sideConversation.sessionId}).
        group.MapPost("/{id}/side", async (string id, SideQuestionApiRequest req, SessionSideConversations sideConversations, SessionService sessionService, InstanceTracker tracker, HttpContext http, CancellationToken ct) =>
        {
            // A side question is the user's aside; agents talk to sessions with fleet_message.
            if (http.IsAgentRequest())
                return Results.Json(new ErrorResponse("Side conversations are for the user."), ApiJsonContext.Default.ErrorResponse, statusCode: StatusCodes.Status403Forbidden);

            // The side conversation runs on the session's harness process, so the session's models are its models.
            var modelResolution = await ResolveSessionModelAsync(id, req.Model, sessionService, tracker, ct);
            if (modelResolution.ErrorResult is not null)
                return modelResolution.ErrorResult;

            var options = req.Agent is not null || req.Model is not null || req.Effort is not null
                ? new PromptOptions { Agent = req.Agent, ProviderId = modelResolution.ProviderId, ModelId = modelResolution.ModelId, Effort = req.Effort }
                : null;
            var result = await sideConversations.AskSideQuestionAsync(id, req.Text, options, req.CorrelationId, ct);
            return result.Match(
                r => Results.Ok(new SideQuestionApiResponse(SideConversationResponse.Of(r.SideConversation), r.Prompt.CorrelationId, r.Prompt.MessageId)),
                err => err.ToSessionApiResult());
        })
        .Produces<SideQuestionApiResponse>(200)
        .WithName("AskSideQuestion");

        // DELETE /api/sessions/{id}/side — discard the side conversation: gone at once, its fork deleted once the undo
        // window has passed (POST .../side/restore brings it back until then). 204 when there was none too.
        group.MapDelete("/{id}/side", async (string id, SessionSideConversations sideConversations, CancellationToken ct) =>
        {
            var result = await sideConversations.CloseSideConversationAsync(id, ct);
            return result.Match(_ => Results.NoContent(), err => err.ToSessionApiResult());
        })
        .WithName("CloseSideConversation");

        // POST /api/sessions/{id}/side/restore — Undo a discard, within its window: the side conversation comes back as it was.
        group.MapPost("/{id}/side/restore", async (string id, SessionSideConversations sideConversations, CancellationToken ct) =>
        {
            var result = await sideConversations.RestoreSideConversationAsync(id, ct);
            return result.Match(side => Results.Ok(SideConversationResponse.Of(side)), err => err.ToSessionApiResult());
        })
        .Produces<SideConversationResponse>(200)
        .WithName("RestoreSideConversation");

        // GET /api/sessions/{id}/side/discarded — the side conversation discarded moments ago that Undo can still bring
        // back, with how long Undo is still offered; 204 when there's none. A reload shows Undo again from this.
        group.MapGet("/{id}/side/discarded", async (string id, SessionSideConversations sideConversations) =>
        {
            var result = await sideConversations.GetUndoableSideConversationAsync(id);
            return result.Match(
                undoable => undoable is { } found
                    ? Results.Ok(new UndoableSideConversationResponse(SideConversationResponse.Of(found.SideConversation), (long)found.UndoLeft.TotalMilliseconds))
                    : Results.NoContent(),
                err => err.ToSessionApiResult());
        })
        .Produces<UndoableSideConversationResponse>(200)
        .WithName("GetUndoableSideConversation");

        // PUT /api/sessions/{id}/side/seen — the newest answer the user has seen with the side conversation open.
        group.MapPut("/{id}/side/seen", async (string id, SideSeenApiRequest req, SessionSideConversations sideConversations) =>
        {
            var result = await sideConversations.SetSideConversationSeenAsync(id, req.AnswerId);
            return result.Match(side => Results.Ok(SideConversationResponse.Of(side)), err => err.ToSessionApiResult());
        })
        .Produces<SideConversationResponse>(200)
        .WithName("SetSideConversationSeen");

        // PUT /api/sessions/{id}/side/minimized — fold the side conversation into its tab on the composer, or open it.
        group.MapPut("/{id}/side/minimized", async (string id, SideMinimizedApiRequest req, SessionSideConversations sideConversations, CancellationToken ct) =>
        {
            var result = await sideConversations.SetSideConversationMinimizedAsync(id, req.Minimized, ct);
            return result.Match(side => Results.Ok(SideConversationResponse.Of(side)), err => err.ToSessionApiResult());
        })
        .Produces<SideConversationResponse>(200)
        .WithName("SetSideConversationMinimized");

        // POST /api/sessions/{id}/side/keep — keep the side conversation as a session of its own, listed like any other.
        group.MapPost("/{id}/side/keep", async (string id, SessionSideConversations sideConversations, CancellationToken ct) =>
        {
            var result = await sideConversations.KeepSideConversationAsync(id, ct);
            return result.Match(side => Results.Ok(SideConversationResponse.Of(side)), err => err.ToSessionApiResult());
        })
        .Produces<SideConversationResponse>(200)
        .WithName("KeepSideConversation");

        // DELETE /api/sessions/{id}
        group.MapDelete("/{id}", async (string id, SessionService sessionService) =>
        {
            var result = await sessionService.DeleteSessionAsync(id);
            return result.Match(
                _ => Results.NoContent(),
                error => error.Code switch
                {
                    var c when c.EndsWith(".NotFound", StringComparison.Ordinal) => Results.NotFound(new ErrorResponse(error.Description)),
            _ => Results.Problem(error.Description)
                });
        })
        .WithName("DeleteSession");

        // PATCH /api/sessions/{id}/retention
        group.MapPatch("/{id}/retention", async (string id, UpdateSessionRetentionRequest req, SessionService sessionService) =>
        {
            var result = await sessionService.UpdateRetentionAsync(id, req.RetentionStatus);
            return result.ToNoContentResult();
        })
        .WithName("UpdateSessionRetention");

        // PATCH /api/sessions/{id} — rename
        group.MapPatch("/{id}", async (string id, UpdateSessionTitleRequest req, SessionService sessionService) =>
        {
            var result = await sessionService.UpdateSessionTitleAsync(id, req.Title);
            return result.ToNoContentResult();
        })
        .WithName("UpdateSessionTitle");

        // PATCH /api/sessions/{id}/project — move to project
        group.MapPatch("/{id}/project", async (string id, MoveSessionRequest req, SessionService sessionService) =>
        {
            var result = await sessionService.MoveSessionToProjectAsync(id, req.ProjectId);
            return result.ToNoContentResult();
        })
        .WithName("MoveSessionToProject");

        // PATCH /api/sessions/{id}/lineage — move a fork or a started session out of the session it came from, or back
        group.MapPatch("/{id}/lineage", async (string id, UpdateSessionLineageRequest req, SessionService sessionService) =>
        {
            var result = await sessionService.SetLineageDetachedAsync(id, req.Detached);
            return result.ToNoContentResult();
        })
        .Produces(204)
        .Produces<ApiErrorResponse>(400)
        .Produces<ApiErrorResponse>(404)
        .WithName("UpdateSessionLineage");

        // PUT /api/sessions/{id}/pin — pin a session above the projects, before another pinned one or at the end
        group.MapPut("/{id}/pin", async (string id, PinSessionRequest req, SessionService sessionService) =>
        {
            var result = await sessionService.PinSessionAsync(id, req.BeforeSessionId);
            return result.Match(
                order => Results.Ok(new PinSessionResponse(order)),
                error => error.ToSessionApiResult());
        })
        .Produces<PinSessionResponse>(200)
        .Produces<ApiErrorResponse>(400)
        .Produces<ApiErrorResponse>(404)
        .WithName("PinSession");

        // DELETE /api/sessions/{id}/pin — unpin it; it goes back to its project
        group.MapDelete("/{id}/pin", async (string id, SessionService sessionService) =>
        {
            var result = await sessionService.UnpinSessionAsync(id);
            return result.ToNoContentResult();
        })
        .Produces(204)
        .Produces<ApiErrorResponse>(404)
        .WithName("UnpinSession");

        // PATCH /api/sessions/{id}/tags — replace session tags
        group.MapPatch("/{id}/tags", async (string id, UpdateSessionTagsRequest req, SessionService sessionService) =>
        {
            var result = await sessionService.UpdateSessionTagsAsync(id, req.Tags);
            return result.Match(
                session => Results.Ok(session),
                error => error.ToSessionApiResult());
        })
        .WithName("UpdateSessionTags");

        // GET /api/sessions/{id}/models — session-scoped model list
        group.MapGet("/{id}/models", async (string id, SessionCatalog sessionCatalog, CancellationToken ct) =>
        {
            var result = await sessionCatalog.GetSessionModelsAsync(id, ct);
            return result.Match(
                providers =>
                {
                    var items = providers.Select(p => new InstanceProviderItem(
                        p.Id,
                        p.Name ?? p.Id,
                        p.Models.Select(m => new InstanceModelItem(m.Id, m.Name ?? m.Id, m.Variants, m.PriceTier, m.Capability, m.ContextWindow)).ToList())).ToList();
                    return Results.Ok(items);
                },
                err => err.ToSessionApiResult());
        })
        .WithName("GetSessionModels");

        // GET /api/sessions/{id}/commands — session-scoped commands list
        group.MapGet("/{id}/commands", async (string id, SessionCatalog sessionCatalog, CancellationToken ct) =>
        {
            var result = await sessionCatalog.GetSessionCommandsAsync(id, ct);
            return result.Match(
                commands =>
                {
                    var items = commands.Select(c => new InstanceCommandItem(c.Name, c.Description, c.Kind, c.UserOnly)).ToList();
                    return Results.Ok(new InstanceCommandsResponse(id, items));
                },
                err => err.ToSessionApiResult());
        })
        .WithName("GetSessionCommands");

        // GET /api/sessions/{id}/agents — session-scoped agents list
        group.MapGet("/{id}/agents", async (string id, SessionCatalog sessionCatalog, CancellationToken ct) =>
        {
            var result = await sessionCatalog.GetSessionAgentsAsync(id, ct);
            return result.Match(
                agents =>
                {
                    var items = agents.Select(a => new InstanceAgentItem(
                        a.Name,
                        a.Description,
                        a.Mode ?? "agent",
                        a.Hidden,
                        a.ModelProviderId is not null
                            ? new InstanceAgentModelRef(a.ModelProviderId, a.ModelId ?? string.Empty)
                            : null)).ToList();
                    return Results.Ok(new InstanceAgentsResponse(id, items));
                },
                err => err.ToSessionApiResult());
        })
        .WithName("GetSessionAgents");

        // GET /api/sessions/{id}/find/files?q= — files and folders for composer @ references.
        // An empty q, or one ending in "/", lists that folder; anything else searches. Folders end in "/".
        group.MapGet("/{id}/find/files", async (string id, string? q, SessionFiles sessionFiles, CancellationToken ct) =>
        {
            var result = await sessionFiles.FindSessionFilesAsync(id, q ?? string.Empty, ct);
            return result.Match(
                files => Results.Ok(new InstanceFilesResponse(id, files.ToArray())),
                err => err.ToSessionApiResult());
        })
        .WithName("FindSessionFiles");

        // GET /api/sessions/{id}/find/text?q=&regex=&matchCase=&limit= — text inside the files of the session's folder.
        // A bad pattern is a 400 with the reason; a search that stopped early says so in "stopped".
        group.MapGet("/{id}/find/text", async (string id, string? q, bool? regex, bool? matchCase, int? limit, SessionFiles sessionFiles, CancellationToken ct) =>
        {
            var result = await sessionFiles.FindSessionTextAsync(id, q ?? string.Empty, regex ?? false, matchCase ?? false, limit ?? GitGrepSearch.DefaultLimit, ct);
            return result.Match(
                found => Results.Json(found, ApiJsonContext.Default.TextSearchResult),
                err => err.ToSessionApiResult());
        })
        .WithName("FindSessionText");

        // GET /api/sessions/{id}/files/browse?path= — session directory browser
        group.MapGet("/{id}/files/browse", async (string id, [FromQuery] string? path, SessionFiles sessionFiles, CancellationToken ct) =>
        {
            var result = await sessionFiles.BrowseSessionDirectoryAsync(id, path, ct);
            return result.Match(
                browseResult => Results.Ok(new BrowseSessionDirectoryResponse(
                    browseResult.Entries.Select(e => new BrowseEntryDto(e.Name, e.RelativePath, e.IsDirectory)).ToList(),
                    browseResult.CurrentPath)),
                err => err.ToSessionApiResult());
        })
        .Produces<BrowseSessionDirectoryResponse>(200)
        .Produces(404)
        .Produces(400)
        .WithName("BrowseSessionDirectory");

        // GET /api/sessions/{id}/files/content?path= — read session file content
        group.MapGet("/{id}/files/content", async (string id, [FromQuery] string? path, SessionFiles sessionFiles, CancellationToken ct) =>
        {
            var result = await sessionFiles.ReadSessionFileAsync(id, path, ct);
            return result.Match(
                fileResult => Results.Ok(new ReadSessionFileResponse(
                    fileResult.Path,
                    fileResult.Content,
                    fileResult.IsBinary,
                    fileResult.IsTruncated,
                    fileResult.Hash)),
                err => err.ToSessionApiResult());
        })
        .Produces<ReadSessionFileResponse>(200)
        .Produces(404)
        .Produces(400)
        .WithName("ReadSessionFile");

        // GET /api/sessions/{id}/files/image?path= — an image in the session's folder, for a file tab to show as a picture.
        // The sandbox keeps an SVG's scripts from running as Fleet when the address is opened on its own.
        group.MapGet("/{id}/files/image", async (string id, [FromQuery] string? path, SessionFiles sessionFiles, HttpContext http) =>
        {
            var result = await sessionFiles.ResolveSessionImageAsync(id, path);
            return result.Match(
                image =>
                {
                    var headers = http.Response.Headers;
                    headers.ContentSecurityPolicy = "sandbox";
                    headers.XContentTypeOptions = "nosniff";
                    headers.CacheControl = "no-cache";
                    return Results.File(image.FullPath, image.ContentType, lastModified: File.GetLastWriteTimeUtc(image.FullPath));
                },
                err => err.ToSessionApiResult());
        })
        .Produces(200)
        .Produces(404)
        .Produces(400)
        .WithName("GetSessionImage");

        // POST /api/sessions/{id}/files/resolve — which paths named in a reply are files in the session's folder.
        group.MapPost("/{id}/files/resolve", async (string id, ResolveSessionFilesRequest req, SessionFiles sessionFiles, CancellationToken ct) =>
        {
            var result = await sessionFiles.ResolveSessionFilesAsync(id, req.Paths ?? [], ct);
            return result.Match(
                files => Results.Ok(new ResolveSessionFilesResponse(
                    files.Select(f => new ResolvedSessionFileDto(f.Path, f.RelativePath)).ToList())),
                err => err.ToSessionApiResult());
        })
        .Produces<ResolveSessionFilesResponse>(200)
        .Produces(404)
        .WithName("ResolveSessionFiles");

        // POST /api/sessions/{id}/attachments?name= — a file attached to a prompt, written into the session's folder.
        // The body is the file itself, so a big one is never held in memory.
        group.MapPost("/{id}/attachments", async (string id, [FromQuery] string? name, HttpRequest request, SessionAttachments attachments, CancellationToken ct) =>
        {
            var result = await attachments.SaveAsync(id, name, request.ContentType, request.Body, request.ContentLength, ct);
            return result.Match(
                a => Results.Ok(new SessionAttachmentDto(a.Path, a.Name, a.Size, a.Lines, a.Mime)),
                err => err.ToSessionApiResult());
        })
        .Produces<SessionAttachmentDto>(200)
        .Produces(400)
        .Produces(404)
        .WithName("UploadSessionAttachment");

        // DELETE /api/sessions/{id}/attachments — removes the files attached to the session's prompts, archived or not.
        group.MapDelete("/{id}/attachments", async (string id, SessionAttachments attachments) =>
        {
            var result = await attachments.ClearAsync(id);
            return result.Match(_ => Results.NoContent(), err => err.ToSessionApiResult());
        })
        .Produces(204)
        .Produces(404)
        .WithName("ClearSessionAttachments");

        // PUT /api/sessions/{id}/files/content — save a file from the editor. 409 when the file changed since it was read.
        group.MapPut("/{id}/files/content", async (string id, WriteSessionFileRequest req, SessionFiles sessionFiles, CancellationToken ct) =>
        {
            var result = await sessionFiles.WriteSessionFileAsync(id, req.Path, req.Content, req.BaseHash, ct);
            return result.Match(
                write => write.Saved
                    ? Results.Ok(new WriteSessionFileResponse(write.Hash))
                    : Results.Conflict(new WriteSessionFileConflictResponse(write.CurrentContent, write.Hash)),
                err => err.ToSessionApiResult());
        })
        .Produces<WriteSessionFileResponse>(200)
        .Produces<WriteSessionFileConflictResponse>(409)
        .Produces(404)
        .Produces(400)
        .WithName("WriteSessionFile");

        // POST /api/sessions/{id}/files/restore — put a file back as the session found it: create one that's gone
        // (content) or delete one the session added (no content, with the hash of what's on disk). 409 when refused.
        group.MapPost("/{id}/files/restore", async (
            string id,
            WriteSessionFileRequest req,
            SessionFiles sessionFiles,
            SessionService sessionService,
            GitDiffService gitDiffService,
            CancellationToken ct) =>
        {
            var result = await sessionFiles.RestoreSessionFileAsync(id, req.Path, req.Content, req.BaseHash, ct);
            if (result.IsSuccess && result.Value.Saved && !string.IsNullOrWhiteSpace(req.Path))
            {
                // A staged change (git mv, git add) keeps the path in the index after the file is put back or removed,
                // and git would go on listing it: take the path's index entry back to the session's baseline too.
                var session = await sessionService.GetSessionAsync(id);
                if (session.IsSuccess && await SessionDiffScope.ResolveAsync(session.Value, gitDiffService, ct) is { } scope)
                    await gitDiffService.RestoreIndexPathAsync(scope.RepoRoot, scope.Base.Ref, scope.ToRepoPath(req.Path), ct);
            }

            return result.Match(
                write => write.Saved
                    ? Results.Ok(new WriteSessionFileResponse(write.Hash))
                    : Results.Conflict(new WriteSessionFileConflictResponse(write.CurrentContent, write.Hash)),
                err => err.ToSessionApiResult());
        })
        .Produces<WriteSessionFileResponse>(200)
        .Produces<WriteSessionFileConflictResponse>(409)
        .Produces(404)
        .Produces(400)
        .WithName("RestoreSessionFile");

        return app;
    }

    /// <summary>
    /// The Fleet session an agent's request came from: its process's bridge token (the <c>/agent/{token}</c> prefix) and
    /// the harness session it names in <see cref="AgentRequests.HarnessSessionHeader"/>, which must be one that process
    /// runs for this user. Null for anyone else's request, or one that names no such session.
    /// </summary>
    /// <remarks>The resolvers are asked for only then: a harness's resolver needs its runtime, which a Fleet running
    /// another harness (the test harness) doesn't have.</remarks>
    internal static async Task<string?> CallingSessionAsync(HttpContext http, IUserContext userContext)
    {
        if (http.AgentBridgeToken() is not { } bridgeToken)
            return null;

        // A harness that runs one process per session (Claude Code) knows the caller from the token alone, so an agent
        // that doesn't name its own session (a plain curl) is still placed; the others need the name.
        var harnessSessionId = http.Request.Headers[AgentRequests.HarnessSessionHeader].ToString().Trim();
        var callers = http.RequestServices.GetServices<IHarnessCanvasCallerResolver>();
        var caller = await callers.ResolveAsync(bridgeToken, harnessSessionId, http.RequestAborted);
        return caller is not null && string.Equals(caller.UserId, userContext.UserId, StringComparison.Ordinal) ? caller.FleetSessionId : null;
    }

    /// <summary>
    /// Maps a domain <see cref="Session"/> to a <see cref="SessionListResponse"/> DTO.
    /// Workspace fields (branch, isolation, source directory) come from <paramref name="workspacesById"/> when
    /// given; instance details are still placeholders.
    /// </summary>
    private static SessionListResponse ToListResponse(
        Session s,
        HashSet<string> parentIdsWithBusyChildren,
        Dictionary<string, string> projectNamesById,
        IReadOnlyDictionary<string, SessionSourceUsage> originsBySessionId,
        SessionActivityTracker activityTracker,
        SessionCapabilitiesResolver capabilitiesResolver,
        Dictionary<string, Workspace>? workspacesById = null)
    {
        var workspace = workspacesById is not null && workspacesById.TryGetValue(s.WorkspaceId, out var found) ? found : null;

        // Parse created_at to Unix ms for the frontend
        var createdMs = TryParseUnixMs(s.CreatedAt);
        var updatedMs = createdMs; // Sessions don't have an updated_at; use created_at

        // Prefer the tracker's derived effective activity status (child busy → parent busy)
        // over the DB-persisted value, which may lag real-time state.
        var activityStatus = activityTracker.GetEffectiveActivityStatus(s.Id) ?? "idle";
        var sessionStatus = DeriveAggregatedSessionStatus(s, activityStatus, parentIdsWithBusyChildren);
        var lifecycleStatus = s.LifecycleStatus ?? "running";

        var origin = originsBySessionId.TryGetValue(s.Id, out var sessionSourceUsage)
            ? ToOriginDto(sessionSourceUsage)
            : null;

        return new SessionListResponse(
            InstanceId: s.InstanceId,
            WorkspaceId: s.WorkspaceId,
            WorkspaceDirectory: s.Directory,
            WorkspaceDisplayName: workspace?.DisplayName,
            IsolationStrategy: workspace?.IsolationStrategy ?? "existing",
            SessionStatus: sessionStatus,
            Session: new SessionFleetInfo(
                Id: s.Id,
                Title: s.Title,
                Time: new SessionTime(createdMs, updatedMs),
                Tags: s.Tags ?? []),
            InstanceStatus: "running",        // enriched in Phase 4
            ParentSessionId: s.ParentSessionId,
            SourceDirectory: workspace?.SourceDirectory,
            Branch: workspace?.Branch,
            ActivityStatus: activityStatus,
            LifecycleStatus: lifecycleStatus,
            RetentionStatus: s.RetentionStatus,
            ArchivedAt: s.ArchivedAt,
            TypedInstanceStatus: "running",   // enriched in Phase 4
            IsHidden: s.IsHidden,
            TotalTokens: s.TotalTokens > 0 ? s.TotalTokens : null,
            TotalCost: s.TotalCost > 0 ? s.TotalCost : null,
            ProjectId: s.ProjectId,
            ProjectName: s.ProjectId is not null && projectNamesById.TryGetValue(s.ProjectId, out var projectName)
                ? projectName
                : null,
            HarnessType: s.HarnessType,
            Capabilities: capabilitiesResolver.Resolve(s),
            Tags: s.Tags ?? [])
        {
            Origin = origin,
            CheckoutRemovedAt = workspace is { IsolationStrategy: "worktree" } ? workspace.CleanedUpAt : null,
            SelectedAgent = s.SelectedAgent,
            WorkflowRunId = s.WorkflowRunId,
            SelectedModel = SessionModelChoiceDto.Of(s.SelectedProviderId, s.SelectedModelId),
            ForkedFromSessionId = s.ForkedFromSessionId,
            SpawnedBySessionId = s.SpawnedBySessionId,
            SpawnKind = s.SpawnKind,
            LineageDetachedAt = s.LineageDetachedAt,
            PinOrder = s.PinOrder,
        }.WithRetry(activityTracker);
    }

    private static SessionOriginDto ToOriginDto(SessionSourceUsage usage) =>
        new(
            SourceType: usage.SourceType,
            Title: usage.Title,
            ResourceUrl: usage.ResourceUrl,
            ResourceId: usage.ResourceId,
            ProviderId: usage.ProviderId);

    private static SessionOriginRecordDto ToOriginRecordDto(SessionSourceUsage usage) =>
        new(
            SourceType: usage.SourceType,
            Title: usage.Title,
            ResourceUrl: usage.ResourceUrl,
            ResourceId: usage.ResourceId,
            ProviderId: usage.ProviderId,
            ActionId: usage.ActionId,
            Summary: usage.Summary,
            CreatedAt: usage.CreatedAt);

    private static string DeriveSessionStatus(Session s, string activityStatus) =>
        s.Status switch
        {
            "stopped" => "stopped",
            "completed" => "completed",
            _ => activityStatus switch
            {
                ActivityStatuses.Idle => "idle",
                // The one in-turn status the list shows on its own: it needs the user, not the agent.
                ActivityStatuses.WaitingInput => ActivityStatuses.WaitingInput,
                _ => "active"
            }
        };

    private static string DeriveAggregatedSessionStatus(Session session, string activityStatus, HashSet<string> parentIdsWithBusyChildren)
    {
        if (session.Status is "stopped" or "completed" or "error" or "disconnected")
        {
            return session.Status;
        }

        // A busy child makes its parent read as working, unless the parent is itself stopped on a question.
        return parentIdsWithBusyChildren.Contains(session.Id) && activityStatus != ActivityStatuses.WaitingInput
            ? "active"
            : DeriveSessionStatus(session, activityStatus);
    }

    private static SessionDiffBase ToSessionDiffBase(GitDiffBase diffBase) =>
        diffBase.Kind == GitDiffBaseKind.Branch
            ? new SessionDiffBase("branch", diffBase.MainBranch, diffBase.Ref)
            : new SessionDiffBase("session", Branch: null, Commit: null);

    private static FileDiffSummary ToFileDiffSummary(WeaveFleet.Application.Git.FileDiffSummary diff, SessionDiffScope scope) =>
        new(
            file: scope.ToSessionPath(diff.Path),
            status: diff.Status ?? (diff.IsUntracked ? "added" : "modified"),
            additions: diff.AddedLines ?? 0,
            deletions: diff.DeletedLines ?? 0)
        {
            IsBinary = diff.IsBinary
        };

    private static FileDiffSummary ToFileDiffSummary(WeaveFleet.Application.Git.FileDiffContent diff, SessionDiffScope scope) =>
        new(
            File: scope.ToSessionPath(diff.Path),
            Status: diff.Status,
            Additions: diff.Additions,
            Deletions: diff.Deletions,
            Before: diff.Before,
            After: diff.After,
            IsBinary: diff.IsBinary,
            IsTruncated: diff.IsTruncated);


    private static long TryParseUnixMs(string? iso)
    {
        if (iso is null) return 0;
        if (DateTime.TryParse(iso, null, System.Globalization.DateTimeStyles.RoundtripKind, out var dt))
            return new DateTimeOffset(dt).ToUnixTimeMilliseconds();
        return 0;
    }

    /// <summary>
    /// Shared helper (no origin enrichment).
    /// </summary>
    internal static SessionListResponse ToListResponseNoOrigin(
        Session s,
        HashSet<string> parentIdsWithBusyChildren,
        Dictionary<string, string> projectNamesById,
        SessionActivityTracker activityTracker,
        SessionCapabilitiesResolver capabilitiesResolver)
    {
        var createdMs = TryParseUnixMs(s.CreatedAt);
        var updatedMs = createdMs;
        var activityStatus = activityTracker.GetEffectiveActivityStatus(s.Id) ?? "idle";
        var sessionStatus = DeriveAggregatedSessionStatus(s, activityStatus, parentIdsWithBusyChildren);
        var lifecycleStatus = s.LifecycleStatus ?? "running";

        return new SessionListResponse(
            InstanceId: s.InstanceId,
            WorkspaceId: s.WorkspaceId,
            WorkspaceDirectory: s.Directory,
            WorkspaceDisplayName: null,
            IsolationStrategy: "existing",
            SessionStatus: sessionStatus,
            Session: new SessionFleetInfo(
                Id: s.Id,
                Title: s.Title,
                Time: new SessionTime(createdMs, updatedMs),
                Tags: s.Tags ?? []),
            InstanceStatus: "running",
            ParentSessionId: s.ParentSessionId,
            SourceDirectory: null,
            Branch: null,
            ActivityStatus: activityStatus,
            LifecycleStatus: lifecycleStatus,
            RetentionStatus: s.RetentionStatus,
            ArchivedAt: s.ArchivedAt,
            TypedInstanceStatus: "running",
            IsHidden: s.IsHidden,
            TotalTokens: s.TotalTokens > 0 ? s.TotalTokens : null,
            TotalCost: s.TotalCost > 0 ? s.TotalCost : null,
            ProjectId: s.ProjectId,
            ProjectName: s.ProjectId is not null && projectNamesById.TryGetValue(s.ProjectId, out var projectName)
                ? projectName
                : null,
            HarnessType: s.HarnessType,
            Capabilities: capabilitiesResolver.Resolve(s),
            Tags: s.Tags ?? [])
        {
            SelectedAgent = s.SelectedAgent,
            WorkflowRunId = s.WorkflowRunId,
            SelectedModel = SessionModelChoiceDto.Of(s.SelectedProviderId, s.SelectedModelId),
            ForkedFromSessionId = s.ForkedFromSessionId,
            SpawnedBySessionId = s.SpawnedBySessionId,
            SpawnKind = s.SpawnKind,
            LineageDetachedAt = s.LineageDetachedAt,
            PinOrder = s.PinOrder,
        }.WithRetry(activityTracker);
    }

    /// <summary>A page opened while the harness waits to retry still says which attempt, why and when.</summary>
    private static SessionListResponse WithRetry(this SessionListResponse response, SessionActivityTracker activityTracker)
        => response.ActivityStatus == ActivityStatuses.Retry && activityTracker.Get(response.Session.Id) is { } retry
            ? response with
            {
                RetryAttempt = retry.RetryAttempt,
                RetryMaxAttempts = retry.RetryMax,
                RetryMessage = retry.RetryMessage,
                RetryNext = retry.RetryNext?.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            }
            : response;

    private static List<SessionReference>? ToSessionReferences(SessionReferenceDto[]? references)
        => references?.Select(reference => new SessionReference(reference?.Token ?? "", reference?.SessionId ?? "")).ToList();

    /// <summary>A prompt the user sends says how it goes in: a request that leaves it out is queued, as before.</summary>
    internal static bool TryReadDelivery(string? value, out PromptDelivery delivery)
    {
        switch (value)
        {
            case null or "" or "queue":
                delivery = PromptDelivery.Queue;
                return true;
            case "steer":
                delivery = PromptDelivery.Steer;
                return true;
            default:
                delivery = PromptDelivery.Queue;
                return false;
        }
    }

    private static async Task<ModelResolutionResult> ResolveSessionModelAsync(
        string sessionId,
        ModelRef? model,
        SessionService sessionService,
        InstanceTracker tracker,
        CancellationToken ct)
    {
        // No model in the request: SessionPrompting gives the prompt the session's own.
        if (model is null)
            return ModelResolutionResult.Empty;

        var sessionResult = await sessionService.GetSessionAsync(sessionId);
        if (sessionResult.IsFailure)
            return new ModelResolutionResult(null, null, sessionResult.Error.ToSessionApiResult());

        var instance = tracker.Get(sessionResult.Value.InstanceId);
        if (instance is null)
            return new ModelResolutionResult(null, null, Results.NotFound(new ErrorResponse($"Instance '{sessionResult.Value.InstanceId}' not found or not running.")));

        var providers = await instance.GetProvidersAsync(ct);
        return ModelRef.TryResolve(model, providers, out var resolved, out var error)
            ? new ModelResolutionResult(resolved.ProviderId, resolved.ModelId, null)
            : new ModelResolutionResult(null, null, Results.BadRequest(new ErrorResponse(error!)));
    }
}

// ── Request record types ────────────────────────────────────────────────────

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record CreateSessionApiRequest(
    string? Directory,
    string? Title,
    string? IsolationStrategy,
    string? Branch,
    string? HarnessType,
    string? InitialPrompt,
    SessionSourceSelection? Source,
    OnCompleteInfo? OnComplete,
    string? ProjectId,
    List<string>? Tags,
    string? HarnessProfileId = null,
    string? Agent = null,
    ModelRef? Model = null,
    SessionReferenceDto[]? SessionReferences = null,
    ImageAttachmentDto[]? Attachments = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record OnCompleteInfo(string NotifySessionId, string NotifyInstanceId);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record PreviewSessionSourceApiRequest(SessionSourceSelection Source);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record AddSessionSourceApiRequest(SessionSourceSelection Source, bool Confirm);

internal sealed record SendPromptApiRequest(
    [property: JsonRequired] string Text,
    string? Agent,
    ModelRef? Model,
    ImageAttachmentDto[]? Attachments,
    string? UserMessageId,
    string? CorrelationId,
    string? Effort,
    // "queue" (the default: Fleet sends it once the session is idle) or "steer" (into the running turn).
    string? Delivery = null,
    // Sessions picked from the composer's @ list, by the token each left in the text.
    SessionReferenceDto[]? SessionReferences = null,
    // Skills named with $ in the text, without the $, in the order they appear.
    string[]? Skills = null);

/// <summary>A session picked from the composer's <c>@</c> list: the token it left in the text (<c>@t3code-notes</c>), and its id.</summary>
internal sealed record SessionReferenceDto(string Token, string SessionId);

/// <summary>
/// The answer to a prompt. <c>MessageId</c> is the user message it became, so a client holding a place for it (the
/// phone's queue) knows which message in the conversation is its own.
/// </summary>
internal sealed record SendPromptApiResponse(long? EventId, string CorrelationId, string? MessageId = null);

/// <summary>A message to queue. <c>kind</c> is "prompt" (the default), "command" (with its name and arguments) or "shell".</summary>
internal sealed record QueuePromptApiRequest(
    [property: JsonRequired] string Text,
    string? Kind = null,
    string? Command = null,
    string? Arguments = null,
    string? Agent = null,
    ModelRef? Model = null,
    string? Effort = null,
    SessionReferenceDto[]? SessionReferences = null,
    string[]? Skills = null);

internal sealed record ImageAttachmentDto(string Mime, string? Filename, string Data);

internal sealed record ForkSessionApiRequest(string? Title);

internal sealed record SendCommandApiRequest(
    [property: JsonRequired] string Command,
    string? Arguments,
    string? Agent,
    ModelRef? Model);

internal sealed record RunShellCommandApiRequest(string? Command);

internal sealed record SideQuestionApiRequest(
    string? Text,
    string? Agent,
    ModelRef? Model,
    string? Effort,
    string? CorrelationId);

/// <summary>A side conversation (<c>/btw</c>): a hidden session of its own, shown after message <c>BoundaryMessageId</c>.</summary>
internal sealed record SideConversationResponse(
    string SessionId,
    string InstanceId,
    string Title,
    string? BoundaryMessageId,
    string CreatedAt,
    bool Minimized,
    string? SeenAnswerId)
{
    public static SideConversationResponse Of(Session side)
        => new(side.Id, side.InstanceId, side.Title, side.SideBoundaryMessageId, side.CreatedAt, side.SideMinimized, side.SideSeenAnswerId);
}

internal sealed record SideMinimizedApiRequest(bool Minimized);

internal sealed record SideSeenApiRequest(string? AnswerId);

/// <summary>A side conversation discarded moments ago, and how many milliseconds Undo is still offered for.</summary>
internal sealed record UndoableSideConversationResponse(SideConversationResponse SideConversation, long UndoRemainingMs);

internal sealed record SideQuestionApiResponse(SideConversationResponse SideConversation, string CorrelationId, string? MessageId);

internal sealed record QuestionAnswerApiRequest(IReadOnlyList<IReadOnlyList<string>> Answers);

/// <summary>An answer to an agent's ask: <c>once</c>, <c>always</c> or <c>reject</c>, with words for the agent when refused.</summary>
internal sealed record PermissionReplyApiRequest(string Reply, string? Message = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record UpdateSessionTagsRequest(List<string> Tags);

internal sealed record SessionOriginRecordDto(
    string SourceType,
    string? Title,
    string? ResourceUrl,
    string? ResourceId,
    string ProviderId,
    string ActionId,
    string? Summary,
    string CreatedAt);

internal sealed record ModelResolutionResult(string? ProviderId, string? ModelId, IResult? ErrorResult)
{
    public static ModelResolutionResult Empty { get; } = new(null, null, null);
}

// ── ModelRef — accepts either a plain string or { providerID, modelID } object ──

/// <summary>
/// Represents a model reference that can be deserialized from either a plain string
/// (backward-compat: split on first '/') or an object <c>{ providerID, modelID }</c>.
/// </summary>
[JsonConverter(typeof(ModelRefJsonConverter))]
internal sealed record ModelRef
{
    public string? ProviderId { get; init; }
    public string? ModelId { get; init; }
    public string? LegacyValue { get; init; }

    /// <summary>Creates a <see cref="ModelRef"/> from an object payload.</summary>
    public static ModelRef FromObject(string? providerId, string? modelId) =>
        new() { ProviderId = providerId, ModelId = modelId };

    /// <summary>Creates a <see cref="ModelRef"/> from a backward-compat plain string.</summary>
    public static ModelRef FromString(string value) =>
        new() { LegacyValue = value };

    public static bool TryResolve(
        ModelRef? model,
        IReadOnlyList<ProviderInfo> providers,
        out ResolvedModelRef resolved,
        out string? error)
    {
        if (model is null)
        {
            resolved = ResolvedModelRef.Empty;
            error = null;
            return true;
        }

        return TryResolveCore(model, providers, out resolved, out error);
    }

    private static bool TryResolveCore(
        ModelRef model,
        IReadOnlyList<ProviderInfo> providers,
        out ResolvedModelRef resolved,
        out string? error)
    {
        if (model.LegacyValue is null)
            return TryResolveStructuredValue(model.ProviderId, model.ModelId, providers, out resolved, out error);

        return TryResolveLegacyValue(model.LegacyValue, providers, out resolved, out error);
    }

    private static bool TryResolveStructuredValue(
        string? providerId,
        string? modelId,
        IReadOnlyList<ProviderInfo> providers,
        out ResolvedModelRef resolved,
        out string? error)
    {
        if (string.IsNullOrWhiteSpace(providerId) && string.IsNullOrWhiteSpace(modelId))
        {
            resolved = ResolvedModelRef.Empty;
            error = null;
            return true;
        }

        if (string.IsNullOrWhiteSpace(providerId) || string.IsNullOrWhiteSpace(modelId))
        {
            resolved = ResolvedModelRef.Empty;
            error = "Model must include both providerID and modelID.";
            return false;
        }

        var exists = providers.Any(provider =>
            string.Equals(provider.Id, providerId, StringComparison.Ordinal)
            && provider.Models.Any(model => string.Equals(model.Id, modelId, StringComparison.Ordinal)));

        if (!exists)
        {
            resolved = ResolvedModelRef.Empty;
            error = $"Unknown model '{providerId}/{modelId}'.";
            return false;
        }

        resolved = new ResolvedModelRef(providerId, modelId);
        error = null;
        return true;
    }

    private static bool TryResolveLegacyValue(
        string legacyValue,
        IReadOnlyList<ProviderInfo> providers,
        out ResolvedModelRef resolved,
        out string? error)
    {
        var exactMatches = providers
            .SelectMany(static provider => provider.Models.Select(model => new ResolvedModelRef(provider.Id, model.Id)))
            .Where(candidate => string.Equals($"{candidate.ProviderId}/{candidate.ModelId}", legacyValue, StringComparison.Ordinal))
            .ToArray();

        if (exactMatches.Length == 1)
        {
            resolved = exactMatches[0];
            error = null;
            return true;
        }

        if (exactMatches.Length > 1)
        {
            resolved = ResolvedModelRef.Empty;
            error = $"Model '{legacyValue}' is ambiguous. Send model as {{ providerID, modelID }}.";
            return false;
        }

        var rawMatches = providers
            .SelectMany(static provider => provider.Models.Select(model => new ResolvedModelRef(provider.Id, model.Id)))
            .Where(candidate => string.Equals(candidate.ModelId, legacyValue, StringComparison.Ordinal))
            .ToArray();

        if (rawMatches.Length == 1)
        {
            resolved = rawMatches[0];
            error = null;
            return true;
        }

        if (rawMatches.Length > 1)
        {
            resolved = ResolvedModelRef.Empty;
            error = $"Model '{legacyValue}' is ambiguous. Send model as {{ providerID, modelID }}.";
            return false;
        }

        resolved = ResolvedModelRef.Empty;
        error = $"Unknown model '{legacyValue}'. Send model as {{ providerID, modelID }}.";
        return false;
    }
}

internal sealed record ResolvedModelRef(string? ProviderId, string? ModelId)
{
    public static ResolvedModelRef Empty { get; } = new(null, null);
}

internal sealed class ModelRefJsonConverter : JsonConverter<ModelRef>
{
    public override ModelRef Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
            return ModelRef.FromString(reader.GetString()!);

        if (reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("Expected string or object for model.");

        string? providerId = null;
        string? modelId = null;

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
                continue;

            var propName = reader.GetString();
            reader.Read();
            if (string.Equals(propName, "providerID", StringComparison.Ordinal))
                providerId = reader.GetString();
            else if (string.Equals(propName, "modelID", StringComparison.Ordinal))
                modelId = reader.GetString();
            else
                reader.Skip();
        }

        return ModelRef.FromObject(providerId, modelId);
    }

    public override void Write(Utf8JsonWriter writer, ModelRef value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteString("providerID", value.ProviderId);
        writer.WriteString("modelID", value.ModelId);
        writer.WriteEndObject();
    }
}

// ── Browse directory response types ────────────────────────────────────────────

internal sealed record BrowseSessionDirectoryResponse(
    IReadOnlyList<BrowseEntryDto> Entries,
    string CurrentPath);

internal sealed record BrowseEntryDto(
    string Name,
    string RelativePath,
    bool IsDirectory);

// ── Read file response types ───────────────────────────────────────────────────

internal sealed record ReadSessionFileResponse(
    string Path,
    string? Content,
    bool IsBinary,
    bool IsTruncated,
    string? Hash);

// ── Resolve file types ─────────────────────────────────────────────────────────

internal sealed record ResolveSessionFilesRequest(IReadOnlyList<string>? Paths);

internal sealed record ResolveSessionFilesResponse(IReadOnlyList<ResolvedSessionFileDto> Files);

/// <param name="Path">The path as it was asked for.</param>
/// <param name="RelativePath">The file's path from the session's folder, with <c>/</c> between names.</param>
internal sealed record ResolvedSessionFileDto(string Path, string RelativePath);

internal sealed record SessionAttachmentDto(string Path, string Name, long Size, int? Lines, string Mime);

// ── Write file types ───────────────────────────────────────────────────────────

/// <param name="BaseHash">The hash the read endpoint returned for the content this edit started from.</param>
internal sealed record WriteSessionFileRequest(string? Path, string? Content, string? BaseHash);

internal sealed record WriteSessionFileResponse(string Hash);

/// <summary>The file changed since it was read: what's on disk now. Content is null if it's no longer text.</summary>
internal sealed record WriteSessionFileConflictResponse(string? Content, string Hash);

// ── FleetError → IResult helper ─────────────────────────────────────────────

internal static class SessionFleetErrorExtensions
{
    public static IResult ToSessionApiResult(this WeaveFleet.Domain.Common.FleetError error) =>
        error.Code switch
        {
            var c when c.EndsWith(".NotFound", StringComparison.Ordinal) => Results.NotFound(new ErrorResponse(error.Description)),
            "General.Conflict" or "Session.CheckoutRemoved" or "Session.FolderGone" or "Harness.StartFailed" => Results.Conflict(new ErrorResponse(error.Description)),
            var c when c.StartsWith("Validation.", StringComparison.Ordinal) => Results.BadRequest(new ErrorResponse(error.Description)),
            _ => Results.Problem(error.Description)
        };
}
#pragma warning restore IL2026
