using Shouldly;
using WeaveFleet.Application.Sessions.Tree;
using WeaveFleet.Domain.Entities;

namespace WeaveFleet.Application.Tests.Sessions;

/// <summary>
/// The sidebar's session tree: each listed session under the session it came from, in the same project, with counts
/// rolled up. Sessions are named by when they last did something: minute <c>n</c> of 2026-12-01 10:00.
/// </summary>
public sealed class SessionTreeTests
{
    private static readonly DateTimeOffset Base = new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    private static SessionTreeNode Node(
        string id,
        int minute,
        string? project = "p1",
        string? startedBy = null,
        string? forkedFrom = null,
        string? spawnKind = null,
        string? detachedAt = null,
        double? pin = null,
        string? title = null,
        int? lastMinute = null,
        string status = "idle")
        => new(
            id,
            project,
            title ?? id.ToUpperInvariant(),
            forkedFrom,
            startedBy,
            spawnKind ?? (forkedFrom is not null && startedBy is null ? "fork" : startedBy is not null ? "api" : null),
            detachedAt,
            pin,
            Base.AddMinutes(minute).ToString("O"),
            lastMinute is { } last ? SessionActivityTime.Format(Base.AddMinutes(last)) : null,
            status);

    private static SessionTree Build(IReadOnlyList<SessionTreeNode> nodes, Dictionary<string, SessionLiveState>? states = null)
        => SessionTree.Build(nodes, node => states?.GetValueOrDefault(node.Id) ?? SessionLiveState.None);

    private static IReadOnlyList<string> Roots(SessionTree tree, string project = "p1", int limit = 50)
        => tree.RootsPage(project, limit, before: null)!.RootIds;

    [Fact]
    public void A_session_started_by_another_or_forked_from_it_sits_under_it()
    {
        var tree = Build([Node("a", 0), Node("b", 1, startedBy: "a"), Node("c", 2, forkedFrom: "b")]);

        Roots(tree).ShouldBe(["a"]);
        tree.ParentOf("b").ShouldBe("a");
        tree.ParentOf("c").ShouldBe("b");
        tree.ChildrenOf("a").ShouldBe(["b"]);
        tree.RollupOf("a").ChildCount.ShouldBe(1);
        tree.RollupOf("a").DescendantCount.ShouldBe(2);
        tree.RollupOf("c").DescendantCount.ShouldBe(0);
    }

    [Fact]
    public void A_fork_made_by_an_agent_follows_its_spawn_kind()
    {
        var forked = Node("x", 3, startedBy: "a", forkedFrom: "b", spawnKind: "fork");
        var started = Node("y", 4, startedBy: "a", forkedFrom: "b", spawnKind: "api");

        SessionTree.LineageParentOf(forked).ShouldBe("b");
        SessionTree.LineageParentOf(started).ShouldBe("a");

        var tree = Build([Node("a", 0), Node("b", 1), forked, started]);
        tree.ParentOf("x").ShouldBe("b");
        tree.ParentOf("y").ShouldBe("a");
    }

    [Fact]
    public void A_session_moved_out_of_its_parent_stands_on_its_own()
    {
        var tree = Build([Node("a", 0), Node("b", 1, startedBy: "a", detachedAt: "2026-12-01T11:00:00Z")]);

        Roots(tree).ShouldBe(["b", "a"]);
        tree.ParentOf("b").ShouldBeNull();
        tree.RollupOf("a").ChildCount.ShouldBe(0);
    }

    [Fact]
    public void A_session_whose_parent_is_missing_archived_or_in_another_project_is_a_root()
    {
        // "gone" isn't in the read at all (deleted, archived and not asked for, or a subagent's hidden session).
        var tree = Build([
            Node("a", 0, project: "p2"),
            Node("b", 1, startedBy: "a"),
            Node("c", 2, startedBy: "gone"),
        ]);

        Roots(tree).ShouldBe(["c", "b"]);
        Roots(tree, "p2").ShouldBe(["a"]);
        tree.ParentOf("b").ShouldBeNull();
        tree.RollupOf("a").ChildCount.ShouldBe(0);
    }

    [Fact]
    public void Sessions_without_a_project_are_in_scratch()
    {
        var tree = Build([Node("a", 0, project: null), Node("b", 1, project: null, startedBy: "a")]);

        Roots(tree, SessionTree.ScratchKey).ShouldBe(["a"]);
        tree.ParentOf("b").ShouldBe("a");
        tree.Projects[SessionTree.ScratchKey].RootCount.ShouldBe(1);
    }

    [Fact]
    public void Every_session_in_a_loop_of_parents_is_a_root_and_what_hangs_off_the_loop_stays_under_it()
    {
        var tree = Build([
            Node("a", 0, startedBy: "c"),
            Node("b", 1, startedBy: "a"),
            Node("c", 2, startedBy: "b"),
            Node("d", 3, startedBy: "a"),
            Node("self", 4, startedBy: "self"),
        ]);

        Roots(tree).OrderBy(id => id, StringComparer.Ordinal).ShouldBe(["a", "b", "c", "self"]);
        tree.ParentOf("d").ShouldBe("a");
        tree.RollupOf("a").DescendantCount.ShouldBe(1);
        tree.Projects["p1"].RootCount.ShouldBe(4);
    }

    [Fact]
    public void Counts_roll_up_working_and_waiting_sessions_below_each_one_but_not_the_session_itself()
    {
        var tree = Build(
            [
                Node("a", 0),
                Node("b", 1, startedBy: "a"),
                Node("c", 2, startedBy: "b"),
                Node("d", 3, startedBy: "b"),
                Node("e", 4, startedBy: "a"),
            ],
            new()
            {
                ["a"] = SessionLiveState.Working,
                ["c"] = SessionLiveState.Working,
                ["d"] = SessionLiveState.Waiting,
                ["e"] = SessionLiveState.Working,
            });

        tree.RollupOf("a").ShouldSatisfyAllConditions(
            r => r.ChildCount.ShouldBe(2),
            r => r.DescendantCount.ShouldBe(4),
            r => r.LiveCount.ShouldBe(2),
            r => r.WaitingCount.ShouldBe(1));
        tree.RollupOf("b").LiveCount.ShouldBe(1);
        tree.RollupOf("b").WaitingCount.ShouldBe(1);

        var project = tree.Projects["p1"];
        project.SessionCount.ShouldBe(5);
        project.RootCount.ShouldBe(1);
        project.LiveCount.ShouldBe(3);
        project.WaitingCount.ShouldBe(1);
    }

    [Fact]
    public void A_tree_is_as_recent_as_its_most_recent_session_and_last_activity_beats_created()
    {
        var tree = Build([
            Node("old", 0),
            Node("child", 1, startedBy: "old", lastMinute: 50),
            Node("mid", 10),
            Node("busy", 5, lastMinute: 30),
        ]);

        tree.RollupOf("old").TreeActivityAt.ShouldBe(Base.AddMinutes(50));
        tree.RollupOf("busy").TreeActivityAt.ShouldBe(Base.AddMinutes(30));
        Roots(tree).ShouldBe(["old", "busy", "mid"]);
        tree.Projects["p1"].LastActivityAt.ShouldBe(Base.AddMinutes(50));
    }

    [Fact]
    public void Children_come_newest_activity_first()
    {
        var tree = Build([
            Node("a", 0),
            Node("b", 1, startedBy: "a"),
            Node("c", 2, startedBy: "a"),
            Node("d", 3, startedBy: "a", lastMinute: 0),
            Node("e", 0, startedBy: "b", lastMinute: 9),
        ]);

        tree.ChildrenOf("a").ShouldBe(["b", "d", "c"]);
        tree.ChildrenOf("e").ShouldBeEmpty();
        tree.ChildrenOf("nope").ShouldBeEmpty();
    }

    [Fact]
    public void Pinned_roots_come_first_in_pin_order_on_the_first_page_only()
    {
        var tree = Build([
            Node("a", 0, pin: 2),
            Node("b", 1),
            Node("c", 2, pin: 1),
            Node("d", 3),
            Node("e", 4),
        ]);

        var first = tree.RootsPage("p1", 2, before: null)!;
        first.RootIds.ShouldBe(["c", "a", "e", "d"]);
        first.NextBefore.ShouldNotBeNull();

        var second = tree.RootsPage("p1", 2, first.NextBefore)!;
        second.RootIds.ShouldBe(["b"]);
        second.NextBefore.ShouldBeNull();
    }

    [Fact]
    public void Paging_with_the_cursor_visits_every_root_once_even_with_ties()
    {
        var nodes = Enumerable.Range(0, 23)
            .Select(i => Node($"s{i:00}", i % 4))
            .ToList();
        var tree = Build(nodes);

        var seen = new List<string>();
        string? before = null;
        var pages = 0;
        do
        {
            var page = tree.RootsPage("p1", 5, before)!;
            seen.AddRange(page.RootIds);
            before = page.NextBefore;
            pages++;
        }
        while (before is not null);

        pages.ShouldBe(5);
        seen.Count.ShouldBe(23);
        seen.Distinct().Count().ShouldBe(23);
        seen.ShouldBe(nodes
            .OrderByDescending(n => n.CreatedAt, StringComparer.Ordinal)
            .ThenByDescending(n => n.Id, StringComparer.Ordinal)
            .Select(n => n.Id));
    }

    [Fact]
    public void A_cursor_that_isnt_one_is_refused()
    {
        var tree = Build([Node("a", 0)]);

        tree.RootsPage("p1", 5, "nonsense").ShouldBeNull();
        tree.RootsPage("p1", 5, "|a").ShouldBeNull();
    }

    [Fact]
    public void A_page_of_roots_brings_the_live_sessions_below_them_and_everything_between()
    {
        var tree = Build(
            [
                Node("a", 0),
                Node("b", 1, startedBy: "a"),
                Node("c", 2, startedBy: "b"),
                Node("quiet", 3, startedBy: "a"),
                Node("d", 4, startedBy: "c"),
                Node("ask", 5, startedBy: "a"),
                Node("other", 6),
                Node("o1", 7, startedBy: "other"),
            ],
            new()
            {
                ["d"] = SessionLiveState.Working,
                ["ask"] = SessionLiveState.Waiting,
            });

        var page = tree.RootsPage("p1", 50, before: null)!;

        // a's tree last moved at minute 5 (ask), other's at 7 (o1).
        page.RootIds.ShouldBe(["other", "a"]);
        // Parents before children: b and c lead to d. quiet, d's children and o1 aren't live.
        page.ExtraIds.ShouldBe(["ask", "b", "c", "d"]);
    }

    [Fact]
    public void Search_finds_titles_ignoring_case_across_projects_newest_first()
    {
        var tree = Build([
            Node("a", 0, title: "Fix the login bug"),
            Node("b", 5, project: "p2", title: "LOGIN page"),
            Node("c", 9, title: "Something else"),
            Node("d", 1, startedBy: "a", title: "login follow-up", lastMinute: 20),
        ]);

        tree.Search("login", 50).ShouldBe(["d", "b", "a"]);
        tree.Search("login", 2).ShouldBe(["d", "b"]);
    }

    [Fact]
    public void The_cursor_round_trips_an_activity_written_to_the_millisecond()
    {
        SessionActivityTime.TryParse("2026-12-11T14:38:29.7858500Z", out var a).ShouldBeTrue();
        SessionActivityTime.Format(a).ShouldBe("2026-12-11T14:38:29.785Z");
        SessionActivityTime.TryParse("2026-12-11T16:38:29.785+02:00", out var b).ShouldBeTrue();
        b.ShouldBe(a);
        SessionTree.TryParseCursor("2026-12-11T14:38:29.785Z|ses-1", out var cursor).ShouldBeTrue();
        cursor.At.ShouldBe(a);
        cursor.Id.ShouldBe("ses-1");
    }
}
