namespace WeaveFleet.Application.McpViews;

/// <summary>
/// A view an MCP tool returned, as Fleet keeps it: whose call it drew under, which server's resource it is, what it may
/// load, and whether Fleet saved a copy (<see cref="Kept"/>, at most <see cref="McpViewDocuments.MaxKeptBytes"/>) that a reopened
/// session shows. <see cref="ViewId"/> is 128 random bits, the address the frame loads.
/// </summary>
public sealed record McpView(
    string ViewId,
    string SessionId,
    string CallId,
    string Server,
    string Uri,
    McpViewDomains Domains,
    bool PrefersBorder,
    DateTimeOffset FetchedAt,
    bool Kept);

/// <summary>Where views are kept: small ones on disk with the session, larger ones in memory while Fleet runs.</summary>
public interface IMcpViewStore
{
    /// <summary>Keeps <paramref name="html"/> as <paramref name="view"/>, on disk when it's <see cref="McpView.Kept"/>.</summary>
    Task SaveAsync(McpView view, byte[] html, CancellationToken ct = default);

    /// <summary>The view drawn under the session's call <paramref name="callId"/>, or null when Fleet has none.</summary>
    Task<McpView?> FindAsync(string sessionId, string callId, CancellationToken ct = default);

    /// <summary>The view with this id, or null.</summary>
    Task<McpView?> GetAsync(string viewId, CancellationToken ct = default);

    /// <summary>The view's HTML, or null.</summary>
    Task<byte[]?> ReadHtmlAsync(string viewId, CancellationToken ct = default);

    /// <summary>Deletes every view the session kept, once the session is gone.</summary>
    Task DeleteSessionAsync(string sessionId, CancellationToken ct = default);
}
