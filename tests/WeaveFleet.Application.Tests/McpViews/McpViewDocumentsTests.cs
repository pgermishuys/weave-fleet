using System.Text;
using System.Text.Json;
using WeaveFleet.Application.McpViews;

namespace WeaveFleet.Application.Tests.McpViews;

/// <summary>How Fleet reads a view out of a server's resource, and the policy the view runs under.</summary>
public sealed class McpViewDocumentsTests
{
    private const string Uri = "ui://harbor-metrics/latency";

    [Fact]
    public void Reads_the_html_and_keeps_only_plain_origins_from_the_declared_domains()
    {
        var read = Json($$"""
            { "contents": [ { "uri": "{{Uri}}", "mimeType": "text/html;profile=mcp-app", "text": "<p>hi</p>",
              "_meta": { "ui": { "prefersBorder": true, "csp": {
                "connectDomains": ["https://api.harbor.example", "https://a.example; script-src *", "'unsafe-eval'", "*"],
                "resourceDomains": ["https://*.cdn.example", "http://localhost:3000", "javascript:alert(1)"],
                "baseUriDomains": ["https://harbor.example"] } } } } ] }
            """);

        var (document, problem) = McpViewDocuments.Read(read, Uri);

        problem.ShouldBeNull();
        Encoding.UTF8.GetString(document!.Html).ShouldBe("<p>hi</p>");
        document.PrefersBorder.ShouldBeTrue();
        document.Domains.Connect.ShouldBe(["https://api.harbor.example"]);
        document.Domains.Resource.ShouldBe(["https://*.cdn.example", "http://localhost:3000"]);
        document.Domains.BaseUri.ShouldBe(["https://harbor.example"]);
    }

    [Fact]
    public void Reads_a_view_sent_as_a_blob()
    {
        var blob = Convert.ToBase64String(Encoding.UTF8.GetBytes("<p>blob</p>"));
        var read = Json($$"""{ "contents": [ { "uri": "{{Uri}}", "mimeType": "text/html", "blob": "{{blob}}" } ] }""");

        Encoding.UTF8.GetString(McpViewDocuments.Read(read, Uri).Document!.Html).ShouldBe("<p>blob</p>");
    }

    [Theory]
    [InlineData("""{ "contents": [ { "uri": "ui://x", "mimeType": "image/png", "blob": "AAAA" } ] }""", "The server's view isn't a page Fleet can show.")]
    [InlineData("""{ "contents": [] }""", "The server's view isn't a page Fleet can show.")]
    [InlineData("""{ "nothing": true }""", "The server sent no view.")]
    [InlineData("""{ "contents": [ { "uri": "ui://x", "mimeType": "text/html" } ] }""", "The server's view is empty.")]
    public void Says_why_when_theres_no_view_to_show(string json, string reason)
        => McpViewDocuments.Read(Json(json), Uri).Problem.ShouldBe(reason);

    [Fact]
    public void A_view_with_no_declared_domains_reaches_nothing_and_never_Fleet()
    {
        var policy = McpViewDocuments.Policy(McpViewDomains.None);

        policy.ShouldStartWith("sandbox allow-scripts allow-forms; default-src 'none'");
        policy.ShouldContain("connect-src 'none'");
        policy.ShouldContain("frame-src 'none'");
        policy.ShouldContain("base-uri 'none'");
        policy.ShouldContain("form-action 'none'");
        policy.ShouldNotContain("'self'");
        policy.ShouldNotContain("allow-same-origin");
    }

    [Fact]
    public void Declared_domains_open_only_their_own_directives()
    {
        var policy = McpViewDocuments.Policy(new McpViewDomains(["https://api.harbor.example"], ["https://cdn.example"], []));

        policy.ShouldContain("connect-src https://api.harbor.example");
        policy.ShouldContain("script-src 'unsafe-inline' https://cdn.example");
        policy.ShouldContain("img-src data: blob: https://cdn.example");
        policy.ShouldContain("frame-src 'none'");
    }

    private static JsonElement Json(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }
}
