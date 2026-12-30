using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WeaveFleet.Application.Analytics;
using WeaveFleet.Application.FleetTools;
using WeaveFleet.Domain.Events;
using WeaveFleet.Domain.Harnesses;
using WeaveFleet.Domain.Identity;
using WeaveFleet.Infrastructure.Harnesses.Acp;
using WeaveFleet.Infrastructure.Harnesses.OpenCode2;

namespace WeaveFleet.Infrastructure.Harnesses.Copilot;

/// <summary>
/// A Fleet session on weave-copilot: standard ACP (<see cref="AcpHarnessSession"/>) and what weave-copilot adds to it, its
/// <c>_fleet/*</c> requests and notifications and its keys in <c>_meta</c>. That's steering, custom agents, commands, compaction,
/// forks, side questions, shell commands, views from MCP tools, and subagents and background work.
/// </summary>
/// <remarks>IHarnessSession is listed again so what only this class has (a fork, say) takes the place of the interface's defaults.</remarks>
internal sealed partial class CopilotHarnessSession(string harnessType, string instanceId, string fleetSessionId, string acpSessionId, string workingDirectory,
    IAcpAgent agent, ILogger logger, IAnalyticsCollector? analytics = null, string? projectId = null, string? projectName = null,
    string ownerUserId = "local-user", FleetToolCallRecords? fleetToolCalls = null, IServiceScopeFactory? scopes = null)
    : AcpHarnessSession(CopilotHarness.Identity with { HarnessType = harnessType }, instanceId, fleetSessionId, acpSessionId, workingDirectory, agent, logger,
        analytics, projectId, projectName, ownerUserId, fleetToolCalls, (id, fleetToolCall, model) => new CopilotMapper(id, fleetToolCall, model)), IHarnessSession
{
    /// <summary>weave-copilot's answer to a <c>_fleet/steer</c> that arrived after the turn ended, or a <c>_fleet/shell</c> that arrived during one.</summary>
    internal const int NoTurnRunning = -32001;

    private string? _selectedAgent;
    private bool _compacting;
    private bool _wantedMcpViews;

    private new CopilotMapper Mapper => (CopilotMapper)base.Mapper;

    /// <summary>Fleet's folder of skills the session's process was given, which a new one is given again.</summary>
    internal string? SkillDirectory { get; set; }

    /// <summary>Whether the process was started with views from MCP tools on (Labs), which Copilot reads once per process.</summary>
    internal bool McpViews { get; set; }

    /// <summary>Whether views from MCP tools are on now; a change takes a new process, like a change of Fleet's tools.</summary>
    internal Func<Task<bool>>? ReadMcpViews { get; init; }

    /// <summary>The models in a <c>session/new</c> result and the current one.</summary>
    internal static (IReadOnlyList<ModelInfo> Models, string? Current) ParseModels(JsonElement result) => ParseModels(result, ReadCopilotModel);

    /// <summary>The models of a <c>_fleet/models</c> result (<c>models</c>: <c>[{modelId, name}]</c>) and the current one.</summary>
    internal static (IReadOnlyList<ModelInfo> Models, string? Current) ParseModelList(JsonElement result) => ParseModelList(result, "models", ReadCopilotModel);

    private protected override ModelInfo ReadModel(JsonElement model, string id) => ReadCopilotModel(model, id);

    private static readonly string[] PriceTiers = ["low", "medium", "high", "very_high"];

    /// <summary>A model entry; weave-copilot may tell its price tier and class in <c>_meta</c>.</summary>
    private static ModelInfo ReadCopilotModel(JsonElement model, string id)
    {
        string? tier = null, capability = null;
        if (model.TryGetProperty("_meta", out var meta) && meta.ValueKind == JsonValueKind.Object)
        {
            tier = AcpMapper.Str(meta, "copilotPriceTier")?.ToLowerInvariant();
            if (!PriceTiers.Contains(tier))
                tier = null;
            capability = AcpMapper.Str(meta, "copilotCategory")?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(capability))
                capability = null;
        }

        return new ModelInfo { Id = id, Name = AcpMapper.Str(model, "name") ?? id, PriceTier = tier, Capability = capability };
    }

    /// <summary>Loads the conversation again; <paramref name="skillDirectory"/> is Fleet's folder of skills, which a loaded session needs again.</summary>
    internal Task LoadAsync(JsonArray? mcpServers, CancellationToken ct, string? skillDirectory = null)
    {
        SkillDirectory = skillDirectory;
        return base.LoadAsync(mcpServers, ct);
    }

    private protected override JsonObject? LoadMeta() => SkillDirectoriesMeta(SkillDirectory);

    /// <summary>The <c>_meta</c> of a <c>session/new</c> or <c>session/load</c> that points Copilot at Fleet's skills folder; null without one.</summary>
    internal static JsonObject? SkillDirectoriesMeta(string? folder)
        => string.IsNullOrEmpty(folder) ? null : new JsonObject { ["skillDirectories"] = new JsonArray(JsonValue.Create(folder)) };

    /// <summary>Copilot reads whether views from MCP tools are on (Labs) once per process, as it lists Fleet's tools.</summary>
    private protected override async Task<bool> NeedsNewProcessAsync()
    {
        _wantedMcpViews = ReadMcpViews is null ? McpViews : await ReadMcpViews().ConfigureAwait(false);
        return _wantedMcpViews != McpViews;
    }

    private protected override void OnRelaunched()
    {
        // Copilot doesn't keep a selected agent across a load: the next prompt naming one selects it again.
        _selectedAgent = null;
        McpViews = _wantedMcpViews;
        LoseRunningWork();
    }

    private protected override void OnTurnEnded() => EndSyncChildren();

    private protected override void ThrowIfOccupied()
    {
        if (_compacting)
            throw new HarnessBusyException("The session is compacting its context.");
    }

    private protected override async Task SteerAsync(string text, PromptOptions options, CancellationToken ct)
    {
        if (options.Attachments is { Count: > 0 })
            throw new NotSupportedException("An image can't steer a turn that's running: send it when the turn is over.");
        try
        {
            await Agent.Client.RequestAsync("_fleet/steer", new JsonObject { ["sessionId"] = ResumeToken, ["prompt"] = text }, ct).ConfigureAwait(false);
        }
        catch (AcpException ex) when (ex.Code == NoTurnRunning)
        {
            // The turn ended while this was on its way: Fleet queues it as a prompt of its own.
            throw new HarnessBusyException("The turn had just ended, so the message can't steer it.");
        }

        Emit(Mapper.UserPrompt(text, messageId: options.MessageId, steer: true));
    }

    private protected override async Task SelectAgentAsync(string? agent, CancellationToken ct)
    {
        if (agent is not { Length: > 0 } || agent == (_selectedAgent ?? CopilotAgent))
            return;
        try
        {
            await SetConfigOptionAsync("agent", agent == CopilotAgent ? "" : agent, ct).ConfigureAwait(false);
        }
        catch (AcpException ex)
        {
            // Running on another agent than the one asked for would be worse than not running.
            throw new InvalidOperationException($"GitHub Copilot couldn't switch to the agent \"{agent}\": {ex.Message}", ex);
        }

        _selectedAgent = agent;
    }

    /// <summary>
    /// Fleet's notes, which weave-copilot puts ahead of the prompt out of the thread, and the skills it loads ahead of it;
    /// null when there is neither.
    /// </summary>
    private protected override JsonObject? PromptMeta(PromptOptions? options)
    {
        var meta = new JsonObject();
        if (options?.ModelNotes is { Count: > 0 } notes)
            meta["modelNotes"] = new JsonArray([.. notes.Select(n => (JsonNode)JsonValue.Create(n))]);
        if (options?.Skills is { Count: > 0 } skills)
            meta["skills"] = new JsonArray([.. skills.Select(name => (JsonNode)JsonValue.Create(name))]);
        return meta.Count > 0 ? meta : null;
    }

    private protected override IReadOnlyList<HarnessEvent> MapNotification(string method, JsonElement parameters)
    {
        if (HandleChildTraffic(method, parameters))
            return [];
        return method switch
        {
            "_fleet/fusion" => Mapper.Fusion(parameters),
            "_fleet/compaction" => Mapper.Compaction(parameters),
            "_fleet/shell_command" => Mapper.ShellCommand(parameters),
            _ => base.MapNotification(method, parameters),
        };
    }

    /// <summary>A view's call shows what it's called with; the tool and the view are on the card already.</summary>
    private protected override PermissionAsk DescribeAsk(JsonElement call, PermissionAsk ask)
        => ViewOf(call) is { } view ? ask with { View = view, Title = ViewArguments(call) ?? AcpMapper.Str(call, "title") } : ask;

    /// <summary>
    /// The server whose view asks to call one of its tools (weave-copilot puts <c>_meta.mcpApp</c> on that ask); null
    /// for the agent's own calls.
    /// </summary>
    internal static string? ViewOf(JsonElement call)
        => call.TryGetProperty("_meta", out var meta) && meta.ValueKind == JsonValueKind.Object
           && meta.TryGetProperty("mcpApp", out var app) && app.ValueKind == JsonValueKind.Object
            ? AcpMapper.Str(app, "server")
            : null;

    private static string? ViewArguments(JsonElement call)
        => call.TryGetProperty("rawInput", out var input) && input.ValueKind == JsonValueKind.Object && input.EnumerateObject().Any()
            ? input.GetRawText()
            : null;

    /// <inheritdoc />
    /// <remarks>
    /// weave-copilot's <c>_fleet/mcp_app/read</c> (0.3.0 and later), for a process Fleet started with views on
    /// (<c>clientCapabilities._meta.mcpApps</c>). An agent without it can't hand Fleet views (null); one whose session
    /// has views off says so, and the card shows its words.
    /// </remarks>
    public async Task<JsonElement?> ReadMcpViewResourceAsync(string server, string uri, CancellationToken ct)
    {
        ThrowIfDisposed();
        try
        {
            return await Agent.Client.RequestAsync("_fleet/mcp_app/read",
                new JsonObject { ["sessionId"] = ResumeToken, ["server"] = server, ["uri"] = uri }, ct).ConfigureAwait(false);
        }
        catch (AcpException ex) when (ex.Code == AcpException.MethodNotFound)
        {
            return null;
        }
        catch (AcpException ex)
        {
            throw new McpViewRefusedException(ex.Message, ex);
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// weave-copilot's <c>_fleet/mcp_app/call</c>: it asks first with <c>session/request_permission</c> (the CLI itself
    /// wouldn't), and Fleet's card names the view. A refusal, or any failure, goes back to the view as a failed result.
    /// </remarks>
    public async Task<JsonElement?> CallMcpViewToolAsync(string server, string name, JsonElement? arguments, CancellationToken ct)
    {
        ThrowIfDisposed();
        var request = new JsonObject { ["sessionId"] = ResumeToken, ["server"] = server, ["tool"] = name };
        if (arguments is { ValueKind: JsonValueKind.Object } args)
            request["arguments"] = JsonNode.Parse(args.GetRawText());
        try
        {
            return await Agent.Client.RequestAsync("_fleet/mcp_app/call", request, ct).ConfigureAwait(false);
        }
        catch (AcpException ex) when (ex.Code == AcpException.MethodNotFound)
        {
            return null;
        }
        catch (AcpException ex)
        {
            var reason = ex.Code == PermissionRefused ? "The user said no to this call." : ex.Message;
            var refused = new JsonObject { ["isError"] = true, ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = reason }) };
            using var document = JsonDocument.Parse(refused.ToJsonString());
            return document.RootElement.Clone();
        }
    }

    /// <summary>weave-copilot's answer to a view's call the user refused or never answered.</summary>
    private const int PermissionRefused = -32003;

    /// <inheritdoc />
    /// <remarks>What weave-copilot last said the context is made of; null until a weave-copilot that says so does.</remarks>
    public Task<ContextSplit?> GetContextSplitAsync(CancellationToken ct) => Task.FromResult(Mapper.ContextSplit);

    /// <summary>
    /// Asks weave-copilot to compact the session (<c>_fleet/compact</c>), which answers when Copilot is done. The session shows
    /// as working meanwhile, so a prompt typed in the meantime waits in Fleet's queue and goes when the session idles after.
    /// </summary>
    public async Task CompactAsync(CompactOptions options, CancellationToken ct)
    {
        ThrowIfDisposed();
        if (Status == HarnessSessionStatus.Running || _compacting)
            throw new HarnessBusyException("Wait for the agent to finish its turn, then compact.");

        _compacting = true;
        Emit(Mapper.Status(ActivityStatuses.Busy));
        try
        {
            await Agent.Client.RequestAsync("_fleet/compact", new JsonObject { ["sessionId"] = ResumeToken }, ct).ConfigureAwait(false);
        }
        catch (AcpException ex) when (ex.Code == NoTurnRunning)
        {
            throw new HarnessBusyException("A turn is running; compact the session when it's over.");
        }
        finally
        {
            _compacting = false;
            if (Status != HarnessSessionStatus.Running)
                Emit(Mapper.Status(ActivityStatuses.Idle));
        }
    }

    /// <summary>Copilot's own agent, and the name Fleet gives it: the session runs on it when no custom agent is selected.</summary>
    internal const string CopilotAgent = "copilot";

    /// <summary>The agents of the session's folder (<c>_fleet/agents</c>), Copilot's own first.</summary>
    public override Task<IReadOnlyList<AgentInfo>> GetAgentsAsync(CancellationToken ct) => ListAgentsAsync(Agent.Client, WorkingDirectory, ct);

    /// <summary>
    /// <c>_fleet/agents</c> for a folder, with Copilot's own agent first. A weave-copilot too old to know it (-32601) has
    /// no custom agents to offer, so the list is Copilot's own alone.
    /// </summary>
    internal static async Task<IReadOnlyList<AgentInfo>> ListAgentsAsync(AcpClient client, string directory, CancellationToken ct)
    {
        List<AgentInfo> agents = [new() { Name = CopilotAgent, Description = "GitHub Copilot's own agent, without a custom agent", Mode = "primary" }];
        try
        {
            var result = await client.RequestAsync("_fleet/agents", new JsonObject { ["cwd"] = directory }, ct).ConfigureAwait(false);
            if (result.TryGetProperty("agents", out var listed) && listed.ValueKind == JsonValueKind.Array)
            {
                foreach (var agent in listed.EnumerateArray())
                {
                    if (AcpMapper.Str(agent, "name") is { Length: > 0 } name && agents.All(a => a.Name != name))
                        agents.Add(new AgentInfo { Name = name, Description = AcpMapper.Str(agent, "description") ?? AcpMapper.Str(agent, "displayName"), Mode = "primary" });
                }
            }
        }
        catch (AcpException ex) when (ex.Code == AcpException.MethodNotFound)
        {
        }

        return agents;
    }

    /// <summary>The built-in commands of Copilot that Fleet offers: the rest are Fleet's own controls, or need Copilot's terminal.</summary>
    private static readonly HashSet<string> OfferedBuiltIns = new(["init", "review", "security-review", "research", "blame", "env"], StringComparer.Ordinal);

    /// <summary>The commands a session offers (<c>_fleet/commands</c>): its skills and the allow-listed built-ins; -32601 (an older weave-copilot) gives none.</summary>
    public override async Task<IReadOnlyList<CommandInfo>> GetCommandsAsync(CancellationToken ct)
    {
        try
        {
            var result = await Agent.Client.RequestAsync("_fleet/commands", new JsonObject { ["sessionId"] = ResumeToken }, ct).ConfigureAwait(false);
            return ParseCommands(result);
        }
        catch (AcpException ex) when (ex.Code == AcpException.MethodNotFound)
        {
            return [];
        }
    }

    /// <summary>The commands of a <c>_fleet/commands</c> result Fleet shows: skills as skills, allow-listed built-ins as commands.</summary>
    internal static IReadOnlyList<CommandInfo> ParseCommands(JsonElement result)
    {
        List<CommandInfo> commands = [];
        if (!result.TryGetProperty("commands", out var listed) || listed.ValueKind != JsonValueKind.Array)
            return commands;
        foreach (var command in listed.EnumerateArray())
        {
            if (AcpMapper.Str(command, "name") is not { Length: > 0 } name || commands.Any(c => c.Name == name))
                continue;
            var kind = AcpMapper.Str(command, "kind") switch
            {
                "skill" => "skill",
                "builtin" when OfferedBuiltIns.Contains(name) => "command",
                _ => null,
            };
            if (kind is not null)
                commands.Add(new CommandInfo { Name = name, Description = AcpMapper.Str(command, "description"), Kind = kind });
        }

        return commands;
    }

    /// <summary>A question to the model about the conversation that leaves no trace in it (<c>_fleet/ask</c>); null when it had no answer.</summary>
    public override async Task<string?> AskOffTheRecordAsync(string prompt, CancellationToken ct)
    {
        ThrowIfDisposed();
        var result = await Agent.Client.RequestAsync("_fleet/ask", new JsonObject { ["sessionId"] = ResumeToken, ["question"] = prompt }, ct).ConfigureAwait(false);
        return AcpMapper.Str(result, "answer") is { Length: > 0 } answer ? answer : null;
    }

    /// <summary>
    /// Copilot keeps nothing between <c>_fleet/ask</c> calls, so each follow-up carries the questions and answers before it
    /// (as OpenCode 2's does).
    /// </summary>
    public Task<IOffTheRecordConversation?> StartOffTheRecordAsync(CancellationToken ct)
    {
        ThrowIfDisposed();
        return Task.FromResult<IOffTheRecordConversation?>(
            new OpenCode2OffTheRecordConversation(AskOffTheRecordAsync, OpenCode2HarnessRuntime.ConversationQuestionTimeout));
    }

    /// <summary>
    /// A new Copilot session holding this one's conversation (<c>_fleet/fork</c>), up to before the turn running now. The
    /// fork's replay keys every message it copied by the newest user message or shell command before it, so the boundary is
    /// an id that sorts after everything keyed by the last one: Fleet splits a reply into steps the agent can't count.
    /// </summary>
    public async Task<ConversationFork?> ForkConversationAsync(CancellationToken ct)
    {
        ThrowIfDisposed();
        var result = await Agent.Client.RequestAsync("_fleet/fork", new JsonObject { ["sessionId"] = ResumeToken }, ct).ConfigureAwait(false);
        var forkId = AcpMapper.Str(result, "sessionId") ?? throw new AcpException("The agent forked the session but didn't say which one it made.");
        if (!result.TryGetProperty("boundary", out var boundary) || boundary.ValueKind != JsonValueKind.Object || AcpMapper.Str(boundary, "id") is null)
            return new ConversationFork(forkId, null);
        return new ConversationFork(forkId, AscendingMessageId.Ceiling(CopilotMapper.AtMillis(boundary)));
    }

    /// <summary>
    /// Runs a command the user typed in the session's folder (<c>_fleet/shell</c>), which returns when it ends. Its message
    /// shows from the agent's <c>_fleet/shell_command</c> notifications, under the id Fleet gave it. This waits only long
    /// enough to hear a refusal: a turn running (Fleet's composer holds a command back until it's over).
    /// </summary>
    public async Task RunShellCommandAsync(ShellCommandOptions options, CancellationToken ct)
    {
        ThrowIfDisposed();
        if (Status == HarnessSessionStatus.Running)
            throw new HarnessBusyException(StillWorking);
        ThrowIfOccupied();

        Mapper.ExpectShell(options.MessageId);
        try
        {
            await ShellCommandCall.RunUntilTakenAsync(
                async token =>
                {
                    try
                    {
                        await Agent.Client.RequestAsync("_fleet/shell", new JsonObject { ["sessionId"] = ResumeToken, ["command"] = options.Command }, token).ConfigureAwait(false);
                    }
                    catch (AcpException ex) when (ex.Code == NoTurnRunning)
                    {
                        throw new HarnessBusyException("A turn is running; run the command when it's over.");
                    }
                },
                ex => LogShellCommandFailed(Logger, ex),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            Mapper.ExpectShell(null);
            throw;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "A shell command the user ran failed after it was taken.")]
    private static partial void LogShellCommandFailed(ILogger logger, Exception exception);
}
