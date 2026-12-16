using Microsoft.Extensions.Logging.Abstractions;
using WeaveFleet.Application.McpViews;
using WeaveFleet.Infrastructure.McpViews;
using ViewIds = WeaveFleet.Application.McpViews.McpViewIds;

namespace WeaveFleet.Infrastructure.Tests.McpViews;

/// <summary>Views a session keeps: small ones on disk, so a reopened session and a restarted Fleet have them; large ones in memory.</summary>
public sealed class McpViewStoreTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("fleet-mcp-views-");

    public void Dispose() => _root.Delete(recursive: true);

    private McpViewStore NewStore() => new(_root.FullName, NullLogger<McpViewStore>.Instance);

    private static McpView View(string session = "ses-1", string call = "call-1", bool kept = true) => new(
        ViewIds.NewId(), session, call, "harbor-metrics", "ui://harbor-metrics/latency",
        new McpViewDomains(["https://api.harbor.example"], [], []), PrefersBorder: true, DateTimeOffset.UnixEpoch, kept);

    [Fact]
    public async Task A_kept_view_outlives_the_store_found_by_call_and_by_id()
    {
        var view = View();
        await NewStore().SaveAsync(view, "<p>chart</p>"u8.ToArray());

        var restarted = NewStore();

        var found = (await restarted.FindAsync("ses-1", "call-1")).ShouldNotBeNull();
        found.ViewId.ShouldBe(view.ViewId);
        found.Domains.Connect.ShouldBe(["https://api.harbor.example"]);
        found.PrefersBorder.ShouldBeTrue();
        (await restarted.GetAsync(view.ViewId))!.Uri.ShouldBe(view.Uri);
        (await restarted.ReadHtmlAsync(view.ViewId)).ShouldBe("<p>chart</p>"u8.ToArray());
        (await restarted.FindAsync("ses-1", "call-2")).ShouldBeNull();
        (await restarted.FindAsync("ses-2", "call-1")).ShouldBeNull();
    }

    [Fact]
    public async Task A_view_too_large_to_keep_lives_in_memory_only()
    {
        var view = View(kept: false);
        var store = NewStore();
        await store.SaveAsync(view, "<p>big</p>"u8.ToArray());

        (await store.GetAsync(view.ViewId)).ShouldBe(view);
        (await store.FindAsync("ses-1", "call-1")).ShouldBe(view);
        Directory.EnumerateFileSystemEntries(_root.FullName, "*", SearchOption.AllDirectories).ShouldBeEmpty();
        (await NewStore().GetAsync(view.ViewId)).ShouldBeNull("a reopened session shows the text instead");
    }

    [Fact]
    public async Task Deleting_a_session_deletes_its_views_only()
    {
        var store = NewStore();
        var mine = View();
        var theirs = View(session: "ses-2");
        await store.SaveAsync(mine, "<p>1</p>"u8.ToArray());
        await store.SaveAsync(theirs, "<p>2</p>"u8.ToArray());

        await store.DeleteSessionAsync("ses-1");

        (await store.GetAsync(mine.ViewId)).ShouldBeNull();
        (await store.GetAsync(theirs.ViewId))!.SessionId.ShouldBe("ses-2");
    }

    [Theory]
    [InlineData("../../etc/passwd")]
    [InlineData("ABCDEF0123456789ABCDEF0123456789")]
    [InlineData("")]
    public async Task An_id_that_isnt_Fleets_never_touches_the_disk(string id)
        => (await NewStore().ReadHtmlAsync(id)).ShouldBeNull();
}
