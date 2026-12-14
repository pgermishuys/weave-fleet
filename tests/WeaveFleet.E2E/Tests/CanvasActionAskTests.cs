using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using WeaveFleet.Domain.Entities;
using WeaveFleet.Domain.Repositories;
using WeaveFleet.E2E.Infrastructure;
using static WeaveFleet.E2E.Tests.CanvasPageTests;

namespace WeaveFleet.E2E.Tests;

/// <summary>
/// An action that declares <c>asks</c>, through the agent's real <c>fleet_canvas_act</c>: Fleet puts an ask in the conversation
/// first, and the call waits (<c>canvas-act-asks</c>). No shipped kind asks yet, so the canvas is of a test kind
/// (<see cref="E2EAskingKind"/>) stored straight into the session.
/// </summary>
[Trait("Category", "E2E")]
public sealed class CanvasActionAskTests : CanvasE2ETestBase,
    IClassFixture<FleetWebApplicationFactory>,
    IClassFixture<PlaywrightFixture>
{
    public CanvasActionAskTests(FleetWebApplicationFactory factory, PlaywrightFixture playwright)
        : base(factory, playwright) { }

    private async Task<string> StartAskedTurnAsync(string title)
    {
        var turnedOn = await Context.APIRequest.PutAsync("/api/preferences/CanvasKinds", new() { DataObject = new { value = "true" } });
        Assert.True(turnedOn.Ok, await turnedOn.TextAsync());
        var canvasId = "cv_e2e_ask_" + Guid.NewGuid().ToString("N");
        E2EAskingKind.Ran.Clear();
        ConfigureScenario(b => b.WithFleetToolCall("fleet_canvas_act", Args(new { canvasId, action = "deploy" })));
        var sessionId = await CreateSessionAsync(title, NewFolder());

        await using (var scope = ServerServices.CreateAsyncScope())
        {
            var canvases = scope.ServiceProvider.GetRequiredService<ICanvasRepository>();
            var now = DateTimeOffset.UtcNow.ToString("O");
            await canvases.InsertAsync(
                new WeaveFleet.Domain.Entities.Canvas { Id = canvasId, SessionId = sessionId, UserId = "local-user", Kind = E2EAskingKind.Id, Title = "Staging deploys", StateJson = "{}", Version = 1, CreatedAt = now, UpdatedAt = now },
                new CanvasRevision { CanvasId = canvasId, Version = 1, Actor = CanvasRevision.AgentActor, CreatedAt = now });
        }

        await SendPromptAsync("Deploy it to staging");
        await Assertions.Expect(Page.GetByTestId("permission-card")).ToBeVisibleAsync(new() { Timeout = 30_000 });
        return sessionId;
    }

    [Fact]
    public async Task canvas_act_asks_before_it_runs_and_Allow_runs_it()
    {
        await WithFailureCapture(async () =>
        {
            await StartAskedTurnAsync("Act asks, allowed");

            await Assertions.Expect(Page.GetByTestId("permission-card")).ToContainTextAsync("Deploy to staging · Staging deploys");
            Assert.Empty(E2EAskingKind.Ran);
            // Option 2 says what it saves: this action on this canvas, as the Allowed list words it.
            await Assertions.Expect(Page.GetByTestId("permission-allow-always")).ToContainTextAsync("Don't ask again to deploy to staging on Staging deploys");
            await ShootAllowedAsync(opened: false, card: true);
            await ShootAsync("canvas-act-asks");

            await Page.GetByTestId("permission-allow-once").ClickAsync();
            await ExpectTurnIdleAsync(60_000);
            Assert.Equal(["deploy"], E2EAskingKind.Ran);
        });
    }

    [Fact]
    public async Task canvas_act_asks_and_Deny_refuses_it_so_nothing_runs()
    {
        await WithFailureCapture(async () =>
        {
            await StartAskedTurnAsync("Act asks, denied");

            await Page.GetByTestId("permission-deny-input").FillAsync("Not today");
            await Page.GetByTestId("permission-deny").ClickAsync();
            await ExpectTurnIdleAsync(60_000);
            Assert.Empty(E2EAskingKind.Ran);
        });
    }

    // ASK_ALWAYS_SHOTS=<folder>: the composer after "Don't ask again", in dark, light and phone, for the pull request.
    private async Task ShootAllowedAsync(bool opened, bool card = false)
    {
        if (Environment.GetEnvironmentVariable("ASK_ALWAYS_SHOTS") is not { Length: > 0 } folder)
            return;
        Directory.CreateDirectory(folder);
        var original = Page.ViewportSize;
        foreach (var (name, theme, width) in new[] { ("dark", "dark", 0), ("light", "light", 0), ("phone", "dark", 390) })
        {
            await Page.EvaluateAsync("t => { document.documentElement.dataset.theme = t; }", theme);
            if (width > 0)
            {
                await Page.SetViewportSizeAsync(width, 844);
                await Page.WaitForFunctionAsync("() => window.innerWidth === 390");
            }

            if (opened && !card && !await Page.GetByTestId("allowed-popover").IsVisibleAsync())
                await Page.GetByTestId("allowed-chip").ClickAsync();
            await Page.WaitForTimeoutAsync(600);
            await Page.ScreenshotAsync(new() { Path = Path.Combine(folder, $"{(card ? "card" : opened ? "list" : "composer")}-{name}.png") });
            if (opened)
                await Page.Keyboard.PressAsync("Escape");
        }

        await Page.SetViewportSizeAsync(original!.Width, original.Height);
        await Page.EvaluateAsync("t => { document.documentElement.dataset.theme = t; }", "dark");
    }

    [Fact]
    public async Task canvas_act_Always_is_listed_in_the_composers_Allowed_list_and_can_be_undone()
    {
        await WithFailureCapture(async () =>
        {
            var sessionId = await StartAskedTurnAsync("Act asks, always");

            await Page.GetByTestId("permission-allow-always").ClickAsync();
            await ExpectTurnIdleAsync(60_000);
            Assert.Equal(["deploy"], E2EAskingKind.Ran);

            // The card promised "undo option 2 from Allowed in the composer": it is there, in words naming the action and the kind.
            await ShootAllowedAsync(opened: false);
            await Page.GetByTestId("allowed-chip").ClickAsync();
            var row = Page.GetByTestId("allowed-rule");
            await Assertions.Expect(row).ToHaveCountAsync(1);
            await Assertions.Expect(row).ToContainTextAsync("deploy");
            await Assertions.Expect(row).ToContainTextAsync(E2EAskingKind.Id);
            await ShootAllowedAsync(opened: true);

            // It was saved the way every other always-allow is: in Fleet's database, not in memory.
            await using (var scope = ServerServices.CreateAsyncScope())
            {
                var saved = await scope.ServiceProvider.GetRequiredService<ISessionPermissionRuleRepository>().ListAsync(sessionId);
                Assert.Single(saved);
            }

            // The screenshots may have closed the popover (it fades out): let it go, then open it afresh.
            await Page.Keyboard.PressAsync("Escape");
            await Assertions.Expect(Page.GetByTestId("allowed-popover")).ToHaveCountAsync(0);
            await Page.GetByTestId("allowed-chip").ClickAsync();
            await Assertions.Expect(Page.GetByTestId("allowed-popover")).ToBeVisibleAsync();
            await Page.GetByTestId("allowed-remove").ClickAsync();
            await Assertions.Expect(Page.GetByTestId("allowed-chip")).ToHaveCountAsync(0);
            // The chip goes the moment Remove is clicked; the DELETE lands a beat later. Wait for the saved list to empty.
            var deadline = DateTime.UtcNow.AddSeconds(15);
            IReadOnlyList<SessionPermissionRule> left;
            while (true)
            {
                await using var after = ServerServices.CreateAsyncScope();
                left = await after.ServiceProvider.GetRequiredService<ISessionPermissionRuleRepository>().ListAsync(sessionId);
                if (left.Count == 0 || DateTime.UtcNow > deadline) break;
                await Task.Delay(100);
            }
            Assert.Empty(left);
        });
    }
}
