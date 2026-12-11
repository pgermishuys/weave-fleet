using System.Data;
using WeaveFleet.Domain.Entities;

namespace WeaveFleet.Domain.Repositories;

public interface ISessionRepository
{
    Task InsertAsync(Session session);
    Task InsertAsync(IDbConnection connection, IDbTransaction? transaction, Session session);
    Task<Session?> GetByIdAsync(string id);
    Task<Session?> GetByHarnessIdAsync(string harnessSessionId);

    /// <summary>The current user's session whose harness resume token is <paramref name="resumeToken"/> (for Claude Code, its session id), if there is one.</summary>
    Task<Session?> GetByResumeTokenAsync(string resumeToken);

    /// <summary>The side conversation open on session <paramref name="sessionId"/> (<c>/btw</c>), if there is one.</summary>
    Task<Session?> GetSideConversationAsync(string sessionId);

    /// <summary>The side conversation of session <paramref name="sessionId"/> discarded most recently, still in its undo window.</summary>
    Task<Session?> GetDiscardedSideConversationAsync(string sessionId);

    /// <summary>Every session delegated from session <paramref name="parentSessionId"/> (its children, whatever their status), side conversations not included.</summary>
    Task<IReadOnlyList<Session>> ListChildrenAsync(string parentSessionId);

    /// <summary>Every side conversation of session <paramref name="sessionId"/>, discarded ones included.</summary>
    Task<IReadOnlyList<Session>> ListSideConversationsAsync(string sessionId);

    /// <summary>Every owner's side conversations discarded before <paramref name="cutoff"/> (ISO 8601): past their undo window.</summary>
    Task<IReadOnlyList<Session>> ListSideConversationsDiscardedBeforeAsync(string cutoff);

    /// <summary>Every owner's sessions archived before <paramref name="cutoff"/> (ISO 8601).</summary>
    Task<IReadOnlyList<Session>> ListArchivedBeforeAsync(string cutoff);

    /// <summary>Records the newest answer of side conversation <paramref name="id"/> the user has seen.</summary>
    Task SetSideSeenAnswerAsync(string id, string? answerId);

    /// <summary>Sets whether side conversation <paramref name="id"/> is minimized, and when it was discarded (null: it wasn't).</summary>
    Task SetSideConversationStateAsync(string id, bool minimized, string? discardedAt);

    /// <summary>
    /// Makes side conversation <paramref name="id"/> a session of its own, listed like any other, in workspace
    /// <paramref name="workspaceId"/>.
    /// </summary>
    Task KeepSideConversationAsync(string id, string workspaceId);
    Task<IReadOnlyList<Session>> ListAsync(int limit = 100, int offset = 0, IReadOnlyList<string>? statuses = null, string? projectId = null);
    Task<IReadOnlyList<Session>> ListAsync(int limit, int offset, IReadOnlyList<string>? statuses, string? projectId, IReadOnlyList<string>? retentionStatuses);
    Task<IReadOnlyList<Session>> ListAsync(int limit, int offset, IReadOnlyList<string>? statuses, string? projectId, IReadOnlyList<string>? retentionStatuses, IReadOnlyList<string>? tags);
    /// <summary>
    /// The current user's top-level sessions started at or after <paramref name="sinceUtc"/> (ISO 8601), newest first, at
    /// most <paramref name="limit"/>; archived and hidden ones included. What a night of dreaming has to read.
    /// </summary>
    Task<IReadOnlyList<Session>> ListCreatedSinceAsync(string sinceUtc, int limit);
    Task DeleteByProjectIdAsync(string projectId);
    Task<int> CountAsync(IReadOnlyList<string>? statuses = null);
    Task<int> CountAsync(IReadOnlyList<string>? statuses, IReadOnlyList<string>? retentionStatuses);
    Task<(int Active, int Idle)> GetStatusCountsAsync();
    Task<IReadOnlyList<Session>> ListActiveAsync();
    Task<IReadOnlyList<Session>> ListActiveAsync(IReadOnlyList<string>? retentionStatuses);
    Task UpdateStatusAsync(string id, string status, string? stoppedAt = null);
    Task UpdateStatusAsync(IDbConnection connection, IDbTransaction? transaction, string id, string status, string? stoppedAt);
    Task ArchiveAsync(string id, string archivedAt);
    Task ArchiveAsync(IDbConnection connection, IDbTransaction? transaction, string id, string archivedAt);
    Task UnarchiveAsync(string id);
    Task UnarchiveAsync(IDbConnection connection, IDbTransaction? transaction, string id);
    Task<IReadOnlyList<Session>> GetForInstanceAsync(string instanceId);
    Task<Session?> GetAnyForInstanceAsync(string instanceId);
    Task<IReadOnlyList<Session>> GetNonTerminalForInstanceAsync(string instanceId);
    Task UpdateTitleAsync(string id, string title);
    Task UpdateForResumeAsync(string id, string instanceId);
    Task UpdateResumeTokenAsync(string id, string resumeToken);
    Task<IReadOnlyList<Session>> GetActiveChildrenAsync(string parentDbId);
    Task<IReadOnlySet<string>> GetIdsWithActiveChildrenAsync();
    /// <summary>Maps active child sessions to their parents, leaving out children whose delegations have all finished.</summary>
    Task<IReadOnlyDictionary<string, string>> GetActiveChildToParentMappingAsync();
    Task<IReadOnlyList<Session>> GetForWorkspaceAsync(string workspaceId);
    Task<IReadOnlyList<Session>> GetForWorkspaceAsync(string workspaceId, IReadOnlyList<string>? retentionStatuses);
    Task<bool> DeleteAsync(string id);
    Task<bool> DeleteAsync(IDbConnection connection, IDbTransaction? transaction, string id);
    Task<(int TotalTokens, double TotalCost)?> IncrementTokensAsync(string id, int tokens, double cost);
    Task<(int TotalTokens, double TotalCost)> GetFleetTokenTotalsAsync();
    Task<int> MarkAllNonTerminalStoppedAsync(string stoppedAt);
    Task UpdateProjectAsync(string id, string? projectId);

    /// <summary>A workflow run's step sessions, newest first.</summary>
    Task<IReadOnlyList<Session>> GetForWorkflowRunAsync(string workflowRunId);

    /// <summary>Moves the session out of the session it came from (a time), or back under it (null).</summary>
    Task UpdateLineageDetachedAsync(string id, string? detachedAt);

    /// <summary>Pins the session at <paramref name="pinOrder"/> in the Pinned group, or unpins it (null).</summary>
    Task UpdatePinOrderAsync(string id, double? pinOrder);

    /// <summary>The user's pinned sessions that aren't archived, in the order they're pinned.</summary>
    Task<IReadOnlyList<(string Id, double PinOrder)>> ListPinnedAsync();

    /// <summary>
    /// The user's listed sessions (not a subagent's, not a side conversation) whose retention status is one of
    /// <paramref name="retentionStatuses"/> (all of them when null), as the session tree needs them: a light read.
    /// </summary>
    Task<IReadOnlyList<SessionTreeNode>> ListTreeNodesAsync(IReadOnlyList<string>? retentionStatuses);

    /// <summary>The user's sessions with these ids, in no particular order; ids that aren't theirs are left out.</summary>
    Task<IReadOnlyList<Session>> GetByIdsAsync(IReadOnlyCollection<string> ids);

    /// <summary>Records that something happened in the session at <paramref name="at"/> (ISO 8601 UTC): the tree orders by it.</summary>
    Task UpdateLastActivityAsync(string id, string at);
    /// <summary>
    /// Persist the most-recent model selection used on this session, so a SPA refresh
    /// (which loses local state) can fall back to it on the next prompt.
    /// </summary>
    Task UpdateSelectedModelAsync(string id, string providerId, string modelId);
    /// <summary>
    /// Record the agent a session was prompted with by name, so prompts that name none go to it too.
    /// </summary>
    Task UpdateSelectedAgentAsync(string id, string agent);
    /// <summary>Record the effort a session was last prompted with, so prompts that name none keep it.</summary>
    Task UpdateSelectedEffortAsync(string id, string effort);
    /// <summary>
    /// Update the tags for a session.
    /// </summary>
    Task UpdateTagsAsync(string id, List<string> tags);
}
