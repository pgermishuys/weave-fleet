using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using WeaveFleet.Api.Tests.Infrastructure;
using WeaveFleet.Application.McpViews;

namespace WeaveFleet.Api.Tests.Endpoints;

/// <summary>
/// A view an MCP tool returned, as its frame loads it: like an agent's page, the address is what it takes (sign-in is on
/// and the client has none), and the view runs sandboxed under a policy that lets it reach only its declared domains.
/// </summary>
#pragma warning disable CA1001 // Type owns disposable fields — disposal handled by IAsyncLifetime.DisposeAsync
public sealed class McpViewEndpointTests : IClassFixture<McpViewEndpointTests.Server>, IAsyncLifetime
#pragma warning restore CA1001
{
    private readonly ApiWebApplicationFactory _factory;
    private HttpClient? _client;
    private string _viewId = "";

    public McpViewEndpointTests(Server server) => _factory = server.Factory;

    public async Task InitializeAsync()
    {
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        _viewId = McpViewIds.NewId();
        await _factory.Services.GetRequiredService<IMcpViewStore>().SaveAsync(
            new McpView(_viewId, "sess-1", "call-1", "harbor-metrics", "ui://harbor-metrics/latency",
                new McpViewDomains(["https://api.harbor.example", "http://localhost"], [], []), false, DateTimeOffset.UnixEpoch, Kept: true),
            "<p>chart</p>"u8.ToArray());
    }

    public Task DisposeAsync()
    {
        _client?.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task A_view_opens_without_signing_in_sandboxed_and_reaching_only_its_declared_domains()
    {
        var response = await _client!.GetAsync($"/pages/mcp/{_viewId}/");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("text/html");
        (await response.Content.ReadAsStringAsync()).ShouldBe("<p>chart</p>");
        var policy = response.Headers.GetValues("Content-Security-Policy").ShouldHaveSingleItem();
        policy.ShouldStartWith("sandbox allow-scripts allow-forms;");
        policy.ShouldNotContain("allow-same-origin");
        policy.ShouldContain("connect-src https://api.harbor.example");
        policy.Contains("http://localhost", StringComparison.Ordinal).ShouldBeFalse("the view never gets Fleet's own address");
        policy.ShouldContain("frame-src 'none'");
        response.Headers.GetValues("Referrer-Policy").ShouldHaveSingleItem().ShouldBe("no-referrer");
        response.Headers.CacheControl!.NoStore.ShouldBeTrue();
        response.Headers.Contains("Set-Cookie").ShouldBeFalse();

        using var call = new StringContent("""{"name":"get_latency"}""", System.Text.Encoding.UTF8, "application/json");
        (await _client.PostAsync($"/api/sessions/sess-1/mcp-views/{_viewId}/call", call)).StatusCode.ShouldBeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.BadRequest);
        (await _client.GetAsync("/api/sessions/sess-1")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task An_unknown_or_malformed_view_is_not_found()
    {
        (await _client!.GetAsync($"/pages/mcp/{McpViewIds.NewId()}/")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await _client.GetAsync("/pages/mcp/..%2F..%2Fetc/")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    public sealed class Server : IDisposable
    {
        public ApiWebApplicationFactory Factory { get; } = new(authEnabled: true);
        public void Dispose() => Factory.Dispose();
    }
}
