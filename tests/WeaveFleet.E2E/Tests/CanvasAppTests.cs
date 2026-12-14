using System.Text.RegularExpressions;
using Microsoft.Playwright;
using WeaveFleet.E2E.Infrastructure;
using static WeaveFleet.E2E.Tests.CanvasPageTests;

namespace WeaveFleet.E2E.Tests;

/// <summary>
/// App and browser tabs, through the agent's real <c>fleet_app_start</c> and <c>fleet_browser_open</c>: Fleet runs a tiny
/// Node server the scripted agent starts, frames it through the preview proxy, and offers Start, Restart, Stop and Output
/// (<c>app-strip</c>, <c>app-panel</c>, <c>app-output</c>, <c>br-frame</c>, <c>app-keeps-strip-after-navigate</c>).
/// </summary>
[Trait("Category", "E2E")]
public sealed class CanvasAppTests : CanvasE2ETestBase,
    IClassFixture<FleetWebApplicationFactory>,
    IClassFixture<PlaywrightFixture>
{
    private const string Server = """
        const http = require("http");
        http.createServer((req, res) => { res.setHeader("content-type", "text/html"); res.end("<h1 id=app>Tiny app</h1>"); })
          .listen(Number(process.env.PORT), "127.0.0.1", () => console.log("tiny app listening on " + process.env.PORT));
        """;

    public CanvasAppTests(FleetWebApplicationFactory factory, PlaywrightFixture playwright)
        : base(factory, playwright) { }

    private async Task<string> StartAppAsync(string sessionTitle)
    {
        var folder = NewFolder();
        File.WriteAllText(Path.Combine(folder, "server.js"), Server);
        ConfigureScenario(b => b.WithFleetToolCall("fleet_app_start", Args(new { command = "node server.js", title = "Tiny app" })));
        await CreateSessionAsync(sessionTitle, folder);
        await SendPromptAsync("Run the app");
        await Assertions.Expect(Page.GetByTestId("browser-canvas-strip")).ToBeVisibleAsync(new() { Timeout = 60_000 });

        // The call answers once the app serves a page: the strip then says "running".
        await ExpectTurnIdleAsync(60_000);
        await Assertions.Expect(Page.GetByTestId("browser-canvas-strip")).ToContainTextAsync("running");
        return folder;
    }

    private ILocator Strip => Page.GetByTestId("browser-canvas-strip");

    [Fact]
    public async Task app_strip_offers_restart_stop_and_output_then_start_after_a_stop()
    {
        await WithFailureCapture(async () =>
        {
            await StartAppAsync("App strip");

            await Assertions.Expect(Strip.GetByRole(AriaRole.Button, new() { Name = "Restart" })).ToBeVisibleAsync();
            await Assertions.Expect(Strip.GetByRole(AriaRole.Button, new() { Name = "Stop" })).ToBeVisibleAsync();
            await Assertions.Expect(Strip.GetByRole(AriaRole.Button, new() { Name = "Output" })).ToBeVisibleAsync();
            await Assertions.Expect(Strip).ToContainTextAsync("node server.js");
            await ShootAsync("app-strip");

            await Strip.GetByRole(AriaRole.Button, new() { Name = "Stop" }).ClickAsync();
            await Assertions.Expect(Strip.GetByRole(AriaRole.Button, new() { Name = "Start" })).ToBeVisibleAsync(new() { Timeout = 15_000 });
            await Assertions.Expect(Strip.GetByRole(AriaRole.Button, new() { Name = "Stop" })).ToHaveCountAsync(0);

            await Strip.GetByRole(AriaRole.Button, new() { Name = "Start" }).ClickAsync();
            await Assertions.Expect(Strip.GetByRole(AriaRole.Button, new() { Name = "Restart" })).ToBeVisibleAsync(new() { Timeout = 30_000 });
            await Assertions.Expect(Page.FrameLocator("iframe.browser-canvas__frame").Locator("#app")).ToHaveTextAsync("Tiny app", new() { Timeout = 30_000 });
        });
    }

    // Labs → Canvas kinds: fleet_canvas_act answers only while it's on.
    private async Task SetCanvasKindsAsync(bool on)
    {
        var response = await Context.APIRequest.PutAsync("/api/preferences/CanvasKinds", new() { DataObject = new { value = on ? "true" : "false" } });
        Assert.True(response.Ok, await response.TextAsync());
    }

    [Fact]
    public async Task app_act_agent_restarts_the_app_through_fleet_canvas_act()
    {
        await WithFailureCapture(async () =>
        {
            await SetCanvasKindsAsync(true);
            try
            {
                var folder = NewFolder();
                File.WriteAllText(Path.Combine(folder, "server.js"), Server);
                ConfigureScenario(b => b.WithFleetToolCalls(
                    new TestHarness.FleetToolCall("fleet_app_start", Args(new { command = "node server.js", title = "Tiny app" })),
                    new TestHarness.FleetToolCall("fleet_canvas_act", Args(new { canvasId = "title:Tiny app", action = "restart" }))));
                await CreateSessionAsync("Agent restarts the app", folder);
                await SendPromptAsync("Run the app, then restart it");
                await Assertions.Expect(Strip).ToBeVisibleAsync(new() { Timeout = 60_000 });
                await ExpectTurnIdleAsync(90_000);

                // Fleet writes this line into the app's output when a live app starts again.
                await Strip.GetByRole(AriaRole.Button, new() { Name = "Output" }).ClickAsync();
                await Assertions.Expect(Page.GetByLabel("Output", new() { Exact = true }).Filter(new() { HasText = "restarted by Fleet" }))
                    .ToBeVisibleAsync(new() { Timeout = 30_000 });
                // And the app's own first line after it: shot before it arrives, the output is a line shorter.
                await Assertions.Expect(Page.GetByLabel("Output", new() { Exact = true })
                        .Filter(new() { HasTextRegex = new System.Text.RegularExpressions.Regex(@"restarted by Fleet[\s\S]*tiny app listening on") }))
                    .ToBeVisibleAsync(new() { Timeout = 30_000 });
                await ShootAsync("app-act-agent");
            }
            finally
            {
                await SetCanvasKindsAsync(false);
            }
        });
    }

    [Fact]
    public async Task app_panel_says_the_app_is_stopped_and_starts_it_again()
    {
        await WithFailureCapture(async () =>
        {
            await StartAppAsync("App panel");
            await Assertions.Expect(Page.FrameLocator("iframe.browser-canvas__frame").Locator("#app")).ToHaveTextAsync("Tiny app", new() { Timeout = 30_000 });

            await Strip.GetByRole(AriaRole.Button, new() { Name = "Stop" }).ClickAsync();
            var panel = Page.GetByTestId("browser-canvas-panel");
            await Assertions.Expect(panel).ToContainTextAsync("The app is stopped", new() { Timeout = 15_000 });
            await ShootAsync("app-panel");

            await panel.GetByRole(AriaRole.Button, new() { Name = "Start" }).ClickAsync();
            await Assertions.Expect(Page.FrameLocator("iframe.browser-canvas__frame").Locator("#app")).ToHaveTextAsync("Tiny app", new() { Timeout = 30_000 });
        });
    }

    [Fact]
    public async Task app_output_shows_what_the_app_printed()
    {
        await WithFailureCapture(async () =>
        {
            await StartAppAsync("App output");

            await Strip.GetByRole(AriaRole.Button, new() { Name = "Output" }).ClickAsync();
            await Assertions.Expect(Page.GetByLabel("Output", new() { Exact = true }).Filter(new() { HasText = "tiny app listening on" }))
                .ToBeVisibleAsync(new() { Timeout = 15_000 });
            await ShootAsync("app-output");
        });
    }

    [Fact]
    public async Task br_frame_draws_a_loopback_page_through_the_preview_proxy_with_no_app_strip()
    {
        await WithFailureCapture(async () =>
        {
            await using var site = new LoopbackSite("Browser site");
            ConfigureScenario(b => b.WithFleetToolCall("fleet_browser_open", Args(new { url = site.Url("/"), title = "Site" })));
            await CreateSessionAsync("Browser frame", NewFolder());
            await SendPromptAsync("Open the site");

            var frame = Page.Locator("iframe.browser-canvas__frame");
            await Assertions.Expect(frame).ToBeVisibleAsync(new() { Timeout = 30_000 });
            // Fleet frames it through its preview proxy, not the page's own address.
            await Assertions.Expect(frame).ToHaveAttributeAsync("src", new Regex(@"^(?!http://127\.0\.0\.1:" + site.Port + ")"));
            await Assertions.Expect(Page.FrameLocator("iframe.browser-canvas__frame").Locator("#site")).ToHaveTextAsync("Browser site");
            await Assertions.Expect(Strip).ToHaveCountAsync(0);
            await ShootAsync("br-frame");
        });
    }

    [Fact]
    public async Task app_keeps_strip_after_navigate_when_the_agent_opens_another_page_in_the_same_tab()
    {
        await WithFailureCapture(async () =>
        {
            await using var site = new LoopbackSite("Other page");
            var folder = NewFolder();
            File.WriteAllText(Path.Combine(folder, "server.js"), Server);
            ConfigureScenario(b => b
                .WithFleetToolCall("fleet_app_start", Args(new { command = "node server.js", title = "Tiny app" }))
                .WithFleetToolCall("fleet_browser_open", Args(new { url = site.Url("/other"), title = "Tiny app" })));
            await CreateSessionAsync("App navigates", folder);
            await SendPromptAsync("Run the app");
            await Assertions.Expect(Strip).ToBeVisibleAsync(new() { Timeout = 60_000 });
            await ExpectTurnIdleAsync(60_000);

            await SendPromptAsync("Go to the other page");
            await Assertions.Expect(Page.FrameLocator("iframe.browser-canvas__frame").Locator("#path")).ToHaveTextAsync("/other", new() { Timeout = 30_000 });
            await Assertions.Expect(Strip.GetByRole(AriaRole.Button, new() { Name = "Restart" })).ToBeVisibleAsync();
            await ShootAsync("app-keeps-strip-after-navigate");
        });
    }
}
