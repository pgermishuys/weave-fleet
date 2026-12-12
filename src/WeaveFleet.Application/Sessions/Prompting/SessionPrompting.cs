using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using WeaveFleet.Application.Diagnostics;
using WeaveFleet.Application.DTOs;
using WeaveFleet.Application.Events;
using WeaveFleet.Application.Harnesses;
using WeaveFleet.Application.Memory;
using WeaveFleet.Application.Mods;
using WeaveFleet.Application.Recaps;
using WeaveFleet.Application.Sessions.Activation;
using WeaveFleet.Application.SessionSources;
using WeaveFleet.Application.Users;
using WeaveFleet.Domain.Common;
using WeaveFleet.Domain.DTOs;
using WeaveFleet.Domain.Entities;
using WeaveFleet.Domain.Harnesses;
using WeaveFleet.Domain.Identity;
using WeaveFleet.Domain.Repositories;

using WeaveFleet.Application.Updates;

namespace WeaveFleet.Application.Sessions.Prompting;

/// <summary>
/// What the user sends a session: prompts (queued or steered into a running turn), slash commands, a source's context,
/// and Stop. Every prompt wakes the session if it must, tells the harness the permission level, shows the message at
/// once under the id the harness is given, and carries the notes the harness passes on unseen (side-conversation
/// boundary, memory changes, lost work). The agent or model a prompt names becomes the session's.
/// </summary>
public sealed partial class SessionPrompting(
    ISessionRepository sessionRepository,
    IHarnessRegistry harnessRegistry,
    SessionActivation activation,
    SessionActivityTracker sessionActivityTracker,
    DelegationService delegationService,
    SessionSourceResolutionService sessionSourceResolutionService,
    ISessionSourceUsageRepository sessionSourceUsageRepository,
    IEventBroadcaster eventBroadcaster,
    IUserContext userContext,
    ILogger<SessionPrompting> logger,
    IMessageRepository? messageRepository = null,
    SessionRecapService? sessionRecaps = null,
    AgentMemoryService? agentMemory = null,
    ModPromptHook? modPrompts = null,
    ModTurnHook? modTurns = null,
    SessionUpdates? updates = null,
    SessionTurnOutcomes? turnOutcomes = null,
    UserActivityClock? activity = null,
    PromptReceipts? receipts = null)
{
    /// <summary>The error code of a prompt the harness refused because its turn is still running.</summary>
    public const string BusyErrorCode = "Session.Busy";

    public async Task<Result<Unit>> PromptSessionAsync(
        string id,
        string text,
        PromptOptions? options = null,
        CancellationToken ct = default)
        => await PromptSessionAsync(id, text, options, userMessageId: null, correlationId: null, ct).ConfigureAwait(false);

    public async Task<Result<Unit>> PromptSessionAsync(
        string id,
        string text,
        PromptOptions? options,
        string? userMessageId,
        CancellationToken ct)
        => await PromptSessionAsync(id, text, options, userMessageId, correlationId: null, ct).ConfigureAwait(false);

    public async Task<Result<Unit>> PromptSessionAsync(
        string id,
        string text,
        PromptOptions? options,
        string? userMessageId,
        string? correlationId,
        CancellationToken ct)
    {
        var result = await PromptSessionCoreAsync(id, text, options, userMessageId, correlationId, saveUserMessage: false, rememberChoices: true, ct).ConfigureAwait(false);
        return result.IsSuccess ? Unit.Value : result.Error;
    }

    public async Task<Result<PromptSessionResult>> PromptSessionWithReceiptAsync(
        string id,
        string text,
        PromptOptions? options,
        string? userMessageId,
        string? correlationId,
        CancellationToken ct)
    {
        // A client that sends its own correlation id may send the same prompt again (it never got the answer): once.
        if (receipts is null || string.IsNullOrWhiteSpace(correlationId))
            return await PromptSessionCoreAsync(id, text, options, userMessageId, correlationId, saveUserMessage: false, rememberChoices: true, ct).ConfigureAwait(false);
        return await receipts.OnceAsync(id, correlationId, () =>
            PromptSessionCoreAsync(id, text, options, userMessageId, correlationId, saveUserMessage: false, rememberChoices: true, ct)).ConfigureAwait(false);
    }

    /// <summary>
    /// Prompts a session with an agent or model for this prompt only; later prompts that name none still get the
    /// session's own. Automations prompt existing sessions this way, so a run on a cheaper model doesn't change
    /// the model the session's owner picked.
    /// </summary>
    public async Task<Result<Unit>> PromptSessionOnceAsync(
        string id,
        string text,
        PromptOptions? options,
        CancellationToken ct = default)
    {
        var result = await PromptSessionCoreAsync(id, text, options, userMessageId: null, correlationId: null, saveUserMessage: false, rememberChoices: false, ct).ConfigureAwait(false);
        return result.IsSuccess ? Unit.Value : result.Error;
    }

    /// <summary>
    /// Every prompt goes through here: the session's own creation (its first message) and side questions too.
    /// <paramref name="saveUserMessage"/> keeps a copy of the message for the snapshot until the harness has it;
    /// <paramref name="rememberChoices"/> makes an agent or model the prompt names the session's from now on.
    /// </summary>
    internal async Task<Result<PromptSessionResult>> PromptSessionCoreAsync(
        string id,
        string text,
        PromptOptions? options,
        string? userMessageId,
        string? correlationId,
        bool saveUserMessage,
        bool rememberChoices,
        CancellationToken ct)
    {
        // A prompt from any device counts as the machine being in use, before its turn starts (the automatic update waits on it).
        activity?.Touch();
        using var promptActivity = FleetInstrumentation.ActivitySource.StartActivity(
            "fleet.prompt_session",
            ActivityKind.Internal);
        promptActivity?.SetTag(FleetInstrumentation.SessionIdTag, id);

        // Store trace context so the async relay pump can link response events back to this prompt.
        if (promptActivity is not null)
            sessionActivityTracker.SetPromptTraceContext(id, promptActivity.Context);

        using var _ = logger.BeginSessionScope(id);
        var sessionResult = await sessionRepository.GetSessionAsync(id);
        if (sessionResult.IsFailure)
            return sessionResult.Error;

        if (string.Equals(sessionResult.Value.RetentionStatus, "archived", StringComparison.Ordinal))
            return FleetError.ValidationError("Session.RetentionStatus", "Archived sessions are read-only.");

        // A harness that can't pass images on would drop them without a word.
        if (options?.Attachments is { Count: > 0 }
            && harnessRegistry.GetByType(sessionResult.Value.HarnessType)?.Capabilities.SupportsImageAttachments != true)
        {
            return FleetError.ValidationError("Prompt.Attachments", "This session's harness can't take images. Send the prompt without them.");
        }

        var delivery = SteeringDelivery(options?.Delivery, sessionResult.Value, out var steeringError);
        if (steeringError is not null)
            return steeringError;
        if (options is not null && delivery != options.Delivery)
            options = options with { Delivery = delivery };

        // What the caller named is remembered below; what it left out comes from the session.
        var requestedOptions = rememberChoices ? options : null;
        options = WithSessionChoices(options, sessionResult.Value);

        var instanceResult = await activation.GetOrActivateInstanceAsync(sessionResult.Value, ct).ConfigureAwait(false);
        if (instanceResult.IsFailure)
            return instanceResult.Error;

        await activation.ApplyPermissionsAsync(sessionResult.Value, instanceResult.Value, ct).ConfigureAwait(false);

        // Before the harness has it, and in the words it came in: the model may call fleet_message the moment it does.
        updates?.Prompted(id, text);

        // The user's mods may reword the prompt or add notes for the model. The words they leave are what the
        // conversation shows and the harness gets; the notes go with the harness's other model-only notes.
        var modPrompt = modPrompts is null
            ? ModPromptOutcome.Unchanged(text)
            : await modPrompts.ApplyAsync(sessionResult.Value.UserId, id, text, ct).ConfigureAwait(false);
        text = modPrompt.Text;

        // From the broadcast on, the conversation shows the message, so it goes to the harness even if the caller stops
        // waiting (a request closed mid-send, a machine that handed over a task and gave up): cut off, it would read as
        // sent and never arrive. The harness's own waits bound the send. A caller gone before then gets nothing shown.
        ct.ThrowIfCancellationRequested();
        var sendCt = CancellationToken.None;

        // The message shown below that the harness doesn't have yet: a send that fails before it does takes it back.
        string? shownNotSent = null;
        try
        {
            // Generate ascending message ID for the user prompt.
            var generatedMessageId = AscendingMessageId.New();
            
            // Broadcast user message for optimistic UI update.
            // The harness echo is suppressed in HarnessEventPersistenceService to avoid duplicates.
            var effectiveCorrelationId = string.IsNullOrWhiteSpace(correlationId)
                ? Guid.NewGuid().ToString()
                : correlationId;
            var userMsg = MessagePersistenceService.CreateUserPromptMessage(
                text,
                DateTimeOffset.UtcNow,
                options?.Agent,
                generatedMessageId,
                options?.Attachments) with
            {
                Steered = delivery == PromptDelivery.Steer,
                Mod = options?.SentByMod is { Length: > 0 } sender
                    ? new ModMark(ModMark.Sent, sender)
                    : modPrompt.Mod is { Length: > 0 } rewriter ? new ModMark(ModMark.Rewritten, rewriter) : null,
            };

            await BroadcastUserMessageAsync(id, userMsg, effectiveCorrelationId, sendCt).ConfigureAwait(false);
            shownNotSent = generatedMessageId;

            // Ensure the event subscription is established before sending the prompt.
            // This prevents early events from being lost during activation/resume.
            await activation.EnsureEventSubscriptionReadyAsync(instanceResult.Value, id, sendCt).ConfigureAwait(false);

            // With memory on, write what the session's folder reads before the model sees the prompt: OpenCode reads that
            // file at a session's first model request. A harness that doesn't read the file (Claude Code) takes the notes
            // with the prompt instead; with Fleet's tools it saves notes as OpenCode does, and without them only reads them.
            var memoryNotes = agentMemory is null
                ? null
                : await agentMemory.PrepareSessionAsync(
                    sessionResult.Value.UserId,
                    sessionResult.Value.Directory,
                    canSave: harnessRegistry.GetByType(sessionResult.Value.HarnessType)?.Capabilities.SupportsFleetTools == true,
                    sendCt).ConfigureAwait(false);

            // A session's instructions keep the notes it started with, so a change since then goes with this prompt, in
            // the notes the harness gives the model unseen. Only the harnesses that pass those notes on are told.
            var modelNotes = SideConversations.ModelNotesFor(sessionResult.Value);
            if (agentMemory is not null
                && harnessRegistry.GetByType(sessionResult.Value.HarnessType)?.Capabilities.SupportsSideConversations == true
                && await agentMemory.ChangesForAsync(sessionResult.Value, sendCt).ConfigureAwait(false) is { } memoryChanges)
                modelNotes = [.. modelNotes ?? [], memoryChanges];

            // Work the agent left running that was lost (Fleet or its harness process restarted) won't report back: the
            // first prompt after says which, once, to a harness that passes Fleet's notes on.
            var lostWork = harnessRegistry.GetByType(sessionResult.Value.HarnessType)?.Capabilities.TakesModelNotes == true
                ? await delegationService.GetUnreportedLostWorkAsync(id).ConfigureAwait(false)
                : [];
            if (LostWorkNote.For(lostWork) is { } lostWorkNote)
                modelNotes = [.. modelNotes ?? [], lostWorkNote];

            if (modPrompt.Context.Count > 0
                && harnessRegistry.GetByType(sessionResult.Value.HarnessType)?.Capabilities.TakesModelNotes == true)
                modelNotes = [.. modelNotes ?? [], .. modPrompt.Context];

            // A harness that doesn't send the named skills itself is told which they are, unseen by the user: as a model
            // note where it passes those on, else at the end of the text it gets (the conversation keeps the user's own).
            var wireText = text;
            if (options?.Skills is { Count: > 0 } skills
                && harnessRegistry.GetByType(sessionResult.Value.HarnessType)?.Capabilities.TakesSkills != true)
            {
                if (harnessRegistry.GetByType(sessionResult.Value.HarnessType)?.Capabilities.TakesModelNotes == true)
                    modelNotes = [.. modelNotes ?? [], SkillMentions.Note(skills)];
                else
                    wireText = text + "\n\n" + SkillMentions.Note(skills);
            }

            // Pass the generated message ID through to the harness, with any notes the session's prompts carry.
            var promptOptionsWithMessageId = options is null
                ? new PromptOptions { MessageId = generatedMessageId, ModelNotes = modelNotes, MemoryNotes = memoryNotes }
                : options with { MessageId = generatedMessageId, ModelNotes = modelNotes, MemoryNotes = memoryNotes };

            try
            {
                await instanceResult.Value.SendPromptAsync(wireText, promptOptionsWithMessageId, sendCt);
            }
            catch (PromptUnconfirmedException ex)
            {
                // The harness has the prompt but Fleet stopped waiting for its answer; it may still take it. A failure here
                // would show an error row for a message that arrives, and put a queued prompt back to be sent a second
                // time. The turn's own events say whether it started. A timeout anywhere else means it never went (below).
                LogPromptUnconfirmed(ex, id);
            }

            shownNotSent = null;

            if (lostWork.Count > 0)
                await delegationService.MarkLostWorkReportedAsync(lostWork).ConfigureAwait(false);

            // Your reply is what a recap waits for: it clears the current one and counts toward the next. A side
            // conversation gets none: it's only ever seen beside its session.
            if (sessionRecaps is not null && sessionResult.Value.SideOfSessionId is null)
                await sessionRecaps.OnPromptSentAsync(id, sessionResult.Value.UserId, sendCt).ConfigureAwait(false);

            // The harness keeps its own copy of the words; the mark is Fleet's, by the same id.
            if (userMsg.Mod is { } mark && messageRepository is not null)
                await messageRepository.SaveModMarkAsync(id, generatedMessageId, mark).ConfigureAwait(false);

            // Saved under the id the harness was given, so the snapshot can tell when the harness has its own copy.
            if (saveUserMessage && messageRepository is not null)
                await messageRepository.UpsertAsync(MessagePersistenceService.ToPersistedMessage(id, userMsg)).ConfigureAwait(false);

            // Remember an agent or model the prompt named, so later prompts that name none (after a refresh,
            // from an automation, or with "Default" picked) keep it rather than drop to the harness's default.
            // A model is only remembered as a pair; the API resolves the pair before it gets here.
            if (HasModel(requestedOptions?.ProviderId, requestedOptions?.ModelId)
                && (requestedOptions!.ProviderId != sessionResult.Value.SelectedProviderId
                    || requestedOptions.ModelId != sessionResult.Value.SelectedModelId))
            {
                await sessionRepository.UpdateSelectedModelAsync(id, requestedOptions.ProviderId!, requestedOptions.ModelId!);
            }

            if (requestedOptions?.Agent is { Length: > 0 } agent
                && !string.Equals(agent, sessionResult.Value.SelectedAgent, StringComparison.Ordinal))
            {
                await sessionRepository.UpdateSelectedAgentAsync(id, agent);
            }

            if (requestedOptions?.Effort is { Length: > 0 } effort
                && !string.Equals(effort, sessionResult.Value.SelectedEffort, StringComparison.Ordinal))
            {
                await sessionRepository.UpdateSelectedEffortAsync(id, effort);
            }

            return new PromptSessionResult(EventId: null, effectiveCorrelationId, generatedMessageId);
        }
        catch (Exception ex)
        {
            return SendFailure(ex, id, sessionResult.Value.HarnessType);
        }
        finally
        {
            if (shownNotSent is not null)
                await TakeBackUserMessageAsync(id, shownNotSent).ConfigureAwait(false);
        }
    }

    public async Task<Result<ContextEnvelope>> PreviewAddSourceToSessionAsync(
        string sessionId,
        SessionSourceSelection source,
        CancellationToken ct = default)
    {
        using var _ = logger.BeginSessionScope(sessionId);
        var session = await sessionRepository.GetByIdAsync(sessionId);
        if (session is null)
            return FleetError.NotFoundFor(nameof(Session), sessionId);

        if (string.Equals(session.RetentionStatus, "archived", StringComparison.Ordinal))
        {
            return FleetError.ValidationError(
                "Session.RetentionStatus",
                "Archived sessions are read-only.");
        }

        var resolutionResult = await sessionSourceResolutionService.ResolveForSessionActionAsync(
            sessionId,
            source,
            SessionSourceActions.AddToSession,
            ct);
        if (resolutionResult.IsFailure)
            return resolutionResult.Error;

        var envelope = resolutionResult.Value.Input.ContextEnvelope;
        if (envelope is null)
        {
            return FleetError.ValidationError(
                "SessionSource.ContextEnvelope",
                "The selected session source did not resolve any previewable context.");
        }

        return envelope;
    }

    public async Task<Result<Unit>> AddSourceToSessionAsync(
        string sessionId,
        SessionSourceSelection source,
        bool confirm,
        CancellationToken ct = default)
    {
        using var _ = logger.BeginSessionScope(sessionId);
        if (!confirm)
        {
            return FleetError.ValidationError(
                "SessionSource.Confirm",
                "Source context must be explicitly confirmed before it can be added to a session.");
        }

        var session = await sessionRepository.GetByIdAsync(sessionId);
        if (session is null)
            return FleetError.NotFoundFor(nameof(Session), sessionId);

        if (string.Equals(session.RetentionStatus, "archived", StringComparison.Ordinal))
        {
            return FleetError.ValidationError(
                "Session.RetentionStatus",
                "Archived sessions are read-only.");
        }

        var resolutionResult = await sessionSourceResolutionService.ResolveForSessionActionAsync(
            sessionId,
            source,
            SessionSourceActions.AddToSession,
            ct);
        if (resolutionResult.IsFailure)
            return resolutionResult.Error;

        var envelope = resolutionResult.Value.Input.ContextEnvelope;
        if (envelope is null)
        {
            return FleetError.ValidationError(
                "SessionSource.ContextEnvelope",
                "The selected session source did not resolve any context.");
        }

        var prompt = $"[Source: {envelope.OriginLabel}]\n\n{envelope.Content}";
        var promptResult = await PromptSessionAsync(sessionId, prompt, null, ct);
        if (promptResult.IsFailure)
            return promptResult.Error;

        await sessionSourceUsageRepository.InsertAsync(new SessionSourceUsage
        {
            Id = Guid.NewGuid().ToString(),
            SessionId = sessionId,
            WorkspaceId = session.WorkspaceId,
            ProviderId = resolutionResult.Value.Input.Provenance.ProviderId,
            SourceType = resolutionResult.Value.Input.Provenance.SourceType,
            ActionId = resolutionResult.Value.Input.Provenance.ActionId,
            ResourceId = resolutionResult.Value.Input.Provenance.ResourceId,
            ResourceUrl = resolutionResult.Value.Input.Provenance.ResourceUrl,
            Title = resolutionResult.Value.Input.Provenance.Title,
            Summary = resolutionResult.Value.Input.Provenance.Summary,
            CreatedAt = DateTime.UtcNow.ToString("O")
        });

        return Unit.Value;
    }

    public async Task<Result<Unit>> AbortSessionAsync(string id, CancellationToken ct = default)
    {
        using var _ = logger.BeginSessionScope(id);
        var sessionResult = await sessionRepository.GetSessionAsync(id);
        if (sessionResult.IsFailure)
            return sessionResult.Error;

        if (string.Equals(sessionResult.Value.RetentionStatus, "archived", StringComparison.Ordinal))
            return FleetError.ValidationError("Session.RetentionStatus", "Archived sessions are read-only.");

        var instanceResult = await activation.GetOrActivateInstanceAsync(sessionResult.Value, ct).ConfigureAwait(false);
        if (instanceResult.IsFailure)
            return instanceResult.Error;

        // So a mod hearing the turn end knows the user stopped it.
        modTurns?.Aborted(id);
        // So a session that asked to hear when this turn ends isn't told it finished.
        updates?.MarkStopped(id);
        turnOutcomes?.MarkStopped(id);
        await instanceResult.Value.AbortAsync(ct);
        return Unit.Value;
    }

    public async Task<Result<Unit>> CommandSessionAsync(
        string id,
        CommandOptions options,
        CancellationToken ct = default)
    {
        using var _ = logger.BeginSessionScope(id);
        var sessionResult = await sessionRepository.GetSessionAsync(id);
        if (sessionResult.IsFailure)
            return sessionResult.Error;

        if (string.Equals(sessionResult.Value.RetentionStatus, "archived", StringComparison.Ordinal))
            return FleetError.ValidationError("Session.RetentionStatus", "Archived sessions are read-only.");

        var instanceResult = await activation.GetOrActivateInstanceAsync(sessionResult.Value, ct).ConfigureAwait(false);
        if (instanceResult.IsFailure)
            return instanceResult.Error;

        await activation.ApplyPermissionsAsync(sessionResult.Value, instanceResult.Value, ct).ConfigureAwait(false);

        // Shown straight away as "/name arguments", under an id that sorts where it was sent. A harness that takes the
        // id stores the command's message under it; one that doesn't says which id it chose.
        options = options with { MessageId = AscendingMessageId.New() };
        var userMsg = MessagePersistenceService.CreateUserCommandMessage(options, DateTimeOffset.UtcNow);

        // Shown, so sent even if the caller stops waiting, as a prompt is (PromptSessionCoreAsync).
        ct.ThrowIfCancellationRequested();
        await BroadcastUserMessageAsync(id, userMsg, CancellationToken.None).ConfigureAwait(false);

        string? harnessMessageId;
        try
        {
            harnessMessageId = await instanceResult.Value.SendCommandAsync(options, CancellationToken.None);
        }
        catch (PromptUnconfirmedException ex)
        {
            // The harness has it but Fleet stopped waiting for its answer, as for a prompt: it may still run, so it stays,
            // and the composer isn't handed "/name" back to send a second time.
            LogPromptUnconfirmed(ex, id);
            harnessMessageId = options.MessageId;
        }
        catch (Exception ex)
        {
            // Not sent: taken back from the conversation, with the error a refused prompt gets, so the composer says why
            // and puts the command back.
            await TakeBackUserMessageAsync(id, userMsg.Id).ConfigureAwait(false);
            return SendFailure(ex, id, sessionResult.Value.HarnessType);
        }

        // The harness's message holds what it made of the command (OpenCode's whole template). Remembering the command
        // under that message's id lets the conversation show "/name arguments" there too, after a reload. A command the
        // harness kept no message for (a plugin's that only answered with a note) Fleet keeps itself, so it still shows.
        if (messageRepository is not null && userMsg.Command is { } command)
        {
            if (harnessMessageId is null)
                await messageRepository.UpsertAsync(MessagePersistenceService.ToPersistedMessage(id, userMsg)).ConfigureAwait(false);
            await messageRepository.SaveCommandAsync(id, harnessMessageId ?? userMsg.Id, command).ConfigureAwait(false);
        }

        return Unit.Value;
    }

    internal async Task BroadcastUserMessageAsync(
        string sessionId,
        HarnessMessage message,
        CancellationToken ct)
    {
        if (message.Role is not "user")
            return;

        var parts = new List<JsonElement>(message.Parts.Count);
        for (var index = 0; index < message.Parts.Count; index++)
        {
            var partPayload = MessagePersistenceService.BuildCommittedMessagePartPayload(
                message.Id,
                sessionId,
                message.Parts[index],
                index);
            if (partPayload.HasValue)
                parts.Add(partPayload.Value);
        }

        var payload = JsonSerializer.SerializeToElement(new CommittedMessage(
            new CommittedMessageInfo(
                message.Id,
                message.Role,
                sessionId,
                message.Agent,
                message.ModelId,
                new CommittedMessageTime(message.Timestamp.ToUnixTimeMilliseconds()),
                message.Steered ? true : null,
                message.Command,
                message.Mod),
            parts),
            ApplicationJsonContext.Default.CommittedMessage);

        await eventBroadcaster.BroadcastAsync(
            $"session:{sessionId}",
            EventTypes.MessageUpdated,
            payload,
            userContext.UserId,
            ct).ConfigureAwait(false);
    }

    private async Task BroadcastUserMessageAsync(
        string sessionId,
        HarnessMessage message,
        string correlationId,
        CancellationToken ct)
    {
        if (message.Role is not "user")
            return;

        var parts = new List<JsonElement>(message.Parts.Count);
        for (var index = 0; index < message.Parts.Count; index++)
        {
            var partPayload = MessagePersistenceService.BuildCommittedMessagePartPayload(
                message.Id,
                sessionId,
                message.Parts[index],
                index);
            if (partPayload.HasValue)
                parts.Add(partPayload.Value);
        }

        var payload = JsonSerializer.SerializeToElement(new CommittedUserPromptMessage(
            new CommittedMessageInfo(
                message.Id,
                message.Role,
                sessionId,
                message.Agent,
                message.ModelId,
                new CommittedMessageTime(message.Timestamp.ToUnixTimeMilliseconds()),
                message.Steered ? true : null,
                message.Command,
                message.Mod),
            parts,
            correlationId),
            ApplicationJsonContext.Default.CommittedUserPromptMessage);

        await eventBroadcaster.BroadcastAsync(
            $"session:{sessionId}",
            EventTypes.MessageUpdated,
            payload,
            userContext.UserId,
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Takes back a message shown when it came in whose send then failed before the harness had it: from every open
    /// conversation (<c>message.removed</c>), and from what Fleet keeps, where a harness that saves the prompt before
    /// sending it (Claude Code) put it under the same id. Otherwise it stays beside the error, and a resend shows it twice.
    /// </summary>
    private async Task TakeBackUserMessageAsync(string sessionId, string messageId)
    {
        try
        {
            if (messageRepository is not null)
                await messageRepository.DeleteByIdAsync(messageId, sessionId).ConfigureAwait(false);

            var payload = JsonSerializer.SerializeToElement(
                new RemovedMessage(sessionId, messageId),
                ApplicationJsonContext.Default.RemovedMessage);
            await eventBroadcaster.BroadcastAsync(
                $"session:{sessionId}",
                EventTypes.MessageRemoved,
                payload,
                userContext.UserId,
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogTakeBackFailed(ex, sessionId);
        }
    }

    /// <summary>
    /// What the user reads when a prompt or command wasn't sent because the harness didn't take it, so the composer can
    /// say why and put the text back. One set of words for both: the user typed either into the same box.
    /// </summary>
    private FleetError SendFailure(Exception ex, string id, string harnessType)
    {
        switch (ex)
        {
            case HarnessBusyException:
                // The harness can't take a prompt in the middle of its turn: a caller that can wait queues it.
                return new FleetError(BusyErrorCode, ex.Message);
            case var _ when HarnessStartFailures.Describe(ex, harnessRegistry.GetByType(harnessType)?.DisplayName) is { } startFailed:
                // The harness's program is gone or won't run (removed, or partway through an update): say which harness and
                // where to put it back, not "An unexpected error occurred."
                LogHarnessProgramWontStart(ex, id, harnessType);
                return startFailed;
            case InvalidOperationException:
                LogPromptFailed(ex, id);
                return new FleetError("Session.PromptFailed", ex.Message);
            case var _ when IsTimeout(ex):
                // A step before the harness had the prompt timed out (its server didn't start, a folder or model read stalled):
                // the prompt never went. Said so, the user gets their text back to send again, instead of a message shown as
                // sent that nothing answers and a refresh drops.
                LogPromptTimedOut(ex, id);
                return new FleetError("Session.PromptFailed", "The harness didn't answer in time, so the message wasn't sent. Try again.");
            default:
                LogPromptUnexpectedFailure(ex, id);
                return FleetError.Unexpected;
        }
    }

    private static bool HasModel(string? providerId, string? modelId)
        => !string.IsNullOrWhiteSpace(providerId) && !string.IsNullOrWhiteSpace(modelId);

    /// <summary>
    /// How a prompt goes in: a steer needs a harness that can take one, and only steers a turn that is running. When the
    /// turn ended before the prompt got here, the prompt starts a turn of its own, the way a queued one does, and isn't
    /// shown as having gone in mid-turn.
    /// </summary>
    private PromptDelivery? SteeringDelivery(PromptDelivery? requested, Session session, out FleetError? error)
    {
        error = null;
        if (requested != PromptDelivery.Steer)
            return requested;

        if (harnessRegistry.GetByType(session.HarnessType)?.Capabilities.SupportsSteering != true)
        {
            error = FleetError.ValidationError(
                "Prompt.Delivery",
                "This session's harness can't take a message while it works. Queue it instead: it's sent when the turn ends.");
            return requested;
        }

        return sessionActivityTracker.Get(session.Id)?.ActivityStatus
            is ActivityStatuses.Busy or ActivityStatuses.Retry or ActivityStatuses.Delegating
            ? PromptDelivery.Steer
            : PromptDelivery.Queue;
    }

    /// <summary>
    /// A prompt that names no agent or model gets the session's: the ones it started with or was last given. So
    /// "Default" in a session means what that session runs on, for people and automations alike.
    /// </summary>
    internal static PromptOptions? WithSessionChoices(PromptOptions? options, Session session)
    {
        var agent = string.IsNullOrWhiteSpace(options?.Agent) ? session.SelectedAgent : options.Agent;
        var namesModel = HasModel(options?.ProviderId, options?.ModelId);
        var useSessionModel = !namesModel && HasModel(session.SelectedProviderId, session.SelectedModelId);
        var useSessionEffort = string.IsNullOrWhiteSpace(options?.Effort) && !string.IsNullOrWhiteSpace(session.SelectedEffort);
        if (agent == options?.Agent && !useSessionModel && !useSessionEffort)
            return options;

        var withChoices = (options ?? new PromptOptions()) with { Agent = agent };
        if (useSessionEffort)
            withChoices = withChoices with { Effort = session.SelectedEffort };
        return useSessionModel
            ? withChoices with { ProviderId = session.SelectedProviderId, ModelId = session.SelectedModelId }
            : withChoices;
    }

    private static bool IsTimeout(Exception ex)
        => ex is TimeoutException || ex is TaskCanceledException { InnerException: TimeoutException };

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Sending a prompt to session {SessionId} timed out; the harness may still take it")]
    private partial void LogPromptUnconfirmed(Exception ex, string sessionId);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "The harness of session {SessionId} timed out before it had the prompt; the prompt wasn't sent")]
    private partial void LogPromptTimedOut(Exception ex, string sessionId);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Failed to send prompt to session {SessionId}")]
    private partial void LogPromptFailed(Exception ex, string sessionId);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Session {SessionId}'s prompt wasn't sent: Fleet couldn't start the {HarnessType} harness's program")]
    private partial void LogHarnessProgramWontStart(Exception ex, string sessionId, string? harnessType);

    [LoggerMessage(Level = LogLevel.Error,
        Message = "Unexpected failure sending prompt to session {SessionId}")]
    private partial void LogPromptUnexpectedFailure(Exception ex, string sessionId);

    [LoggerMessage(Level = LogLevel.Warning,
        Message = "Couldn't take back the refused prompt's message in session {SessionId}")]
    private partial void LogTakeBackFailed(Exception ex, string sessionId);
}
