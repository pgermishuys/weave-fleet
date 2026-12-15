using WeaveFleet.Domain.Common;
using WeaveFleet.Domain.Entities;
using WeaveFleet.Domain.Harnesses;
using WeaveFleet.Domain.Repositories;

namespace WeaveFleet.Application.Sessions.Tree;

/// <summary>A session the tree hands out: the session, its counts and its parent in the tree (null at the top level).</summary>
public sealed record SessionTreeEntry(Session Session, SessionTreeRollup Rollup, string? TreeParentId);

/// <summary>Sessions from the tree, in the order to show them, and the cursor for the next page of roots.</summary>
public sealed record SessionTreeSlice(IReadOnlyList<SessionTreeEntry> Entries, string? NextBefore);

/// <summary>
/// The sidebar's reads of the session tree (<see cref="SessionTree"/>): a project's top level a page at a time, a
/// session's children, single rows, a title search, and each project's counts. Each read builds the tree afresh from
/// <see cref="ISessionRepository.ListTreeNodesAsync"/> and the live activity in <see cref="SessionActivityTracker"/>.
/// </summary>
public sealed class SessionTreeService(ISessionRepository sessions, SessionActivityTracker activityTracker, IDelegationRepository delegations)
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 200;

    /// <summary>The most rows one <c>ids</c> read returns.</summary>
    public const int MaxIds = 100;

    /// <summary>The retention filter a <c>retentionStatus</c> query asks for, as the session list reads it.</summary>
    public static IReadOnlyList<string>? RetentionFilter(string? retentionStatus) => retentionStatus switch
    {
        null or "" => ["active"],
        "all" => null,
        _ => [retentionStatus],
    };

    public async Task<SessionTree> LoadAsync(string? retentionStatus = null)
    {
        var nodes = await sessions.ListTreeNodesAsync(RetentionFilter(retentionStatus)).ConfigureAwait(false);
        // Work an agent left running (background agents, shells, monitors) keeps a session live between turns.
        var ids = nodes.Select(node => node.Id).ToHashSet(StringComparer.Ordinal);
        var withRunningWork = (await delegations.CountRunningAsync(ids).ConfigureAwait(false)).Keys.ToHashSet(StringComparer.Ordinal);
        return SessionTree.Build(nodes, node => StateOf(node, withRunningWork));
    }

    /// <summary>A page of the project's top level, with what's live below it (see <see cref="SessionTree.RootsPage"/>).</summary>
    public async Task<Result<SessionTreeSlice>> RootsAsync(string projectKey, int? limit, string? before, string? retentionStatus)
    {
        var tree = await LoadAsync(retentionStatus).ConfigureAwait(false);
        var page = tree.RootsPage(projectKey, Clamp(limit), before);
        if (page is null)
            return FleetError.ValidationError("Before", "That isn't a cursor from an earlier page; start from the first page.");
        var entries = await EntriesAsync(tree, [.. page.RootIds, .. page.ExtraIds]).ConfigureAwait(false);
        return new SessionTreeSlice(entries, page.NextBefore);
    }

    /// <summary>Every child of the session, newest activity first; none when it isn't in the tree.</summary>
    public async Task<SessionTreeSlice> ChildrenAsync(string parentId, string? retentionStatus)
    {
        var tree = await LoadAsync(retentionStatus).ConfigureAwait(false);
        return new SessionTreeSlice(await EntriesAsync(tree, tree.ChildrenOf(parentId)).ConfigureAwait(false), null);
    }

    /// <summary>The sessions with these ids that are in the tree, in the order asked, at most <see cref="MaxIds"/>.</summary>
    public async Task<SessionTreeSlice> ByIdsAsync(IReadOnlyList<string> ids, string? retentionStatus)
    {
        var tree = await LoadAsync(retentionStatus).ConfigureAwait(false);
        var wanted = ids.Distinct(StringComparer.Ordinal).Where(tree.Contains).Take(MaxIds).ToList();
        return new SessionTreeSlice(await EntriesAsync(tree, wanted).ConfigureAwait(false), null);
    }

    /// <summary>Sessions whose title contains <paramref name="query"/>, across projects, newest activity first.</summary>
    public async Task<SessionTreeSlice> SearchAsync(string query, int? limit, string? retentionStatus)
    {
        var tree = await LoadAsync(retentionStatus).ConfigureAwait(false);
        var trimmed = query.Trim();
        if (trimmed.Length == 0)
            return new SessionTreeSlice([], null);
        return new SessionTreeSlice(await EntriesAsync(tree, tree.Search(trimmed, Clamp(limit))).ConfigureAwait(false), null);
    }

    /// <summary>Each project's counts over its sessions that aren't archived, by project key.</summary>
    public async Task<IReadOnlyDictionary<string, SessionTreeProjectRollup>> ProjectRollupsAsync()
        => (await LoadAsync().ConfigureAwait(false)).Projects;

    private async Task<IReadOnlyList<SessionTreeEntry>> EntriesAsync(SessionTree tree, IReadOnlyList<string> ids)
    {
        if (ids.Count == 0)
            return [];
        var byId = (await sessions.GetByIdsAsync(ids).ConfigureAwait(false))
            .ToDictionary(session => session.Id, StringComparer.Ordinal);
        var entries = new List<SessionTreeEntry>(ids.Count);
        foreach (var id in ids)
        {
            if (byId.TryGetValue(id, out var session))
                entries.Add(new SessionTreeEntry(session, tree.RollupOf(id), tree.ParentOf(id)));
        }
        return entries;
    }

    private static int Clamp(int? limit) => Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit);

    /// <summary>
    /// Working and waiting as the session list reads them; a session that has stopped is neither. A session in a turn
    /// or with work still running is working.
    /// </summary>
    private SessionLiveState StateOf(SessionTreeNode node, HashSet<string> withRunningWork)
    {
        if (node.Status is "stopped" or "completed" or "error" or "disconnected")
            return SessionLiveState.None;
        var status = activityTracker.GetEffectiveActivityStatus(node.Id);
        if (status == ActivityStatuses.WaitingInput)
            return SessionLiveState.Waiting;
        return SessionActivityTracker.IsWorking(status) || withRunningWork.Contains(node.Id) ? SessionLiveState.Working : SessionLiveState.None;
    }
}
