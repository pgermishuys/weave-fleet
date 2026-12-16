using System.Text.Json;
using WeaveFleet.Application.McpViews;
using WeaveFleet.Application.Sessions;

namespace WeaveFleet.Api.Endpoints;

#pragma warning disable IL2026 // RDG intercepts MapX calls in Web SDK projects making them trim-safe

/// <summary>Asks for the view under a call: the call's id, and the server and <c>ui://</c> resource its result names.</summary>
public sealed record McpViewOpenRequest(string CallId, string Server, string Uri);

/// <summary>A tool the view calls on its own server, and the arguments.</summary>
public sealed record McpViewCallRequest(string Name, JsonElement? Arguments);

/// <summary>A resource the view reads from its own server.</summary>
public sealed record McpViewReadRequest(string Uri);

/// <summary>
/// Views from MCP tools (MCP Apps, in Labs). The session's routes find the view and pass on what the view asks of its
/// server to the session's harness (<see cref="McpViewService"/>); the harness asks the user as it would for the agent.
/// The view itself is served at <c>/pages/mcp/{viewId}/</c> like an agent's page: outside sign-in, in a sandbox that
/// gives it an opaque origin, and under a policy that lets it load only from the domains its server declared.
/// </summary>
public static class McpViewEndpoints
{
    public static IEndpointRouteBuilder MapMcpViewEndpoints(this IEndpointRouteBuilder app)
    {
        var sessions = app.MapGroup("/api/sessions")
            .WithTags("Sessions");

        // POST /api/sessions/{id}/mcp-views: the view under a call, the copy Fleet kept or the server's, fetched now.
        sessions.MapPost("/{id}/mcp-views", async (string id, McpViewOpenRequest req, SessionService sessionService, McpViewService views, HttpContext http, CancellationToken ct) =>
        {
            if (http.IsAgentRequest())
                return AgentsRefused();
            var session = await sessionService.GetSessionAsync(id);
            if (session.IsFailure)
                return session.Error.ToSessionApiResult();

            var result = await views.OpenAsync(session.Value, req.CallId ?? "", req.Server ?? "", req.Uri ?? "", ct);
            return result.Value is { } info ? Results.Json(info, ApiJsonContext.Default.McpViewInfo) : Problem(result);
        })
        .Produces<McpViewInfo>(200)
        .WithName("OpenMcpView");

        // POST /api/sessions/{id}/mcp-views/{viewId}/call: a tool call from the view, through the harness's ask.
        sessions.MapPost("/{id}/mcp-views/{viewId}/call", async (string id, string viewId, McpViewCallRequest req, SessionService sessionService, McpViewService views, HttpContext http, CancellationToken ct) =>
        {
            if (http.IsAgentRequest())
                return AgentsRefused();
            var session = await sessionService.GetSessionAsync(id);
            if (session.IsFailure)
                return session.Error.ToSessionApiResult();

            var result = await views.CallToolAsync(session.Value, viewId, req.Name ?? "", req.Arguments, ct);
            return result.Problem == McpViewProblem.None ? Results.Json(result.Value, ApiJsonContext.Default.JsonElement) : Problem(result);
        })
        .WithName("CallMcpViewTool");

        // POST /api/sessions/{id}/mcp-views/{viewId}/read: a resource the view reads from its server.
        sessions.MapPost("/{id}/mcp-views/{viewId}/read", async (string id, string viewId, McpViewReadRequest req, SessionService sessionService, McpViewService views, HttpContext http, CancellationToken ct) =>
        {
            if (http.IsAgentRequest())
                return AgentsRefused();
            var session = await sessionService.GetSessionAsync(id);
            if (session.IsFailure)
                return session.Error.ToSessionApiResult();

            var result = await views.ReadResourceAsync(session.Value, viewId, req.Uri ?? "", ct);
            return result.Problem == McpViewProblem.None ? Results.Json(result.Value, ApiJsonContext.Default.JsonElement) : Problem(result);
        })
        .WithName("ReadMcpViewResource");

        // The view itself, with or without the trailing slash. The more specific route wins over /pages/{pageId}.
        var pages = app.MapGroup(McpViewIds.PathPrefix)
            .AllowAnonymous()
            .WithTags("Pages")
            .ExcludeFromDescription();
        pages.MapMethods("/{viewId}", ["GET", "HEAD"], (string viewId, HttpContext http, IMcpViewStore store, CancellationToken ct)
            => ServeAsync(viewId, http, store, ct));

        return app;
    }

    /// <summary>
    /// The view's HTML under its policy (<see cref="McpViewDocuments.Policy"/>), never cached. The id, 128 random bits,
    /// is what it takes to open one, as with pages; the view's requests are the server's business, not Fleet's.
    /// </summary>
    private static async Task<IResult> ServeAsync(string viewId, HttpContext http, IMcpViewStore store, CancellationToken ct)
    {
        if (!McpViewIds.IsViewId(viewId)
            || await store.GetAsync(viewId, ct) is not { } view
            || await store.ReadHtmlAsync(viewId, ct) is not { } html)
        {
            return Results.NotFound();
        }

        var headers = http.Response.Headers;
        headers.ContentSecurityPolicy = McpViewDocuments.Policy(WithoutFleet(view.Domains, http.Request.Host.Value));
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";
        headers.CacheControl = "no-store";
        return Results.Bytes(html, "text/html; charset=utf-8");
    }

    /// <summary>A server can't give its view Fleet's own address: the view would reach Fleet's API from inside the frame.</summary>
    private static McpViewDomains WithoutFleet(McpViewDomains domains, string? fleetHost)
    {
        if (string.IsNullOrEmpty(fleetHost))
            return domains;
        bool IsFleet(string origin) => Uri.TryCreate(origin, UriKind.Absolute, out var uri)
            && string.Equals(uri.Authority, fleetHost, StringComparison.OrdinalIgnoreCase);
        return new McpViewDomains(
            [.. domains.Connect.Where(d => !IsFleet(d))],
            [.. domains.Resource.Where(d => !IsFleet(d))],
            [.. domains.BaseUri.Where(d => !IsFleet(d))]);
    }

    private static IResult AgentsRefused()
        => Results.Json(new ErrorResponse("Views from MCP tools are the user's."), ApiJsonContext.Default.ErrorResponse, statusCode: StatusCodes.Status403Forbidden);

    private static IResult Problem<T>(McpViewResult<T> result)
        => Results.Json(new ErrorResponse(result.Reason ?? "Fleet couldn't show the view."), ApiJsonContext.Default.ErrorResponse, statusCode: result.Problem switch
        {
            McpViewProblem.NotFound => StatusCodes.Status404NotFound,
            McpViewProblem.Invalid => StatusCodes.Status400BadRequest,
            _ => StatusCodes.Status409Conflict,
        });
}
#pragma warning restore IL2026
