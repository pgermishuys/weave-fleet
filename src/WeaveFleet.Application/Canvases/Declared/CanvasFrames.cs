using System.Text;
using WeaveFleet.Application.Pages;

namespace WeaveFleet.Application.Canvases;

/// <summary>
/// The files a declared kind's frame loads (<c>/pages/kinds/{id}/…</c>): the package's own, from inside Fleet. An HTML file gets
/// Fleet's theme (<see cref="PageTheme"/>) and then the canvas SDK (<c>window.fleetCanvas</c>), so a package needs no client code.
/// </summary>
public static class CanvasFrames
{
    private static readonly byte[] SdkTag = Encoding.UTF8.GetBytes(
        "<script id=\"fleet-canvas\">" + Encoding.UTF8.GetString(CanvasPackage.ReadShippedFile("_sdk", "canvas-sdk.js")!) + "</script>\n");

    /// <summary>The file (<paramref name="path"/> empty means the package's frame page) as it's served, or null when the package has none.</summary>
    public static byte[]? Read(string kind, string path)
    {
        var package = CanvasPackage.Shipped.FirstOrDefault(p => p.Id == kind);
        if (package is null)
            return null;

        var file = path.Length == 0 ? package.Frame : path;
        // The manifest is Fleet's, not part of what the frame shows.
        if (file.Contains("..", StringComparison.Ordinal) || file.Contains('\\', StringComparison.Ordinal)
            || file.Equals("canvas.json", StringComparison.OrdinalIgnoreCase))
            return null;

        var bytes = CanvasPackage.ReadShippedFile(kind, file);
        return bytes is not null && PageTheme.Themes(file) ? WithSdk(PageTheme.Inject(bytes)) : bytes;
    }

    /// <summary>The SDK goes right after Fleet's page script, so it's there before the package's own scripts.</summary>
    private static byte[] WithSdk(byte[] html)
    {
        var text = Encoding.UTF8.GetString(html);
        var marker = text.IndexOf("id=\"fleet-page\"", StringComparison.Ordinal);
        var at = marker < 0 ? -1 : text.IndexOf("</script>", marker, StringComparison.Ordinal);
        if (at < 0)
            return html;

        var end = at + "</script>".Length;
        return Encoding.UTF8.GetBytes(string.Concat(text.AsSpan(0, end), "\n", Encoding.UTF8.GetString(SdkTag), text.AsSpan(end)));
    }
}
