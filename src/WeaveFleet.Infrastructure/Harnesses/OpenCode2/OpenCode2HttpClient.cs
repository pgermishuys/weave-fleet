using WeaveFleet.Domain.Common;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using WeaveFleet.Application.Harnesses;
using WeaveFleet.Domain.Harnesses;

namespace WeaveFleet.Infrastructure.Harnesses.OpenCode2;

/// <summary>
/// The parts of OpenCode 2's server API (<c>/api/…</c>) Fleet uses. One per server; the caller sets the base
/// address and Basic auth on both clients.
/// </summary>
/// <param name="http">For requests; has a timeout.</param>
/// <param name="events">For the event stream; no timeout, since the stream stays open.</param>
internal sealed partial class OpenCode2HttpClient(HttpClient http, HttpClient events, ILogger<OpenCode2HttpClient> logger) : IDisposable
{
    /// <summary>
    /// Hides V2's built-in browser tools (<c>opencode.browser</c>). They only work while a desktop app is attached as
    /// the session's browser, and nothing in Fleet attaches, yet 2.0.18 lists them in every session's Code Mode catalog
    /// (about 1,000 tokens) and a call tells the agent to open the desktop app. Later versions hide them until something
    /// attaches, but Fleet's allow-everything rule would show them again. V2 drops a tool that's denied for every
    /// resource from what the model is offered, and a subagent's session follows its parent's rules.
    /// </summary>
    internal static readonly OpenCode2PermissionRule DenyBrowser =
        new() { Action = "browser", Resource = "*", Effect = "deny" };

    /// <summary>
    /// Every V2 session Fleet creates allows everything, the way Fleet runs OpenCode (1.x) headless: nobody is
    /// there to answer a permission prompt. The session's rules win over an <c>ask</c> in the user's config. V2 applies
    /// the last rule that matches, so <see cref="DenyBrowser"/> goes after the allow.
    /// </summary>
    internal static readonly IReadOnlyList<OpenCode2PermissionRule> AllowAll =
        [new OpenCode2PermissionRule { Action = "*", Resource = "*", Effect = "allow" }, DenyBrowser];

    /// <summary>
    /// Hides the workflow step tool. V2 applies the last rule that matches, and drops a tool that's denied for every
    /// resource from what the model is offered, so the deny goes after <see cref="AllowAll"/>.
    /// </summary>
    internal static readonly OpenCode2PermissionRule DenyStepTool =
        new() { Action = WeaveFleet.Application.Workflows.FleetWorkflows.StepTool, Resource = "*", Effect = "deny" };

    /// <summary>
    /// The rules for a session at permission <paramref name="level"/>: <see cref="AllowAll"/> at
    /// <see cref="PermissionLevels.All"/>; otherwise everything asks but reading (and editing, at
    /// <see cref="PermissionLevels.Edits"/>), and Fleet answers each ask for the session's level. V2 applies the last
    /// rule that matches, so the ask for everything goes first and the denies (<see cref="DenyBrowser"/>, the step
    /// tool's) last.
    /// </summary>
    internal static IReadOnlyList<OpenCode2PermissionRule> RulesFor(string level, bool hideStepTool, bool readOnly = false)
    {
        // A read-only run (Dreaming): the reading tools run, every other tool asks and Fleet refuses what the read-only policy
        // doesn't allow (PermissionPolicy.DecideReadOnly). Fleet's own tools are plugin tools V2 never asks about, so they
        // are denied (V2 drops a denied tool from what the model is offered), except fleet_session_read, which goes after.
        List<OpenCode2PermissionRule> rules = readOnly
            ? [new OpenCode2PermissionRule { Action = "*", Resource = "*", Effect = "ask" },
               .. PermissionKinds.AllowedWithoutAsking.Where(action => action != "fleet_*").Select(Allow),
               new OpenCode2PermissionRule { Action = "fleet_*", Resource = "*", Effect = "deny" },
               Allow(PermissionPolicy.ReadOnlyFleetTool),
               DenyBrowser]
            : level == PermissionLevels.All
            ? [.. AllowAll]
            : [new OpenCode2PermissionRule { Action = "*", Resource = "*", Effect = "ask" },
               .. PermissionKinds.AllowedWithoutAsking.Select(Allow),
               .. (level == PermissionLevels.Edits ? EditActions.Select(Allow) : []),
               DenyBrowser];
        if (hideStepTool)
            rules.Add(DenyStepTool);
        return rules;

        static OpenCode2PermissionRule Allow(string action) => new() { Action = action, Resource = "*", Effect = "allow" };
    }

    /// <summary>Shows the browser tools again while Fleet is attached as the session's browser; it goes after <see cref="DenyBrowser"/>.</summary>
    internal static readonly OpenCode2PermissionRule AllowBrowser =
        new() { Action = "browser", Resource = "*", Effect = "allow" };

    /// <summary>
    /// <paramref name="rules"/> with the browser's rules where they belong. Detached, <see cref="DenyBrowser"/> goes after
    /// everything else, so the tools stay hidden. Attached (Fleet is the session's browser), there is no deny, only
    /// <see cref="AllowBrowser"/>: OpenCode 2.4's browser plugin refuses any call that a browser deny other than its own
    /// grant covers, wherever the deny sits, and a 2.3 server shows and allows the tools on the allow alone. Every other
    /// rule stays as it is, in order.
    /// </summary>
    internal static List<OpenCode2PermissionRule> WithBrowser(IEnumerable<OpenCode2PermissionRule> rules, bool attached)
    {
        List<OpenCode2PermissionRule> result = [.. rules.Where(rule => rule != DenyBrowser && rule != AllowBrowser)];
        result.Add(attached ? AllowBrowser : DenyBrowser);
        return result;
    }

    /// <summary>Whether Fleet's browser is attached to a session with <paramref name="rules"/>.</summary>
    internal static bool BrowserAllowed(IEnumerable<OpenCode2PermissionRule>? rules)
        => rules?.Contains(AllowBrowser) == true;

    private static readonly string[] EditActions = ["edit", "write", "patch", "apply_patch", "multiedit", "move"];

    /// <summary><see cref="AllowAll"/>, then <see cref="DenyStepTool"/>: every session on a server with workflows on that isn't a step.</summary>
    internal static readonly IReadOnlyList<OpenCode2PermissionRule> AllowAllButStepTool = [.. AllowAll, DenyStepTool];

    /// <summary>
    /// Calls <paramref name="method"/> of the browser plugin's RPC (<c>POST /api/rpc/experimental.browser/{method}</c>)
    /// in <paramref name="directory"/> and returns its output, or null when it has none. <paramref name="longLived"/>
    /// uses the client without a timeout, for <c>attach</c>, which stays pending for the attachment's life.
    /// </summary>
    public async Task<JsonNode?> BrowserRpcAsync(string method, string directory, JsonObject input, bool longLived, CancellationToken ct)
    {
        using var content = new StringContent(new JsonObject { ["input"] = input }.ToJsonString(), System.Text.Encoding.UTF8, "application/json");
        using var response = await (longLived ? events : http).PostAsync(
            $"api/rpc/{OpenCode2BrowserAttachments.RpcId}/{Uri.EscapeDataString(method)}?{LocationQuery(directory)}", content, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, $"call the browser plugin's {method}", ct).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text) is JsonObject reply && reply.TryGetPropertyValue("output", out var output) ? output : null;
    }

    /// <summary>
    /// Reads a resource of MCP server <paramref name="server"/> for a view in the session (<c>POST
    /// /api/experimental/mcp/{server}/app/resource</c>, 2.5.0 and later with the <c>mcp_apps</c> flag): MCP's read result,
    /// <c>{ "contents": [...] }</c>. A refusal (the server isn't connected, the flag is off, the user said no) throws
    /// <see cref="McpViewRefusedException"/> with V2's reason. Waits without a timeout: a resource other than the view's
    /// own asks the user first.
    /// </summary>
    public async Task<JsonElement> ReadMcpAppResourceAsync(string server, string directory, string sessionId, string uri, CancellationToken ct)
    {
        var body = new JsonObject { ["sessionID"] = sessionId, ["uri"] = uri };
        return await McpAppAsync(server, "resource", directory, body, "read the view", ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Calls tool <paramref name="name"/> of MCP server <paramref name="server"/> for a view in the session (<c>POST
    /// /api/experimental/mcp/{server}/app/call</c>): V2 asks the user as it would for the model's call, and runs only a
    /// tool the server lets its view call. Returns MCP's call result; a refused or failed call comes back with
    /// <c>isError</c>. Waits without a timeout, for the user's answer.
    /// </summary>
    public async Task<JsonElement> CallMcpAppAsync(string server, string directory, string sessionId, string name, JsonElement? arguments, CancellationToken ct)
    {
        var body = new JsonObject { ["sessionID"] = sessionId, ["name"] = name };
        if (arguments is { ValueKind: JsonValueKind.Object } args)
            body["arguments"] = JsonNode.Parse(args.GetRawText());
        try
        {
            return await McpAppAsync(server, "call", directory, body, "call the view's tool", ct).ConfigureAwait(false);
        }
        catch (McpViewRefusedException ex)
        {
            // The view expects a result either way; V2 answers a refusal of the call itself as one too.
            var refused = new JsonObject { ["isError"] = true, ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = ex.Message }) };
            using var document = JsonDocument.Parse(refused.ToJsonString());
            return document.RootElement.Clone();
        }
    }

    private async Task<JsonElement> McpAppAsync(string server, string route, string directory, JsonObject body, string action, CancellationToken ct)
    {
        using var content = new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json");
        using var response = await events.PostAsync(
            $"api/experimental/mcp/{Uri.EscapeDataString(server)}/app/{route}?{LocationQuery(directory)}", content, ct).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var reason = ReadableBody(text);
            throw new McpViewRefusedException(response.StatusCode == HttpStatusCode.NotFound && reason.Length == 0
                ? $"The {server} server isn't connected."
                : reason.Length > 300 ? TextCut.Head(reason, 300) : reason.Length > 0 ? reason : $"OpenCode 2 couldn't {action}.");
        }

        using var reply = JsonDocument.Parse(text);
        return reply.RootElement.TryGetProperty("data", out var data) ? data.Clone() : reply.RootElement.Clone();
    }

    public Task<OpenCode2ServerInfo?> GetInfoAsync(CancellationToken ct)
        => http.GetFromJsonAsync("api/info", OpenCode2JsonContext.Default.OpenCode2ServerInfo, ct);

    /// <param name="hideStepTool">The server has the workflow step tool and the session isn't a step.</param>
    public async Task<OpenCode2SessionInfo> CreateSessionAsync(string directory, CancellationToken ct, bool hideStepTool = false)
    {
        using var response = await http.PostAsJsonAsync(
            "api/session",
            new OpenCode2CreateSessionRequest
            {
                Location = new OpenCode2Location { Directory = directory },
                Permissions = hideStepTool ? AllowAllButStepTool : AllowAll,
            },
            OpenCode2JsonContext.Default.OpenCode2CreateSessionRequest,
            ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "create a session", ct).ConfigureAwait(false);

        var body = await response.Content.ReadFromJsonAsync(
            OpenCode2JsonContext.Default.OpenCode2EnvelopeOpenCode2SessionInfo, ct).ConfigureAwait(false);
        return body?.Data is { Id: { Length: > 0 } } session
            ? session
            : throw new InvalidOperationException("OpenCode 2 created a session but didn't say its id.");
    }

    /// <summary>The session, or <see langword="null"/> when this server's database has no session <paramref name="sessionId"/>.</summary>
    public async Task<OpenCode2SessionInfo?> GetSessionAsync(string sessionId, CancellationToken ct)
    {
        using var response = await http.GetAsync($"api/session/{Uri.EscapeDataString(sessionId)}", ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        await EnsureSuccessAsync(response, "read the session", ct).ConfigureAwait(false);

        var body = await response.Content.ReadFromJsonAsync(
            OpenCode2JsonContext.Default.OpenCode2EnvelopeOpenCode2SessionInfo, ct).ConfigureAwait(false);
        return body?.Data;
    }

    /// <summary>Replaces the session's permission rules.</summary>
    public async Task SetPermissionsAsync(string sessionId, IReadOnlyList<OpenCode2PermissionRule> permissions, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Patch, $"api/session/{Uri.EscapeDataString(sessionId)}")
        {
            Content = JsonContent.Create(
                new OpenCode2SessionUpdateRequest { Permissions = permissions },
                OpenCode2JsonContext.Default.OpenCode2SessionUpdateRequest),
        };
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "change the session's permissions", ct).ConfigureAwait(false);
    }

    /// <param name="delivery">One of <see cref="OpenCode2Deliveries"/>; <see langword="null"/> leaves it to V2, which steers.</param>
    /// <remarks>A steered prompt is marked in its metadata, so history can say it went into a running turn.</remarks>
    public async Task PromptAsync(
        string sessionId,
        string text,
        string? messageId,
        IReadOnlyList<OpenCode2PromptFile>? files,
        string? delivery,
        CancellationToken ct,
        IReadOnlyList<OpenCode2PromptSkill>? skills = null)
    {
        using var response = await http.PostAsJsonAsync(
            $"api/session/{Uri.EscapeDataString(sessionId)}/prompt",
            new OpenCode2PromptRequest
            {
                Id = messageId,
                Text = text,
                Files = files is { Count: > 0 } ? files : null,
                Skills = skills is { Count: > 0 } ? skills : null,
                Delivery = delivery,
                Metadata = delivery == OpenCode2Deliveries.Steer ? new OpenCode2PromptMetadata { FleetDelivery = delivery } : null,
            },
            OpenCode2JsonContext.Default.OpenCode2PromptRequest,
            ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "send the prompt", ct).ConfigureAwait(false);
    }

    public async Task InterruptAsync(string sessionId, CancellationToken ct)
    {
        using var content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
        using var response = await http.PostAsync(
            $"api/session/{Uri.EscapeDataString(sessionId)}/interrupt", content, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "interrupt the session", ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Asks V2 to compact the session's context. V2 takes it into the session's inbox and answers at once; the
    /// compaction's progress arrives as <c>session.compaction.*</c> events.
    /// </summary>
    public async Task CompactAsync(string sessionId, CancellationToken ct)
    {
        using var content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
        using var response = await http.PostAsync(
            $"api/session/{Uri.EscapeDataString(sessionId)}/compact", content, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "compact the session", ct).ConfigureAwait(false);
    }

    /// <summary>
    /// What fills the session's context, from V2's experimental <c>context/usage</c> (2.5.0 and later) and, for who wrote
    /// the chat, <c>context/raw</c>. Null for a V2 without the route (404, 405) or that answers something else:
    /// Fleet then estimates. A failed or unreadable answer is the same, so a change in an experimental route can't
    /// break the popover.
    /// </summary>
    public async Task<ContextSplit?> GetContextSplitAsync(string sessionId, CancellationToken ct)
    {
        var id = Uri.EscapeDataString(sessionId);
        using var usage = await GetJsonOrNullAsync($"api/experimental/session/{id}/context/usage?topItems=20", ct).ConfigureAwait(false);
        if (usage is null)
            return null;

        // Only the roles are wanted, so the text stays out (the default).
        using var raw = await GetJsonOrNullAsync($"api/experimental/session/{id}/context/raw", ct).ConfigureAwait(false);
        return OpenCode2ContextSplits.From(usage.RootElement, raw?.RootElement);
    }

    private async Task<JsonDocument?> GetJsonOrNullAsync(string url, CancellationToken ct)
    {
        try
        {
            using var response = await http.GetAsync(url, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;
            return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    public async Task DeleteSessionAsync(string sessionId, CancellationToken ct)
    {
        using var response = await http.DeleteAsync($"api/session/{Uri.EscapeDataString(sessionId)}", ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.NotFound)
            await EnsureSuccessAsync(response, "delete the session", ct).ConfigureAwait(false);
    }

    /// <summary>
    /// One page of the session's messages, newest first. <paramref name="cursor"/> is a page's <c>cursor.next</c>,
    /// for the page of older messages after it.
    /// </summary>
    public async Task<OpenCode2MessagePage> GetMessagesAsync(string sessionId, int? limit, string? cursor, CancellationToken ct)
    {
        var query = new List<string>();
        if (limit is { } n)
            query.Add($"limit={n}");
        // V2 takes either an order or a cursor; newest first is its order for a first page.
        query.Add(cursor is null ? "order=desc" : $"cursor={Uri.EscapeDataString(cursor)}");

        using var response = await http.GetAsync(
            $"api/session/{Uri.EscapeDataString(sessionId)}/message?{string.Join('&', query)}", ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "read the session's messages", ct).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync(OpenCode2JsonContext.Default.OpenCode2MessagePage, ct).ConfigureAwait(false)
            ?? new OpenCode2MessagePage();
    }

    /// <summary>The inputs waiting in the session's inbox: prompts V2 hasn't taken into the conversation yet.</summary>
    public async Task<IReadOnlyList<OpenCode2InboxItem>> GetInboxAsync(string sessionId, CancellationToken ct)
    {
        using var response = await http.GetAsync($"api/session/{Uri.EscapeDataString(sessionId)}/inbox", ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "read the session's inbox", ct).ConfigureAwait(false);
        var page = await response.Content.ReadFromJsonAsync(OpenCode2JsonContext.Default.OpenCode2InboxPage, ct).ConfigureAwait(false);
        return page?.Data ?? [];
    }

    /// <summary>The session's forms waiting for an answer (the question tool asks with a form).</summary>
    public async Task<IReadOnlyList<OpenCode2Form>> GetFormsAsync(string sessionId, CancellationToken ct)
    {
        var body = await http.GetFromJsonAsync(
            $"api/session/{Uri.EscapeDataString(sessionId)}/form",
            OpenCode2JsonContext.Default.OpenCode2EnvelopeListOpenCode2Form,
            ct).ConfigureAwait(false);
        return body?.Data ?? [];
    }

    /// <summary>
    /// The session's permission requests waiting for an answer (<c>GET /api/session/{id}/permission</c>), each as V2's
    /// <c>permission.asked</c> carries it. Null when this V2 has no such route.
    /// </summary>
    public async Task<IReadOnlyList<JsonElement>?> GetPermissionsAsync(string sessionId, CancellationToken ct)
    {
        using var response = await http.GetAsync($"api/session/{Uri.EscapeDataString(sessionId)}/permission", ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            return null;
        using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false), cancellationToken: ct).ConfigureAwait(false);
        return document.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array
            ? [.. data.EnumerateArray().Select(item => item.Clone())]
            : null;
    }

    public async Task ReplyToFormAsync(string sessionId, string formId, Dictionary<string, JsonElement> answer, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync(
            $"api/session/{Uri.EscapeDataString(sessionId)}/form/{Uri.EscapeDataString(formId)}/reply",
            new OpenCode2FormReply { Answer = answer },
            OpenCode2JsonContext.Default.OpenCode2FormReply,
            ct).ConfigureAwait(false);
        await EnsureFormFoundAsync(response, formId, "answer the question", ct).ConfigureAwait(false);
    }

    /// <summary>Dismisses a form. V2 fails the tool call that asked, which ends the turn.</summary>
    public async Task CancelFormAsync(string sessionId, string formId, CancellationToken ct)
    {
        using var response = await http.DeleteAsync(
            $"api/session/{Uri.EscapeDataString(sessionId)}/form/{Uri.EscapeDataString(formId)}", ct).ConfigureAwait(false);
        await EnsureFormFoundAsync(response, formId, "dismiss the question", ct).ConfigureAwait(false);
    }

    /// <summary>
    /// V2 answers 404 (<c>FormNotFoundError</c>) for a form it no longer holds: answered elsewhere, dismissed, or its
    /// server restarted since it asked. Any other failure stays an error.
    /// </summary>
    private static async Task EnsureFormFoundAsync(HttpResponseMessage response, string formId, string action, CancellationToken ct)
    {
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new KeyNotFoundException($"OpenCode 2 isn't waiting on question '{formId}' any more.");
        await EnsureSuccessAsync(response, action, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Answers a permission request: <paramref name="decision"/> is <c>once</c>, <c>always</c> or <c>reject</c>. A 404
    /// means V2 no longer holds the ask (the turn was interrupted, or its server restarted): a <see cref="KeyNotFoundException"/>.
    /// </summary>
    public async Task ReplyToPermissionAsync(string sessionId, string requestId, string decision, CancellationToken ct, string? message = null)
    {
        using var response = await http.PostAsJsonAsync(
            $"api/session/{Uri.EscapeDataString(sessionId)}/permission/{Uri.EscapeDataString(requestId)}/reply",
            new OpenCode2PermissionReply { Decision = decision, Message = message },
            OpenCode2JsonContext.Default.OpenCode2PermissionReply,
            ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new KeyNotFoundException($"OpenCode 2 isn't waiting on permission request '{requestId}' any more.");
        await EnsureSuccessAsync(response, "answer the permission request", ct).ConfigureAwait(false);
    }

    /// <summary>Selects the agent the session's next turns run as. V2 takes any name here and fails the turn if it's unknown.</summary>
    public async Task SwitchAgentAsync(string sessionId, string agent, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync(
            $"api/session/{Uri.EscapeDataString(sessionId)}/agent",
            new OpenCode2SwitchAgentRequest { Agent = agent },
            OpenCode2JsonContext.Default.OpenCode2SwitchAgentRequest,
            ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "switch the agent", ct).ConfigureAwait(false);
    }

    /// <summary>Selects the model (and variant) the session's next turns use.</summary>
    public async Task SwitchModelAsync(string sessionId, OpenCode2ModelRef model, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync(
            $"api/session/{Uri.EscapeDataString(sessionId)}/model",
            new OpenCode2SwitchModelRequest { Model = model },
            OpenCode2JsonContext.Default.OpenCode2SwitchModelRequest,
            ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "switch the model", ct).ConfigureAwait(false);
    }

    /// <summary>Runs a command as the session's next turn; V2 sends its expanded template as the user's message.</summary>
    public async Task RunCommandAsync(string sessionId, string name, string arguments, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync(
            $"api/session/{Uri.EscapeDataString(sessionId)}/command",
            new OpenCode2CommandRequest { Name = name, Text = arguments },
            OpenCode2JsonContext.Default.OpenCode2CommandRequest,
            ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "run the command", ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Runs a command the user typed in the session's folder. V2 keeps it as a <c>shell</c> message under
    /// <paramref name="messageId"/>, streams <c>session.shell.started</c> and <c>session.shell.ended</c>, and gives the
    /// output to the model with the next prompt.
    /// </summary>
    public async Task RunShellAsync(string sessionId, string? messageId, string command, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync(
            $"api/session/{Uri.EscapeDataString(sessionId)}/shell",
            new OpenCode2ShellRequest { Id = messageId, Command = command },
            OpenCode2JsonContext.Default.OpenCode2ShellRequest,
            ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "run the command", ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Forks the session: a new child session holding its history before message <paramref name="before"/>, or all of
    /// it when that's null.
    /// </summary>
    public async Task<OpenCode2SessionInfo> ForkSessionAsync(string sessionId, string? before, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync(
            $"api/session/{Uri.EscapeDataString(sessionId)}/fork",
            new OpenCode2ForkRequest { Before = before },
            OpenCode2JsonContext.Default.OpenCode2ForkRequest,
            ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "fork the session", ct).ConfigureAwait(false);

        var body = await response.Content.ReadFromJsonAsync(
            OpenCode2JsonContext.Default.OpenCode2EnvelopeOpenCode2SessionInfo, ct).ConfigureAwait(false);
        return body?.Data is { Id: { Length: > 0 } } session
            ? session
            : throw new InvalidOperationException("OpenCode 2 forked the session but didn't say the fork's id.");
    }

    /// <summary>
    /// Adds text for the model to the session, without starting a turn: the next prompt takes it along. V2 keeps it as a
    /// <c>synthetic</c> message, which the conversation doesn't show.
    /// </summary>
    public async Task AddSyntheticAsync(string sessionId, string text, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync(
            $"api/session/{Uri.EscapeDataString(sessionId)}/synthetic",
            new OpenCode2SyntheticRequest { Text = text, Resume = false },
            OpenCode2JsonContext.Default.OpenCode2SyntheticRequest,
            ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "add a note for the model", ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Answers <paramref name="prompt"/> from the session's conversation without adding to it. It waits for the whole
    /// answer, so it has no request timeout of its own; <paramref name="ct"/> bounds it.
    /// </summary>
    public async Task<string?> GenerateAsync(string sessionId, string prompt, CancellationToken ct)
        => (await GenerateWithUsageAsync(sessionId, prompt, ct).ConfigureAwait(false))?.Text;

    /// <summary>
    /// <see cref="GenerateAsync"/> with what the call used (2.2.7 and later report it; before that the tokens are null).
    /// </summary>
    public async Task<OpenCode2GenerateResult?> GenerateWithUsageAsync(string sessionId, string prompt, CancellationToken ct)
    {
        using var response = await events.PostAsJsonAsync(
            $"api/session/{Uri.EscapeDataString(sessionId)}/generate",
            new OpenCode2GenerateRequest { Prompt = prompt },
            OpenCode2JsonContext.Default.OpenCode2GenerateRequest,
            ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "answer off the record", ct).ConfigureAwait(false);
        var body = await response.Content.ReadFromJsonAsync(
            OpenCode2JsonContext.Default.OpenCode2EnvelopeOpenCode2GenerateResult, ct).ConfigureAwait(false);
        return body?.Data;
    }

    /// <summary>
    /// Loads <paramref name="directory"/> on the server. V2 reads a folder's config lazily: until something loads it,
    /// its catalog comes back without the folder's (and the user's) agents, models and commands.
    /// </summary>
    public async Task LoadLocationAsync(string directory, CancellationToken ct)
    {
        using var response = await http.GetAsync($"api/location?{LocationQuery(directory)}", ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "load the folder", ct).ConfigureAwait(false);
    }

    /// <summary>How long to wait before asking again after a 503; a test shortens it.</summary>
    internal TimeSpan RetryDelay { get; set; } = TimeSpan.FromMilliseconds(500);

    private const int SettleAttempts = 12;

    /// <summary>
    /// A catalog read (agents, plugins, models, providers). 2.2 answers 503 <c>ServiceUnavailableError</c> while a
    /// folder's plugins haven't settled, which lasts a moment on a cold server, so it's asked again a few times before
    /// the 503 is let through.
    /// </summary>
    private async Task<T?> GetWhenSettledAsync<T>(string url, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await http.GetFromJsonAsync(url, typeInfo, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.ServiceUnavailable && attempt < SettleAttempts)
            {
                await Task.Delay(RetryDelay, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>How long a catalog read waits for the plugins the config lists to appear in V2's plugin list; a test shortens it.</summary>
    internal TimeSpan PluginWait { get; set; } = TimeSpan.FromSeconds(45);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _pluginWaitGaveUp = new(StringComparer.Ordinal);

    internal TimeSpan PluginPollDelay { get; set; } = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Waits until every plugin the folder's config lists is in V2's plugin list, loaded or failed. Since 2.2.7 the
    /// agent and skill lists answer at once with what is loaded (no 503 while plugins settle), so on a cold folder
    /// they can come back without the agents and skills plugins add (Weave's). A plugin V2 never lists (it failed
    /// without a trace) is waited for only up to <see cref="PluginWait"/>, and only once per folder.
    /// </summary>
    public async Task WaitForPluginsAsync(string directory, CancellationToken ct)
    {
        HashSet<string> wanted;
        try
        {
            wanted = OpenCode2Weave.ListedPlugins(await GetConfigAsync(directory, ct).ConfigureAwait(false))
                .Select(OpenCode2Weave.PackageOf)
                .OfType<string>()
                .ToHashSet(StringComparer.Ordinal);
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException)
        {
            return; // Not being able to tell what the config lists must not hold up the catalog.
        }

        if (wanted.Count == 0 || _pluginWaitGaveUp.ContainsKey(directory))
            return;

        var until = DateTimeOffset.UtcNow + PluginWait;
        while (true)
        {
            var listed = (await GetPluginsAsync(directory, ct).ConfigureAwait(false))
                .Select(plugin => OpenCode2Weave.Describe(plugin)?.Package)
                .OfType<string>()
                .ToHashSet(StringComparer.Ordinal);
            if (wanted.IsSubsetOf(listed))
                return;
            if (DateTimeOffset.UtcNow >= until)
            {
                _pluginWaitGaveUp.TryAdd(directory, 0);
                return;
            }

            await Task.Delay(PluginPollDelay, ct).ConfigureAwait(false);
        }
    }

    /// <summary>The agents in <paramref name="directory"/>; load the location first.</summary>
    public async Task<IReadOnlyList<OpenCode2AgentInfo>> GetAgentsAsync(string directory, CancellationToken ct)
        => (await GetWhenSettledAsync(
            $"api/agent?{LocationQuery(directory)}",
            OpenCode2JsonContext.Default.OpenCode2EnvelopeListOpenCode2AgentInfo,
            ct).ConfigureAwait(false))?.Data ?? [];

    /// <summary>The plugins V2 loaded in <paramref name="directory"/>, its own built-in ones too; load the location first.</summary>
    public async Task<IReadOnlyList<OpenCode2PluginInfo>> GetPluginsAsync(string directory, CancellationToken ct)
        => (await GetWhenSettledAsync(
            $"api/plugin?{LocationQuery(directory)}",
            OpenCode2JsonContext.Default.OpenCode2EnvelopeListOpenCode2PluginInfo,
            ct).ConfigureAwait(false))?.Data ?? [];

    /// <summary>
    /// Shuts down and rebuilds every folder the server has loaded (<c>POST /api/location/reload</c>), which reads the
    /// config again, plugins included. Running turns go on at their next step; open questions and permission asks are
    /// cancelled. Returns once the rebuilt folders have settled.
    /// </summary>
    public async Task ReloadLocationsAsync(CancellationToken ct)
    {
        using var content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
        using var response = await http.PostAsync("api/location/reload", content, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "reload its folders", ct).ConfigureAwait(false);
    }

    /// <summary>The models in <paramref name="directory"/>, of every provider; load the location first.</summary>
    public async Task<IReadOnlyList<OpenCode2ModelInfo>> GetModelsAsync(string directory, CancellationToken ct)
        => (await GetWhenSettledAsync(
            $"api/model?{LocationQuery(directory)}",
            OpenCode2JsonContext.Default.OpenCode2EnvelopeListOpenCode2ModelInfo,
            ct).ConfigureAwait(false))?.Data ?? [];

    /// <summary>The model a session gets when nothing picks one (the config's <c>model</c>, else V2's choice), if any.</summary>
    public async Task<OpenCode2ModelInfo?> GetDefaultModelAsync(string directory, CancellationToken ct)
        => (await GetWhenSettledAsync(
            $"api/model/default?{LocationQuery(directory)}",
            OpenCode2JsonContext.Default.OpenCode2EnvelopeOpenCode2ModelInfo,
            ct).ConfigureAwait(false))?.Data;

    public async Task<IReadOnlyList<OpenCode2ProviderInfo>> GetProvidersAsync(string directory, CancellationToken ct)
        => (await GetWhenSettledAsync(
            $"api/provider?{LocationQuery(directory)}",
            OpenCode2JsonContext.Default.OpenCode2EnvelopeListOpenCode2ProviderInfo,
            ct).ConfigureAwait(false))?.Data ?? [];

    public async Task<IReadOnlyList<OpenCode2CommandInfo>> GetCommandsAsync(string directory, CancellationToken ct)
        => (await http.GetFromJsonAsync(
            $"api/command?{LocationQuery(directory)}",
            OpenCode2JsonContext.Default.OpenCode2EnvelopeListOpenCode2CommandInfo,
            ct).ConfigureAwait(false))?.Data ?? [];

    public async Task<IReadOnlyList<OpenCode2SkillInfo>> GetSkillsAsync(string directory, CancellationToken ct)
        => (await http.GetFromJsonAsync(
            $"api/skill?{LocationQuery(directory)}",
            OpenCode2JsonContext.Default.OpenCode2EnvelopeListOpenCode2SkillInfo,
            ct).ConfigureAwait(false))?.Data ?? [];

    /// <summary>The config V2 read for <paramref name="directory"/>, global first and the folder's own last.</summary>
    public async Task<IReadOnlyList<OpenCode2ConfigSource>> GetConfigAsync(string directory, CancellationToken ct)
        => await http.GetFromJsonAsync(
            $"api/config?{LocationQuery(directory)}",
            OpenCode2JsonContext.Default.ListOpenCode2ConfigSource,
            ct).ConfigureAwait(false) ?? [];

    /// <summary>The ids of the sessions with a turn running on this server.</summary>
    public async Task<IReadOnlySet<string>> GetActiveSessionIdsAsync(CancellationToken ct)
    {
        var body = await http.GetFromJsonAsync(
            "api/session/active",
            OpenCode2JsonContext.Default.OpenCode2EnvelopeDictionaryStringJsonElement,
            ct).ConfigureAwait(false);
        return body?.Data is { } active
            ? active.Keys.ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
    }

    /// <summary>
    /// The folders the server has loaded (<c>GET /api/debug/location</c>). V2 loads a folder on first use (a turn, a
    /// catalog read), and only a loaded folder can have a shell running.
    /// </summary>
    public async Task<IReadOnlyList<string>> GetLoadedLocationsAsync(CancellationToken ct)
        => (await http.GetFromJsonAsync(
            "api/debug/location",
            OpenCode2JsonContext.Default.ListOpenCode2Location,
            ct).ConfigureAwait(false))?.Select(l => l.Directory).ToList() ?? [];

    /// <summary>
    /// The shell commands running in <paramref name="directory"/>, including backgrounded shell calls whose turn has
    /// ended. V2 lists one folder at a time (without one, only the folder it was started in), and asking about a
    /// folder loads it.
    /// </summary>
    public async Task<IReadOnlyList<OpenCode2ShellInfo>> GetRunningShellsAsync(string directory, CancellationToken ct)
        => (await http.GetFromJsonAsync(
            $"api/shell?{LocationQuery(directory)}",
            OpenCode2JsonContext.Default.OpenCode2EnvelopeListOpenCode2ShellInfo,
            ct).ConfigureAwait(false))?.Data ?? [];

    /// <summary>
    /// Terminates and removes shell <paramref name="shellId"/> (<c>DELETE /api/shell/{id}</c>), backgrounded or not, with
    /// the output V2 kept for it. False when V2 has no such shell (it was removed already): V2 answers a delete of one
    /// that's gone with 204 too, so this asks <c>GET /api/shell/{id}</c> first.
    /// </summary>
    public async Task<bool> RemoveShellAsync(string directory, string shellId, CancellationToken ct)
    {
        var path = $"api/shell/{Uri.EscapeDataString(shellId)}?{LocationQuery(directory)}";
        using (var known = await http.GetAsync(path, ct).ConfigureAwait(false))
        {
            if (known.StatusCode == HttpStatusCode.NotFound)
                return false;
            await EnsureSuccessAsync(known, "find the shell", ct).ConfigureAwait(false);
        }

        using var response = await http.DeleteAsync(path, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "stop the shell", ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// A page of shell <paramref name="shellId"/>'s combined output from byte <paramref name="cursor"/>
    /// (<c>GET /api/shell/{id}/output</c>), or null when V2 has no such shell.
    /// </summary>
    public async Task<OpenCode2ShellOutputPage?> GetShellOutputAsync(string directory, string shellId, long cursor, CancellationToken ct)
    {
        using var response = await http.GetAsync(
            $"api/shell/{Uri.EscapeDataString(shellId)}/output?{LocationQuery(directory)}&cursor={cursor.ToString(System.Globalization.CultureInfo.InvariantCulture)}",
            ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        await EnsureSuccessAsync(response, "read the shell's output", ct).ConfigureAwait(false);
        var body = await response.Content.ReadFromJsonAsync(OpenCode2JsonContext.Default.OpenCode2EnvelopeOpenCode2ShellOutputPage, ct).ConfigureAwait(false);
        return body?.Data;
    }

    /// <summary>
    /// Every provider V2 can sign in to in <paramref name="directory"/>, with its sign-in methods and the sign-ins it
    /// has. Integrations, and the browser sign-ins under way, belong to a location; load it first.
    /// </summary>
    public async Task<IReadOnlyList<OpenCode2Integration>> GetIntegrationsAsync(string directory, CancellationToken ct)
    {
        using var response = await http.GetAsync($"api/integration?{LocationQuery(directory)}", ct).ConfigureAwait(false);
        await EnsureSignInSuccessAsync(response, "list its providers", ct).ConfigureAwait(false);
        var body = await response.Content.ReadFromJsonAsync(
            OpenCode2JsonContext.Default.OpenCode2EnvelopeListOpenCode2Integration, ct).ConfigureAwait(false);
        return body?.Data ?? [];
    }

    /// <summary>Stores a key for <paramref name="integrationId"/> and makes it the one in use. The key is only ever in the request body.</summary>
    public async Task ConnectKeyAsync(string directory, string integrationId, string key, IReadOnlyDictionary<string, JsonElement> answer, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync(
            $"api/integration/{Uri.EscapeDataString(integrationId)}/connect/key?{LocationQuery(directory)}",
            new OpenCode2ConnectKeyRequest { Key = key, Answer = answer.Count > 0 ? answer : null },
            OpenCode2JsonContext.Default.OpenCode2ConnectKeyRequest,
            ct).ConfigureAwait(false);
        await EnsureSignInSuccessAsync(response, "sign in", ct).ConfigureAwait(false);
    }

    /// <summary>Starts a browser sign-in; V2 keeps the attempt in this server's memory for ten minutes.</summary>
    public async Task<OpenCode2OAuthAttempt> StartOAuthAsync(
        string directory,
        string integrationId,
        string methodId,
        IReadOnlyDictionary<string, JsonElement> answer,
        CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync(
            $"api/integration/{Uri.EscapeDataString(integrationId)}/connect/oauth?{LocationQuery(directory)}",
            new OpenCode2StartOAuthRequest { MethodId = methodId, Answer = answer.Count > 0 ? answer : null },
            OpenCode2JsonContext.Default.OpenCode2StartOAuthRequest,
            ct).ConfigureAwait(false);
        await EnsureSignInSuccessAsync(response, "start the sign-in", ct).ConfigureAwait(false);
        var body = await response.Content.ReadFromJsonAsync(
            OpenCode2JsonContext.Default.OpenCode2EnvelopeOpenCode2OAuthAttempt, ct).ConfigureAwait(false);
        return body?.Data is { AttemptId: { Length: > 0 }, Url: { Length: > 0 } } attempt
            ? attempt
            : throw new HarnessSignInException("OpenCode 2 started the sign-in but didn't say where to go.");
    }

    /// <summary>
    /// Where a browser sign-in is; <see langword="null"/> when V2 no longer knows it (cancelled, or finished more than
    /// a minute ago).
    /// </summary>
    public async Task<OpenCode2OAuthStatus?> GetOAuthStatusAsync(string directory, string integrationId, string attemptId, CancellationToken ct)
    {
        using var response = await http.GetAsync($"{OAuthAttemptPath(integrationId, attemptId)}?{LocationQuery(directory)}", ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        await EnsureSignInSuccessAsync(response, "check the sign-in", ct).ConfigureAwait(false);
        var body = await response.Content.ReadFromJsonAsync(
            OpenCode2JsonContext.Default.OpenCode2EnvelopeOpenCode2OAuthStatus, ct).ConfigureAwait(false);
        return body?.Data;
    }

    /// <summary>Finishes a browser sign-in in <c>code</c> mode with the code the provider showed.</summary>
    public async Task CompleteOAuthAsync(string directory, string integrationId, string attemptId, string code, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync(
            $"{OAuthAttemptPath(integrationId, attemptId)}/complete?{LocationQuery(directory)}",
            new OpenCode2CompleteOAuthRequest { Code = code },
            OpenCode2JsonContext.Default.OpenCode2CompleteOAuthRequest,
            ct).ConfigureAwait(false);
        await EnsureSignInSuccessAsync(response, "finish the sign-in", ct).ConfigureAwait(false);
    }

    /// <summary>Stops a browser sign-in, which closes its callback listener. One V2 no longer knows is left alone.</summary>
    public async Task CancelOAuthAsync(string directory, string integrationId, string attemptId, CancellationToken ct)
    {
        using var response = await http.DeleteAsync($"{OAuthAttemptPath(integrationId, attemptId)}?{LocationQuery(directory)}", ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.NotFound)
            await EnsureSignInSuccessAsync(response, "cancel the sign-in", ct).ConfigureAwait(false);
    }

    /// <summary>Makes a stored sign-in the one its provider uses.</summary>
    public async Task ActivateCredentialAsync(string credentialId, CancellationToken ct)
    {
        using var content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
        using var response = await http.PostAsync(
            $"api/credential/{Uri.EscapeDataString(credentialId)}/activate", content, ct).ConfigureAwait(false);
        await EnsureSignInSuccessAsync(response, "switch sign-ins", ct).ConfigureAwait(false);
    }

    /// <summary>Removes a stored sign-in; the provider's newest other one takes over.</summary>
    public async Task RemoveCredentialAsync(string credentialId, CancellationToken ct)
    {
        using var response = await http.DeleteAsync($"api/credential/{Uri.EscapeDataString(credentialId)}", ct).ConfigureAwait(false);
        await EnsureSignInSuccessAsync(response, "sign out", ct).ConfigureAwait(false);
    }

    private static string OAuthAttemptPath(string integrationId, string attemptId)
        => $"api/integration/{Uri.EscapeDataString(integrationId)}/connect/oauth/{Uri.EscapeDataString(attemptId)}";

    /// <summary>
    /// For sign-in requests, which carry keys and codes: V2's refusal (400, 404) becomes a
    /// <see cref="HarnessSignInException"/> with V2's own message, and anything else an error that says only what failed,
    /// never the response or the request.
    /// </summary>
    private static async Task EnsureSignInSuccessAsync(HttpResponseMessage response, string action, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
            return;

        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound)
        {
            OpenCode2ErrorBody? error = null;
            try
            {
                error = await response.Content.ReadFromJsonAsync(OpenCode2JsonContext.Default.OpenCode2ErrorBody, ct).ConfigureAwait(false);
            }
            catch (JsonException)
            {
            }

            if (error?.Message is { Length: > 0 } message)
                throw new HarnessSignInException(message.Length > 300 ? TextCut.Head(message, 300) : message, notFound: response.StatusCode == HttpStatusCode.NotFound);
        }

        throw new HttpRequestException(
            $"OpenCode 2 couldn't {action}: {(int)response.StatusCode} {response.ReasonPhrase}.",
            inner: null,
            response.StatusCode);
    }

    /// <summary>
    /// Reads <c>GET /api/event</c> until it ends. <paramref name="connected"/> runs once the server has accepted the
    /// subscription, before any event is read. The stream is live only: V2 doesn't replay what was missed.
    /// </summary>
    public async IAsyncEnumerable<OpenCode2Event> ReadEventsAsync(
        Action connected,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "api/event");
        request.Headers.Accept.ParseAdd("text/event-stream");
        using var response = await events.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, "subscribe to events", ct).ConfigureAwait(false);
        connected();

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream);
        var data = new System.Text.StringBuilder();
        while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
        {
            // An event is "data:" lines up to a blank line; lines starting with ':' are heartbeats.
            if (line.Length == 0)
            {
                if (data.Length > 0 && Parse(data.ToString()) is { } evt)
                    yield return evt;
                data.Clear();
            }
            else if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (data.Length > 0)
                    data.Append('\n');
                data.Append(line.AsSpan(5).TrimStart(' '));
            }
        }
    }

    /// <summary>One event's JSON, or <see langword="null"/> when it isn't an event Fleet can read.</summary>
    internal OpenCode2Event? Parse(string json)
    {
        try
        {
            return JsonSerializer.Deserialize(json, OpenCode2JsonContext.Default.OpenCode2Event);
        }
        catch (JsonException ex)
        {
            LogUnreadableEvent(logger, ex);
            return null;
        }
    }

    /// <summary>V2 takes a location as a deep-object query parameter: <c>location[directory]=…</c>.</summary>
    internal static string LocationQuery(string directory) => $"location%5Bdirectory%5D={Uri.EscapeDataString(directory)}";

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, string action, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
            return;

        var body = ReadableBody(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        if (body.Length > 500)
            body = TextCut.Head(body, 500);
        throw new HttpRequestException(
            $"OpenCode 2 couldn't {action}: {(int)response.StatusCode} {response.ReasonPhrase}. {body}".TrimEnd(),
            inner: null,
            response.StatusCode);
    }

    /// <summary>
    /// What an error body says to a person: V2 answers a failure with JSON (<c>{"_tag":…,"message":…,"ref":…}</c>), so its
    /// <c>message</c> is shown (with the <c>ref</c> that finds it in the server log), and any other body as it is.
    /// </summary>
    internal static string ReadableBody(string body)
    {
        if (!body.AsSpan().TrimStart().StartsWith("{", StringComparison.Ordinal))
            return body;

        try
        {
            if (JsonNode.Parse(body) is JsonObject error && error["message"] is JsonValue message && message.TryGetValue<string>(out var text)
                && !string.IsNullOrWhiteSpace(text))
            {
                return error["ref"] is JsonValue reference && reference.TryGetValue<string>(out var id) && !string.IsNullOrWhiteSpace(id)
                    ? $"{text.Trim()} (ref {id})"
                    : text.Trim();
            }
        }
        catch (JsonException)
        {
            // Not JSON after all: shown as it is.
        }

        return body;
    }

    public void Dispose()
    {
        http.Dispose();
        events.Dispose();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Skipped an OpenCode 2 event Fleet couldn't read")]
    private static partial void LogUnreadableEvent(ILogger logger, Exception exception);
}
