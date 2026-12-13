using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using WeaveFleet.Application.Configuration;
using WeaveFleet.Application.Users;
using WeaveFleet.Application.Workspaces;
using WeaveFleet.E2E.Infrastructure;
using static WeaveFleet.E2E.Tests.CanvasPageTests;

namespace WeaveFleet.E2E.Tests;

/// <summary>
/// Canvases of a session that lives on ANOTHER machine, end to end. Machine A serves the page the browser is on; machine B
/// is a second Fleet (own port, databases, identity and scripted agent) that A knows through the real
/// <c>POST /api/machines</c> (it asks B who it is with B's token, as pairing does). The scripted agent on B calls Fleet's
/// real <c>fleet_page_show</c> and <c>fleet_app_start</c>; the browser connected to A opens that session and draws its tabs.
/// Capability ids from the canvas inventory: <c>mm-page</c>, <c>br-elsewhere</c>, <c>mm-routing</c>, <c>mm-events</c>.
/// </summary>
[Trait("Category", "E2E")]
public sealed class CanvasMultiMachineTests : CanvasE2ETestBase,
    IClassFixture<PhoneFleetWebApplicationFactory>,
    IClassFixture<NodeFleetWebApplicationFactory>,
    IClassFixture<PlaywrightFixture>, IDisposable
{
    private const string Server = """
        const http = require("http");
        http.createServer((req, res) => { res.setHeader("content-type", "text/html"); res.end("<h1 id=app>Tiny app</h1>"); })
          .listen(Number(process.env.PORT), "127.0.0.1", () => console.log("tiny app listening on " + process.env.PORT));
        """;

    private readonly PhoneFleetWebApplicationFactory _a;
    private readonly NodeFleetWebApplicationFactory _b;
    private readonly List<(string Url, string Text)> _hubFrames = [];
    private readonly List<string> _requests = [];
    private readonly HttpClient _bOwner = new();
    private string _bUrl = "";

    public CanvasMultiMachineTests(PhoneFleetWebApplicationFactory a, NodeFleetWebApplicationFactory b, PlaywrightFixture playwright)
        : base(a, playwright)
    {
        _a = a;
        _b = b;
    }

    public override async Task InitializeAsync()
    {
        await base.InitializeAsync();
        await _b.EnsureStartedAsync();
        // Both run on this computer: name them, so the pictures say which is which.
        _a.KestrelServices.GetRequiredService<MachineIdentityStore>().Update(i => i with { Name = "Machine A" });
        _b.KestrelServices.GetRequiredService<MachineIdentityStore>().Update(i => i with { Name = "Machine B" });
        _bUrl = _b.ServerUrl.TrimEnd('/');

        // B's own workspace root, and an HTTP client signed in with B's access token.
        await using (var scope = _b.KestrelServices.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<WorkspaceRootService>().AddRootAsync(Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar));
        _bOwner.BaseAddress = new Uri(_bUrl);
        _bOwner.DefaultRequestHeaders.Authorization = new("Bearer", BToken);

        // A learns B the way pairing does: it asks B who it is, with B's token, and keeps it.
        // A asks for its token too (machines are only managed on a Fleet that has one), so the browser signs in with it, as a desktop does.
        var aToken = _a.KestrelServices.GetRequiredService<ILocalTokenAuthService>().Token;
        (await Context.APIRequest.PostAsync("/auth/token-login", new() { DataObject = new { token = aToken } })).Status.ShouldBe(200);
        using var aOwner = new HttpClient { BaseAddress = new Uri(ServerUrl) };
        aOwner.DefaultRequestHeaders.Authorization = new("Bearer", aToken);
        var added = await aOwner.PostAsJsonAsync("/api/machines", new { baseUrl = _bUrl, token = BToken });
        added.IsSuccessStatusCode.ShouldBeTrue($"A couldn't add B: {(int)added.StatusCode} {await added.Content.ReadAsStringAsync()}");

        Page.SetDefaultTimeout(15_000);
        Page.Request += (_, request) => { lock (_requests) _requests.Add(request.Url); };
        Page.WebSocket += (_, socket) => socket.FrameSent += (_, frame) =>
        {
            if (frame.Text is { } text) lock (_hubFrames) _hubFrames.Add((socket.Url, text));
        };
    }

    public void Dispose() => _bOwner.Dispose();

    private string BToken => _b.KestrelServices.GetRequiredService<ILocalTokenAuthService>().Token;

    private string BMachineId => _b.KestrelServices.GetRequiredService<MachineIdentityStore>().Get().Id;

    private string[] RequestsSoFar() { lock (_requests) return [.. _requests]; }

    /// <summary>A session on B, started through B's own API, and the scripted agent's turn run by a prompt there.</summary>
    private async Task<string> StartSessionOnBAsync(string title, string folder)
    {
        var response = await _bOwner.PostAsJsonAsync("/api/sessions", new { directory = folder, title, harnessType = "opencode" });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("session").GetProperty("id").GetString()!;
    }

    private async Task PromptBAsync(string sessionId, string text)
    {
        var response = await _bOwner.PostAsJsonAsync($"/api/sessions/{sessionId}/prompt", new { text });
        response.EnsureSuccessStatusCode();
    }

    /// <summary>Opens B's session from A's sidebar, where A lists the machines it knows, and opens the right panel.</summary>
    private async Task OpenOnBAsync(string sessionId, string tab)
    {
        await Page.GotoAsync("/");
        var leaf = Page.Locator($"[data-tree-leaf][data-session-id='{sessionId}']");
        await leaf.WaitForAsync(new() { Timeout = 30_000 });
        await leaf.ClickAsync();
        await Page.WaitForURLAsync(url => url.Contains($"/sessions/{sessionId}", StringComparison.Ordinal));
        // The agent showed it before this page opened the session, so the tab is there but not the selected one.
        await Tab(tab).ClickAsync(new() { Timeout = 30_000 });
    }

    private void ConfigureB(Action<WeaveFleet.TestHarness.TestScenarioBuilder> configure) => _b.TestHarnessRuntime.Configure(configure);

    [Fact]
    public async Task mm_page_frames_the_page_on_the_machine_the_session_lives_on_and_it_renders()
    {
        await WithFailureCapture(async () =>
        {
            var folder = NewFolder();
            var page = WritePage(folder, "mockup.html", "Pricing mockup on B");
            ConfigureB(s => s.WithFleetToolCall("fleet_page_show", Args(new { path = page, title = "Pricing mockup", placement = "tab" })));
            var sessionId = await StartSessionOnBAsync("Page on B", folder);
            await PromptBAsync(sessionId, "Show me the mockup");

            await OpenOnBAsync(sessionId, "Pricing mockup");
            var frame = Page.Locator("iframe.page-canvas__frame");
            await Assertions.Expect(frame).ToBeVisibleAsync(new() { Timeout = 30_000 });
            // The frame points at B's address, not A's, and the page B serves renders in it.
            await Assertions.Expect(frame).ToHaveAttributeAsync("src", new Regex("^" + Regex.Escape(_bUrl) + @"/pages/[^/]+/mockup\.html"));
            await Assertions.Expect(Page.FrameLocator("iframe.page-canvas__frame").Locator("#heading")).ToHaveTextAsync("Pricing mockup on B");
            await ShootAsync("mm-page");
        });
    }

    [Fact]
    public async Task br_elsewhere_says_the_app_runs_on_the_other_machine()
    {
        await WithFailureCapture(async () =>
        {
            var folder = NewFolder();
            File.WriteAllText(Path.Combine(folder, "server.js"), Server);
            ConfigureB(s => s.WithFleetToolCall("fleet_app_start", Args(new { command = "node server.js", title = "Tiny app" })));
            var sessionId = await StartSessionOnBAsync("App on B", folder);
            await PromptBAsync(sessionId, "Run the app");

            await OpenOnBAsync(sessionId, "Tiny app");
            var elsewhere = Page.GetByTestId("browser-canvas-elsewhere");
            await Assertions.Expect(elsewhere).ToBeVisibleAsync(new() { Timeout = 60_000 });
            await Assertions.Expect(elsewhere).ToContainTextAsync("This app runs on Machine B");
            await Assertions.Expect(elsewhere).ToContainTextAsync("Its preview opens there.");
            // A frame for the app is not drawn here: the preview needs B's own sign-in.
            await Assertions.Expect(Page.Locator("iframe.browser-canvas__frame")).ToHaveCountAsync(0);
            // Whether "Open on B" is a link depends on B serving a web app of its own; either way the panel says so (characterised, not changed).
            var hasLink = await elsewhere.GetByTestId("browser-canvas-open-there").CountAsync();
            if (hasLink == 1)
                (await elsewhere.GetByTestId("browser-canvas-open-there").GetAttributeAsync("href"))!.ShouldContain($"/sessions/{sessionId}");
            else
                await Assertions.Expect(elsewhere).ToContainTextAsync("has no web app of its own");
            await ShootAsync("br-elsewhere");
        });
    }

    [Fact]
    public async Task mm_routing_sends_every_canvas_request_and_hub_subscription_of_the_session_to_its_machine()
    {
        await WithFailureCapture(async () =>
        {
            var folder = NewFolder();
            var page = WritePage(folder, "mockup.html", "Routed page");
            ConfigureB(s => s.WithFleetToolCall("fleet_page_show", Args(new { path = page, title = "Routed", placement = "tab" })));
            var sessionId = await StartSessionOnBAsync("Routing on B", folder);
            await PromptBAsync(sessionId, "Show me the page");

            await OpenOnBAsync(sessionId, "Routed");
            await Assertions.Expect(Page.FrameLocator("iframe.page-canvas__frame").Locator("#heading")).ToHaveTextAsync("Routed page", new() { Timeout = 30_000 });
            // Hub frames name the session once the conversation has subscribed.
            await Page.WaitForFunctionAsync("() => document.querySelector('[data-testid=\"activity-stream\"]') !== null");
            await EventuallyAsync(() => { lock (_hubFrames) return _hubFrames.Any(f => f.Text.Contains("SubscribeToSessionAsync") && f.Text.Contains(sessionId)); });

            var owner = new Uri(_bUrl).GetLeftPart(UriPartial.Authority);
            var home = new Uri(ServerUrl).GetLeftPart(UriPartial.Authority);

            // Every HTTP request that names the session (or a page) went to B, and none went to A. (Open-in-new-tab isn't used here.)
            var named = RequestsSoFar().Where(u => u.Contains(sessionId, StringComparison.Ordinal) || u.Contains("/pages/", StringComparison.Ordinal)).ToArray();
            named.ShouldNotBeEmpty("the session's canvases were loaded");
            var canvasRequests = named.Where(u => u.Contains("/canvases", StringComparison.Ordinal) || u.Contains("/pages/", StringComparison.Ordinal)).ToArray();
            canvasRequests.ShouldNotBeEmpty("the canvas list and the page were asked for");
            var wrong = named.Where(u => u.StartsWith(home, StringComparison.Ordinal)).ToArray();
            wrong.ShouldBeEmpty($"requests for B's session went to A: {string.Join(", ", wrong)}");
            canvasRequests.ShouldAllBe(u => u.StartsWith(owner, StringComparison.Ordinal));

            // Hub frames for the session went down B's socket, none down A's.
            List<(string Url, string Text)> subscribes;
            lock (_hubFrames) subscribes = [.. _hubFrames.Where(f => f.Text.Contains("SubscribeToSessionAsync") && f.Text.Contains(sessionId))];
            subscribes.ShouldNotBeEmpty();
            var bSocket = "ws://" + new Uri(_bUrl).Authority;
            subscribes.ShouldAllBe(f => f.Url.StartsWith(bSocket, StringComparison.Ordinal), "every subscription for B's session used B's socket");
            lock (_hubFrames)
                _hubFrames.Where(f => f.Url.StartsWith("ws://" + new Uri(ServerUrl).Authority, StringComparison.Ordinal) && f.Text.Contains(sessionId)).ShouldBeEmpty("A's socket never names B's session");
            BMachineId.ShouldNotBe(_a.KestrelServices.GetRequiredService<MachineIdentityStore>().Get().Id);
            await ShootAsync("mm-routing");
        });
    }

    [Fact]
    public async Task mm_events_a_canvas_updated_on_the_other_machine_reaches_the_tab_live()
    {
        await WithFailureCapture(async () =>
        {
            var folder = NewFolder();
            var page = WritePage(folder, "mockup.html", "Version one");
            var args = Args(new { path = page, title = "Live page", placement = "tab" });
            ConfigureB(s => s.WithFleetToolCall("fleet_page_show", args).WithFleetToolCall("fleet_page_show", args));
            var sessionId = await StartSessionOnBAsync("Events on B", folder);
            await PromptBAsync(sessionId, "Show me the page");

            await OpenOnBAsync(sessionId, "Live page");
            var heading = Page.FrameLocator("iframe.page-canvas__frame").Locator("#heading");
            await Assertions.Expect(heading).ToHaveTextAsync("Version one", new() { Timeout = 30_000 });
            await EventuallyAsync(() => { lock (_hubFrames) return _hubFrames.Any(f => f.Text.Contains("SubscribeToSessionAsync") && f.Text.Contains(sessionId)); });

            // On B the agent edits the file and shows it again; A's tab reloads without the browser doing anything.
            WritePage(folder, "mockup.html", "Version two");
            await PromptBAsync(sessionId, "Show it again");
            await Assertions.Expect(heading).ToHaveTextAsync("Version two", new() { Timeout = 30_000 });
            await Assertions.Expect(Tabs.GetByRole(AriaRole.Tab, new() { NameRegex = new Regex("^Live page") })).ToHaveCountAsync(1);
            await ShootAsync("mm-events");
        });
    }

    private static async Task EventuallyAsync(Func<bool> condition, int seconds = 20)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition() && DateTime.UtcNow < until)
            await Task.Delay(100);
        condition().ShouldBeTrue();
    }
}
