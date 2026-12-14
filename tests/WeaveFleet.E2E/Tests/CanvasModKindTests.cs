using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using WeaveFleet.Application.Canvases;
using WeaveFleet.Application.Mods;
using WeaveFleet.Application.Mods.Host;
using WeaveFleet.E2E.Infrastructure;
using static WeaveFleet.E2E.Tests.CanvasPageTests;

namespace WeaveFleet.E2E.Tests;

/// <summary>
/// A mod that declares a canvas kind in <c>mod.json</c> (the flaky-tests sample), as the scripted agent and the user drive it
/// (<c>mod-kind-declared</c>, <c>mod-kind-frame</c>, <c>mod-kind-act-asks</c>, <c>mod-kind-off</c>, <c>mod-kind-labs-off</c>). The kind goes
/// into the registry through Fleet's own <see cref="ModCanvasKinds"/>, from the sample's real <c>mod.json</c> and folder; the host that
/// runs the mod's <c>canvas.act</c> hook is a script, since tests never start Bun here. The real host is exercised by
/// <c>RealModHostTests</c> and the live check.
/// </summary>
[Trait("Category", "E2E")]
public sealed class CanvasModKindTests : CanvasE2ETestBase,
    IClassFixture<FleetWebApplicationFactory>,
    IClassFixture<PlaywrightFixture>
{
    private const string Kind = "mod:flaky-tests:board";
    private const string User = "local-user";
    private static readonly string[] ThemeRounds = ["dark", "light", "dark"];

    public CanvasModKindTests(FleetWebApplicationFactory factory, PlaywrightFixture playwright)
        : base(factory, playwright) { }

    private IFrameLocator Frame => Page.FrameLocator("iframe[data-testid='declared-canvas-frame']");

    private static string SampleFolder()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var sample = Path.Combine(dir.FullName, "mods", "samples", "flaky-tests");
            if (Directory.Exists(sample))
                return sample;
        }

        throw new DirectoryNotFoundException("mods/samples/flaky-tests");
    }

    /// <summary>Loads (or unloads) the sample the way the host does when it loads (or drops) the mod.</summary>
    private void SetModLoaded(bool loaded)
    {
        var sample = SampleFolder();
        var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(sample, "mod.json"))).RootElement;
        var route = new ModRoute("flaky-tests@v1", "flaky-tests", null, [], null, [.. manifest.GetProperty("canvases").EnumerateArray().Select(c => c.Clone())], sample);
        var services = new ScriptedServices(ServerServices, new ScriptedModHost());
        foreach (var registry in new[] { CanvasKindRegistry.Default, ServerServices.GetRequiredService<CanvasKindRegistry>() })
            new ModCanvasKinds(registry, services, Microsoft.Extensions.Logging.Abstractions.NullLogger<ModCanvasKinds>.Instance)
                .RoutesChanged(User, loaded ? [route] : []);
    }

    /// <summary>The panel is closed until something opens in it; the header's panel button opens it.</summary>
    private async Task OpenPanelAsync()
    {
        if (!await Tabs.IsVisibleAsync())
            await Page.GetByTestId("right-panel-toggle").ClickAsync();
        await Assertions.Expect(Tabs).ToBeVisibleAsync();
    }

    private async Task SetCanvasKindsAsync(bool on)
    {
        var response = await Context.APIRequest.PutAsync("/api/preferences/CanvasKinds", new() { DataObject = new { value = on.ToString().ToLowerInvariant() } });
        Assert.True(response.Ok, await response.TextAsync());
    }

    [Fact]
    public async Task a_mods_kind_is_opened_filled_acted_on_after_an_ask_and_kept_when_the_mod_is_off()
    {
        await WithFailureCapture(async () =>
        {
            SetModLoaded(true);
            try
            {
                await SetCanvasKindsAsync(true);
                const string Name = "Checkout suite";
                ConfigureScenario(b => b
                    .WithFleetToolCall("fleet_canvas_open", Args(new { kind = Kind, input = new { name = Name } }))
                    .WithFleetToolCall("fleet_canvas_write", Args(new
                    {
                        canvasId = "title:" + Name,
                        ifVersion = 1,
                        patch = new object[]
                        {
                            new { op = "add", path = "/tests/-", value = new { name = "checkout > pays by card", failures = 4, quarantined = false } },
                            new { op = "add", path = "/tests/-", value = new { name = "cart > totals round", failures = 2, quarantined = false } },
                        },
                    }))
                    .WithFleetToolCall("fleet_canvas_act", Args(new { canvasId = "title:" + Name, action = "quarantine", input = new { test = "cart > totals round" } })));
                await CreateSessionAsync("Mod canvas kind", NewFolder());
                await Page.GotoAsync(Page.Url);
                await new Pages.SessionDetailPage(Page).WaitForLoadedAsync();

                // mod-kind-declared: the mod's kind is in the + menu, under "From mods".
                await OpenPanelAsync();
                await Page.GetByRole(AriaRole.Button, new() { Name = "Open a canvas" }).ClickAsync();
                await Assertions.Expect(Page.GetByTestId("canvas-picker-mod-kind-mod-flaky-tests-board")).ToContainTextAsync("Flaky tests");
                await ShootAsync("mod-kind-declared", phone: false);
                await Page.Keyboard.PressAsync("Escape");

                // mod-kind-frame: the agent opens it and fills it; the tab draws the mod's own page in the sandboxed frame.
                await SendPromptAsync("Open the flaky tests list");
                await Assertions.Expect(Tab(Name)).ToBeVisibleAsync(new() { Timeout = 30_000 });
                await ExpectTurnIdleAsync();
                await SendPromptAsync("Fill it in");
                await Assertions.Expect(Frame.Locator("#tests li")).ToHaveCountAsync(2, new() { Timeout = 30_000 });
                await ExpectTurnIdleAsync();
                var sandbox = await Page.Locator("iframe[data-testid='declared-canvas-frame']").GetAttributeAsync("sandbox");
                Assert.DoesNotContain("allow-same-origin", sandbox, StringComparison.Ordinal);
                // mod-kind-frame-theme: the frame's text reads on its background in dark and light, and follows a switch while open.
                foreach (var theme in ThemeRounds)
                {
                    await SwitchThemeAsync(theme);
                    await AssertFrameContrastAsync(theme);
                }

                await ShootAsync("mod-kind-frame");

                // mod-kind-act-asks: the agent calls the action; Fleet asks first, and the mod's action runs only after Allow.
                await SendPromptAsync("Quarantine the rounding test");
                await Assertions.Expect(Page.GetByTestId("permission-card")).ToBeVisibleAsync(new() { Timeout = 30_000 });
                await Assertions.Expect(Page.GetByTestId("permission-card")).ToContainTextAsync("Quarantine a test");
                await Assertions.Expect(Frame.Locator(".q")).ToHaveCountAsync(0);
                await ShootAsync("mod-kind-act-asks");
                await Page.GetByTestId("permission-allow-once").ClickAsync();
                await ExpectTurnIdleAsync(60_000);
                await Assertions.Expect(Frame.Locator(".q")).ToHaveTextAsync("cart > totals round", new() { Timeout = 15_000 });
                await ShootAsync("mod-kind-acted");

                // mod-kind-off: the mod goes; its canvas stays, saying so, with its state kept; back on, the state is as it was.
                SetModLoaded(false);
                await Page.ReloadAsync();
                await new Pages.SessionDetailPage(Page).WaitForLoadedAsync();
                await OpenPanelAsync();
                await Tab(Name).ClickAsync();
                await Assertions.Expect(Page.GetByTestId("mod-kind-off")).ToContainTextAsync("flaky-tests is off", new() { Timeout = 15_000 });
                await ShootAsync("mod-kind-off");
                SetModLoaded(true);
                await Page.ReloadAsync();
                await new Pages.SessionDetailPage(Page).WaitForLoadedAsync();
                await OpenPanelAsync();
                await Tab(Name).ClickAsync();
                await Assertions.Expect(Frame.Locator(".q")).ToHaveTextAsync("cart > totals round", new() { Timeout = 15_000 });

                // mod-kind-labs-off: with Labs → Canvas kinds off there is no mod canvas anywhere.
                await SetCanvasKindsAsync(false);
                await Page.ReloadAsync();
                await new Pages.SessionDetailPage(Page).WaitForLoadedAsync();
                await OpenPanelAsync();
                await Assertions.Expect(Tab(Name)).ToHaveCountAsync(0);
                await Page.GetByRole(AriaRole.Button, new() { Name = "Open a canvas" }).ClickAsync();
                await Assertions.Expect(Page.GetByTestId("canvas-picker-mod-kind-mod-flaky-tests-board")).ToHaveCountAsync(0);
            }
            finally
            {
                SetModLoaded(false);
            }
        });
    }

    private async Task SwitchThemeAsync(string name)
    {
        await Page.EvaluateAsync("t => { document.documentElement.dataset.theme = t; }", name);
        await SettleAsync();
    }

    /// <summary>
    /// The frame's list text against what it's drawn on (the first opaque background up its ancestors), as theme-contrast.test.ts
    /// holds Fleet's own text: at least 4.5:1. Retries for a moment, since the theme reaches the frame by a message.
    /// </summary>
    private async Task AssertFrameContrastAsync(string theme)
    {
        const string Probe = "(under) => { const walk = (e) => { for (; e; e = e.parentElement) { const c = getComputedStyle(e).backgroundColor;"
            + " if (c && !/rgba?\\(.*, 0\\)$|transparent/.test(c)) return c; } return under; };"
            + " const rows = [...document.querySelectorAll('#tests li > span:last-child, #tests li > .count, #name')];"
            + " return rows.map(e => [getComputedStyle(e).color, walk(e)]); }";
        var frame = Page.Frames.First(f => f != Page.MainFrame && f.Url.Contains("/pages/kinds/", StringComparison.Ordinal));
        double worst = 0;
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var under = await Page.Locator("iframe[data-testid='declared-canvas-frame']").EvaluateAsync<string>("e => getComputedStyle(e).backgroundColor");
            var pairs = await frame.EvaluateAsync<string[][]>(Probe, under);
            Assert.NotEmpty(pairs);
            worst = pairs.Min(p => Contrast(p[0], p[1]));
            if (worst >= 4.5)
                return;
            await Task.Delay(250);
        }

        Assert.True(worst >= 4.5, $"In {theme}, the mod frame's text has contrast {worst:0.00}:1 on its background (needs 4.5:1).");
    }

    private static double Contrast(string foreground, string background)
    {
        static double Luminance(string css)
        {
            var parts = System.Text.RegularExpressions.Regex.Matches(css, @"[\d.]+").Select(m => double.Parse(m.Value, System.Globalization.CultureInfo.InvariantCulture)).Take(3).ToArray();
            double Channel(double v) { v /= 255; return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4); }
            return 0.2126 * Channel(parts[0]) + 0.7152 * Channel(parts[1]) + 0.0722 * Channel(parts[2]);
        }

        var (a, b) = (Luminance(foreground), Luminance(background));
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }

    /// <summary>The services the mod's actions use: Fleet's own, but a host that answers <c>canvas.act</c> as the sample's hook does.</summary>
    private sealed class ScriptedServices(IServiceProvider inner, IModHost host) : IServiceProvider
    {
        public object? GetService(Type serviceType) => serviceType == typeof(IModHost) ? host : inner.GetService(serviceType);
    }

    private sealed class ScriptedModHost : IModHost
    {
        public Task<ModDispatchResult> DispatchAsync(string userId, ModDispatchRequest request, CancellationToken ct = default)
        {
            var test = request.E.GetProperty("input").GetProperty("test").GetString();
            var at = request.E.GetProperty("state").GetProperty("tests").EnumerateArray().ToList().FindIndex(t => t.GetProperty("name").GetString() == test);
            var answer = JsonDocument.Parse($$"""{ "summary": "Quarantined {{test}}", "patch": [{ "op": "replace", "path": "/tests/{{at}}/quarantined", "value": true }] }""").RootElement.Clone();
            return Task.FromResult(new ModDispatchResult(true, answer, []));
        }

        public ModHostStatus GetStatus(string userId) => throw new NotSupportedException();
        public Task EnsureAsync(string userId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<JsonElement> CheckAsync(string userId, string folder, CancellationToken ct = default) => throw new NotSupportedException();
        public Task ReloadDraftAsync(string userId, string sessionId, string name, CancellationToken ct = default) => throw new NotSupportedException();
        public Task ForgetSessionAsync(string userId, string sessionId, CancellationToken ct = default) => throw new NotSupportedException();
        public IReadOnlyList<ModSiteHooks> SitesFor(string userId, string sessionId) => [];
        public ModLoadProblem? GetLoadProblem(string userId, string modId) => null;
    }
}
