using WeaveFleet.Application.Canvases;
using WeaveFleet.Application.DTOs;
using WeaveFleet.Application.Progress;
using WeaveFleet.Application.Sessions;
using WeaveFleet.Application.SessionSources;
using WeaveFleet.Application.TerminalSessions;
using WeaveFleet.Domain.Entities;
using WeaveFleet.Domain.Repositories;

namespace WeaveFleet.Api.Endpoints;

/// <summary>
/// Builds the session list's rows (<see cref="SessionListResponse"/>) for a set of sessions, with everything the list
/// shows beside the session itself: project name, origin, workspace, progress, running work, pages, a scheduled retry,
/// a restart's interruption, a failed last turn, and whether a terminal has it open. The session list and the session
/// tree build their rows here, so a row reads the same in both.
/// </summary>
public sealed class SessionListRows(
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
    TerminalSessionPresence terminalPresence)
{
    public async Task<List<SessionListResponse>> BuildAsync(IReadOnlyList<Session> sessions, CancellationToken ct)
    {
        if (sessions.Count == 0)
            return [];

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

        var sessionIds = sessions.Select(session => session.Id).ToArray();

        var originsBySessionId = await sessionSourceUsageRepository.GetPrimaryBySessionIdsAsync(sessionIds);

        var workspacesById = (await workspaceRepository.ListAsync())
            .ToDictionary(workspace => workspace.Id, StringComparer.Ordinal);

        var progressBySessionId = await progressReader.GetSummariesAsync(sessionIds, ct);

        var runningWorkBySessionId = await delegationRepository.CountRunningAsync(sessionIds);

        var pagesBySessionId = await canvasRepository.SummarizePagesAsync();

        var retriesBySessionId = (await scheduledRetries.ListForUserAsync())
            .ToDictionary(retry => retry.SessionId, ScheduledRetryView.From, StringComparer.Ordinal);

        var interruptedBySessionId = restartInterruptions.Enabled
            ? (await interruptionRepository.ListForUserAsync())
                .ToDictionary(item => item.SessionId, item => SessionInterruptionView.From(item, restartInterruptions.WillContinueByItself(item.SessionId)), StringComparer.Ordinal)
            : new Dictionary<string, SessionInterruptionView>(StringComparer.Ordinal);

        var failedBySessionId = (await interruptionRepository.ListFailuresForUserAsync())
            .ToDictionary(item => item.Key, item => SessionFailureView.From(item.Value), StringComparer.Ordinal);

        return sessions.Select(session => SessionEndpoints.ToListResponse(session, parentIdsWithBusyChildren, projectNamesById, originsBySessionId, activityTracker, capabilitiesResolver, workspacesById) with
        {
            Progress = progressBySessionId.GetValueOrDefault(session.Id),
            RunningWorkCount = runningWorkBySessionId.GetValueOrDefault(session.Id),
            PageCount = pagesBySessionId.GetValueOrDefault(session.Id)?.Count ?? 0,
            LastPageShownAt = pagesBySessionId.GetValueOrDefault(session.Id)?.LastShownAt,
            ScheduledRetry = retriesBySessionId.GetValueOrDefault(session.Id),
            Interrupted = interruptedBySessionId.GetValueOrDefault(session.Id),
            Failed = failedBySessionId.GetValueOrDefault(session.Id),
            InTerminal = session.SpawnKind == SpawnKinds.Terminal && session.HarnessResumeToken is { } resumeToken && terminalPresence.IsOpen(resumeToken),
        }).ToList();
    }
}
