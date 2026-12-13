using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using WeaveFleet.Api.Endpoints;
using WeaveFleet.Api.Tests.Infrastructure;

namespace WeaveFleet.Api.Tests.Endpoints;

/// <summary>The frame of a declared kind: served sandboxed and outside sign-in, themed, with the canvas SDK before the package's scripts.</summary>
#pragma warning disable CA1001 // Type owns disposable fields — disposal handled by IAsyncLifetime.DisposeAsync
public sealed class CanvasFrameEndpointTests : IClassFixture<CanvasFrameEndpointTests.Server>, IAsyncLifetime
#pragma warning restore CA1001
{
    private readonly ApiWebApplicationFactory _factory;
    private HttpClient? _client;

    public CanvasFrameEndpointTests(Server server) => _factory = server.Factory;

    public Task InitializeAsync()
    {
        _client = _factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        _client?.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task The_plan_frame_opens_without_signing_in_sandboxed_with_no_Fleet_origin()
    {
        var response = await _client!.GetAsync("/pages/kinds/plan/");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("text/html");
        response.Headers.GetValues("Content-Security-Policy").ShouldHaveSingleItem().ShouldBe(PageEndpoints.Sandbox);
        response.Headers.GetValues("Content-Security-Policy").Single().ShouldNotContain("allow-same-origin");
        response.Headers.Contains("Set-Cookie").ShouldBeFalse();
        (await _client.GetAsync("/api/sessions")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task The_html_gets_the_theme_then_the_sdk_before_the_packages_own_script()
    {
        var html = await _client!.GetStringAsync("/pages/kinds/plan/index.html");

        var theme = html.IndexOf("id=\"fleet-theme\"", StringComparison.Ordinal);
        var sdk = html.IndexOf("id=\"fleet-canvas\"", StringComparison.Ordinal);
        var own = html.IndexOf("src=\"plan.js\"", StringComparison.Ordinal);
        theme.ShouldBeGreaterThan(-1);
        sdk.ShouldBeGreaterThan(theme);
        own.ShouldBeGreaterThan(sdk);
        html.ShouldContain("window.fleetCanvas");
    }

    [Fact]
    public async Task The_packages_other_files_load_with_their_types_and_the_root_redirects_to_its_slash()
    {
        (await _client!.GetAsync("/pages/kinds/plan/plan.js")).Content.Headers.ContentType!.MediaType.ShouldBe("text/javascript");
        (await _client.GetAsync("/pages/kinds/plan/plan.css")).Content.Headers.ContentType!.MediaType.ShouldBe("text/css");
        var redirect = await _client.GetAsync("/pages/kinds/plan");
        redirect.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        redirect.Headers.Location!.OriginalString.ShouldBe("/pages/kinds/plan/");
    }

    [Theory]
    [InlineData("/pages/kinds/board/")]
    [InlineData("/pages/kinds/plan/nothing.js")]
    [InlineData("/pages/kinds/plan/..%2fcanvas.json")]
    [InlineData("/pages/kinds/plan/../plan/canvas.json")]
    [InlineData("/pages/kinds/_sdk/canvas-sdk.js")]
    public async Task Anything_that_is_not_a_declared_kinds_frame_file_is_not_found(string path)
    {
        var status = (await _client!.GetAsync(path)).StatusCode;

        status.ShouldBeOneOf(HttpStatusCode.NotFound, HttpStatusCode.BadRequest);
    }

    public sealed class Server : IDisposable
    {
        public ApiWebApplicationFactory Factory { get; } = new(authEnabled: true);
        public void Dispose() => Factory.Dispose();
    }
}
