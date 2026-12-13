using System.Text.RegularExpressions;
using Microsoft.Playwright;
using WeaveFleet.E2E.Pages;
using WeaveFleet.TestHarness;

namespace WeaveFleet.E2E.Infrastructure;

/// <summary>
/// Base for the canvas E2E tests: a scripted agent that calls Fleet's real canvas tools (see <see cref="TestHarnessBridge"/>),
/// a session in a folder of its own, and screenshots named <c>{capability-id}-{variant}.png</c> (dark, light, phone) in
/// the folder CI uploads as the <c>canvas-e2e-screens</c> artifact. Waits are on signals, never on timers.
/// </summary>
public abstract class CanvasE2ETestBase : E2ETestBase
{
    private readonly List<string> _folders = [];

    protected CanvasE2ETestBase(FleetWebApplicationFactory factory, PlaywrightFixture playwright)
        : base(factory, playwright) { }

    /// <summary>Where the screenshots go: <c>CANVAS_E2E_SCREENS</c>, else <c>canvas-e2e-screens</c> next to the test assembly.</summary>
    protected static string ScreensDirectory
    {
        get
        {
            var configured = Environment.GetEnvironmentVariable("CANVAS_E2E_SCREENS");
            return !string.IsNullOrWhiteSpace(configured)
                ? configured
                : Path.Combine(Path.GetDirectoryName(typeof(CanvasE2ETestBase).Assembly.Location) ?? ".", "canvas-e2e-screens");
        }
    }

    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        foreach (var folder in _folders)
        {
            try { Directory.Delete(folder, recursive: true); } catch { /* best effort */ }
        }
    }

    /// <summary>
    /// Lets the test cut the page's WebSockets, as a dropped network does: closes them with an error code, so the hub
    /// reconnects by itself, and holds new ones shut while <see cref="SetSocketsDownAsync"/> says so. (Offline emulation
    /// leaves an open socket alone.) Call before the first navigation.
    /// </summary>
    protected Task InstallSocketControlAsync() => Page.AddInitScriptAsync("""
        (() => {
          const Native = window.WebSocket;
          window.__fleetSockets = [];
          window.__fleetSocketsDown = false;
          function Controlled(...args) {
            const socket = new Native(...args);
            window.__fleetSockets.push(socket);
            if (window.__fleetSocketsDown) socket.addEventListener("open", () => socket.close(4000, "down"));
            return socket;
          }
          Controlled.prototype = Native.prototype;
          for (const name of ["CONNECTING", "OPEN", "CLOSING", "CLOSED"]) Controlled[name] = Native[name];
          window.WebSocket = Controlled;
        })();
        """);

    /// <summary>Cuts every open WebSocket and keeps new ones shut, or lets them through again.</summary>
    protected Task SetSocketsDownAsync(bool down) => Page.EvaluateAsync(
        "down => { window.__fleetSocketsDown = down; if (down) for (const s of window.__fleetSockets) if (s.readyState <= 1) s.close(4000, 'down'); }", down);

    /// <summary>A folder under the temp root (registered as a workspace root) for the session to work in.</summary>
    protected string NewFolder()
    {
        var folder = Path.Combine(Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar), $"fleet-e2e-canvas-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        _folders.Add(folder);
        return folder;
    }

    /// <summary>Writes a small HTML page into <paramref name="folder"/> and returns its path.</summary>
    protected static string WritePage(string folder, string name, string heading, string body = "")
    {
        var path = Path.Combine(folder, name);
        File.WriteAllText(path, $"<!doctype html><html><head><meta charset=\"utf-8\"><title>{heading}</title></head>"
            + $"<body style=\"font-family:sans-serif;padding:24px\"><h1 id=\"heading\">{heading}</h1>{body}</body></html>");
        return path;
    }

    /// <summary>Opens a session in <paramref name="folder"/> and returns its id.</summary>
    protected async Task<string> CreateSessionAsync(string title, string folder)
    {
        var dashboard = new FleetDashboardPage(Page);
        await dashboard.GotoAsync();

        var dialog = await dashboard.ClickNewSessionAsync();
        await dialog.SetDirectoryAsync(folder);
        await dialog.SetTitleAsync(title);

        var detail = await dialog.SubmitAsync();
        await detail.WaitForLoadedAsync();
        return new Uri(Page.Url).AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).Last();
    }

    /// <summary>Sends a prompt and waits until the session has taken it (the scripted turn then runs on its own).</summary>
    protected Task SendPromptAsync(string text) => new SessionDetailPage(Page).SendPromptAsync(text, 30_000);

    protected ILocator Tabs => Page.GetByRole(AriaRole.Tablist, new() { Name = "Canvases" });

    protected ILocator Tab(string name) => Tabs.GetByRole(AriaRole.Tab, new() { NameRegex = new Regex("^" + Regex.Escape(name)) });

    /// <summary>Waits until every <c>fleet_*</c> tool card in the conversation has finished.</summary>
    protected Task ExpectTurnIdleAsync(int timeoutMs = 30_000)
        => new SessionDetailPage(Page).WaitForIdleAsync(timeoutMs);

    // The theme attribute the page's CSS keys on, then two frames so the colours have painted.
    private async Task SetThemeAsync(string name) => await Page.EvaluateAsync(
        "async t => { document.documentElement.dataset.theme = t; await new Promise(r => requestAnimationFrame(() => requestAnimationFrame(r))); }", name);

    /// <summary>
    /// Screenshots the page in dark, light and, with <paramref name="phone"/>, at 390 px wide, as
    /// <c>{id}-dark.png</c>, <c>{id}-light.png</c> and <c>{id}-phone.png</c>. The viewport and theme are put back after.
    /// </summary>
    protected async Task ShootAsync(string id, bool phone = true)
    {
        Directory.CreateDirectory(ScreensDirectory);
        var original = Page.ViewportSize;
        var theme = await Page.EvaluateAsync<string?>("document.documentElement.dataset.theme");

        async Task ShootThemeAsync(string name)
        {
            await SetThemeAsync(name);
            await Page.ScreenshotAsync(new() { Path = Path.Combine(ScreensDirectory, $"{id}-{(name == "light" ? "light" : "dark")}.png") });
        }

        await ShootThemeAsync("dark");
        await ShootThemeAsync("light");
        if (phone)
        {
            await Page.SetViewportSizeAsync(390, 844);
            await Page.WaitForFunctionAsync("() => window.innerWidth === 390");
            // Beside the chat on a desktop, a sheet over it on a phone: open it, so the picture shows the canvas.
            if (!await Tabs.IsVisibleAsync() && await Page.GetByTestId("right-panel-toggle").IsVisibleAsync())
            {
                await Page.GetByTestId("right-panel-toggle").ClickAsync();
                await Assertions.Expect(Tabs).ToBeVisibleAsync();
            }

            // The sheet slides in: shoot it once it has stopped moving. Only animations that end count: a spinner or a
            // pulse loops forever (iterations Infinity), and waiting for it to stop timed out whenever one was on screen.
            await Page.WaitForFunctionAsync(
                "() => document.getAnimations().every(a => a.playState !== 'running' || a.effect?.getComputedTiming().iterations === Infinity)");

            await Page.ScreenshotAsync(new() { Path = Path.Combine(ScreensDirectory, $"{id}-phone.png") });
        }

        await SetThemeAsync(theme ?? "dark");
        if (original is not null)
            await Page.SetViewportSizeAsync(original.Width, original.Height);
    }
}
