using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WeaveFleet.Application.McpViews;

/// <summary>The domains a view's resource declares it loads from (<c>_meta.ui.csp</c> in MCP Apps), each list checked.</summary>
public sealed record McpViewDomains(
    IReadOnlyList<string> Connect,
    IReadOnlyList<string> Resource,
    IReadOnlyList<string> BaseUri)
{
    public static readonly McpViewDomains None = new([], [], []);
}

/// <summary>A view's HTML, what it may load, and whether it asked for a border, read from the server's resource.</summary>
public sealed record McpViewDocument(byte[] Html, McpViewDomains Domains, bool PrefersBorder);

/// <summary>
/// Reads the view out of a resource read (MCP's <c>{ "contents": [...] }</c>) and builds the policy it runs under. The
/// view gets no Fleet origin (the sandbox) and reaches only the domains its server declared: none by default, never
/// Fleet's own, and no frames inside it. Scripts and styles may be inline, as MCP Apps views are built.
/// </summary>
public static partial class McpViewDocuments
{
    /// <summary>The MCP Apps type of a view. Plain <c>text/html</c> is taken too.</summary>
    public const string MimeType = "text/html;profile=mcp-app";

    /// <summary>The largest view Fleet saves for a reopened session; a larger one is drawn only while Fleet runs.</summary>
    public const int MaxKeptBytes = 1024 * 1024;

    /// <summary>The largest view Fleet draws at all.</summary>
    public const int MaxBytes = 5 * 1024 * 1024;

    private const int MaxDomains = 32;

    /// <summary>The view in <paramref name="read"/>, or the reason there's none to show.</summary>
    public static (McpViewDocument? Document, string? Problem) Read(JsonElement read, string uri)
    {
        if (read.ValueKind != JsonValueKind.Object
            || !read.TryGetProperty("contents", out var contents)
            || contents.ValueKind != JsonValueKind.Array)
        {
            return (null, "The server sent no view.");
        }

        JsonElement? chosen = null;
        foreach (var item in contents.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !IsHtml(String(item, "mimeType")))
                continue;
            if (chosen is null || String(item, "uri") == uri)
                chosen = item;
        }

        if (chosen is not { } content)
            return (null, "The server's view isn't a page Fleet can show.");

        byte[] html;
        if (String(content, "text") is { } text)
        {
            html = Encoding.UTF8.GetBytes(text);
        }
        else if (String(content, "blob") is { } blob)
        {
            try
            {
                html = Convert.FromBase64String(blob);
            }
            catch (FormatException)
            {
                return (null, "The server's view couldn't be read.");
            }
        }
        else
        {
            return (null, "The server's view is empty.");
        }

        if (html.Length > MaxBytes)
            return (null, "The server's view is too large to show (over 5 MB).");

        var ui = content.TryGetProperty("_meta", out var meta) && meta.ValueKind == JsonValueKind.Object
                 && meta.TryGetProperty("ui", out var u) && u.ValueKind == JsonValueKind.Object
            ? u
            : default;
        var csp = ui.ValueKind == JsonValueKind.Object && ui.TryGetProperty("csp", out var c) && c.ValueKind == JsonValueKind.Object ? c : default;
        var domains = new McpViewDomains(Domains(csp, "connectDomains"), Domains(csp, "resourceDomains"), Domains(csp, "baseUriDomains"));
        var border = ui.ValueKind == JsonValueKind.Object && ui.TryGetProperty("prefersBorder", out var b) && b.ValueKind == JsonValueKind.True;
        return (new McpViewDocument(html, domains, border), null);
    }

    /// <summary>
    /// The <c>Content-Security-Policy</c> a view is served with: Fleet's sandbox (scripts and forms, an opaque origin)
    /// and the domains its server declared. Nothing is loaded from Fleet itself: there is no <c>'self'</c>.
    /// </summary>
    public static string Policy(McpViewDomains domains)
    {
        var resources = domains.Resource.Count > 0 ? " " + string.Join(' ', domains.Resource) : string.Empty;
        return string.Join("; ",
            "sandbox allow-scripts allow-forms",
            "default-src 'none'",
            $"script-src 'unsafe-inline'{resources}",
            $"style-src 'unsafe-inline'{resources}",
            $"img-src data: blob:{resources}",
            $"font-src data:{resources}",
            $"media-src data: blob:{resources}",
            $"connect-src {(domains.Connect.Count > 0 ? string.Join(' ', domains.Connect) : "'none'")}",
            "frame-src 'none'",
            "object-src 'none'",
            "form-action 'none'",
            $"base-uri {(domains.BaseUri.Count > 0 ? string.Join(' ', domains.BaseUri) : "'none'")}");
    }

    private static bool IsHtml(string? mimeType)
    {
        if (mimeType is null)
            return false;
        var essence = mimeType.Split(';')[0].Trim();
        return essence.Equals("text/html", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The origins in <paramref name="csp"/>'s <paramref name="name"/> that are plain origins: a scheme Fleet allows, a host
    /// (optionally <c>*.</c>) and a port. Anything else, a keyword or a second directive smuggled in, is dropped.
    /// </summary>
    private static List<string> Domains(JsonElement csp, string name)
    {
        if (csp.ValueKind != JsonValueKind.Object || !csp.TryGetProperty(name, out var list) || list.ValueKind != JsonValueKind.Array)
            return [];

        var domains = new List<string>();
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { } origin && Origin().IsMatch(origin)
                && !domains.Contains(origin, StringComparer.OrdinalIgnoreCase))
            {
                domains.Add(origin);
            }

            if (domains.Count == MaxDomains)
                break;
        }

        return domains;
    }

    private static string? String(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    [GeneratedRegex(@"^(https|wss|http|ws)://(\*\.)?[A-Za-z0-9-]+(\.[A-Za-z0-9-]+)*(:[0-9]{1,5})?$", RegexOptions.CultureInvariant)]
    private static partial Regex Origin();
}
