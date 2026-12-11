using WeaveFleet.Domain.Entities;

namespace WeaveFleet.Application.Sessions.Tree;

/// <summary>What a session is doing now, as the tree's counts see it.</summary>
public enum SessionLiveState
{
    None,

    /// <summary>In a turn (busy, or waiting out a retry).</summary>
    Working,

    /// <summary>Stopped on a question only the user can answer.</summary>
    Waiting,
}

/// <summary>A session's counts over everything below it in the tree.</summary>
/// <param name="ChildCount">Its direct children.</param>
/// <param name="DescendantCount">Everything below it, at any depth.</param>
/// <param name="LiveCount">Sessions below it that are working.</param>
/// <param name="WaitingCount">Sessions below it that wait on the user.</param>
/// <param name="TreeActivityAt">The latest last activity of the session and everything below it.</param>
public sealed record SessionTreeRollup(int ChildCount, int DescendantCount, int LiveCount, int WaitingCount, DateTimeOffset TreeActivityAt);

/// <summary>A project's counts in the tree.</summary>
/// <param name="RootCount">Sessions at the project's top level.</param>
/// <param name="LiveCount">Sessions in the project, at any depth, that are working.</param>
/// <param name="WaitingCount">Sessions in the project, at any depth, that wait on the user.</param>
/// <param name="LastActivityAt">The latest last activity of any of its sessions; null when it has none.</param>
public sealed record SessionTreeProjectRollup(int SessionCount, int RootCount, int LiveCount, int WaitingCount, DateTimeOffset? LastActivityAt);

/// <summary>A page of a project's top-level sessions.</summary>
/// <param name="RootIds">The page's roots, pinned ones first (first page only), then newest activity first.</param>
/// <param name="ExtraIds">
/// Sessions below those roots that are working or wait on the user, and every session between each of them and its
/// root, parents before children: what the sidebar opens by itself without asking again.
/// </param>
/// <param name="NextBefore">The cursor for the next page, or null when this is the last.</param>
public sealed record SessionTreeRootsPage(IReadOnlyList<string> RootIds, IReadOnlyList<string> ExtraIds, string? NextBefore);

/// <summary>
/// The listed sessions as a forest: each session under the session it came from (a fork under the session it was forked
/// from, a session an agent started under the session that started it), one tree per project, with counts rolled up.
/// Subagents' sessions and side conversations aren't in it. Built in memory from a light read, in time linear in the
/// number of sessions. The same rules as <c>lineageOf</c> and <c>nestLineage</c> in <c>client/src/lib/session-lineage.ts</c>.
/// </summary>
public sealed class SessionTree
{
    /// <summary>The project key for sessions without a project.</summary>
    public const string ScratchKey = "__scratch__";

    private static readonly IReadOnlyList<string> None = [];

    private readonly Dictionary<string, SessionTreeNode> _nodes;
    private readonly Dictionary<string, SessionLiveState> _states;
    private readonly Dictionary<string, string> _parentOf = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _childrenOf = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SessionTreeRollup> _rollups = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _activity = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _rootsOf = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SessionTreeProjectRollup> _projects = new(StringComparer.Ordinal);

    private SessionTree(IReadOnlyList<SessionTreeNode> nodes, Func<SessionTreeNode, SessionLiveState> stateOf)
    {
        _nodes = new Dictionary<string, SessionTreeNode>(nodes.Count, StringComparer.Ordinal);
        foreach (var node in nodes)
            _nodes[node.Id] = node;
        _states = new Dictionary<string, SessionLiveState>(_nodes.Count, StringComparer.Ordinal);
        foreach (var node in _nodes.Values)
        {
            _states[node.Id] = stateOf(node);
            _activity[node.Id] = ActivityOf(node);
        }

        LinkParents();
        RollUp();
        SummarizeProjects();
    }

    /// <summary>Builds the tree over <paramref name="nodes"/>; <paramref name="stateOf"/> says what each is doing now.</summary>
    public static SessionTree Build(IReadOnlyList<SessionTreeNode> nodes, Func<SessionTreeNode, SessionLiveState> stateOf)
        => new(nodes, stateOf);

    /// <summary>
    /// The session a session came from, the tree's way: a fork's origin first when it was made by forking, else the
    /// session whose agent started it; null for one the user started or moved out of the session it came from.
    /// </summary>
    public static string? LineageParentOf(SessionTreeNode node)
    {
        if (node.LineageDetachedAt is not null)
            return null;
        return node.SpawnKind == "fork"
            ? node.ForkedFromSessionId ?? node.SpawnedBySessionId
            : node.SpawnedBySessionId ?? node.ForkedFromSessionId;
    }

    /// <summary>The project key of a session: its project id, or <see cref="ScratchKey"/>.</summary>
    public static string ProjectKeyOf(SessionTreeNode node) => node.ProjectId ?? ScratchKey;

    public bool Contains(string id) => _nodes.ContainsKey(id);

    public SessionTreeNode? Get(string id) => _nodes.GetValueOrDefault(id);

    /// <summary>The session's parent in the tree, or null when it's at its project's top level.</summary>
    public string? ParentOf(string id) => _parentOf.GetValueOrDefault(id);

    public SessionTreeRollup RollupOf(string id) => _rollups[id];

    public SessionLiveState StateOf(string id) => _states.GetValueOrDefault(id);

    /// <summary>Each project's counts by project key (<see cref="ScratchKey"/> for sessions without one).</summary>
    public IReadOnlyDictionary<string, SessionTreeProjectRollup> Projects => _projects;

    /// <summary>The session's children, newest activity (over each child's own tree) first.</summary>
    public IReadOnlyList<string> ChildrenOf(string id)
    {
        if (!_childrenOf.TryGetValue(id, out var children))
            return None;
        var ordered = children.ToList();
        ordered.Sort(ByActivityDesc);
        return ordered;
    }

    /// <summary>
    /// A page of the project's roots: on the first page (<paramref name="before"/> null) every pinned root by its pin
    /// order, then up to <paramref name="limit"/> unpinned ones, newest activity first; later pages carry on after the
    /// cursor. Returns null when <paramref name="before"/> isn't a cursor this tree made.
    /// </summary>
    public SessionTreeRootsPage? RootsPage(string projectKey, int limit, string? before)
    {
        (DateTimeOffset At, string Id)? cursor = null;
        if (before is not null)
        {
            if (!TryParseCursor(before, out var parsed))
                return null;
            cursor = parsed;
        }

        var roots = _rootsOf.GetValueOrDefault(projectKey) ?? [];
        var pinned = new List<string>();
        var unpinned = new List<string>();
        foreach (var id in roots)
        {
            if (_nodes[id].PinOrder is not null)
                pinned.Add(id);
            else
                unpinned.Add(id);
        }

        var page = new List<string>();
        if (cursor is null)
        {
            pinned.Sort((a, b) =>
            {
                var order = _nodes[a].PinOrder!.Value.CompareTo(_nodes[b].PinOrder!.Value);
                return order != 0 ? order : string.CompareOrdinal(a, b);
            });
            page.AddRange(pinned);
        }

        unpinned.Sort(ByActivityDesc);
        var start = 0;
        if (cursor is { } after)
        {
            while (start < unpinned.Count && !IsAfter(unpinned[start], after.At, after.Id))
                start++;
        }

        var taken = 0;
        var index = start;
        for (; index < unpinned.Count && taken < limit; index++, taken++)
            page.Add(unpinned[index]);

        string? next = null;
        if (index < unpinned.Count && taken > 0)
            next = CursorOf(unpinned[index - 1]);

        return new SessionTreeRootsPage(page, LiveBelow(page), next);
    }

    /// <summary>
    /// Sessions whose title contains <paramref name="query"/> (ignoring case), across projects, newest activity first.
    /// </summary>
    public IReadOnlyList<string> Search(string query, int limit)
    {
        var matches = _nodes.Values
            .Where(node => node.Title.Contains(query, StringComparison.OrdinalIgnoreCase))
            .Select(node => node.Id)
            .ToList();
        matches.Sort((a, b) =>
        {
            var order = _activity[b].CompareTo(_activity[a]);
            return order != 0 ? order : string.CompareOrdinal(b, a);
        });
        return matches.Count > limit ? matches.GetRange(0, limit) : matches;
    }

    /// <summary>The cursor that pages on after <paramref name="id"/>: its tree activity and its id.</summary>
    public string CursorOf(string id) => SessionActivityTime.Format(_rollups[id].TreeActivityAt) + "|" + id;

    public static bool TryParseCursor(string value, out (DateTimeOffset At, string Id) cursor)
    {
        var bar = value.IndexOf('|', StringComparison.Ordinal);
        if (bar > 0 && bar < value.Length - 1 && SessionActivityTime.TryParse(value[..bar], out var at))
        {
            cursor = (at, value[(bar + 1)..]);
            return true;
        }

        cursor = default;
        return false;
    }

    private bool IsAfter(string id, DateTimeOffset at, string afterId)
    {
        var mine = _rollups[id].TreeActivityAt;
        return mine < at || (mine == at && string.CompareOrdinal(id, afterId) < 0);
    }

    private int ByActivityDesc(string a, string b)
    {
        var order = _rollups[b].TreeActivityAt.CompareTo(_rollups[a].TreeActivityAt);
        return order != 0 ? order : string.CompareOrdinal(b, a);
    }

    /// <summary>
    /// The sessions under <paramref name="roots"/> that are working or waiting, and every session between each one and
    /// its root, in depth-first order so a parent comes before its children.
    /// </summary>
    private List<string> LiveBelow(IReadOnlyList<string> roots)
    {
        var found = new List<string>();
        var stack = new Stack<string>();
        foreach (var root in roots)
        {
            PushLiveChildren(root, stack);
            while (stack.Count > 0)
            {
                var id = stack.Pop();
                found.Add(id);
                PushLiveChildren(id, stack);
            }
        }
        return found;
    }

    /// <summary>The children of <paramref name="id"/> that are live themselves or have something live below them.</summary>
    private void PushLiveChildren(string id, Stack<string> stack)
    {
        if (!_childrenOf.TryGetValue(id, out var children))
            return;
        var live = children
            .Where(child => _states[child] != SessionLiveState.None
                || _rollups[child].LiveCount + _rollups[child].WaitingCount > 0)
            .ToList();
        // Popped newest first.
        live.Sort((a, b) => ByActivityDesc(b, a));
        foreach (var child in live)
            stack.Push(child);
    }

    private static DateTimeOffset ActivityOf(SessionTreeNode node)
    {
        var created = SessionActivityTime.TryParse(node.CreatedAt, out var c) ? c : DateTimeOffset.MinValue;
        return SessionActivityTime.TryParse(node.LastActivityAt, out var last) && last > created ? last : created;
    }

    /// <summary>
    /// Links each session to its lineage parent when the parent is listed and in the same project. Each session has at
    /// most one parent, so a loop is a cycle in a functional graph: every session on one stays at the top level, which
    /// leaves the rest a forest.
    /// </summary>
    private void LinkParents()
    {
        var candidate = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var node in _nodes.Values)
        {
            if (LineageParentOf(node) is { } parentId
                && parentId != node.Id
                && _nodes.TryGetValue(parentId, out var parent)
                && string.Equals(parent.ProjectId, node.ProjectId, StringComparison.Ordinal))
            {
                candidate[node.Id] = parentId;
            }
        }

        // 0 unseen, 1 on the current walk, 2 done.
        var mark = new Dictionary<string, byte>(_nodes.Count, StringComparer.Ordinal);
        var inLoop = new HashSet<string>(StringComparer.Ordinal);
        var walk = new List<string>();
        foreach (var start in _nodes.Keys)
        {
            if (mark.GetValueOrDefault(start) != 0)
                continue;
            walk.Clear();
            var id = start;
            while (true)
            {
                var state = mark.GetValueOrDefault(id);
                if (state == 1)
                {
                    // Back to a session on this walk: everything from it on is a loop.
                    for (var i = walk.IndexOf(id); i < walk.Count; i++)
                        inLoop.Add(walk[i]);
                    break;
                }
                if (state == 2)
                    break;
                mark[id] = 1;
                walk.Add(id);
                if (!candidate.TryGetValue(id, out var next))
                    break;
                id = next;
            }
            foreach (var each in walk)
                mark[each] = 2;
        }

        foreach (var (childId, parentId) in candidate)
        {
            if (inLoop.Contains(childId))
                continue;
            _parentOf[childId] = parentId;
            if (!_childrenOf.TryGetValue(parentId, out var children))
                _childrenOf[parentId] = children = [];
            children.Add(childId);
        }

        foreach (var node in _nodes.Values)
        {
            if (_parentOf.ContainsKey(node.Id))
                continue;
            var key = ProjectKeyOf(node);
            if (!_rootsOf.TryGetValue(key, out var roots))
                _rootsOf[key] = roots = [];
            roots.Add(node.Id);
        }
    }

    /// <summary>Counts each session's tree, children before parents (the reverse of a breadth-first walk from the roots).</summary>
    private void RollUp()
    {
        var order = new List<string>(_nodes.Count);
        foreach (var roots in _rootsOf.Values)
            order.AddRange(roots);
        for (var i = 0; i < order.Count; i++)
        {
            if (_childrenOf.TryGetValue(order[i], out var children))
                order.AddRange(children);
        }

        var descendants = new Dictionary<string, int>(_nodes.Count, StringComparer.Ordinal);
        var live = new Dictionary<string, int>(_nodes.Count, StringComparer.Ordinal);
        var waiting = new Dictionary<string, int>(_nodes.Count, StringComparer.Ordinal);
        var activity = new Dictionary<string, DateTimeOffset>(_activity, StringComparer.Ordinal);
        for (var i = order.Count - 1; i >= 0; i--)
        {
            var id = order[i];
            var mine = descendants.GetValueOrDefault(id);
            var myLive = live.GetValueOrDefault(id);
            var myWaiting = waiting.GetValueOrDefault(id);
            _rollups[id] = new SessionTreeRollup(
                _childrenOf.TryGetValue(id, out var children) ? children.Count : 0,
                mine, myLive, myWaiting, activity[id]);

            if (_parentOf.TryGetValue(id, out var parentId))
            {
                descendants[parentId] = descendants.GetValueOrDefault(parentId) + 1 + mine;
                live[parentId] = live.GetValueOrDefault(parentId) + myLive + (_states[id] == SessionLiveState.Working ? 1 : 0);
                waiting[parentId] = waiting.GetValueOrDefault(parentId) + myWaiting + (_states[id] == SessionLiveState.Waiting ? 1 : 0);
                if (activity[id] > activity[parentId])
                    activity[parentId] = activity[id];
            }
        }
    }

    private void SummarizeProjects()
    {
        var sessions = new Dictionary<string, (int Count, int Live, int Waiting, DateTimeOffset? Last)>(StringComparer.Ordinal);
        foreach (var node in _nodes.Values)
        {
            var key = ProjectKeyOf(node);
            var (count, live, waiting, last) = sessions.GetValueOrDefault(key);
            var state = _states[node.Id];
            var at = _activity[node.Id];
            sessions[key] = (
                count + 1,
                live + (state == SessionLiveState.Working ? 1 : 0),
                waiting + (state == SessionLiveState.Waiting ? 1 : 0),
                last is null || at > last ? at : last);
        }

        foreach (var (key, (count, live, waiting, last)) in sessions)
            _projects[key] = new SessionTreeProjectRollup(count, _rootsOf.GetValueOrDefault(key)?.Count ?? 0, live, waiting, last);
    }
}
