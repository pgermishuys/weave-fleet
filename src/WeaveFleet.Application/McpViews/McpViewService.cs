using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using WeaveFleet.Application.Sessions;
using WeaveFleet.Domain.Entities;
using WeaveFleet.Domain.Harnesses;

namespace WeaveFleet.Application.McpViews;

public static partial class McpViewIds
{
    /// <summary>Where Fleet serves a view: <c>/pages/mcp/{viewId}/</c>, in the pages' sandbox.</summary>
    public const string PathPrefix = "/pages/mcp";

    public static string NewId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    public static bool IsViewId(string? id) => id is not null && ViewId().IsMatch(id);

    public static string PathOf(string viewId) => $"{PathPrefix}/{viewId}/";

    [GeneratedRegex("^[0-9a-f]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex ViewId();
}

/// <summary>Why Fleet can't answer about a view: the switch is off, there's no such view, or it can't be drawn or reached now.</summary>
public enum McpViewProblem
{
    None,
    TurnedOff,
    NotFound,
    Invalid,
    Unavailable,
}

/// <summary>An answer about a view, or the problem and its reason in words the card shows.</summary>
public sealed record McpViewResult<T>(T? Value, McpViewProblem Problem = McpViewProblem.None, string? Reason = null);

/// <summary>A view the card draws: where it's served, whether it's live, and whether Fleet kept a copy of it.</summary>
public sealed record McpViewInfo(string ViewId, string Path, string Server, bool Live, bool Kept, bool PrefersBorder);

/// <summary>
/// Views from MCP tools (MCP Apps, Settings → Labs). When a tool's result names a view, the card asks Fleet for it; Fleet
/// asks the session's harness for the server's <c>ui://</c> resource, keeps it, and serves it sandboxed. Fleet is a
/// relay, never an MCP client: the view's own tool calls go to the harness, which asks the user as it would for the
/// agent. A session that isn't running gets the copy Fleet kept, read only; Fleet never wakes it for a view.
/// </summary>
public sealed partial class McpViewService(
    McpViewsFeature feature,
    IMcpViewStore store,
    McpViewGate gate,
    InstanceTracker instances,
    TimeProvider time,
    ILogger<McpViewService> logger)
{
    private const int MaxNameLength = 512;
    private const int MaxUriLength = 4096;

    /// <summary>The view for the session's call <paramref name="callId"/>: the one Fleet kept, or the server's, fetched now.</summary>
    public async Task<McpViewResult<McpViewInfo>> OpenAsync(Session session, string callId, string server, string uri, CancellationToken ct)
    {
        if (!await feature.IsEnabledAsync().ConfigureAwait(false))
            return new McpViewResult<McpViewInfo>(default, McpViewProblem.TurnedOff, McpViewsFeature.TurnedOffMessage);
        if (string.IsNullOrWhiteSpace(callId) || callId.Length > MaxNameLength
            || string.IsNullOrWhiteSpace(server) || server.Length > MaxNameLength
            || !uri.StartsWith("ui://", StringComparison.Ordinal) || uri.Length > MaxUriLength)
        {
            return new McpViewResult<McpViewInfo>(default, McpViewProblem.Invalid, "That isn't a view Fleet can show.");
        }

        var instance = Running(session);
        if (await store.FindAsync(session.Id, callId, ct).ConfigureAwait(false) is { } kept && kept.Server == server && kept.Uri == uri)
            return new McpViewResult<McpViewInfo>(Info(kept, live: instance is not null));

        if (instance is null)
            return new McpViewResult<McpViewInfo>(default, McpViewProblem.Unavailable, "The session isn't running, and Fleet has no saved copy of this view.");

        JsonElement? read;
        try
        {
            read = await instance.ReadMcpViewResourceAsync(server, uri, ct).ConfigureAwait(false);
        }
        catch (McpViewRefusedException ex)
        {
            return new McpViewResult<McpViewInfo>(default, McpViewProblem.Unavailable, ex.Message);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            LogReadFailed(logger, ex, session.Id, server);
            return new McpViewResult<McpViewInfo>(default, McpViewProblem.Unavailable, "The harness didn't answer.");
        }

        if (read is not { } resource)
            return new McpViewResult<McpViewInfo>(default, McpViewProblem.Unavailable, "This session's harness can't hand Fleet a view.");

        var (document, problem) = McpViewDocuments.Read(resource, uri);
        if (document is null)
            return new McpViewResult<McpViewInfo>(default, McpViewProblem.Unavailable, problem!);

        var view = new McpView(
            McpViewIds.NewId(), session.Id, callId, server, uri, document.Domains, document.PrefersBorder,
            time.GetUtcNow(), Kept: document.Html.Length <= McpViewDocuments.MaxKeptBytes);
        await store.SaveAsync(view, document.Html, ct).ConfigureAwait(false);
        return new McpViewResult<McpViewInfo>(Info(view, live: true));
    }

    /// <summary>
    /// A call the view makes to its own server's tool, relayed to the harness, which asks the user first. A view whose
    /// session isn't running is a saved copy and can't call anything.
    /// </summary>
    public Task<McpViewResult<JsonElement>> CallToolAsync(Session session, string viewId, string name, JsonElement? arguments, CancellationToken ct)
        => RelayAsync(session, viewId, name, async (instance, view) =>
            await gate.AskFirstAsync(session, view.Server, name, arguments, ct).ConfigureAwait(false) is { } refused
                ? RefusedCall(refused)
                : await instance.CallMcpViewToolAsync(view.Server, name, arguments, ct).ConfigureAwait(false), ct);

    /// <summary>A call the user or Fleet refused, as the result a view expects: <c>isError</c> with the reason.</summary>
    private static JsonElement RefusedCall(string reason)
    {
        var result = new System.Text.Json.Nodes.JsonObject
        {
            ["isError"] = true,
            ["content"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["type"] = "text", ["text"] = reason }),
        };
        using var document = JsonDocument.Parse(result.ToJsonString());
        return document.RootElement.Clone();
    }

    /// <summary>A resource the view reads from its own server, relayed to the harness, which asks for any that isn't a <c>ui://</c> one.</summary>
    public Task<McpViewResult<JsonElement>> ReadResourceAsync(Session session, string viewId, string uri, CancellationToken ct)
        => RelayAsync(session, viewId, uri, (instance, view) => instance.ReadMcpViewResourceAsync(view.Server, uri, ct), ct);

    private async Task<McpViewResult<JsonElement>> RelayAsync(
        Session session, string viewId, string what, Func<IHarnessSession, McpView, Task<JsonElement?>> relay, CancellationToken ct)
    {
        if (!await feature.IsEnabledAsync().ConfigureAwait(false))
            return new McpViewResult<JsonElement>(default, McpViewProblem.TurnedOff, McpViewsFeature.TurnedOffMessage);
        if (string.IsNullOrWhiteSpace(what) || what.Length > MaxUriLength)
            return new McpViewResult<JsonElement>(default, McpViewProblem.Invalid, "The view's request names nothing Fleet can pass on.");
        if (!McpViewIds.IsViewId(viewId) || await store.GetAsync(viewId, ct).ConfigureAwait(false) is not { } view || view.SessionId != session.Id)
            return new McpViewResult<JsonElement>(default, McpViewProblem.NotFound, "Fleet has no such view in this session.");
        if (Running(session) is not { } instance)
            return new McpViewResult<JsonElement>(default, McpViewProblem.Unavailable, "This is a saved view: its session isn't running, so it can't call its server.");

        try
        {
            return await relay(instance, view).ConfigureAwait(false) is { } answer
                ? new McpViewResult<JsonElement>(answer)
                : new McpViewResult<JsonElement>(default, McpViewProblem.Unavailable, "This session's harness can't pass on a view's requests.");
        }
        catch (McpViewRefusedException ex)
        {
            return new McpViewResult<JsonElement>(default, McpViewProblem.Unavailable, ex.Message);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException || (ex is TaskCanceledException && !ct.IsCancellationRequested))
        {
            LogRelayFailed(logger, ex, session.Id, view.Server);
            return new McpViewResult<JsonElement>(default, McpViewProblem.Unavailable, "The harness didn't answer.");
        }
    }

    /// <summary>The session's harness while it runs in Fleet, or null: Fleet doesn't wake a session for a view.</summary>
    private IHarnessSession? Running(Session session)
        => string.IsNullOrEmpty(session.InstanceId) || instances.Get(session.InstanceId) is not { ProcessGone: false } instance ? null : instance;

    private static McpViewInfo Info(McpView view, bool live)
        => new(view.ViewId, McpViewIds.PathOf(view.ViewId), view.Server, live, view.Kept, view.PrefersBorder);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Couldn't read the view of MCP server {Server} for session {SessionId}")]
    private static partial void LogReadFailed(ILogger logger, Exception exception, string sessionId, string server);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Couldn't pass on a request from the view of MCP server {Server} in session {SessionId}")]
    private static partial void LogRelayFailed(ILogger logger, Exception exception, string sessionId, string server);
}
