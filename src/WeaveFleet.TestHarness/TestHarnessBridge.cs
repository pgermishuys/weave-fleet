using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using WeaveFleet.Application.Canvases;
using WeaveFleet.Application.Sessions;

namespace WeaveFleet.TestHarness;

/// <summary>
/// One Fleet tool the scripted agent calls during a turn: <c>fleet_page_show</c>, <c>fleet_app_start</c>,
/// <c>fleet_canvas_focus</c> and the like. <see cref="ArgsJson"/> holds the tool's arguments as the model would send them
/// (<c>{"path":"…","placement":"tab"}</c>); the bridge adds the harness session id and the call id.
/// </summary>
public sealed record FleetToolCall(string ToolName, string ArgsJson = "{}", string? CallId = null)
{
    /// <summary>The call id, fixed when the scenario is written so a test can name it.</summary>
    public string Id { get; } = CallId ?? $"call-{Guid.NewGuid():N}";
}

/// <summary>
/// What a harness process has to be to call Fleet's tools: a bridge token Fleet knows, and a session it can place.
/// The test harness stands in for one, so a scripted turn reaches Fleet's real <c>/api/bridge/canvas/*</c> endpoints the way
/// OpenCode 2's plugin or Claude Code's MCP server does: loopback HTTP with <c>Authorization: Bearer {token}</c> and the
/// harness's own session id (here, Fleet's own). Test-only: this project is only referenced by test hosts.
/// </summary>
public sealed class TestHarnessBridge
{
    /// <summary>The token the test harness "process" holds.</summary>
    public const string Token = "test-harness-bridge-token";

    /// <summary>In a <c>canvasId</c> argument: the canvas with this title, found the way a model finds it, from the list.</summary>
    public const string TitlePrefix = "title:";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };

    private readonly ConcurrentDictionary<string, string> _owners = new(StringComparer.Ordinal);

    /// <summary>Where Fleet listens, once the host is up (e.g. <c>http://127.0.0.1:54321</c>).</summary>
    public string? BaseUrl { get; set; }

    /// <summary>What Fleet answered each call, by call id: the text the model read, for a test to check against.</summary>
    public ConcurrentDictionary<string, JsonObject> Answers { get; } = new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonObject>> _answered = new(StringComparer.Ordinal);

    /// <summary>Completes when Fleet has answered the call with this id (a signal to wait on, not a timer).</summary>
    public Task<JsonObject> WaitForAnswerAsync(string callId)
        => _answered.GetOrAdd(callId, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

    internal void Register(string fleetSessionId, string? ownerUserId)
        => _owners[fleetSessionId] = string.IsNullOrWhiteSpace(ownerUserId) ? "local-user" : ownerUserId;

    internal string? OwnerOf(string fleetSessionId) => _owners.GetValueOrDefault(fleetSessionId);

    /// <summary>Registers what Fleet needs to place the harness's tool calls. Call once per test host.</summary>
    public void AddTo(IServiceCollection services)
    {
        services.AddSingleton<IHarnessCanvasCallerResolver>(new Resolver(this));
        services.AddSingleton<IHarnessBridgeTokens>(new Tokens());
    }

    /// <summary>The bridge route a tool posts to, or null for a tool the test harness doesn't script.</summary>
    internal static string? RouteOf(string toolName) => toolName switch
    {
        "fleet_canvas_list" => "/api/bridge/canvas/list",
        "fleet_canvas_read" => "/api/bridge/canvas/read",
        "fleet_canvas_focus" => "/api/bridge/canvas/focus",
        "fleet_canvas_kinds" => "/api/bridge/canvas/kinds",
        "fleet_canvas_open" => "/api/bridge/canvas/open",
        "fleet_canvas_write" => "/api/bridge/canvas/write",
        "fleet_canvas_act" => "/api/bridge/canvas/act",
        "fleet_app_start" => "/api/bridge/canvas/app-start",
        "fleet_browser_open" => "/api/bridge/canvas/browser-open",
        "fleet_browser_screenshot" => "/api/bridge/canvas/screenshot",
        "fleet_page_show" => "/api/bridge/canvas/page-show",
        "fleet_walkthrough_show" => "/api/bridge/canvas/walkthrough-show",
        _ => null,
    };

    /// <summary>
    /// Calls the tool as the session, and for a page that waits for a pick, keeps asking until the user has answered (the
    /// plugin's loop). Returns Fleet's answer: <c>{title, output, metadata}</c>, or the error text and its status code.
    /// </summary>
    [UnconditionalSuppressMessage("AOT", "IL2026", Justification = "Test infrastructure only")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Test infrastructure only")]
    internal async Task<(JsonObject? Answer, string? Error)> CallAsync(FleetToolCall call, string fleetSessionId, CancellationToken ct)
    {
        var route = RouteOf(call.ToolName) ?? throw new InvalidOperationException($"The test harness doesn't script {call.ToolName}.");
        var baseUrl = BaseUrl ?? throw new InvalidOperationException("TestHarnessBridge.BaseUrl isn't set: the host hasn't started.");

        var body = JsonNode.Parse(call.ArgsJson)?.AsObject() ?? new JsonObject();
        body["harnessSessionId"] = fleetSessionId;
        body["callId"] = call.Id;

        // "title:Pricing mockup" stands for the id a model would read off fleet_canvas_list's answer.
        if (body["canvasId"]?.GetValue<string>() is { } named && named.StartsWith(TitlePrefix, StringComparison.Ordinal))
        {
            var list = new JsonObject { ["harnessSessionId"] = fleetSessionId };
            var (listed, listError) = await PostAsync(baseUrl + "/api/bridge/canvas/list", list, ct).ConfigureAwait(false);
            var title = named[TitlePrefix.Length..];
            var id = listed?["output"]?.GetValue<string>()?.Split('\n')
                .Select(line => System.Text.RegularExpressions.Regex.Match(line, "^(\\S+) \\S+ \"(.*)\" v\\d+$"))
                .FirstOrDefault(m => m.Success && m.Groups[2].Value == title)?.Groups[1].Value;
            if (id is null)
                return (null, listError ?? $"No canvas titled \"{title}\" in: {listed?["output"]}");
            body["canvasId"] = id;
        }

        var (answer, error) = await PostAsync(baseUrl + route, body, ct).ConfigureAwait(false);
        // An action that asks the user first holds each round, and the plugin calls the same tool again until they answer.
        while (answer is not null && call.ToolName == "fleet_canvas_act"
               && answer["metadata"]?["choice"]?["waiting"]?.GetValue<bool>() == true)
            (answer, error) = await PostAsync(baseUrl + route, body, ct).ConfigureAwait(false);

        while (answer is not null
               && answer["metadata"]?["choice"]?["waiting"]?.GetValue<bool>() == true
               && answer["metadata"]?["canvasId"]?.GetValue<string>() is { } canvasId)
        {
            var round = new JsonObject { ["harnessSessionId"] = fleetSessionId, ["callId"] = call.Id, ["canvasId"] = canvasId };
            var (next, nextError) = await PostAsync(baseUrl + "/api/bridge/canvas/page-choice", round, ct).ConfigureAwait(false);
            if (next is null)
                return (null, nextError);
            if (next["metadata"]?["choice"]?["waiting"]?.GetValue<bool>() != true)
                answer = next;
        }

        if (answer is not null)
        {
            Answers[call.Id] = answer;
            _answered.GetOrAdd(call.Id, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult(answer);
        }
        return (answer, error);
    }

    private static async Task<(JsonObject? Answer, string? Error)> PostAsync(string url, JsonObject body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        using var response = await Http.SendAsync(request, ct).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return (null, $"{(int)response.StatusCode}: {text}");
        return (JsonNode.Parse(text)?.AsObject(), null);
    }

    private sealed class Resolver(TestHarnessBridge bridge) : IHarnessCanvasCallerResolver
    {
        public Task<HarnessCanvasCaller?> ResolveAsync(string bridgeToken, string harnessSessionId, CancellationToken ct = default)
            => Task.FromResult(
                bridgeToken == Token && bridge.OwnerOf(harnessSessionId) is { } owner
                    ? new HarnessCanvasCaller(harnessSessionId, owner)
                    : null);
    }

    private sealed class Tokens : IHarnessBridgeTokens
    {
        public bool IsKnown(string bridgeToken) => bridgeToken == Token;
    }
}
