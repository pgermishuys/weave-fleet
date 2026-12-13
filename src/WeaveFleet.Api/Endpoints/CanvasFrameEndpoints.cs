using Microsoft.AspNetCore.StaticFiles;
using WeaveFleet.Application.Canvases;

namespace WeaveFleet.Api.Endpoints;

#pragma warning disable IL2026 // RDG intercepts MapX calls in Web SDK projects making them trim-safe

/// <summary>
/// Serves the frame of a declared canvas kind at <c>/pages/kinds/{kind}/…</c>, like <see cref="PageEndpoints"/> serves a page: the same
/// sandbox, so the frame has no Fleet origin and no cookies, and sits outside sign-in for the same reason. The files are Fleet's own
/// (the package's), so there's nothing to guard; a kind that isn't declared is a 404. The more specific route wins over <c>/pages/{pageId}</c>.
/// </summary>
public static class CanvasFrameEndpoints
{
    private static readonly FileExtensionContentTypeProvider ContentTypes = new();

    public static IEndpointRouteBuilder MapCanvasFrameEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup($"{PageEndpoints.PathPrefix}/kinds")
            .AllowAnonymous()
            .WithTags("CanvasFrames")
            .ExcludeFromDescription();

        group.MapMethods("/{kind}", ["GET", "HEAD"], (string kind, HttpContext http)
            => http.Request.Path.Value?.EndsWith('/') == true
                ? Serve(kind, string.Empty, http)
                : Results.Redirect($"{PageEndpoints.PathPrefix}/kinds/{Uri.EscapeDataString(kind)}/{http.Request.QueryString}"))
            .WithName("CanvasFrameRoot");

        group.MapMethods("/{kind}/{**path}", ["GET", "HEAD"], (string kind, string? path, HttpContext http)
            => Serve(kind, path ?? string.Empty, http))
            .WithName("CanvasFrameFile");

        return app;
    }

    private static IResult Serve(string kind, string path, HttpContext http)
    {
        if (CanvasFrames.Read(kind, path) is not { } bytes)
            return Results.NotFound();

        var headers = http.Response.Headers;
        headers.ContentSecurityPolicy = PageEndpoints.Sandbox;
        headers.XContentTypeOptions = "nosniff";
        headers["Referrer-Policy"] = "no-referrer";
        headers.CacheControl = "no-cache";

        var name = path.Length == 0 ? "index.html" : path;
        return Results.Bytes(bytes, ContentTypes.TryGetContentType(name, out var type) ? type : "application/octet-stream");
    }
}
#pragma warning restore IL2026
