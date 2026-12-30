using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using WeaveFleet.Application.Analytics;
using WeaveFleet.Application.FleetTools;
using WeaveFleet.Application.Harnesses;
using WeaveFleet.Domain.Events;
using WeaveFleet.Domain.Harnesses;
using WeaveFleet.Domain.Identity;

namespace WeaveFleet.Infrastructure.Harnesses.Acp;

/// <summary>
/// A Fleet session on an ACP agent, one agent process per session. Prompts run as a long <c>session/prompt</c> request
/// whose updates stream into Fleet's events; permission asks wait for the user; a restart loads the session again with
/// <c>session/load</c>, which replays the conversation.
/// <para>
/// This is standard ACP, for any agent: <see cref="AcpAgentIdentity"/> says which one. What an agent adds of its own goes
/// in a session that derives from this one, as <see cref="Copilot.CopilotHarnessSession"/> does for weave-copilot. Here a
/// message that comes during a turn waits for it to end (ACP can't steer), and there are no agents, commands, compaction,
/// fork, side questions or subagents.
/// </para>
/// </summary>
internal partial class AcpHarnessSession : IHarnessSession
{
    /// <summary>Makes the session's mapper: for its Fleet session, reading what Fleet kept of its own tools' calls, and the model in use.</summary>
    internal delegate AcpMapper NewMapper(string fleetSessionId, Func<string, JsonElement, FleetToolCallRecord?> fleetToolCall, Func<string?> model);

    private readonly AcpAgentIdentity _identity;
    private IAcpAgent _agent;
    private readonly AcpMapper _mapper;
    private readonly string _fleetSessionId;
    private readonly string _workingDirectory;
    private readonly ILogger _logger;
    private readonly Channel<HarnessEvent> _events = Channel.CreateBounded<HarnessEvent>(new BoundedChannelOptions(2000)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
    });

    private readonly PermissionGate _permissions = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<string>> _asks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, JsonElement> _askOptions = new(StringComparer.Ordinal);
    private IReadOnlyList<ModelInfo> _models = [];
    private string? _model;
    private readonly IAnalyticsCollector? _analytics;
    private readonly string? _projectId;
    private readonly string? _projectName;
    private readonly string _ownerUserId;
    private bool _replaying;
    // A new process is loading the conversation the mapper already has: what it replays is dropped, and its ending
    // (it failed to start) doesn't end the session, which carries on with the process it had.
    private bool _relaunching;
    private readonly SemaphoreSlim _relaunch = new(1, 1);
    private static readonly TimeSpan RelaunchWait = TimeSpan.FromSeconds(30);
    private bool _disposed;
    private int _ended;

    internal AcpHarnessSession(AcpAgentIdentity identity, string instanceId, string fleetSessionId, string acpSessionId, string workingDirectory,
        IAcpAgent agent, ILogger logger, IAnalyticsCollector? analytics = null, string? projectId = null, string? projectName = null,
        string ownerUserId = "local-user", FleetToolCallRecords? fleetToolCalls = null, NewMapper? newMapper = null)
    {
        _identity = identity;
        _analytics = analytics;
        _projectId = projectId;
        _projectName = projectName;
        _ownerUserId = ownerUserId;
        InstanceId = instanceId;
        _fleetSessionId = fleetSessionId;
        ResumeToken = acpSessionId;
        _workingDirectory = workingDirectory;
        _agent = agent;
        _logger = logger;
        // A replayed call is an old one: what Fleet keeps now is for the calls of the turn running.
        FleetToolCallRecord? Kept(string tool, JsonElement arguments) => _replaying ? null : fleetToolCalls?.Take(fleetSessionId, tool, arguments);
        string? Model() => _model;
        _mapper = newMapper?.Invoke(fleetSessionId, Kept, Model) ?? new AcpMapper(fleetSessionId, identity.ProviderId, Kept, Model);
        Attach(agent);
    }

    private void Attach(IAcpAgent agent)
    {
        agent.Client.Notification += OnNotification;
        agent.Client.RequestHandler = OnRequestAsync;
        agent.Client.Closed += OnClosed;
    }

    private void Detach(IAcpAgent agent)
    {
        agent.Client.Notification -= OnNotification;
        agent.Client.RequestHandler = null;
        agent.Client.Closed -= OnClosed;
    }

    private protected IAcpAgent Agent => _agent;

    private protected AcpMapper Mapper => _mapper;

    private protected ILogger Logger => _logger;

    private protected string FleetSessionId => _fleetSessionId;

    private protected string WorkingDirectory => _workingDirectory;

    private protected string OwnerUserId => _ownerUserId;

    /// <summary>The agent is replaying a conversation it already has: nothing it says is news.</summary>
    private protected bool Replaying => _replaying;

    private protected void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    /// <summary>The <c>mcpServers</c> the session's process was started with, which a new one is given again.</summary>
    internal JsonArray? McpServers { get; set; }

    /// <summary>Which of Fleet's tools the process listed when it started; null where Fleet can't tell.</summary>
    internal FleetToolSwitches? FleetTools { get; set; }

    /// <summary>Which of Fleet's tools the session should have now; null where Fleet can't tell (tests).</summary>
    internal Func<Task<FleetToolSwitches?>>? ReadFleetTools { get; init; }

    /// <summary>Starts a new agent process for the session, as the first one was; null where the session can't restart (tests).</summary>
    internal Func<CancellationToken, Task<IAcpAgent>>? Relaunch { get; init; }

    /// <summary>Runs once when the session ends, for whoever issued it something that must not outlive it.</summary>
    internal Action? OnEnded { get; init; }

    private void End()
    {
        if (Interlocked.Exchange(ref _ended, 1) == 0)
            OnEnded?.Invoke();
    }

    /// <summary>An archived session's agent can no longer call back into Fleet.</summary>
    public Task ArchiveAsync(CancellationToken ct)
    {
        End();
        return Task.CompletedTask;
    }

    public string InstanceId { get; }

    public int? ProcessId => _agent.ProcessId;

    public string? ResumeToken { get; }

    public string HarnessType => _identity.HarnessType;

    public HarnessSessionStatus Status { get; private set; } = HarnessSessionStatus.Idle;

    /// <summary>The models the agent offered (<c>session/new</c>'s <c>models</c>), and the one in use.</summary>
    internal IReadOnlyList<ModelInfo> Models => _models;

    /// <summary>Takes the model list a <c>session/new</c> or <c>session/load</c> result carries.</summary>
    internal void ReadModels(JsonElement result)
    {
        (_models, _model) = ParseModels(result, ReadModel);
    }

    /// <summary>The models in a <c>session/new</c> result, each read by <paramref name="read"/>, and the current one.</summary>
    private protected static (IReadOnlyList<ModelInfo> Models, string? Current) ParseModels(JsonElement result, Func<JsonElement, string, ModelInfo> read)
        => result.TryGetProperty("models", out var models) ? ParseModelList(models, "availableModels", read) : ([], null);

    /// <summary>The models listed under <paramref name="name"/>, each once, and the <c>currentModelId</c> beside them.</summary>
    private protected static (IReadOnlyList<ModelInfo> Models, string? Current) ParseModelList(JsonElement owner, string name, Func<JsonElement, string, ModelInfo> read)
    {
        var list = new List<ModelInfo>();
        if (owner.TryGetProperty(name, out var models) && models.ValueKind == JsonValueKind.Array)
        {
            foreach (var model in models.EnumerateArray())
            {
                if (AcpMapper.Str(model, "modelId") is { } id && list.All(m => m.Id != id))
                    list.Add(read(model, id));
            }
        }

        return (list, AcpMapper.Str(owner, "currentModelId"));
    }

    /// <summary>One model the agent offers; a derived session reads what its agent adds (a price).</summary>
    private protected virtual ModelInfo ReadModel(JsonElement model, string id) => new() { Id = id, Name = AcpMapper.Str(model, "name") ?? id };

    /// <summary>Loads the conversation again from the agent, which replays it as updates; none of them reach Fleet as events.</summary>
    internal async Task LoadAsync(JsonArray? mcpServers, CancellationToken ct)
    {
        McpServers = mcpServers;
        _replaying = true;
        _mapper.Replaying = true;
        try
        {
            ReadModels(await LoadOnAsync(_agent, ct).ConfigureAwait(false));
        }
        finally
        {
            _replaying = false;
            _mapper.Replaying = false;
        }
    }

    private Task<JsonElement> LoadOnAsync(IAcpAgent agent, CancellationToken ct)
    {
        var load = new JsonObject { ["sessionId"] = ResumeToken, ["cwd"] = _workingDirectory, ["mcpServers"] = McpServers?.DeepClone() ?? new JsonArray() };
        if (LoadMeta() is { } meta)
            load["_meta"] = meta;
        return agent.Client.RequestAsync("session/load", load, AcpClient.StartupTimeout, ct);
    }

    /// <summary>What a <c>session/load</c> says in <c>_meta</c>, for an agent that takes more than ACP's own; null for nothing.</summary>
    private protected virtual JsonObject? LoadMeta() => null;

    /// <summary>Whether something else the process was started with has changed, so the next prompt needs a new one.</summary>
    private protected virtual Task<bool> NeedsNewProcessAsync() => Task.FromResult(false);

    /// <summary>A new process has taken over: what only the old one knew is gone.</summary>
    private protected virtual void OnRelaunched()
    {
    }

    /// <summary>
    /// An agent lists the tools of Fleet's MCP server once, when its process starts, so a switch that changed since
    /// (Settings → Browser, memory, messages between sessions) takes a new process, which loads the conversation again.
    /// When that fails, the session carries on with the process it has.
    /// </summary>
    private async Task RefreshFleetToolsAsync(CancellationToken ct)
    {
        if (Relaunch is null || ReadFleetTools is null)
            return;

        await _relaunch.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var tools = await ReadFleetTools().ConfigureAwait(false);
            var stale = await NeedsNewProcessAsync().ConfigureAwait(false);
            if ((tools is not null && tools != FleetTools) || stale)
                await RelaunchAsync(tools ?? FleetTools, ct).ConfigureAwait(false);
        }
        finally
        {
            _relaunch.Release();
        }
    }

    private async Task RelaunchAsync(FleetToolSwitches? wanted, CancellationToken ct)
    {
        IAcpAgent? next = null;
        var old = _agent;
        try
        {
            next = await Relaunch!(ct).ConfigureAwait(false);
            _relaunching = true;
            Detach(old);
            Attach(next);
            _agent = next;
            ReadModels(await LoadOnAsync(next, ct).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (next is not null)
            {
                Detach(next);
                Attach(old);
                _agent = old;
                await next.DisposeAsync().ConfigureAwait(false);
            }

            if (ex is OperationCanceledException)
                throw;
            LogRelaunchFailed(_logger, _identity.DisplayName, _fleetSessionId, ex);
            return;
        }
        finally
        {
            _relaunching = false;
        }

        FleetTools = wanted;
        OnRelaunched();
        await old.DisposeAsync().ConfigureAwait(false);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Agent} session {SessionId} couldn't start a process with Fleet's changed tools, so it keeps the one it has")]
    private static partial void LogRelaunchFailed(ILogger logger, string agent, string sessionId, Exception ex);

    public async Task SendPromptAsync(string text, PromptOptions? options, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var images = options?.Attachments ?? [];
        if (images.Any(a => !a.Mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)))
            throw new NotSupportedException($"{_identity.DisplayName} sessions take images, not other kinds of file.");

        ThrowIfOccupied();
        if (Status == HarnessSessionStatus.Running)
        {
            if (options?.Delivery != PromptDelivery.Steer)
                throw new HarnessBusyException(StillWorking);
            await SteerAsync(text, options, ct).ConfigureAwait(false);
            return;
        }

        await RefreshFleetToolsAsync(ct).ConfigureAwait(false);
        if (options?.ModelId is { Length: > 0 } wanted && ModelId(wanted) is { } model && model != _model)
        {
            await _agent.Client.RequestAsync("session/set_model", new JsonObject { ["sessionId"] = ResumeToken, ["modelId"] = model }, ct).ConfigureAwait(false);
            _model = model;
        }

        await SelectAgentAsync(options?.Agent, ct).ConfigureAwait(false);
        Status = HarnessSessionStatus.Running;
        Emit(_mapper.UserPrompt(text, images, options?.MessageId));
        Emit(_mapper.Status(ActivityStatuses.Busy));
        _ = RunPromptAsync(text, images, PromptMeta(options));
    }

    private protected const string StillWorking = "The agent is still working on the last prompt.";

    /// <summary>Throws <see cref="HarnessBusyException"/> while the session does something other than a turn: Fleet queues the prompt and sends it when the session idles.</summary>
    private protected virtual void ThrowIfOccupied()
    {
    }

    /// <summary>Puts a message into the turn that's running. ACP has no way to, so it's busy and Fleet queues the message.</summary>
    private protected virtual Task SteerAsync(string text, PromptOptions options, CancellationToken ct) => throw new HarnessBusyException(StillWorking);

    /// <summary>Switches to the agent a prompt names, for one that has several; an agent ACP knows nothing more of has one.</summary>
    private protected virtual Task SelectAgentAsync(string? agent, CancellationToken ct) => Task.CompletedTask;

    /// <summary>What a <c>session/prompt</c> says in <c>_meta</c>: how an agent takes Fleet's notes and skills, which ACP has no field for; null for nothing.</summary>
    private protected virtual JsonObject? PromptMeta(PromptOptions? options) => null;

    /// <summary>Sets one of the options the agent offers for the session (<c>session/set_config_option</c>).</summary>
    private protected Task SetConfigOptionAsync(string configId, string value, CancellationToken ct)
        => _agent.Client.RequestAsync("session/set_config_option", new JsonObject { ["sessionId"] = ResumeToken, ["configId"] = configId, ["value"] = value }, ct);

    private async Task RunPromptAsync(string text, IReadOnlyList<HarnessAttachment> images, JsonObject? meta)
    {
        try
        {
            var blocks = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text });
            var request = new JsonObject { ["sessionId"] = ResumeToken, ["prompt"] = blocks };
            if (meta is not null)
                request["_meta"] = meta;
            foreach (var image in images)
                blocks.Add((JsonNode)new JsonObject { ["type"] = "image", ["data"] = image.Data, ["mimeType"] = image.Mime, ["uri"] = image.Filename });
            var result = await _agent.Client.RequestAsync("session/prompt", request, CancellationToken.None).ConfigureAwait(false);
            Status = HarnessSessionStatus.Idle;
            SettleAbandonedAsks();
            if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
            {
                Emit(_mapper.Usage(usage));
                ReportTokens(usage);
            }

            Emit(_mapper.EndTurn(AcpMapper.Str(result, "stopReason")));
            OnTurnEnded();
        }
        catch (AcpException ex)
        {
            var alive = !_agent.Client.IsClosed;
            Status = alive ? HarnessSessionStatus.Idle : HarnessSessionStatus.Error;
            SettleAbandonedAsks();
            var why = alive || _agent.Stderr.Length == 0 ? ex.Message : $"{ex.Message} {_agent.Stderr}";
            Emit(_mapper.Fail(why));
            OnTurnEnded();
        }
    }

    /// <summary>The turn is over, however it ended, and its last events are out.</summary>
    private protected virtual void OnTurnEnded()
    {
    }

    /// <summary>
    /// What the turn used goes to the analytics collector, which adds it to the session's tokens (the status bar's count).
    /// The agent's input counts the cached tokens, which Fleet counts apart.
    /// </summary>
    private void ReportTokens(JsonElement usage)
    {
        if (_analytics is null)
            return;
        double Count(string name) => usage.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var n) ? Math.Max(0, n) : 0;
        var cacheRead = Count("cachedReadTokens");
        var cacheWrite = Count("cachedWriteTokens");
        var reasoning = Count("thoughtTokens");
        var input = Math.Max(0, Count("inputTokens") - cacheRead - cacheWrite);
        var output = Math.Max(0, Count("outputTokens") - reasoning);
        if (input + output + reasoning + cacheRead + cacheWrite <= 0)
            return;
        _analytics.AcceptTokenEvent(new TokenEventData(
            EventId: $"{_fleetSessionId}:{Guid.NewGuid():N}",
            SessionId: _fleetSessionId,
            ProjectId: _projectId,
            ProjectName: _projectName,
            WorkspaceDirectory: _workingDirectory,
            ModelId: _model,
            ProviderId: _identity.ProviderId,
            TokensInput: input,
            TokensOutput: output,
            TokensReasoning: reasoning,
            TokensCacheRead: cacheRead,
            TokensCacheWrite: cacheWrite,
            TokensTotal: input + output + reasoning + cacheRead + cacheWrite,
            Cost: 0,
            EstimatedCost: null,
            CreatedAt: DateTimeOffset.UtcNow,
            UserId: _ownerUserId));
    }

    private static string ModelId(string id) => id.Contains('/') ? id[(id.LastIndexOf('/') + 1)..] : id;

    /// <summary>The list the agent last reported, kept by the mapper (it also fills while a loaded conversation replays).</summary>
    public Task<IReadOnlyList<TodoEntry>?> GetTodosAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<TodoEntry>?>(_mapper.Todos());

    public async Task AbortAsync(CancellationToken ct)
    {
        foreach (var id in _asks.Keys)
            Settle(id, PermissionReplies.Reject, "cancelled");
        await _agent.Client.NotifyAsync("session/cancel", new JsonObject { ["sessionId"] = ResumeToken }, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task BindPermissionRulesAsync(IPermissionRules rules, CancellationToken ct) => _permissions.BindAsync(rules, ct);

    public Task ApplyPermissionsAsync(PermissionPolicy policy, CancellationToken ct)
    {
        _permissions.Policy = policy;
        return Task.CompletedTask;
    }

    public async Task ReplyToPermissionAsync(string requestId, string reply, string? message, CancellationToken ct)
    {
        var entry = _permissions.Pending.Get(requestId)
            ?? throw new KeyNotFoundException($"Permission request '{requestId}' isn't waiting for an answer.");
        if (reply == PermissionReplies.Always)
            await _permissions.AllowFromNowOnAsync(entry.Ask, ct).ConfigureAwait(false);
        Settle(requestId, reply, null);
    }

    /// <summary>The agent's <c>session/request_permission</c>: answered by the level at once, or by the user when they get to it.</summary>
    private async Task<JsonNode?> OnRequestAsync(string method, JsonElement parameters)
    {
        if (method != "session/request_permission")
            throw new AcpException($"Fleet doesn't handle {method}.", AcpException.MethodNotFound);

        var call = parameters.GetProperty("toolCall");
        var tool = _mapper.ToolNameOf(call);
        if (_permissions.Decide(tool, []) is { } decision)
            return Outcome(parameters, decision);

        var id = Guid.NewGuid().ToString("N");
        var ask = DescribeAsk(call, new PermissionAsk
        {
            Id = id,
            SessionId = _fleetSessionId,
            Kind = PermissionKinds.Classify(tool),
            Tool = tool,
            Title = _mapper.CommandOf(call, AcpMapper.Str(call, "toolCallId")) ?? AcpMapper.Str(call, "title"),
            CallId = AcpMapper.Str(call, "toolCallId"),
            Directory = _workingDirectory,
        });
        var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _asks[id] = answer;
        _permissions.Pending.Add(ask, _fleetSessionId);
        Emit(PermissionEvents.Asked(ask, _fleetSessionId));
        Emit(_mapper.Status(ActivityStatuses.WaitingInput));
        var reply = await answer.Task.ConfigureAwait(false);
        return Outcome(parameters, reply);
    }

    /// <summary>The ask as the user sees it, with what a derived session can tell about <paramref name="call"/>.</summary>
    private protected virtual PermissionAsk DescribeAsk(JsonElement call, PermissionAsk ask) => ask;

    /// <summary>
    /// The ACP answer for Fleet's: the option of the matching kind, or for Always one that allows once when the agent offers
    /// no <c>allow_always</c> (Fleet remembers the rule itself), or a cancelled outcome when there is none.
    /// </summary>
    private static JsonObject Outcome(JsonElement request, string reply)
    {
        string[] wanted = reply switch
        {
            PermissionReplies.Once => ["allow_once"],
            PermissionReplies.Always => ["allow_always", "allow_once"],
            _ => ["reject_once"],
        };
        if (request.TryGetProperty("options", out var options) && options.ValueKind == JsonValueKind.Array)
        {
            foreach (var kind in wanted)
            {
                foreach (var option in options.EnumerateArray())
                {
                    if (AcpMapper.Str(option, "kind") == kind && AcpMapper.Str(option, "optionId") is { } optionId)
                        return new JsonObject { ["outcome"] = new JsonObject { ["outcome"] = "selected", ["optionId"] = optionId } };
                }
            }
        }

        return new JsonObject { ["outcome"] = new JsonObject { ["outcome"] = "cancelled" } };
    }

    /// <summary>A turn that ended has no use for an ask the agent never waited out: the card and Needs you come down.</summary>
    private void SettleAbandonedAsks()
    {
        foreach (var id in _asks.Keys)
            Settle(id, PermissionReplies.Gone, null);
    }

    private void Settle(string id, string reply, string? _)
    {
        if (!_asks.TryRemove(id, out var answer))
            return;
        answer.TrySetResult(reply);
        var settled = _permissions.Pending.Remove(id);
        if (settled is not null)
            Emit(PermissionEvents.Replied(settled.Ask, reply, _fleetSessionId));
        if (!_permissions.Pending.Any && Status == HarnessSessionStatus.Running)
            Emit(_mapper.Status(ActivityStatuses.Busy));
        // A view's call can come between turns: answered, the session is idle again, not waiting on the user.
        else if (!_permissions.Pending.Any && settled?.Ask.View is not null)
            Emit(_mapper.Status(ActivityStatuses.Idle));
    }

    private void OnNotification(string method, JsonElement parameters)
    {
        if (_relaunching)
            return;
        var events = MapNotification(method, parameters);
        if (!_replaying)
            Emit(events);
    }

    /// <summary>The events of a notification from the agent; a derived session adds its agent's own. None of them go out while a conversation replays.</summary>
    private protected virtual IReadOnlyList<HarnessEvent> MapNotification(string method, JsonElement parameters)
        => method == "session/update" && parameters.TryGetProperty("update", out var update) ? _mapper.Update(update) : [];

    /// <inheritdoc />
    public bool ProcessGone => Volatile.Read(ref _processGone);

    private bool _processGone;

    private void OnClosed()
    {
        if (_relaunching)
            return;
        End();
        if (_disposed)
            return;
        // The agent exited on its own: the next prompt wakes the session on a new process instead of going to this dead one.
        Volatile.Write(ref _processGone, true);
        Status = HarnessSessionStatus.Error;
        foreach (var id in _asks.Keys)
            Settle(id, PermissionReplies.Gone, null);
    }

    private protected void Emit(HarnessEvent evt) => _events.Writer.TryWrite(evt);

    private protected void Emit(IEnumerable<HarnessEvent> events)
    {
        foreach (var evt in events)
            Emit(evt);
    }

    public Task<MessagePage> GetMessagesAsync(MessageQuery? query, CancellationToken ct)
    {
        return Task.FromResult(Page(_mapper.Messages(), query));
    }

    /// <summary>One page of a conversation: what comes before the message asked for, the last <c>Limit</c> of it.</summary>
    internal static MessagePage Page(IEnumerable<HarnessMessage> all, MessageQuery? query)
    {
        var messages = all.ToList();
        if (!string.IsNullOrWhiteSpace(query?.Before) && messages.FindIndex(m => m.Id == query.Before) is >= 0 and var at)
            messages = messages[..at];
        var more = query?.Limit is { } limit && messages.Count > limit;
        if (more)
            messages = messages[^query!.Limit!.Value..];
        return new MessagePage(messages, more);
    }

    public async IAsyncEnumerable<HarnessEvent> SubscribeAsync([EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var evt in _events.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            yield return evt;
    }

    public Task WaitForEventSubscriptionAsync(CancellationToken ct) => Task.CompletedTask;

    public Task<HealthCheckResult> CheckHealthAsync(CancellationToken ct)
        => Task.FromResult(_agent.IsRunning ? new HealthCheckResult(true, null) : new HealthCheckResult(false, $"The {_identity.DisplayName} process is not running."));

    public Task<string?> GetActivityStatusAsync(CancellationToken ct) => Task.FromResult<string?>(null);

    public Task<IReadOnlyList<ProviderInfo>> GetProvidersAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<ProviderInfo>>([new ProviderInfo { Id = _identity.ProviderId, Name = _identity.DisplayName, Models = _models }]);

    public virtual Task<IReadOnlyList<AgentInfo>> GetAgentsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<AgentInfo>>([]);

    public virtual Task<IReadOnlyList<CommandInfo>> GetCommandsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<CommandInfo>>([]);

    public virtual Task<string?> AskOffTheRecordAsync(string prompt, CancellationToken ct) => Task.FromResult<string?>(null);

    /// <summary>Sends <c>/name arguments</c> as a prompt, as ACP has it: the agent expands it, and the conversation keeps what was typed.</summary>
    public async Task<string?> SendCommandAsync(CommandOptions options, CancellationToken ct)
    {
        await SendPromptAsync(CommandFormatting.FormatCommandPrompt(options),
            new PromptOptions { Agent = options.Agent, ModelId = options.ModelId, MessageId = options.MessageId }, ct).ConfigureAwait(false);
        return options.MessageId;
    }

    public Task AnswerQuestionAsync(string requestId, IReadOnlyList<IReadOnlyList<string>> answers, CancellationToken ct)
        => throw new NotSupportedException($"{_identity.DisplayName} sessions don't ask questions yet.");

    public Task RejectQuestionAsync(string requestId, CancellationToken ct)
        => throw new NotSupportedException($"{_identity.DisplayName} sessions don't ask questions yet.");

    public async Task StopAsync(CancellationToken ct)
    {
        if (_disposed)
            return;
        Status = HarnessSessionStatus.Stopped;
        await DisposeAsync().ConfigureAwait(false);
    }

    public Task DeleteAsync(CancellationToken ct) => StopAsync(ct);

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        // A process swap under way finishes first, so the process this ends is the one the session kept.
        var gated = await _relaunch.WaitAsync(RelaunchWait).ConfigureAwait(false);
        End();
        foreach (var id in _asks.Keys)
            Settle(id, PermissionReplies.Gone, null);
        _events.Writer.TryComplete();
        await _agent.DisposeAsync().ConfigureAwait(false);
        if (gated)
            _relaunch.Release();
    }
}
