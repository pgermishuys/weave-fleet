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
}
