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

    // The theme attribute the page's CSS keys on, then until the colours have stopped easing (see SettleAsync).
    private async Task SetThemeAsync(string name)
    {
        await Page.EvaluateAsync("t => { document.documentElement.dataset.theme = t; }", name);
        await SettleAsync();
    }

    /// <summary>
    /// Waits until a screenshot would be the same twice: two frames have painted, no animation or CSS transition that
    /// ends is still running (colours ease over <c>var(--transition)</c>, menus and sheets slide in; a spinner or pulse
    /// loops forever and is ignored) and the fonts are loaded.
    /// </summary>
    protected async Task SettleAsync()
    {
        await Page.WaitForFunctionAsync(
            "async () => { await document.fonts.ready; await new Promise(r => requestAnimationFrame(() => requestAnimationFrame(r)));"
            + " return document.getAnimations().every(a => a.playState !== 'running' || a.effect?.getComputedTiming().iterations === Infinity); }");
        // The canvas tab strip scrolls to the open tab on its own timing, and by an amount that depends on it: centre
        // the open tab in one step, so every run ends alike.
        await Page.EvaluateAsync(
            "() => document.querySelectorAll('[role=tablist]').forEach(list => { const t = list.querySelector('[aria-selected=true]');"
            + " if (!t || list.scrollWidth <= list.clientWidth) return;"
            + " const want = t.offsetLeft - (list.clientWidth - t.offsetWidth) / 2;"
            + " list.scrollTo({ left: Math.round(Math.max(0, Math.min(want, list.scrollWidth - list.clientWidth))), behavior: 'instant' }); })");
        await Page.EvaluateAsync("() => new Promise(r => requestAnimationFrame(() => requestAnimationFrame(r)))");
    }

    // What differs from run to run by design (the session's branch name, the temp path of a page's source): masked in
    // every screenshot, so two runs of the same commit compare equal. Only the picture changes, never the product.
    private IEnumerable<ILocator> RandomText() =>
    [
        Page.GetByTestId("session-branch"),
        Page.Locator(".page-canvas__source"),
        // "Answered 10:42 PM"
        Page.Locator(".page-canvas__choice-time"),
        // The port an app picks.
        Page.Locator(".browser-canvas__address"),
        Page.Locator(".tool-header__detail, .browser-canvas__tail, .browser-canvas__panel-command, .browser-canvas__logs")
            .Filter(new() { HasTextRegex = new Regex(@"localhost:\d+|listening on \d+|127\.0\.0\.1:\d+") }),
        Page.Locator(".tool-header__detail").Filter(new() { HasText = "fleet-e2e-canvas" }),
    ];

    // Shoots until two pictures in a row are byte for byte the same (layout that settles after the animations, such as a
    // tab strip measuring itself, is still moving otherwise), then saves that one. Gives up after 10 and saves the last.
    protected async Task ScreenshotToAsync(string file)
    {
        // The time's text changes its width from run to run, and so would its mask: give it one width. A style rule, not
        // an inline style, so it holds for a time that appears (or is drawn again) after this line.
        await Page.EvaluateAsync(
            "() => { if (document.getElementById('e2e-fixed-time')) return; const s = document.createElement('style'); s.id = 'e2e-fixed-time';"
            + " s.textContent = '.page-canvas__choice-time { display: inline-block !important; width: 9em !important; white-space: nowrap !important; overflow: hidden !important; vertical-align: bottom; }';"
            + " document.head.appendChild(s); }");
        // Hover is part of a picture: the pointer stays where the last click left it, and a tab strip that scrolls under it
        // lights a different tab from run to run. Park it in a corner that nothing answers to.
        await Page.Mouse.MoveAsync(1, 1);
        await SettleAsync();
        byte[]? previous = null;
        for (var attempt = 0; attempt < 10; attempt++)
        {
            var current = await Page.ScreenshotAsync(new()
            {
                Mask = RandomText(),
                MaskColor = "#808080",
                Animations = ScreenshotAnimations.Disabled,
            });
            if (previous is not null && previous.AsSpan().SequenceEqual(current))
            {
                previous = current;
                break;
            }

            previous = current;
            await Page.EvaluateAsync("() => new Promise(r => setTimeout(r, 100))");
        }

        await File.WriteAllBytesAsync(Path.Combine(ScreensDirectory, file), previous!);
    }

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
            await ScreenshotToAsync($"{id}-{(name == "light" ? "light" : "dark")}.png");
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

            // The sheet slides in: shoot it once it has stopped moving.
            await SettleAsync();

            await ScreenshotToAsync($"{id}-phone.png");
        }

        await SetThemeAsync(theme ?? "dark");
        if (original is not null)
            await Page.SetViewportSizeAsync(original.Width, original.Height);
    }
}
