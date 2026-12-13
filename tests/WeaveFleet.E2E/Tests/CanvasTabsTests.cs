using System.Text.RegularExpressions;
using Microsoft.Playwright;
using WeaveFleet.E2E.Infrastructure;
using static WeaveFleet.E2E.Tests.CanvasPageTests;

namespace WeaveFleet.E2E.Tests;

/// <summary>
/// The panel and its tabs as the agent's tools drive them: <c>fleet_canvas_list/read/focus</c>, closing a server tab, a
/// reload, the panel opening by itself and its dot, and a reconnect (<c>tool-canvas</c>, <c>cli-close-srv</c>,
/// <c>host-persistence</c>, <c>panel-auto-open</c>, <c>panel-dot</c>, <c>cli-sync</c>).
/// </summary>
[Trait("Category", "E2E")]
public sealed class CanvasTabsTests : CanvasE2ETestBase,
    IClassFixture<FleetWebApplicationFactory>,
    IClassFixture<PlaywrightFixture>
{
    public CanvasTabsTests(FleetWebApplicationFactory factory, PlaywrightFixture playwright)
        : base(factory, playwright) { }

    private static string Show(string path, string title) => Args(new { path, title, placement = "tab" });

    private ILocator Toggle => Page.GetByTestId("right-panel-toggle");

    private ILocator ActiveTab => Tabs.GetByRole(AriaRole.Tab, new() { Selected = true });

    [Fact]
    public async Task tool_canvas_lists_reads_and_focuses_tabs_by_the_ids_the_list_gives()
    {
        await WithFailureCapture(async () =>
        {
            var folder = NewFolder();
            var first = WritePage(folder, "first.html", "First page");
            var second = WritePage(folder, "second.html", "Second page");
            ConfigureScenario(b => b
                .WithFleetToolCall("fleet_page_show", Show(first, "First page"))
                .WithFleetToolCall("fleet_page_show", Show(second, "Second page"))
                .WithFleetToolCalls(
                    new TestHarness.FleetToolCall("fleet_canvas_list"),
                    new TestHarness.FleetToolCall("fleet_canvas_read", Args(new { canvasId = "title:First page" })),
                    new TestHarness.FleetToolCall("fleet_canvas_focus", Args(new { canvasId = "title:First page" }))));

            await CreateSessionAsync("Canvas tools", folder);
            await SendPromptAsync("Show the first page");
            await Assertions.Expect(Tab("First page")).ToBeVisibleAsync(new() { Timeout = 30_000 });
            await ExpectTurnIdleAsync();
            await SendPromptAsync("Show the second page");
            await Assertions.Expect(ActiveTab).ToContainTextAsync("Second page", new() { Timeout = 30_000 });
            await ExpectTurnIdleAsync();

            // list, read and focus in one turn: Fleet answers each, and focus brings the first tab forward.
            await SendPromptAsync("Look at the canvases");
            await Assertions.Expect(ActiveTab).ToContainTextAsync("First page", new() { Timeout = 30_000 });
            await ExpectTurnIdleAsync();

            // What Fleet told the agent: the list names both tabs, and read returns the first one's state.
            var answers = Bridge.Answers;
            var list = answers.Values.Single(a => a["title"]?.GetValue<string>() == "2 canvases")["output"]!.GetValue<string>();
            Assert.Contains("\"First page\"", list, StringComparison.Ordinal);
            Assert.Contains("\"Second page\"", list, StringComparison.Ordinal);
            Assert.Contains(answers.Values, a => a["title"]?.GetValue<string>() == "First page · v1" && a["output"]!.GetValue<string>().Contains("first.html", StringComparison.Ordinal));
            await Assertions.Expect(Page.GetByTestId("activity-stream")).ToContainTextAsync("Fleet_canvas_focus");
            await ShootAsync("tool-canvas");
        });
    }

    [Fact]
    public async Task cli_close_srv_closing_a_server_tab_removes_it_for_good()
    {
        await WithFailureCapture(async () =>
        {
            var folder = NewFolder();
            var page = WritePage(folder, "page.html", "Closable page");
            ConfigureScenario(b => b.WithFleetToolCall("fleet_page_show", Show(page, "Closable page")));
            var sessionId = await CreateSessionAsync("Close a tab", folder);
            await SendPromptAsync("Show it");
            await Assertions.Expect(Tab("Closable page")).ToBeVisibleAsync(new() { Timeout = 30_000 });

            await Page.GetByRole(AriaRole.Button, new() { Name = "Close Closable page" }).ClickAsync();
            await Assertions.Expect(Tab("Closable page")).ToHaveCountAsync(0);

            // Fleet closed it, not just the browser: it's gone from the server's list and doesn't come back on a reload.
            var list = await Page.APIRequest.GetAsync($"{ServerUrl}/api/sessions/{sessionId}/canvases");
            Assert.DoesNotContain("Closable page", await list.TextAsync(), StringComparison.Ordinal);
            await Page.ReloadAsync();
            await new Pages.SessionDetailPage(Page).WaitForLoadedAsync();
            // Nothing left to show: the panel stays shut, as for any session with no content.
            await Assertions.Expect(Toggle).ToHaveAttributeAsync("aria-label", new Regex("^Show panel"));
            await Assertions.Expect(Tabs).ToHaveCountAsync(0);
            await ShootAsync("cli-close-srv", phone: false);
        });
    }

    [Fact]
    public async Task host_persistence_a_reload_brings_the_server_tabs_back_from_fleet()
    {
        await WithFailureCapture(async () =>
        {
            var folder = NewFolder();
            var page = WritePage(folder, "page.html", "Kept page");
            ConfigureScenario(b => b.WithFleetToolCall("fleet_page_show", Show(page, "Kept page")));
            await CreateSessionAsync("Reload keeps tabs", folder);
            await SendPromptAsync("Show it");
            await Assertions.Expect(Tab("Kept page")).ToBeVisibleAsync(new() { Timeout = 30_000 });

            await Page.ReloadAsync();
            await new Pages.SessionDetailPage(Page).WaitForLoadedAsync();
            // The built-in tabs start over (Changes in front); the agent's tab comes back from Fleet.
            await Assertions.Expect(Tab("Kept page")).ToBeVisibleAsync(new() { Timeout = 15_000 });
            await Tab("Kept page").ClickAsync();
            await Assertions.Expect(Page.FrameLocator("iframe.page-canvas__frame").Locator("#heading")).ToHaveTextAsync("Kept page", new() { Timeout = 15_000 });
            await ShootAsync("host-persistence");
        });
    }

    [Fact]
    public async Task panel_auto_open_stays_shut_for_an_empty_session_and_opens_when_the_agent_shows_something()
    {
        await WithFailureCapture(async () =>
        {
            var folder = NewFolder();
            var page = WritePage(folder, "page.html", "Fresh page");
            ConfigureScenario(b => b.WithFleetToolCall("fleet_page_show", Show(page, "Fresh page")));
            await CreateSessionAsync("Panel opens itself", folder);

            await Assertions.Expect(Toggle).ToHaveAttributeAsync("aria-label", new Regex("^Show panel"));
            await Assertions.Expect(Tabs).ToHaveCountAsync(0);

            await SendPromptAsync("Show it");
            await Assertions.Expect(Tab("Fresh page")).ToBeVisibleAsync(new() { Timeout = 30_000 });
            await Assertions.Expect(Toggle).ToHaveAttributeAsync("aria-label", new Regex("^Hide panel"));
            await ShootAsync("panel-auto-open");
        });
    }

    [Fact]
    public async Task panel_dot_marks_the_panel_button_when_the_agent_adds_a_tab_while_it_is_closed()
    {
        await WithFailureCapture(async () =>
        {
            var folder = NewFolder();
            var first = WritePage(folder, "first.html", "First page");
            var second = WritePage(folder, "second.html", "Second page");
            ConfigureScenario(b => b
                .WithFleetToolCall("fleet_page_show", Show(first, "First page"))
                .WithFleetToolCall("fleet_page_show", Show(second, "Second page")));
            await CreateSessionAsync("Panel dot", folder);
            await SendPromptAsync("Show the first");
            await Assertions.Expect(Tab("First page")).ToBeVisibleAsync(new() { Timeout = 30_000 });
            await ExpectTurnIdleAsync();

            await Toggle.ClickAsync();
            await Assertions.Expect(Tabs).ToHaveCountAsync(0);
            await Assertions.Expect(Page.GetByTestId("right-panel-dot")).ToHaveCountAsync(0);

            await SendPromptAsync("Show the second");
            await Assertions.Expect(Page.GetByTestId("right-panel-dot")).ToBeVisibleAsync(new() { Timeout = 30_000 });
            await ShootAsync("panel-dot", phone: false);

            // Opening the panel takes the dot away and shows the new tab.
            await Toggle.ClickAsync();
            await Assertions.Expect(Tab("Second page")).ToBeVisibleAsync();
            await Assertions.Expect(Page.GetByTestId("right-panel-dot")).ToHaveCountAsync(0);
        });
    }

    [Fact]
    public async Task cli_sync_shows_what_happened_while_the_socket_was_down_once_it_reconnects()
    {
        await WithFailureCapture(async () =>
        {
            await InstallSocketControlAsync();
            var folder = NewFolder();
            var page = WritePage(folder, "page.html", "Missed page");
            ConfigureScenario(b => b.WithFleetToolCall("fleet_page_show", Show(page, "Missed page"), callId: "missed-call"));
            var sessionId = await CreateSessionAsync("Reconnect", folder);
            await Page.WaitForFunctionAsync("() => window.__WEAVE_SOCKET_TEST_API?.hasOpenSocket()");

            // The hub's socket drops and can't come back yet; Fleet and the agent carry on.
            await SetSocketsDownAsync(true);
            await Page.WaitForFunctionAsync("() => !window.__WEAVE_SOCKET_TEST_API.hasOpenSocket()");

            // The page has no socket to hear the turn on; the prompt goes to Fleet's API from outside it.
            var sent = await Context.APIRequest.PostAsync($"{ServerUrl}/api/sessions/{sessionId}/prompt", new() { DataObject = new { text = "Show it while I'm offline" } });
            Assert.True(sent.Ok, await sent.TextAsync());

            // Fleet has the tab (the call answered) before the page has been told.
            await Bridge.WaitForAnswerAsync("missed-call").WaitAsync(TimeSpan.FromSeconds(30));
            await Assertions.Expect(Tab("Missed page")).ToHaveCountAsync(0);

            await SetSocketsDownAsync(false);
            await Assertions.Expect(Tab("Missed page")).ToBeVisibleAsync(new() { Timeout = 60_000 });
            await ShootAsync("cli-sync");
        });
    }
}
