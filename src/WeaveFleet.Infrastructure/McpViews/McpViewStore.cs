using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using WeaveFleet.Application.McpViews;
using ViewIds = WeaveFleet.Application.McpViews.McpViewIds;

namespace WeaveFleet.Infrastructure.McpViews;

/// <summary>
/// Views under <c>{root}/{sessionId}/{viewId}.json</c> (what it is) and <c>.html</c> (the server's document), written
/// whole. A view too large to keep (<see cref="McpView.Kept"/> false) lives in memory only, the newest few, so it draws
/// while Fleet runs and a reopened session shows the text instead. Ids are checked before they touch the disk.
/// </summary>
internal sealed partial class McpViewStore(string root, ILogger<McpViewStore> logger) : IMcpViewStore
{
    private const int MaxInMemory = 16;

    private readonly ConcurrentDictionary<string, (McpView View, byte[] Html)> _unkept = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _unkeptOrder = new();

    /// <summary>View id → session folder, filled as views are saved and found.</summary>
    private readonly ConcurrentDictionary<string, string> _sessionOf = new(StringComparer.Ordinal);

    public async Task SaveAsync(McpView view, byte[] html, CancellationToken ct = default)
    {
        if (!view.Kept || !IsSafe(view.SessionId) || !ViewIds.IsViewId(view.ViewId))
        {
            _unkept[view.ViewId] = (view with { Kept = false }, html);
            _unkeptOrder.Enqueue(view.ViewId);
            while (_unkept.Count > MaxInMemory && _unkeptOrder.TryDequeue(out var oldest))
                _unkept.TryRemove(oldest, out _);
            return;
        }

        try
        {
            var folder = Path.Combine(root, view.SessionId);
            Directory.CreateDirectory(folder);
            var htmlFile = Path.Combine(folder, view.ViewId + ".html");
            await File.WriteAllBytesAsync(htmlFile + ".tmp", html, ct).ConfigureAwait(false);
            File.Move(htmlFile + ".tmp", htmlFile, overwrite: true);
            var json = JsonSerializer.SerializeToUtf8Bytes(view, McpViewStoreJsonContext.Default.McpView);
            var jsonFile = Path.Combine(folder, view.ViewId + ".json");
            await File.WriteAllBytesAsync(jsonFile + ".tmp", json, ct).ConfigureAwait(false);
            File.Move(jsonFile + ".tmp", jsonFile, overwrite: true);
            _sessionOf[view.ViewId] = view.SessionId;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Drawn now all the same; a reopened session shows the text.
            LogSaveFailed(logger, ex, view.SessionId);
            _unkept[view.ViewId] = (view with { Kept = false }, html);
            _unkeptOrder.Enqueue(view.ViewId);
        }
    }

    public async Task<McpView?> FindAsync(string sessionId, string callId, CancellationToken ct = default)
    {
        foreach (var (view, _) in _unkept.Values)
        {
            if (view.SessionId == sessionId && view.CallId == callId)
                return view;
        }

        if (!IsSafe(sessionId))
            return null;

        var folder = Path.Combine(root, sessionId);
        if (!Directory.Exists(folder))
            return null;

        foreach (var file in Directory.EnumerateFiles(folder, "*.json"))
        {
            if (await ReadViewAsync(file, ct).ConfigureAwait(false) is { } view && view.CallId == callId && view.SessionId == sessionId)
            {
                _sessionOf[view.ViewId] = sessionId;
                return view;
            }
        }

        return null;
    }

    public async Task<McpView?> GetAsync(string viewId, CancellationToken ct = default)
    {
        if (_unkept.TryGetValue(viewId, out var unkept))
            return unkept.View;
        return FileOf(viewId, ".json") is { } file ? await ReadViewAsync(file, ct).ConfigureAwait(false) : null;
    }

    public async Task<byte[]?> ReadHtmlAsync(string viewId, CancellationToken ct = default)
    {
        if (_unkept.TryGetValue(viewId, out var unkept))
            return unkept.Html;
        if (FileOf(viewId, ".html") is not { } file)
            return null;

        try
        {
            return await File.ReadAllBytesAsync(file, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public Task DeleteSessionAsync(string sessionId, CancellationToken ct = default)
    {
        foreach (var (id, entry) in _unkept)
        {
            if (entry.View.SessionId == sessionId)
                _unkept.TryRemove(id, out _);
        }

        if (!IsSafe(sessionId))
            return Task.CompletedTask;

        try
        {
            var folder = Path.Combine(root, sessionId);
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogDeleteFailed(logger, ex, sessionId);
        }

        foreach (var (id, session) in _sessionOf)
        {
            if (session == sessionId)
                _sessionOf.TryRemove(id, out _);
        }

        return Task.CompletedTask;
    }

    /// <summary>The view's file, looked up once per view id: views are few, and their sessions' folders are listed only on a miss.</summary>
    private string? FileOf(string viewId, string extension)
    {
        if (!ViewIds.IsViewId(viewId))
            return null;

        if (_sessionOf.TryGetValue(viewId, out var known))
        {
            var file = Path.Combine(root, known, viewId + extension);
            return File.Exists(file) ? file : null;
        }

        if (!Directory.Exists(root))
            return null;

        foreach (var folder in Directory.EnumerateDirectories(root))
        {
            var file = Path.Combine(folder, viewId + extension);
            if (File.Exists(file))
            {
                _sessionOf[viewId] = Path.GetFileName(folder);
                return file;
            }
        }

        return null;
    }

    private static async Task<McpView?> ReadViewAsync(string file, CancellationToken ct)
    {
        try
        {
            await using var stream = File.OpenRead(file);
            return await JsonSerializer.DeserializeAsync(stream, McpViewStoreJsonContext.Default.McpView, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static bool IsSafe(string sessionId) => SessionId().IsMatch(sessionId);

    [GeneratedRegex("^[A-Za-z0-9_-]{1,128}$", RegexOptions.CultureInvariant)]
    private static partial Regex SessionId();

    [LoggerMessage(Level = LogLevel.Warning, Message = "Couldn't save a view from an MCP tool for session {SessionId}")]
    private static partial void LogSaveFailed(ILogger logger, Exception exception, string sessionId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Couldn't delete the views kept for session {SessionId}")]
    private static partial void LogDeleteFailed(ILogger logger, Exception exception, string sessionId);
}

[JsonSerializable(typeof(McpView))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal sealed partial class McpViewStoreJsonContext : JsonSerializerContext;
