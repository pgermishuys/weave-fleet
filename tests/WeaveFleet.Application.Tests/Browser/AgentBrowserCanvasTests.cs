using System.Text.Json.Nodes;
using WeaveFleet.Application.Browser;
using WeaveFleet.Application.Canvases;
using WeaveFleet.Application.Tests.Canvases;
using WeaveFleet.Domain.Entities;
using WeaveFleet.Testing.Fakes.Repositories;

namespace WeaveFleet.Application.Tests.Browser;

/// <summary>
/// Characterises <see cref="AgentBrowserCanvas.ShowAsync"/> as it is today (canvas-engine piece S0-B, capability
/// tool-browser-read-act): the agent's own tab on a page shows the user the browser canvas on that app, or a new one.
/// </summary>
public sealed class AgentBrowserCanvasTests : IDisposable
{
    private const string SessionId = "ses-1";

    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("fleet-agent-browser-canvas-");
    private readonly InMemoryCanvasRepository _repository = new();
    private readonly FakeEventBroadcaster _broadcaster = new();
    private readonly CanvasService _canvases;
    private readonly AgentBrowserCanvas _show;

    public AgentBrowserCanvasTests()
    {
        _repository.AddSession(SessionId);
        var runs = new InMemoryAppRunRepository();
        runs.AddSession(SessionId);
        var sessions = new InMemorySessionRepository();
        sessions.Seed(new Session { Id = SessionId, Directory = _folder.FullName });
        var user = new ScopedUser();
        _canvases = new CanvasService(_repository, _broadcaster, user);
        var previews = new BrowserPreviews(_canvases, new AppRunService(new FakeAppRunner(), runs, sessions, user));
        _show = new AgentBrowserCanvas(_canvases, previews);
    }

    public void Dispose() => _folder.Delete(recursive: true);

    private async Task<Canvas> OpenBrowserAsync(string title, string url)
    {
        var opened = await _canvases.OpenAsync(SessionId, CanvasKinds.Browser, title, new JsonObject { ["url"] = url });
        opened.IsSuccess.ShouldBeTrue(opened.Error?.Message);
        return opened.Value.Canvas;
    }

    private IReadOnlyList<string> FocusedIds() =>
        [.. _broadcaster.Broadcasts.Where(b => b.Type == "canvas.focused").Select(b => b.Payload.GetProperty("canvasId").GetString()!)];

    [Fact]
    public async Task A_page_on_this_machine_with_no_canvas_gets_a_new_browser_canvas_titled_Browser()
    {
        var id = await _show.ShowAsync(SessionId, "http://localhost:5173/cart", title: null);

        var canvas = (await _repository.ListBySessionIdAsync(SessionId)).ShouldHaveSingleItem();
        id.ShouldBe(canvas.Id);
        (canvas.Kind, canvas.Title).ShouldBe((CanvasKinds.Browser, "Browser"));
        BrowserState.Parse(canvas.StateJson).Url.ShouldBe("http://localhost:5173/cart");
        BrowserState.Parse(canvas.StateJson).AppId.ShouldBeNull();
    }

    [Fact]
    public async Task The_title_the_agent_gave_names_the_new_canvas()
    {
        await _show.ShowAsync(SessionId, "http://localhost:5173/", "Shop checkout");

        (await _repository.ListBySessionIdAsync(SessionId)).ShouldHaveSingleItem().Title.ShouldBe("Shop checkout");
    }

    [Fact]
    public async Task A_canvas_already_showing_that_app_is_brought_forward_instead_of_opening_another()
    {
        var existing = await OpenBrowserAsync("Shop", "http://localhost:5173/");
        var focusedBefore = FocusedIds().Count;

        var id = await _show.ShowAsync(SessionId, "http://localhost:5173/admin?x=1", "Admin");

        id.ShouldBe(existing.Id);
        (await _repository.ListBySessionIdAsync(SessionId)).ShouldHaveSingleItem();
        FocusedIds().Count.ShouldBe(focusedBefore + 1);
        FocusedIds()[^1].ShouldBe(existing.Id);
        // The user's own tab keeps the page it showed.
        BrowserState.Parse((await _repository.GetByIdAsync(SessionId, existing.Id))!.StateJson).Url.ShouldBe("http://localhost:5173/");
    }

    [Fact]
    public async Task The_app_is_the_same_by_address_and_port_so_another_port_gets_its_own_canvas()
    {
        var shop = await OpenBrowserAsync("Shop", "http://localhost:5173/");

        var id = await _show.ShowAsync(SessionId, "http://localhost:3000/", title: null);

        id.ShouldNotBe(shop.Id);
        (await _repository.ListBySessionIdAsync(SessionId)).Count.ShouldBe(2);
    }

    [Fact]
    public async Task A_canvas_the_user_closed_isnt_matched_so_the_page_gets_a_new_one()
    {
        var shop = await OpenBrowserAsync("Shop", "http://localhost:5173/");
        await _canvases.CloseAsync(SessionId, shop.Id);

        var id = await _show.ShowAsync(SessionId, "http://localhost:5173/", title: null);

        id.ShouldNotBeNull();
        id.ShouldNotBe(shop.Id);
        (await _repository.GetByIdAsync(SessionId, id))!.Title.ShouldBe("Browser");
        (await _repository.GetByIdAsync(SessionId, shop.Id))!.ClosedAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task A_page_that_isnt_on_this_machine_gets_no_canvas()
    {
        var id = await _show.ShowAsync(SessionId, "https://example.com/", title: null);

        id.ShouldBeNull();
        (await _repository.ListBySessionIdAsync(SessionId)).ShouldBeEmpty();
    }

    [Fact]
    public async Task An_address_that_isnt_one_gets_no_canvas()
    {
        (await _show.ShowAsync(SessionId, "not a url", title: null)).ShouldBeNull();
        (await _repository.ListBySessionIdAsync(SessionId)).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_page_canvas_isnt_taken_for_a_browser_canvas_on_the_same_address()
    {
        await _canvases.OpenAsync(SessionId, CanvasKinds.Page, "Mock", new JsonObject { ["pageId"] = "pg_0123456789abcdef0123456789abcdef", ["entry"] = "index.html" });

        var id = await _show.ShowAsync(SessionId, "http://localhost:5173/", title: null);

        id.ShouldNotBeNull();
        (await _repository.GetByIdAsync(SessionId, id))!.Kind.ShouldBe(CanvasKinds.Browser);
    }
}
