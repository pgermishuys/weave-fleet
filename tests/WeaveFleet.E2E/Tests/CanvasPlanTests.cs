using System.Text.RegularExpressions;
using Microsoft.Playwright;
using WeaveFleet.E2E.Infrastructure;
using static WeaveFleet.E2E.Tests.CanvasPageTests;

namespace WeaveFleet.E2E.Tests;

/// <summary>
/// Declared canvas kinds and Plan, as the scripted agent and the user drive them: with Labs → Canvas kinds on the agent opens
/// a Plan, the user ticks a step in the frame, the agent's next read hears it, a stale write is refused, and a reload keeps it
/// (<c>plan-open</c>, <c>plan-user-edit</c>, <c>plan-agent-sees-edit</c>, <c>plan-stale-write</c>, <c>plan-reload</c>,
/// <c>plan-frame-sandbox</c>, <c>plan-phone-sheet</c>, <c>canvas-kinds-off</c>).
/// </summary>
[Trait("Category", "E2E")]
public sealed class CanvasPlanTests : CanvasE2ETestBase,
    IClassFixture<FleetWebApplicationFactory>,
    IClassFixture<PlaywrightFixture>
{
    private const string Release = """{"kind":"plan","title":"","input":{"title":"Release 0.77","steps":[{"text":"Bump the version","owner":"agent"},{"text":"Write the release notes","owner":"you"},{"text":"Tag and publish","owner":"agent"}]}}""";

    public CanvasPlanTests(FleetWebApplicationFactory factory, PlaywrightFixture playwright)
        : base(factory, playwright) { }

    private IFrameLocator PlanFrame => Page.FrameLocator("iframe[data-testid='declared-canvas-frame']");

    private ILocator Version => PlanFrame.Locator(".pill--version");

    /// <summary>Turns Labs → Canvas kinds on or off the way Settings does: a PUT of the preference, with the page's CSRF token.</summary>
    private async Task SetCanvasKindsAsync(bool on)
    {
        await Page.GotoAsync(ServerUrl);
        await Page.WaitForLoadStateAsync(LoadState.NetworkIdle);
        var status = await Page.EvaluateAsync<int>("""
            async on => {
              const cookie = document.cookie.split(";").map(c => c.trim()).find(c => c.startsWith(".WeaveFleet.CSRF="));
              const response = await fetch("/api/preferences/CanvasKinds", {
                method: "PUT",
                headers: { "content-type": "application/json", "X-CSRF-Token": cookie ? cookie.split("=")[1] : "" },
                body: JSON.stringify({ value: String(on) }),
              });
              return response.status;
            }
            """, on);
        Assert.Equal(204, status);
    }

    [Fact]
    public async Task plan_open_edit_read_stale_and_reload_follow_the_versions()
    {
        await WithFailureCapture(async () =>
        {
            await SetCanvasKindsAsync(true);
            var folder = NewFolder();
            ConfigureScenario(b => b
                .WithFleetToolCall("fleet_canvas_open", Release)
                .WithFleetToolCall("fleet_canvas_read", Args(new { canvasId = "title:Release 0.77" }))
                .WithFleetToolCall("fleet_canvas_write", Args(new { canvasId = "title:Release 0.77", patch = new[] { new { op = "replace", path = "/title", value = "Overwritten" } }, ifVersion = 1 })));
            await CreateSessionAsync("Plan flow", folder);

            // plan-open: the agent opens it and the tab shows the plan in its frame.
            await SendPromptAsync("Open a plan");
            await Assertions.Expect(Tab("Release 0.77")).ToBeVisibleAsync(new() { Timeout = 30_000 });
            await Assertions.Expect(PlanFrame.Locator(".plan__title")).ToHaveTextAsync("Release 0.77", new() { Timeout = 15_000 });
            await Assertions.Expect(PlanFrame.Locator(".step")).ToHaveCountAsync(3);
            await Assertions.Expect(Version).ToHaveTextAsync("v1");
            await ExpectTurnIdleAsync();
            await ShootAsync("plan-open");

            // plan-user-edit: ticking a step saves version 2, as the user.
            await PlanFrame.GetByLabel("Done: Write the release notes").CheckAsync();
            await Assertions.Expect(Version).ToHaveTextAsync("v2", new() { Timeout = 15_000 });
            await Assertions.Expect(PlanFrame.Locator(".step--done")).ToHaveCountAsync(1);
            await Assertions.Expect(PlanFrame.Locator("#log")).ToContainTextAsync("v2 \u00b7 you ticked \u201cWrite the release notes\u201d");
            await ShootAsync("plan-user-edit");

            // plan-agent-sees-edit: the agent's next read says what changed, and who changed it.
            await SendPromptAsync("Read the plan");
            await ExpectTurnIdleAsync();
            Assert.Contains(Bridge.Answers.Values, a =>
                a["output"]?.GetValue<string>().Contains("Since you last read:\nversion 2, by the user: replace /steps/1/done: true", StringComparison.Ordinal) == true);
            await ShootAsync("plan-agent-sees-edit");

            // plan-stale-write: the agent writes against version 1; Fleet refuses and nothing is overwritten.
            await SendPromptAsync("Rename the plan");
            await ExpectTurnIdleAsync();
            await Assertions.Expect(Page.GetByTestId("activity-stream")).ToContainTextAsync("version 2, not 1");
            await Assertions.Expect(PlanFrame.Locator(".plan__title")).ToHaveTextAsync("Release 0.77");
            await Assertions.Expect(Version).ToHaveTextAsync("v2");

            // plan-reload: the plan and the tick come back from Fleet.
            await Page.ReloadAsync();
            await new Pages.SessionDetailPage(Page).WaitForLoadedAsync();
            await Assertions.Expect(Tab("Release 0.77")).ToBeVisibleAsync(new() { Timeout = 15_000 });
            await Tab("Release 0.77").ClickAsync();
            await Assertions.Expect(Version).ToHaveTextAsync("v2", new() { Timeout = 15_000 });
            await Assertions.Expect(PlanFrame.GetByLabel("Done: Write the release notes")).ToBeCheckedAsync();
        });
    }

    [Fact]
    public async Task plan_frame_sandbox_has_no_Fleet_origin_and_the_phone_shows_it_in_the_sheet()
    {
        await WithFailureCapture(async () =>
        {
            await SetCanvasKindsAsync(true);
            ConfigureScenario(b => b.WithFleetToolCall("fleet_canvas_open", Release));
            await CreateSessionAsync("Plan sandbox", NewFolder());
            await SendPromptAsync("Open a plan");
            await Assertions.Expect(PlanFrame.Locator(".plan__title")).ToHaveTextAsync("Release 0.77", new() { Timeout = 30_000 });

            // plan-frame-sandbox: scripts run, but the frame's origin is opaque, so Fleet's cookies and API are out of reach.
            var sandbox = await Page.Locator("iframe[data-testid='declared-canvas-frame']").GetAttributeAsync("sandbox");
            Assert.Contains("allow-scripts", sandbox, StringComparison.Ordinal);
            Assert.DoesNotContain("allow-same-origin", sandbox, StringComparison.Ordinal);
            Assert.Equal("null", await PlanFrame.Locator("body").EvaluateAsync<string>("() => window.origin"));
            Assert.Equal("", await PlanFrame.Locator("body").EvaluateAsync<string>("() => { try { return document.cookie } catch { return '' } }"));

            // plan-phone-sheet: at 390 px the panel is a sheet over the chat, and the plan is in it.
            await Page.SetViewportSizeAsync(390, 844);
            await Page.WaitForFunctionAsync("() => window.innerWidth === 390");
            if (!await Tabs.IsVisibleAsync())
                await Page.GetByTestId("right-panel-toggle").ClickAsync();
            await Assertions.Expect(PlanFrame.Locator(".plan__title")).ToBeVisibleAsync(new() { Timeout = 15_000 });
            await Assertions.Expect(PlanFrame.Locator(".step")).ToHaveCountAsync(3);
            var overflow = await PlanFrame.Locator("body").EvaluateAsync<bool>("() => document.documentElement.scrollWidth > document.documentElement.clientWidth");
            Assert.False(overflow, "The plan scrolls sideways at 390 px.");
            // The sheet slides in and the frame draws itself: settle, mask and shoot until two pictures agree.
            Directory.CreateDirectory(ScreensDirectory);
            await SettleAsync();
            await ScreenshotToAsync("plan-phone-sheet-phone.png");
        });
    }

    [Fact]
    public async Task canvas_kinds_off_the_agent_has_no_tools_and_nothing_asks_for_kinds()
    {
        await WithFailureCapture(async () =>
        {
            await SetCanvasKindsAsync(false);
            var asked = new List<string>();
            Page.Request += (_, request) => { if (request.Url.Contains("/api/canvas-kinds", StringComparison.Ordinal)) asked.Add(request.Url); };
            ConfigureScenario(b => b.WithFleetToolCall("fleet_canvas_open", Release));
            await CreateSessionAsync("Kinds off", NewFolder());

            await SendPromptAsync("Open a plan");
            await ExpectTurnIdleAsync();

            // The tool answers as if it didn't exist, and no Plan tab opens.
            await Assertions.Expect(Page.GetByTestId("activity-stream")).ToContainTextAsync("turned off");
            await Assertions.Expect(Tabs.GetByRole(AriaRole.Tab, new() { NameRegex = new Regex("^Release") })).ToHaveCountAsync(0);
            Assert.Empty(asked);
        });
    }
}
