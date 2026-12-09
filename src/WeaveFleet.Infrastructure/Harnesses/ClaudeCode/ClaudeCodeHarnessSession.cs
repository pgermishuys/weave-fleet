using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using WeaveFleet.Application.Analytics;
using WeaveFleet.Application.Configuration;
using WeaveFleet.Application.FleetTools;
using WeaveFleet.Application.Harnesses;
using WeaveFleet.Application.Sessions;
using WeaveFleet.Application.Sessions.Creation;
using WeaveFleet.Domain.Entities;
using WeaveFleet.Domain.Harnesses;
using WeaveFleet.Domain.Identity;
using WeaveFleet.Domain.Repositories;
using WeaveFleet.Infrastructure.Users;

namespace WeaveFleet.Infrastructure.Harnesses.ClaudeCode;

/// <summary>
/// Wraps a Claude Code CLI session for a single Fleet session.
/// Implements <see cref="IHarnessSession"/> with full database persistence.
/// Each instance owns its own message persistence — the relay is not involved.
/// <para>
/// One <c>claude</c> process runs the session's prompts one after another, so the work an agent leaves running in the
/// background (a <c>Bash</c> call with <c>run_in_background</c>, a <c>Monitor</c>, a background subagent) carries on
/// after its turn. When that work finishes Claude Code starts a turn by itself, which Fleet shows like any other.
/// The process ends when the session stops, when Fleet shuts down, and once it has been idle for
/// <see cref="ClaudeCodeOptions.IdleShutdownSeconds"/> with no background work; the next prompt starts another with
/// <c>--resume</c>. What the agent started from its shell and left running (a dev server) isn't the process's: an idle stop
/// leaves it running. On Windows the session's processes share one Job Object, which ends it when the session is archived
/// or stops.
/// </para>
/// <para>
/// That work is Fleet's running work (<see cref="ClaudeCodeTasks"/>, reported as <c>work.*</c> events). A subagent's
/// own steps (the lines that carry its call's <c>parent_tool_use_id</c>) go to a hidden child session of their own,
/// nested under the conversation that started the subagent. A child session is read-only: Claude Code can't prompt a
/// subagent on its own, so its instance (<c>readOnlyChild</c>) only reads what this one saved.
/// </para>
/// </summary>
internal sealed class ClaudeCodeHarnessSession : IHarnessSession
{
    private static readonly Action<ILogger, string, Exception?> LogSendPrompt =
        LoggerMessage.Define<string>(LogLevel.Debug, new EventId(1, "SendPrompt"),
            "Sending prompt to ClaudeCode instance {InstanceId}.");

    private static readonly Action<ILogger, string, Exception?> LogAbort =
        LoggerMessage.Define<string>(LogLevel.Information, new EventId(2, "Abort"),
            "Aborting ClaudeCode instance {InstanceId}.");

    private static readonly Action<ILogger, string, Exception?> LogStop =
        LoggerMessage.Define<string>(LogLevel.Information, new EventId(3, "Stop"),
            "Stopping ClaudeCode instance {InstanceId}.");

    private static readonly Action<ILogger, string, Exception?> LogPersistFailed =
        LoggerMessage.Define<string>(LogLevel.Warning, new EventId(4, "PersistFailed"),
            "Failed to persist message for ClaudeCode session {SessionId}.");

    private static readonly Action<ILogger, string, Exception?> LogSessionId =
        LoggerMessage.Define<string>(LogLevel.Debug, new EventId(5, "SessionId"),
            "ClaudeCode session ID: {SessionId}.");

    private static readonly Action<ILogger, string, Exception?> LogPumpFailed =
        LoggerMessage.Define<string>(LogLevel.Warning, new EventId(6, "PumpFailed"),
            "Reading output from ClaudeCode instance {InstanceId} failed.");

    private static readonly Action<ILogger, string, string, int, string, Exception?> LogWorkLost =
        LoggerMessage.Define<string, string, int, string>(LogLevel.Warning, new EventId(7, "WorkLost"),
            "Claude Code for session {SessionId} ended ({Reason}) with {Count} background task(s) still running; that work is lost: {Tasks}");

    private static readonly Action<ILogger, string, string, Exception?> LogProcessEnded =
        LoggerMessage.Define<string, string>(LogLevel.Information, new EventId(8, "ProcessEnded"),
            "Claude Code for session {SessionId} ended: {Reason}.");

    private static readonly Action<ILogger, string, string, string, Exception?> LogRequestRefused =
        LoggerMessage.Define<string, string, string>(LogLevel.Warning, new EventId(9, "RequestRefused"),
            "Claude Code for session {SessionId} didn't do '{Request}': {Error}");

    private static readonly Action<ILogger, string, string, string, Exception?> LogBackgroundWork =
        LoggerMessage.Define<string, string, string>(LogLevel.Debug, new EventId(10, "BackgroundWork"),
            "Claude Code for session {SessionId}: {Change}; running in the background: {Tasks}");

    private static readonly Action<ILogger, string, Exception?> LogWakeTurn =
        LoggerMessage.Define<string>(LogLevel.Information, new EventId(11, "WakeTurn"),
            "Claude Code for session {SessionId} started a turn by itself.");

    private static readonly Action<ILogger, string, string, Exception?> LogChildFailed =
        LoggerMessage.Define<string, string>(LogLevel.Warning, new EventId(12, "ChildFailed"),
            "Claude Code for session {SessionId}: couldn't make a child session for subagent call {CallId}; its steps aren't kept.");

    private static readonly Action<ILogger, string, Exception?> LogFleetToolsUnread =
        LoggerMessage.Define<string>(LogLevel.Warning, new EventId(13, "FleetToolsUnread"),
            "Claude Code for session {SessionId}: couldn't read which of Fleet's tools it gets; it keeps the ones it has.");

    private readonly string _workingDirectory;
    private readonly ClaudeCodeOptions _config;
    private readonly IReadOnlyDictionary<string, string> _environmentVariables;
    private readonly TimeSpan _shutdownTimeout;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly string _fleetSessionId;
    private readonly string _ownerUserId;
    private readonly ILogger<ClaudeCodeHarnessSession> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly IAnalyticsCollector? _analyticsCollector;
    private readonly string? _projectId;
    private readonly string? _projectName;

    // Bounded channel for event delivery (DropOldest so slow consumers don't stall the pump)
    private readonly Channel<HarnessEvent> _eventChannel =
        Channel.CreateBounded<HarnessEvent>(new BoundedChannelOptions(1000)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            // The pump writes, and so does an answer to an ask.
            SingleWriter = false,
            SingleReader = false,
        });

    // Held while a prompt is being sent, and by the idle shutdown, so neither starts or stops the process under the other.
    private readonly SemaphoreSlim _promptLock = new(1, 1);

    // Guards the turn, the process and the background work, which the pump, prompts, Stop and the timers all change.
    private readonly Lock _gate = new();

    // The running prompt's messages (see Conversation), started afresh with each turn.
    private readonly Conversation _root;

    // The session's permission level, the asks waiting on the user (with the input each tool call asked with, which the
    // answer sends back), and what they said not to ask again about.
    private readonly PermissionGate _permissions = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, System.Text.Json.JsonElement> _askInputs = new(StringComparer.Ordinal);

    // The work the agent left running: what Fleet shows, whether the process may stop when idle, and what was lost when
    // it ends anyway.
    private readonly ClaudeCodeTasks _tasks = new();

    /// <summary>The agent's todo list, from its calls in every conversation: subagents keep the session's list too.</summary>
    private readonly ClaudeCodeTodos _todos = new();

    // A subagent's child session: Claude Code can't prompt it, so this instance only reads what its parent saved.
    private readonly bool _readOnlyChild;

    // The bridge token each process gets for calling Fleet (FLEET_URL), and where Fleet listens; none in tests.
    private readonly ClaudeCodeBridgeTokenRegistry? _bridgeTokens;
    private readonly Func<string?> _fleetUrl;
    private FleetToolCallRecords? _fleetToolCalls;

    // The models the picker offers; Claude Code's own list, from the runtime.
    private readonly ClaudeCodeCatalog? _catalog;
    private readonly ClaudeCodeFleetSkills? _skills;

    // AskUserQuestion calls waiting on the user, by tool call: Claude Code's request, and the questions it asked.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, PendingQuestion> _questions = new(StringComparer.Ordinal);

    // What the user answered each question call with, kept with the call once it returns.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, IReadOnlyList<IReadOnlyList<string>>> _answers = new(StringComparer.Ordinal);

    // What claude --resume says when the session's transcript is gone.
    private const string ResumeGonePrefix = "No conversation found with session ID:";

    private string? _claudeSessionId;    // captured from init message, used for --resume
    // Where the transcript ended when the running process last finished a turn: a turn added after it came from elsewhere.
    private (string Path, long Length)? _transcriptMark;
    // The memory notes from the session's first prompt, sent with every prompt after it: a system prompt that changes
    // between --resume runs can't reuse the conversation's prompt cache.
    private string? _memoryNotes;
    private string? _modelId;             // captured from init or result messages

    // The context window: the last call reported (its message id; Claude Code repeats a call's usage on each of its
    // lines), and the model's limits from the last result line.
    private string? _reportedContextCallId;
    private int? _contextWindow;
    private int? _maxOutputTokens;
    private HarnessSessionStatus _status = HarnessSessionStatus.Idle;
    private ClaudeCodeProcessManager? _process;
    private ProcessSettings? _processSettings;
    private Task _pump = Task.CompletedTask;
    private Turn? _turn;
    private ITimer? _idleTimer;
    private volatile bool _aborting;

    // The session's Job Object on Windows, which each claude process joins: closing it ends what the agent left running.
    private System.Runtime.InteropServices.SafeHandle? _processGroup;

    // When the limit that turned a claude.ai login away resets (rate_limit_event); cleared once a window allows again.
    private DateTimeOffset? _rejectedResetAt;

    // The message Claude Code wrote itself when the turn's model call failed, held back until the result says whether a
    // limit ended the turn: then the failure card says it instead.
    private ClaudeCodeAssistantMessage? _apiErrorMessage;

    // Claude Code said it's retrying a failed model call; the session reads as retrying until its next output.
    private bool _retrying;

    // The divider for the compaction that just happened, until its summary arrives.
    private HarnessMessage? _compactionDivider;

    // What the process has cost so far: its result lines give the total since it started, so a turn's cost is the
    // difference.
    private decimal _processCost;
    private bool _disposed;

    /// <summary>Initialises the instance with all required dependencies.</summary>
    public ClaudeCodeHarnessSession(
        string instanceId,
        string fleetSessionId,
        string workingDirectory,
        ClaudeCodeOptions config,
        IReadOnlyDictionary<string, string> environmentVariables,
        TimeSpan shutdownTimeout,
        IServiceScopeFactory scopeFactory,
        ILogger<ClaudeCodeHarnessSession> logger,
        ILoggerFactory loggerFactory,
        string ownerUserId,
        IAnalyticsCollector? analyticsCollector = null,
        string? projectId = null,
        string? projectName = null,
        string? claudeSessionId = null,
        bool readOnlyChild = false,
        ClaudeCodeBridgeTokenRegistry? bridgeTokens = null,
        Func<string?>? fleetUrl = null,
        ClaudeCodeCatalog? catalog = null,
        ClaudeCodeFleetSkills? skills = null)
    {
        InstanceId = instanceId;
        _fleetSessionId = fleetSessionId;
        _workingDirectory = workingDirectory;
        _config = config;
        _environmentVariables = environmentVariables;
        _shutdownTimeout = shutdownTimeout;
        _scopeFactory = scopeFactory;
        _logger = logger;
        _loggerFactory = loggerFactory;
        _ownerUserId = ownerUserId;
        _analyticsCollector = analyticsCollector;
        _projectId = projectId;
        _projectName = projectName;
        _claudeSessionId = claudeSessionId;
        _readOnlyChild = readOnlyChild;
        _bridgeTokens = bridgeTokens;
        _fleetUrl = fleetUrl ?? (() => null);
        _catalog = catalog;
        _skills = skills;
        _root = new Conversation(fleetSessionId);
        ChildSessions = MakeChildSessionAsync;
    }

    /// <summary>The clock for the idle shutdown and the turn timeout; the system's unless a test says otherwise.</summary>
    internal TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>
    /// How long a turn that owes a wake turn (<see cref="Turn.OwesWake"/>) waits after its <c>result</c> for Claude to
    /// start it before it counts as over. The wake turn opens with its <c>init</c> as soon as the result is out.
    /// </summary>
    internal TimeSpan WakeGrace { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>The background work Claude Code has reported and not yet reported finished, by task id.</summary>
    internal IReadOnlyCollection<string> BackgroundWork
    {
        get
        {
            lock (_gate)
                return [.. _tasks.Background.Keys];
        }
    }

    /// <summary>
    /// Makes (or finds) the hidden Fleet session a subagent's steps go to: under Fleet session <c>parent</c>, for the
    /// subagent called with tool call <c>callId</c>, titled <c>title</c>. Returns its id, or null when it can't be made.
    /// Fleet's <see cref="SessionCreation.EnsureDelegatedChildSessionAsync"/> unless a test says otherwise.
    /// </summary>
    internal Func<string, string, string, Task<string?>> ChildSessions { get; init; }

    /// <inheritdoc />
    public string InstanceId { get; }

    /// <inheritdoc />
    public int? ProcessId => _process?.ProcessId;

    /// <inheritdoc />
    public string HarnessType => "claude-code";

    /// <inheritdoc />
    public string? ResumeToken => _claudeSessionId;

    /// <inheritdoc />
    public HarnessSessionStatus Status => _status;

    // -----------------------------------------------------------------------
    // IHarnessSession
    // -----------------------------------------------------------------------

    /// <inheritdoc />
    public async Task SendPromptAsync(string text, PromptOptions? options, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_readOnlyChild)
        {
            throw new InvalidOperationException(
                "This is a Claude Code subagent's session: Claude Code can't prompt a subagent on its own. Ask the session that started it.");
        }

        // A message for the running turn goes straight in: Claude Code reads it at the agent's next step.
        if (options?.Delivery == PromptDelivery.Steer && await TrySteerAsync(text, options, ct).ConfigureAwait(false))
            return;

        // A caller that can't wait: the lock is taken by a prompt that is starting or waiting on a turn, which is busy too.
        var failIfBusy = options?.FailIfBusy == true;
        if (failIfBusy)
        {
            if (!await _promptLock.WaitAsync(0, ct).ConfigureAwait(false))
                throw new HarnessBusyException(BusyMessage);
        }
        else
        {
            await _promptLock.WaitAsync(ct).ConfigureAwait(false);
        }

        try
        {
            LogSendPrompt(_logger, InstanceId, null);

            // 1. One turn at a time: a prompt sent mid-turn (Fleet's, or one Claude Code started by itself) waits for
            //    that turn to end, unless the caller can't wait.
            var promptId = options?.MessageId ?? AscendingMessageId.New();
            var turn = await BeginPromptedTurnAsync(promptId, failIfBusy, ct).ConfigureAwait(false);
            try
            {
                // The conversation is read back from Fleet's database, so the prompt is saved there, under
                // the id Fleet already showed it with.
                await PersistUserPromptAsync(text, options, promptId, steered: false).ConfigureAwait(false);

                // 2. Emit session busy status
                var busyEvent = ClaudeCodeMapper.CreateSessionStatusEvent(_fleetSessionId, "busy");
                await _eventChannel.Writer.WriteAsync(busyEvent, ct).ConfigureAwait(false);

                // 3. Send it to the session's claude process, starting one if there's none, with Fleet's notes to the
                //    model ahead of it.
                _memoryNotes ??= options?.MemoryNotes;
                var (wireText, notes) = WithSkills(text, options);
                var entryUuid = Guid.NewGuid().ToString();
                var line = ClaudeCodeInput.UserMessage(wireText, notes, options?.Attachments, entryUuid);
                await ClaimTranscriptEntriesAsync(entryUuid).ConfigureAwait(false);
                var process = await EnsureProcessAsync(options, ct).ConfigureAwait(false);
                if (!await SendToAsync(process, turn, line, ct).ConfigureAwait(false))
                {
                    // It exited between turns; a new one resumes the conversation.
                    await StopProcessAsync(process, "it stopped reading its input").ConfigureAwait(false);
                    process = await EnsureProcessAsync(options, ct).ConfigureAwait(false);
                    if (!await SendToAsync(process, turn, line, ct).ConfigureAwait(false))
                        throw new InvalidOperationException(await DescribeExitBeforePromptAsync(process).ConfigureAwait(false));
                }

                // The account's usage limits, once per process, so they show before the turn reports them. Claude Code
                // calls the request experimental; an answer without limits (an API key, a gateway) or none at all leaves
                // them unknown.
                if (!process.UsageAsked)
                {
                    process.UsageAsked = true;
                    _ = ReadUsageLimitsAsync(process);
                }
            }
            catch
            {
                bool ended;
                lock (_gate)
                    ended = EndTurn(turn);
                if (ended)
                {
                    await _eventChannel.Writer.WriteAsync(ClaudeCodeMapper.CreateSessionIdleEvent(_fleetSessionId), CancellationToken.None)
                        .ConfigureAwait(false);
                }

                throw;
            }
        }
        finally
        {
            _promptLock.Release();
        }
    }

    /// <summary>
    /// Writes a prompt into the running turn. Claude Code reads it when the agent's current step ends (a tool call
    /// returns), in the same turn, and goes on from there; the command running meanwhile isn't stopped (Fleet doesn't
    /// send the <c>priority: now</c> that would). Claude Code doesn't write the message back, so it's saved here, under
    /// the id Fleet showed it with when it was sent. False when no turn is running on a live process: the prompt then
    /// starts one of its own.
    /// </summary>
    private async Task<bool> TrySteerAsync(string text, PromptOptions options, CancellationToken ct)
    {
        ClaudeCodeProcessManager? process;
        lock (_gate)
            process = _turn?.Process is { IsRunning: true } running && ReferenceEquals(running, _process) ? running : null;
        if (process is null)
            return false;

        LogSendPrompt(_logger, InstanceId, null);
        var (wireText, notes) = WithSkills(text, options);
        var entryUuid = Guid.NewGuid().ToString();
        var line = ClaudeCodeInput.UserMessage(wireText, notes, options.Attachments, entryUuid);
        await ClaimTranscriptEntriesAsync(entryUuid).ConfigureAwait(false);
        if (!await process.WriteLineAsync(line, ct).ConfigureAwait(false))
            return false;

        // Had the turn just ended, Claude Code starts one with it by itself, which Fleet follows like any other.
        await PersistUserPromptAsync(text, options, options.MessageId ?? AscendingMessageId.New(), steered: true).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// What goes to Claude Code when the user named skills with <c>$</c>: the first as <c>/name</c> ahead of the text, the
    /// one form Claude Code expands, and the rest in a note for the model. The conversation keeps the user's own words
    /// (<see cref="PersistUserPromptAsync"/> gets the text as typed).
    /// </summary>
    internal static (string Text, IReadOnlyList<string>? Notes) WithSkills(string text, PromptOptions? options)
    {
        if (options?.Skills is not { Count: > 0 } skills)
            return (text, options?.ModelNotes);

        var notes = skills.Count > 1 ? [.. options.ModelNotes ?? [], SkillMentions.Note(skills.Skip(1).ToList())] : options.ModelNotes;
        return ($"/{skills[0]} {text}", notes);
    }

    private const string BusyMessage = "Claude Code is working on a turn.";

    /// <summary>
    /// Waits for a running turn to end, then starts Fleet's, whose replies name <paramref name="promptId"/>; with
    /// <paramref name="failIfBusy"/> it throws instead.
    /// </summary>
    private async Task<Turn> BeginPromptedTurnAsync(string promptId, bool failIfBusy, CancellationToken ct)
    {
        while (true)
        {
            Task running;
            lock (_gate)
            {
                if (_status is HarnessSessionStatus.Stopping or HarnessSessionStatus.Stopped)
                    throw new ObjectDisposedException(nameof(ClaudeCodeHarnessSession), "The session has stopped.");
                if (_turn is null)
                {
                    var turn = BeginTurn(process: null);
                    _root.PromptId = promptId;
                    return turn;
                }
                if (failIfBusy)
                    throw new HarnessBusyException(BusyMessage);
                running = _turn.Done.Task;
            }

            await running.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    /// <summary>Writes the prompt to <paramref name="process"/>; from then on the turn is that process's.</summary>
    private async Task<bool> SendToAsync(ClaudeCodeProcessManager process, Turn turn, string line, CancellationToken ct)
    {
        lock (_gate)
            turn.Process ??= process;
        if (await process.WriteLineAsync(line, ct).ConfigureAwait(false))
            return true;

        lock (_gate)
        {
            if (ReferenceEquals(turn.Process, process))
                turn.Process = null;
        }

        return false;
    }

    /// <summary>
    /// The session's claude process, set up for this prompt: a running one switches model, effort and permission mode
    /// with control requests; one that can't is replaced. A new one resumes the conversation.
    /// </summary>
    private async Task<ClaudeCodeProcessManager> EnsureProcessAsync(PromptOptions? options, CancellationToken ct)
    {
        var policy = _permissions.Policy;
        ClaudeCodeProcessManager? process;
        ProcessSettings? current;
        lock (_gate)
        {
            process = _process;
            current = _processSettings;
        }

        var wanted = new ProcessSettings(
            PermissionMode: PermissionModeFor(policy),
            ReadOnly: policy.ReadOnly,
            Model: options?.ModelId ?? _config.DefaultModel,
            // The reserved "model default" is kept as asked, so a running process is reset; a new one starts without --effort.
            Effort: options?.Effort,
            FleetTools: await ReadFleetToolsAsync(current?.FleetTools).ConfigureAwait(false),
            Skills: await ReadSkillsAsync().ConfigureAwait(false));

        if (process is { IsRunning: true } && current is not null)
        {
            // A turn typed in a terminal (claude --resume) lands in the transcript but not in this process's memory: a
            // new process resumes from the file and so has it. Not while work it left running would end with it.
            if (_transcriptMark is { } mark && ClaudeTranscriptTail.HasTurnsAfter(mark))
            {
                bool working;
                lock (_gate)
                    working = _tasks.HasBackgroundWork;
                if (!working)
                {
                    _transcriptMark = null;
                    await StopProcessAsync(process, "a terminal added turns to the session's transcript").ConfigureAwait(false);
                    return await StartProcessAsync(wanted, ct).ConfigureAwait(false);
                }
            }

            // Claude Code lists an MCP server's tools and its skills when it starts, so a switch that changed since
            // (memory, messages between sessions, Settings → Permissions, a built-in skill) takes a new process, which resumes
            // the conversation. Not while work it left running would end with it: until that's done, the process keeps
            // the tools and skills it has.
            // A process started without the read-only rules can't switch to them (they're arguments), nor back.
            if (current.ReadOnly != wanted.ReadOnly)
            {
                await StopProcessAsync(process, "its read-only rules changed").ConfigureAwait(false);
                return await StartProcessAsync(wanted, ct).ConfigureAwait(false);
            }

            if (current.FleetTools != wanted.FleetTools || current.Skills != wanted.Skills)
            {
                bool working;
                lock (_gate)
                    working = _tasks.HasBackgroundWork;
                if (!working)
                {
                    await StopProcessAsync(process, "Fleet's tools or skills for it changed").ConfigureAwait(false);
                    return await StartProcessAsync(wanted, ct).ConfigureAwait(false);
                }

                wanted = wanted with { FleetTools = current.FleetTools, Skills = current.Skills };
            }

            // A prompt that names no model or effort keeps what the process runs.
            var model = wanted.Model ?? current.Model;
            var effort = PromptEffort.IsModelDefault(wanted.Effort) ? null : wanted.Effort ?? current.Effort;
            if (await SwitchAsync(process, current.PermissionMode, wanted.PermissionMode,
                    id => ClaudeCodeInput.SetPermissionMode(id, wanted.PermissionMode), ct).ConfigureAwait(false)
                && await SwitchAsync(process, current.Model, model,
                    id => ClaudeCodeInput.SetModel(id, model!), ct).ConfigureAwait(false)
                && await SwitchAsync(process, current.Effort, effort,
                    id => ClaudeCodeInput.SetEffort(id, effort), ct,
                    clearing: PromptEffort.IsModelDefault(wanted.Effort)).ConfigureAwait(false))
            {
                lock (_gate)
                    _processSettings = wanted with { Model = model, Effort = effort };
                return process;
            }

            await StopProcessAsync(process, "it couldn't switch to the prompt's model, effort or permission settings").ConfigureAwait(false);
        }
        else if (process is not null)
        {
            await StopProcessAsync(process, "it had exited").ConfigureAwait(false);
        }

        return await StartProcessAsync(wanted, ct).ConfigureAwait(false);
    }

    /// <summary>Notes where the transcript ends, as the process leaves it after a turn.</summary>
    private void MarkTranscript()
    {
        if (_claudeSessionId is not { Length: > 0 } id)
            return;

        _transcriptMark = ClaudeTranscriptTail.Mark(
            id, _workingDirectory, _environmentVariables.GetValueOrDefault("CLAUDE_CONFIG_DIR"));
    }

    /// <summary>Asks the running process to change a setting; true when it's already that, or it did.</summary>
    private async Task<bool> SwitchAsync(
        ClaudeCodeProcessManager process, string? from, string? to, Func<string, string> request, CancellationToken ct,
        bool clearing = false)
    {
        // A null target means "name nothing, keep it", unless the prompt asked to clear the setting.
        if ((to is null && !clearing) || string.Equals(from, to, StringComparison.Ordinal))
            return true;

        var requestId = $"fleet-{Guid.NewGuid():N}";
        var line = request(requestId);
        var answer = await process.RequestAsync(requestId, line, _shutdownTimeout, ct).ConfigureAwait(false);
        if (answer?.Subtype == "success")
            return true;

        LogRequestRefused(_logger, _fleetSessionId, line, answer?.Error ?? "no answer", null);
        return false;
    }

    private async Task<ClaudeCodeProcessManager> StartProcessAsync(ProcessSettings settings, CancellationToken ct)
    {
        var readOnly = settings.ReadOnly;
        var processManager = new ClaudeCodeProcessManager(
            _loggerFactory.CreateLogger<ClaudeCodeProcessManager>());

        // The agent reaches Fleet's API under a path that names this process (FLEET_URL), so its calls are this session's
        // whatever Fleet binds to. The token is the process's own: it stops working when the process ends.
        var environment = new Dictionary<string, string>(_environmentVariables, StringComparer.Ordinal);
        if (_bridgeTokens is not null)
        {
            var bridgeToken = _bridgeTokens.Issue(_fleetSessionId, _ownerUserId);
            processManager.BridgeToken = bridgeToken;
            environment["FLEET_BRIDGE_TOKEN"] = bridgeToken;
            environment["FLEET_HARNESS_SESSION_ID"] = _fleetSessionId;
            if (_fleetUrl() is { Length: > 0 } fleetUrl)
                environment["FLEET_URL"] = $"{fleetUrl.TrimEnd('/')}{WeaveFleet.Application.Sessions.SessionMessages.AgentPathPrefix}/{bridgeToken}";
        }

        var procOptions = new ClaudeCodeProcessOptions
        {
            BinaryPath = _config.BinaryPath,
            WorkingDirectory = _workingDirectory,
            SessionId = _claudeSessionId,  // null for the session's first process
            Model = settings.Model,
            Effort = PromptEffort.Named(settings.Effort),
            PermissionMode = settings.PermissionMode,
            // Always: at "Allow everything" Fleet answers every ask at once, but without it Claude Code takes
            // AskUserQuestion away from the agent, since nothing could answer it.
            AsksForPermission = true,
            AllowedTools = readOnly ? [] : _config.AllowedTools,
            MaxTurns = _config.MaxTurns,
            MaxBudgetUsd = _config.MaxBudgetUsd,
            AppendSystemPrompt = _memoryNotes,
            SkillsDirectory = settings.Skills?.Folder,
            EnvironmentVariables = environment,
            ProcessGroup = _processGroup ??= ProcessGroupHelper.CreateProcessGroup(_logger),
        };

        // A read-only run (Dreaming) can't have its asks skipped by Claude Code's own rules: the user's and the folder's
        // `permissions.allow` (Bash(*), Write...) never reach Fleet's gate. A deny beats an allow, so the tools that change
        // things are taken away; an ask beats an allow, so every command asks Fleet, which allows only the harmless ones.
        if (readOnly)
        {
            procOptions = procOptions with { DisallowedTools = ClaudeCodePermissions.ReadOnlyDisallowed, SettingsJson = ClaudeCodePermissions.ReadOnlySettings };
        }

        // Fleet's own tools, from Fleet's MCP server under the process's FLEET_URL. Each is allowed up front (Fleet allows
        // them at every level), except fleet_app_start, which asks as a shell command does. A read-only run is allowed
        // fleet_session_read up front and asks about the rest, which Fleet refuses.
        if (settings.FleetTools is { } fleetTools && environment.ContainsKey("FLEET_URL"))
        {
            procOptions = procOptions with
            {
                McpConfig = ClaudeCodeFleetTools.McpConfig,
                AllowedTools = readOnly
                    ? [ClaudeCodeTools.ClaudeName(WeaveFleet.Domain.Harnesses.PermissionPolicy.ReadOnlyFleetTool)]
                    : [.. procOptions.AllowedTools, .. ClaudeCodeFleetTools.AllowedWithoutAsking(fleetTools)],
            };
        }

        StreamReader stdout;
        try
        {
            stdout = await processManager.StartAsync(procOptions, ct).ConfigureAwait(false);
        }
        catch
        {
            RevokeBridgeToken(processManager);
            await processManager.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        lock (_gate)
        {
            _process = processManager;
            _processSettings = settings with { Effort = PromptEffort.Named(settings.Effort) };
            _processCost = 0;
            // Background pump — reads every turn this process runs, until it exits.
            _pump = Task.Run(() => PumpStdoutAsync(stdout, processManager), CancellationToken.None);
        }

        return processManager;
    }

    private async Task ReadUsageLimitsAsync(ClaudeCodeProcessManager process)
    {
        try
        {
            var requestId = $"fleet-{Guid.NewGuid():N}";
            var answer = await process.RequestAsync(requestId, ClaudeCodeInput.GetUsage(requestId), _shutdownTimeout, CancellationToken.None)
                .ConfigureAwait(false);
            if (answer is { Subtype: "success", Response: { } usage } && ClaudeCodeMapper.ToUsageLimits(usage) is { } limits)
                _eventChannel.Writer.TryWrite(UsageLimitEvents.Usage(limits, _fleetSessionId));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Only a head start on what the next turn reports anyway.
        }
    }

    /// <summary>
    /// Ends <paramref name="process"/> and waits for its output to be read to the end. Background work still running
    /// in it is lost; the log says so, with <paramref name="reason"/>.
    /// </summary>
    private async Task StopProcessAsync(ClaudeCodeProcessManager process, string reason)
    {
        Task pump;
        lock (_gate)
        {
            process.StopReason ??= reason;
            pump = ReferenceEquals(_process, process) ? _pump : Task.CompletedTask;
        }

        await process.StopAsync(_shutdownTimeout).ConfigureAwait(false);
        try
        {
            await pump.WaitAsync(_shutdownTimeout + TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Its output never closed; the process is gone either way.
        }

        IReadOnlyList<ClaudeCodeTasks.Change> lost = [];
        lock (_gate)
        {
            if (ReferenceEquals(_process, process))
                lost = ForgetProcess();
        }

        // Its output never closed, so nothing settled its work.
        await ReportWorkAsync(lost, children: null).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<string?> SendCommandAsync(CommandOptions options, CancellationToken ct)
    {
        // Sanitize arguments: collapse newlines to spaces to prevent prompt injection
        var promptText = CommandFormatting.FormatCommandPrompt(options);

        // Claude Code expands the command itself; the prompt Fleet keeps is "/name arguments", under Fleet's id.
        var promptOptions = new PromptOptions { Agent = options.Agent, ModelId = options.ModelId, MessageId = options.MessageId };

        await SendPromptAsync(promptText, promptOptions, ct).ConfigureAwait(false);
        return options.MessageId;
    }

    /// <summary>
    /// Compacts the session's context with Claude Code's own <c>/compact</c>, sent as a prompt: Claude Code runs it as a
    /// turn of its own, and reports the compaction's start and end on its way.
    /// </summary>
    public Task CompactAsync(CompactOptions options, CancellationToken ct)
        => SendPromptAsync("/compact", new PromptOptions { ModelId = options.ModelId }, ct);

    /// <inheritdoc />
    /// <remarks>
    /// Claude Code's own <c>get_context_usage</c>, asked of the session's running process. Null when none runs (the
    /// session is asleep) or this Claude Code doesn't know the request.
    /// </remarks>
    public async Task<ContextSplit?> GetContextSplitAsync(CancellationToken ct)
    {
        ClaudeCodeProcessManager? process;
        lock (_gate)
            process = _readOnlyChild ? null : _process;
        if (process is not { IsRunning: true })
            return null;

        try
        {
            var requestId = $"fleet-{Guid.NewGuid():N}";
            var answer = await process.RequestAsync(requestId, ClaudeCodeInput.GetContextUsage(requestId), TimeSpan.FromSeconds(10), ct)
                .ConfigureAwait(false);
            return answer is { Subtype: "success", Response: { } usage } ? ClaudeCodeContextSplits.From(usage) : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<MessagePage> GetMessagesAsync(MessageQuery? query, CancellationToken ct)
    {
        // Claude Code has no "get messages" API — always read from database
        using var userScope = BackgroundUserContext.BeginScope(_ownerUserId);
        using var scope = _scopeFactory.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IMessageRepository>();

        var persisted = await repo.GetBySessionAsync(
            _fleetSessionId,
            query?.Limit ?? 50,
            query?.Before).ConfigureAwait(false);

        var messages = MessagePersistenceService.ToHarnessMessages(persisted);
        bool hasMore = query?.Limit.HasValue == true && persisted.Count >= query.Limit.Value;

        return new MessagePage(messages, hasMore);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<HarnessEvent> SubscribeAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var evt in _eventChannel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            yield return evt;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// Stops the running turn with Claude Code's <c>interrupt</c> request, so work the agent left running in the
    /// background carries on. Only if that doesn't end the turn is the process killed, and that work with it.
    /// </remarks>
    public async Task AbortAsync(CancellationToken ct)
    {
        LogAbort(_logger, InstanceId, null);

        Turn? turn;
        ClaudeCodeProcessManager? process;
        lock (_gate)
        {
            turn = _turn;
            process = turn?.Process ?? _process;
        }

        // No turn running: background work isn't the user's to stop here.
        if (turn is null)
            return;

        _aborting = true;
        if (process is { IsRunning: true })
        {
            var requestId = $"fleet-{Guid.NewGuid():N}";
            var answer = await process.RequestAsync(requestId, ClaudeCodeInput.Interrupt(requestId), _shutdownTimeout, ct)
                .ConfigureAwait(false);
            if (answer?.Subtype == "success" && await EndsWithinAsync(turn, _shutdownTimeout).ConfigureAwait(false))
                return;

            LogRequestRefused(_logger, _fleetSessionId, "interrupt", answer?.Error ?? "the turn didn't end", null);
            await StopProcessAsync(process, "an interrupt didn't stop its turn").ConfigureAwait(false);
        }

        // Nothing is left to end the turn.
        bool ended;
        lock (_gate)
            ended = EndTurn(turn);
        if (ended)
            _eventChannel.Writer.TryWrite(ClaudeCodeMapper.CreateSessionIdleEvent(_fleetSessionId));
    }

    private static async Task<bool> EndsWithinAsync(Turn turn, TimeSpan timeout)
    {
        try
        {
            await turn.Done.Task.WaitAsync(timeout).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public Task BindPermissionRulesAsync(IPermissionRules rules, CancellationToken ct) => _permissions.BindAsync(rules, ct);

    /// <inheritdoc />
    /// <remarks>
    /// Holds from the next tool call: Fleet answers Claude Code's asks by the new policy at once, and a running process
    /// switches its permission mode now, mid-turn too, so a level that asks more makes it ask Fleet again. It can't switch
    /// into <c>bypassPermissions</c> unless it started in it; then Fleet allows each ask itself until the next prompt
    /// starts another process (resuming the conversation).
    /// </remarks>
    public async Task ApplyPermissionsAsync(PermissionPolicy policy, CancellationToken ct)
    {
        _permissions.Policy = policy;

        ClaudeCodeProcessManager? process;
        ProcessSettings? current;
        lock (_gate)
        {
            process = _process;
            current = _processSettings;
        }

        var mode = PermissionModeFor(policy);
        if (process is not { IsRunning: true } || current is null || current.ReadOnly != policy.ReadOnly
            || mode == current.PermissionMode || mode == _config.PermissionMode)
        {
            return;
        }

        if (!await SwitchAsync(process, current.PermissionMode, mode, id => ClaudeCodeInput.SetPermissionMode(id, mode), ct).ConfigureAwait(false))
            return;

        lock (_gate)
        {
            if (ReferenceEquals(_process, process) && _processSettings is { } now)
                _processSettings = now with { PermissionMode = mode };
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// "Don't ask again" is Fleet's to keep (<see cref="PermissionGate"/>): Claude Code's own session rules end with its
    /// process, which can be replaced between prompts.
    /// </remarks>
    public async Task ReplyToPermissionAsync(string requestId, string reply, string? message, CancellationToken ct)
    {
        var entry = _permissions.Pending.Get(requestId)
            ?? throw new KeyNotFoundException($"Permission request '{requestId}' isn't waiting for an answer.");
        if (reply == PermissionReplies.Always)
            await _permissions.AllowFromNowOnAsync(entry.Ask, ct).ConfigureAwait(false);

        var line = reply == PermissionReplies.Reject
            ? ClaudeCodeInput.Deny(requestId, string.IsNullOrWhiteSpace(message)
                ? "The user refused this tool call."
                : $"The user refused this tool call and said: {message}")
            : ClaudeCodeInput.Allow(requestId, _askInputs.GetValueOrDefault(requestId));

        if (_process is not { } process)
        {
            SettlePermission(requestId, PermissionReplies.Gone);
            throw new KeyNotFoundException($"Permission request '{requestId}' isn't waiting for an answer: Claude Code has stopped.");
        }

        // Settled before Claude Code reads the reply: it can run the call and end the turn before the write returns, and
        // the turn's end would then report the ask gone and the session working after its idle.
        if (!SettlePermission(requestId, reply))
            throw new KeyNotFoundException($"Permission request '{requestId}' isn't waiting for an answer.");
        if (!await process.WriteLineAsync(line, ct).ConfigureAwait(false))
            throw new KeyNotFoundException($"Permission request '{requestId}' isn't waiting for an answer: Claude Code has stopped.");
    }

    /// <summary>Whether anything still waits on the user: a permission ask or a question.</summary>
    private bool WaitsOnUser => _permissions.Pending.Any || !_questions.IsEmpty;

    /// <summary>
    /// Claude Code's mode for a policy: it allows reading itself, and asks Fleet about the rest. At
    /// <see cref="PermissionLevels.All"/> it's the configured mode, which bypasses asking.
    /// </summary>
    internal string PermissionModeFor(PermissionPolicy policy) => policy.Level switch
    {
        PermissionLevels.Ask => "default",
        PermissionLevels.Edits => "acceptEdits",
        _ => _config.PermissionMode,
    };

    /// <summary>
    /// A <c>can_use_tool</c> ask. One the level allows, or the user said not to ask again about, is answered at once; any
    /// other waits for the user, and the session needs them.
    /// </summary>
    private async Task OnToolPermissionAsync(string requestId, ClaudeCodeControlRequestBody request, ClaudeCodeProcessManager process)
    {
        // Fleet's own tools under their names, which every level allows (fleet_app_start under the shell's).
        var tool = ClaudeCodeTools.PermissionName(request.ToolName ?? "tool");
        var input = request.Input.ValueKind == System.Text.Json.JsonValueKind.Undefined ? default : request.Input.Clone();

        // A read-only run (Dreaming) calls fleet_session_read and no other Fleet tool, not even fleet_app_start, which would
        // otherwise be judged as the shell command it carries.
        if (_permissions.Policy.ReadOnly)
        {
            var asked = ClaudeCodeTools.FleetTool(request.ToolName) is { } fleetName ? fleetName : tool;
            var readOnlyPatterns = ClaudeCodePermissions.Patterns(tool, input).ToList();
            if (tool == "Glob" && PermissionEvents.String(input, "pattern") is { } glob)
                readOnlyPatterns.Add(glob);
            var answer = _permissions.Policy.DecideReadOnly(asked, readOnlyPatterns);
            await process.WriteLineAsync(
                answer == PermissionReplies.Reject
                    ? ClaudeCodeInput.Deny(requestId, PermissionPolicy.UnattendedRejection)
                    : ClaudeCodeInput.Allow(requestId, input),
                CancellationToken.None).ConfigureAwait(false);
            return;
        }

        // A question is the user's to answer, at any permission level: its call shows as Fleet's question card.
        if (ClaudeCodeTools.IsQuestion(tool) && request.ToolUseId is { } questionCall)
        {
            _questions[questionCall] = new PendingQuestion(requestId, input);
            await _eventChannel.Writer.WriteAsync(PermissionEvents.Status(ActivityStatuses.WaitingInput, _fleetSessionId), CancellationToken.None)
                .ConfigureAwait(false);
            return;
        }

        if (_permissions.Decide(tool, ClaudeCodePermissions.Patterns(tool, input)) is { } decision)
        {
            await process.WriteLineAsync(
                decision == PermissionReplies.Reject
                    ? ClaudeCodeInput.Deny(requestId, PermissionPolicy.UnattendedRejection)
                    : ClaudeCodeInput.Allow(requestId, input),
                CancellationToken.None).ConfigureAwait(false);
            return;
        }

        var ask = ClaudeCodePermissions.ToAsk(requestId, _fleetSessionId, request, _workingDirectory);
        _askInputs[requestId] = input;
        if (!_permissions.Pending.Add(ask, _fleetSessionId))
            return;

        await _eventChannel.Writer.WriteAsync(PermissionEvents.Asked(ask, _fleetSessionId), CancellationToken.None).ConfigureAwait(false);
        await _eventChannel.Writer.WriteAsync(PermissionEvents.Status(ActivityStatuses.WaitingInput, _fleetSessionId), CancellationToken.None)
            .ConfigureAwait(false);
    }

    /// <summary>The ask no longer waits; once none does, the turn is working again. False when it wasn't waiting.</summary>
    private bool SettlePermission(string requestId, string reply)
    {
        _askInputs.TryRemove(requestId, out _);
        if (_permissions.Pending.Remove(requestId) is not { } settled)
            return false;
        _eventChannel.Writer.TryWrite(PermissionEvents.Replied(settled.Ask, reply, _fleetSessionId));
        if (!WaitsOnUser && reply != PermissionReplies.Gone)
            _eventChannel.Writer.TryWrite(PermissionEvents.Status(ActivityStatuses.Busy, _fleetSessionId));
        return true;
    }

    /// <summary>The asks still waiting when the turn or its process ended: nothing will answer them now.</summary>
    private void ForgetPermissionAsks()
    {
        _askInputs.Clear();
        _questions.Clear();
        foreach (var entry in _permissions.Pending.Clear())
            _eventChannel.Writer.TryWrite(PermissionEvents.Replied(entry.Ask, PermissionReplies.Gone, _fleetSessionId));
    }

    /// <inheritdoc />
    /// <remarks>
    /// Answers an <c>AskUserQuestion</c> call. <paramref name="requestId"/> is the tool call's id (what the question card
    /// knows) or Claude Code's request's. The call runs with its questions and the answers, by question text, the
    /// chosen labels joined with ", ".
    /// </remarks>
    public async Task AnswerQuestionAsync(string requestId, IReadOnlyList<IReadOnlyList<string>> answers, CancellationToken ct)
    {
        var (callId, question) = FindQuestion(requestId);
        var byQuestion = new Dictionary<string, string>(StringComparer.Ordinal);
        if (question.Input.ValueKind == System.Text.Json.JsonValueKind.Object
            && question.Input.TryGetProperty("questions", out var questions)
            && questions.ValueKind == System.Text.Json.JsonValueKind.Array)
        {
            var index = 0;
            foreach (var asked in questions.EnumerateArray())
            {
                if (PermissionEvents.String(asked, "question") is { } text)
                    byQuestion[text] = index < answers.Count ? string.Join(", ", answers[index]) : string.Empty;
                index++;
            }

            _answers[callId] = answers;
            await AnswerAsync(callId, question, ClaudeCodeInput.Answer(question.RequestId, questions, byQuestion), ct).ConfigureAwait(false);
            return;
        }

        await AnswerAsync(callId, question, ClaudeCodeInput.Deny(question.RequestId, "The question couldn't be read, so it wasn't asked."), ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>The call is refused, and the agent told the user dismissed it.</remarks>
    public Task RejectQuestionAsync(string requestId, CancellationToken ct)
    {
        var (callId, question) = FindQuestion(requestId);
        return AnswerAsync(callId, question, ClaudeCodeInput.Deny(question.RequestId, "The user dismissed the question without answering."), ct);
    }

    private (string CallId, PendingQuestion Question) FindQuestion(string requestId)
    {
        if (_questions.TryGetValue(requestId, out var byCall))
            return (requestId, byCall);
        foreach (var (callId, question) in _questions)
        {
            if (question.RequestId == requestId)
                return (callId, question);
        }

        throw new KeyNotFoundException($"Question '{requestId}' isn't waiting for an answer.");
    }

    private async Task AnswerAsync(string callId, PendingQuestion question, string line, CancellationToken ct)
    {
        if (_process is not { } process)
        {
            _questions.TryRemove(callId, out _);
            throw new KeyNotFoundException($"Question '{callId}' isn't waiting for an answer: Claude Code has stopped.");
        }

        // Settled before Claude Code reads the answer: it can go on and end the turn before the write returns, and the
        // turn's end forgets the question, so the session would never read as working again, or would after its idle.
        if (!_questions.TryRemove(new KeyValuePair<string, PendingQuestion>(callId, question)))
            throw new KeyNotFoundException($"Question '{callId}' isn't waiting for an answer.");
        if (!WaitsOnUser)
            _eventChannel.Writer.TryWrite(PermissionEvents.Status(ActivityStatuses.Busy, _fleetSessionId));
        if (!await process.WriteLineAsync(line, ct).ConfigureAwait(false))
            throw new KeyNotFoundException($"Question '{callId}' isn't waiting for an answer: Claude Code has stopped.");
    }

    /// <inheritdoc />
    public Task<HealthCheckResult> CheckHealthAsync(CancellationToken ct)
    {
        if (_process?.IsRunning == true)
        {
            return Task.FromResult(new HealthCheckResult(true, _turn is null ? "Claude Code is running." : "Prompt active."));
        }

        return _status is HarnessSessionStatus.Idle or HarnessSessionStatus.Stopping
            ? Task.FromResult(new HealthCheckResult(true, null))
            : Task.FromResult(new HealthCheckResult(false, $"Unexpected status: {_status}"));
    }

    /// <inheritdoc />
    public Task<string?> AskOffTheRecordAsync(string prompt, CancellationToken ct)
        => Task.FromResult<string?>(null);

    /// <inheritdoc />
    public Task<string?> GetActivityStatusAsync(CancellationToken ct)
    {
        // ClaudeCode doesn't have a status query endpoint, so we return null
        return Task.FromResult<string?>(null);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Claude Code's <c>stop_task</c> request stops one task and leaves the turn and the other tasks running. Its end comes
    /// back as a <c>task_notification</c> with status <c>stopped</c>.
    /// </remarks>
    public async Task<bool> StopWorkAsync(string workId, CancellationToken ct)
    {
        ClaudeCodeProcessManager? process;
        lock (_gate)
            process = _tasks.IsRunning(workId) ? _process : null;
        if (process is not { IsRunning: true })
            return false;

        var requestId = $"fleet-{Guid.NewGuid():N}";
        var line = ClaudeCodeInput.StopTask(requestId, workId);
        var answer = await process.RequestAsync(requestId, line, _shutdownTimeout, ct).ConfigureAwait(false);
        if (answer?.Subtype == "success")
            return true;

        LogRequestRefused(_logger, _fleetSessionId, line, answer?.Error ?? "no answer", null);
        lock (_gate)
        {
            // It ended meanwhile.
            if (!_tasks.IsRunning(workId))
                return false;
        }

        throw new NotSupportedException($"Claude Code didn't stop it: {answer?.Error ?? "it didn't answer"}.");
    }

    /// <inheritdoc />
    /// <remarks>
    /// Tails the file Claude Code writes a background command's or monitor's output to. The output of work that ended stays
    /// readable for as long as Claude Code keeps the file. Until Fleet has seen where that is (a monitor started before any
    /// background command says), Claude Code's <c>get_task_output</c> gives the last 8 KiB.
    /// </remarks>
    public async Task<WorkOutput?> ReadWorkOutputAsync(string workId, long offset, CancellationToken ct)
    {
        string? file;
        ClaudeCodeProcessManager? process;
        lock (_gate)
        {
            file = _tasks.OutputFile(workId);
            process = _tasks.IsRunning(workId) ? _process : null;
        }

        if (file is not null)
            return ClaudeCodeTaskOutput.Read(file, offset);
        if (process is not { IsRunning: true })
            return null;

        var requestId = $"fleet-{Guid.NewGuid():N}";
        var answer = await process.RequestAsync(requestId, ClaudeCodeInput.GetTaskOutput(requestId, workId), _shutdownTimeout, ct)
            .ConfigureAwait(false);
        return answer is { Subtype: "success", Response: { } tail } ? ClaudeCodeTaskOutput.FromTail(tail, offset) : null;
    }

    /// <inheritdoc />
    /// <remarks>
    /// What the session's claude process still runs; nothing when there's no process, since its work ends with it. A
    /// subagent's child session can't say: its work runs in its parent's process.
    /// </remarks>
    public Task<IReadOnlyList<WorkReport>?> GetRunningWorkAsync(CancellationToken ct)
    {
        if (_readOnlyChild)
            return Task.FromResult<IReadOnlyList<WorkReport>?>(null);
        lock (_gate)
            return Task.FromResult<IReadOnlyList<WorkReport>?>(_process is null ? [] : _tasks.Running());
    }

    /// <inheritdoc />
    public Task WaitForEventSubscriptionAsync(CancellationToken ct)
    {
        // ClaudeCode uses stdio streams which are synchronously available when the process starts.
        // No async subscription establishment is needed.
        ct.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<AgentInfo>> GetAgentsAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<AgentInfo>>([]);

    /// <inheritdoc />
    /// <remarks>
    /// What the session's process offers (<see cref="ClaudeCodeCatalog"/>): the user's, a project's and plugins' commands
    /// and skills, and Fleet's built-in skills. Not Claude Code's own: its terminal commands do what Fleet's controls do,
    /// and several of its skills do what Fleet's do (<c>/code-review</c> beside <c>/fleet-code-review</c>). They still run
    /// when typed in full.
    /// </remarks>
    public async Task<IReadOnlyList<CommandInfo>> GetCommandsAsync(CancellationToken ct)
    {
        if (_catalog is null)
            return [];

        var skills = await ReadSkillsAsync().ConfigureAwait(false);
        return ComposerCommands(
            await _catalog.GetCommandsAsync(_workingDirectory, skills, ct).ConfigureAwait(false),
            ClaudeCodeSkillFiles.Folders(skills?.Folder, _workingDirectory));
    }

    /// <summary>
    /// The commands that aren't Claude Code's own. Each is a skill as far as Fleet can say (Claude Code expands any
    /// <c>/name</c>, and its model loads either through its Skill tool), unless its <c>SKILL.md</c> in
    /// <paramref name="skillFolders"/> keeps it from the model (<see cref="CommandInfo.UserOnly"/>).
    /// </summary>
    internal static IReadOnlyList<CommandInfo> ComposerCommands(IReadOnlyList<ClaudeCodeCommand> commands, IReadOnlyList<string>? skillFolders = null)
        => [.. commands
            .Where(command => !command.BuiltIn)
            .Select(command => new CommandInfo
            {
                Name = command.Name,
                Description = command.Description,
                Kind = "skill",
                UserOnly = skillFolders is not null && ClaudeCodeSkillFiles.IsUserOnly(command.Name, skillFolders),
            })];

    /// <inheritdoc />
    /// <remarks>Claude Code's own list, with each model's efforts (<see cref="ClaudeCodeCatalog"/>).</remarks>
    public async Task<IReadOnlyList<ProviderInfo>> GetProvidersAsync(CancellationToken ct)
        => _catalog is null
            ? []
            : await _catalog.GetProvidersAsync(_workingDirectory, ct, await ReadSkillsAsync().ConfigureAwait(false)).ConfigureAwait(false);

    /// <inheritdoc />
    /// <remarks>Ends the claude process, and with it any work the agent left running in the background.</remarks>
    public async Task StopAsync(CancellationToken ct)
    {
        LogStop(_logger, InstanceId, null);

        ClaudeCodeProcessManager? process;
        lock (_gate)
        {
            _status = HarnessSessionStatus.Stopping;
            DisarmIdleTimer();
            process = _process;
        }

        if (process is not null)
        {
            await StopProcessAsync(process, "the session stopped").ConfigureAwait(false);
        }

        CloseProcessGroup();
        _eventChannel.Writer.TryComplete();
        _status = HarnessSessionStatus.Stopped;
    }

    /// <inheritdoc />
    public Task DeleteAsync(CancellationToken ct) => StopAsync(ct);

    /// <inheritdoc />
    /// <remarks>Ends the claude process, with any turn or background work it runs, and what the agent left running.</remarks>
    public async Task ArchiveAsync(CancellationToken ct)
    {
        ClaudeCodeProcessManager? process;
        lock (_gate)
        {
            DisarmIdleTimer();
            process = _process;
        }

        if (process is not null)
            await StopProcessAsync(process, "the session was archived").ConfigureAwait(false);

        CloseProcessGroup();
    }

    private void CloseProcessGroup() => Interlocked.Exchange(ref _processGroup, null)?.Dispose();

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        if (_status is not HarnessSessionStatus.Stopped and not HarnessSessionStatus.Error)
        {
            try
            {
                await StopAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Best effort on dispose
            }
        }

        if (_process is { } process)
        {
            await process.DisposeAsync().ConfigureAwait(false);
        }

        CloseProcessGroup();
        lock (_gate)
            DisarmIdleTimer();
    }

    // -----------------------------------------------------------------------
    // Turns, background work and the idle shutdown
    // -----------------------------------------------------------------------

    /// <summary>Starts a turn: Fleet's prompt (<paramref name="process"/> set once it's sent) or one Claude Code started.</summary>
    private Turn BeginTurn(ClaudeCodeProcessManager? process)
    {
        var turn = new Turn { Process = process };
        _turn = turn;
        _aborting = false;
        _retrying = false;
        _root.Clear();
        _status = HarnessSessionStatus.Running;
        DisarmIdleTimer();

        if (_config.ProcessTimeoutSeconds is > 0 and var seconds)
        {
            turn.Timeout = Time.CreateTimer(
                _ => _ = TimeOutAsync(turn), null, TimeSpan.FromSeconds(seconds), Timeout.InfiniteTimeSpan);
        }

        return turn;
    }

    /// <summary>Ends <paramref name="turn"/> if it's still the running one; true when it was.</summary>
    private bool EndTurn(Turn turn)
    {
        if (!ReferenceEquals(_turn, turn))
            return false;

        _turn = null;
        _retrying = false;
        turn.Timeout?.Dispose();
        turn.WakeWait?.Dispose();
        if (_status is not HarnessSessionStatus.Stopping and not HarnessSessionStatus.Stopped)
            _status = HarnessSessionStatus.Idle;
        ArmIdleTimer();
        turn.Done.TrySetResult();
        return true;
    }

    /// <summary>A turn that ran past <see cref="ClaudeCodeOptions.ProcessTimeoutSeconds"/>: its process is killed.</summary>
    private async Task TimeOutAsync(Turn turn)
    {
        ClaudeCodeProcessManager? process;
        lock (_gate)
            process = ReferenceEquals(_turn, turn) ? turn.Process : null;

        if (process is null)
            return;

        process.StopReason ??= $"a turn ran past the {_config.ProcessTimeoutSeconds}-second limit";
        await process.StopForTimeoutAsync(_shutdownTimeout).ConfigureAwait(false);
    }

    private void NoteNotice()
    {
        lock (_gate)
        {
            if (_turn is { } turn)
                turn.OwesWake = true;
        }
    }

    private void NoteNoticeTaken()
    {
        lock (_gate)
        {
            if (_turn is { } turn)
                turn.OwesWake = false;
        }
    }

    /// <summary>The process this line came from, and the turn it belongs to; a line with no turn starts one.</summary>
    private void JoinTurn(ClaudeCodeProcessManager processManager)
    {
        bool woke;
        lock (_gate)
        {
            if (_status is HarnessSessionStatus.Stopping or HarnessSessionStatus.Stopped)
                return;

            woke = _turn is null;
            if (woke)
            {
                BeginTurn(processManager);
            }
            else
            {
                _turn!.Process ??= processManager;
                // The wake turn the last one's end waited for has started: it goes on as one turn.
                if (_turn.WakeWait is { } waiting)
                {
                    waiting.Dispose();
                    _turn.WakeWait = null;
                    _turn.OwesWake = false;
                }
            }
        }

        if (woke)
        {
            // Claude Code went on by itself, e.g. when background work it was waiting on finished.
            LogWakeTurn(_logger, _fleetSessionId, null);
            _eventChannel.Writer.TryWrite(ClaudeCodeMapper.CreateSessionStatusEvent(_fleetSessionId, "busy"));
        }
    }

    /// <summary>
    /// Keeps track of the work the agent left running, from Claude Code's <c>task_*</c> system messages, and says what
    /// changed in Fleet's running work.
    /// </summary>
    private IReadOnlyList<ClaudeCodeTasks.Change> TrackBackgroundWork(ClaudeCodeSystemMessage system)
    {
        IReadOnlyList<ClaudeCodeTasks.Change> changes;
        string running;
        lock (_gate)
        {
            var before = _tasks.Background.Count;
            changes = _tasks.Observe(system);
            if (changes.Count == 0 && before == _tasks.Background.Count && system.Subtype != "background_tasks_changed")
                return changes;

            if (_tasks.HasBackgroundWork)
                DisarmIdleTimer();
            else if (_turn is null)
                ArmIdleTimer();
            running = DescribeBackgroundWork();
        }

        LogBackgroundWork(_logger, _fleetSessionId, $"{system.Subtype} {system.TaskId}".TrimEnd(), running, null);
        return changes;
    }

    private string DescribeBackgroundWork()
        => !_tasks.HasBackgroundWork
            ? "nothing"
            : string.Join(", ", _tasks.Background.Select(work => $"{work.Key} ({work.Value})"));

    /// <summary>
    /// Starts the idle countdown: with no turn running and no background work, the process stops after
    /// <see cref="ClaudeCodeOptions.IdleShutdownSeconds"/>, so an idle session doesn't keep a claude process for ever.
    /// </summary>
    private void ArmIdleTimer()
    {
        DisarmIdleTimer();
        if (_config.IdleShutdownSeconds is not > 0 || _process is null || _turn is not null || _tasks.HasBackgroundWork
            || _status is HarnessSessionStatus.Stopping or HarnessSessionStatus.Stopped)
        {
            return;
        }

        var process = _process;
        // A cron or wakeup the agent set is lost with the process: wait until the last pending one has fired (or its cap).
        var delay = TimeSpan.FromSeconds(_config.IdleShutdownSeconds);
        if (_tasks.ScheduledUntil(Time.GetUtcNow()) is { } scheduledUntil && scheduledUntil - Time.GetUtcNow() + delay is var kept && kept > delay)
            delay = kept;
        _idleTimer = Time.CreateTimer(_ => _ = StopIfIdleAsync(process), null, delay, Timeout.InfiniteTimeSpan);
    }

    private void DisarmIdleTimer()
    {
        _idleTimer?.Dispose();
        _idleTimer = null;
    }

    private async Task StopIfIdleAsync(ClaudeCodeProcessManager process)
    {
        // A prompt on its way in: it's not idle.
        if (!await _promptLock.WaitAsync(0).ConfigureAwait(false))
            return;

        try
        {
            lock (_gate)
            {
                if (!ReferenceEquals(_process, process) || _turn is not null || _tasks.HasBackgroundWork)
                    return;
            }

            await StopProcessAsync(process, $"idle for {_config.IdleShutdownSeconds} seconds with no background work")
                .ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // The session was disposed meanwhile.
        }
        finally
        {
            try
            {
                _promptLock.Release();
            }
            catch (ObjectDisposedException)
            {
                // Disposed meanwhile.
            }
        }
    }

    /// <summary>
    /// The process ended: it's no longer the session's, and the work it was running is gone with it. Returns that work,
    /// ended <see cref="WorkEndedReasons.Lost"/>, for Fleet to be told. Called with <see cref="_gate"/> held.
    /// </summary>
    private IReadOnlyList<ClaudeCodeTasks.Change> ForgetProcess()
    {
        _process = null;
        _processSettings = null;
        DisarmIdleTimer();
        return _tasks.EndAll();
    }

    // -----------------------------------------------------------------------
    // Private helpers
    // -----------------------------------------------------------------------

    internal async Task PumpStdoutAsync(StreamReader stdout, ClaudeCodeProcessManager processManager)
    {
        // This process's subagents' conversations, by the call that started each; null where no child session could be made.
        var children = new Dictionary<string, Conversation?>(StringComparer.Ordinal);
        try
        {
            await foreach (var msg in ClaudeCodeStdioClient
                .ReadMessagesAsync(stdout, _logger, CancellationToken.None)
                .ConfigureAwait(false))
            {
                // Capture session ID from init message. Every turn opens with one, including one Claude Code starts
                // by itself.
                if (msg is ClaudeCodeSystemMessage { Subtype: "init" } init)
                {
                    JoinTurn(processManager);

                    if (init.SessionId is not null && init.SessionId != _claudeSessionId)
                    {
                        _claudeSessionId = init.SessionId;
                        LogSessionId(_logger, init.SessionId, null);
                        // Persist resume token for session recovery
                        _ = PersistResumeTokenAsync(init.SessionId);
                    }

                    if (init.Model is not null)
                        _modelId = init.Model;
                }
                else if (msg is ClaudeCodeSystemMessage system)
                {
                    if (ClaudeCodeMapper.DescribeBlockedPrompt(system) is { } blocked)
                    {
                        JoinTurn(processManager);
                        await PersistNoticeAsync(blocked).ConfigureAwait(false);
                    }
                    else if (system.ParentToolUseId is null && ClaudeCodeMapper.TryMapRetry(system, _fleetSessionId) is { } retry)
                    {
                        JoinTurn(processManager);
                        _retrying = true;
                        await _eventChannel.Writer.WriteAsync(retry, CancellationToken.None).ConfigureAwait(false);
                    }
                    else if (ClaudeCodeMapper.TryMapCompaction(system, _fleetSessionId) is { } compaction)
                    {
                        await _eventChannel.Writer.WriteAsync(compaction, CancellationToken.None).ConfigureAwait(false);
                        if (ClaudeCodeMapper.ToCompactionPart(system) is { } divider)
                            await AddCompactionDividerAsync(divider).ConfigureAwait(false);
                    }
                    else
                    {
                        if (system is { Subtype: "task_notification", ParentToolUseId: null })
                            NoteNotice();
                        await ReportWorkAsync(TrackBackgroundWork(system), children).ConfigureAwait(false);
                    }
                }
                else if (msg is ClaudeCodeStreamEvent { Event: { } streamed } streamEvent)
                {
                    // The text as the model writes it: a subagent's in its child session, the session's own in its turn.
                    Conversation? conversation;
                    if (streamEvent.ParentToolUseId is { } subagentCall)
                    {
                        conversation = await ChildAsync(subagentCall, children).ConfigureAwait(false);
                    }
                    else
                    {
                        JoinTurn(processManager);
                        await EndRetryAsync().ConfigureAwait(false);
                        conversation = _root;
                    }

                    if (conversation is not null)
                        await StreamPartAsync(conversation, streamed).ConfigureAwait(false);
                }
                else if (msg is ClaudeCodeRateLimitEvent { RateLimitInfo: { } rateLimit } rateLimitEvent)
                {
                    ObserveRateLimit(rateLimit);

                    // The account's limits, not the turn's: they go to Fleet's record of them too.
                    if (ClaudeCodeMapper.ToUsageLimits(rateLimitEvent) is { } limits)
                        await _eventChannel.Writer.WriteAsync(UsageLimitEvents.Usage(limits, _fleetSessionId), CancellationToken.None).ConfigureAwait(false);
                }
                else if (msg is ClaudeCodeAssistantMessage { ParentToolUseId: null, IsApiErrorMessage: true, Error: "rate_limit" or "overloaded" or "server_error" } apiErrorMsg)
                {
                    JoinTurn(processManager);
                    _apiErrorMessage = apiErrorMsg;
                }
                else if (msg is ClaudeCodeAssistantMessage assistantMsg)
                {
                    ObserveToolCalls(assistantMsg);

                    // Lines with a parent_tool_use_id are a subagent's own steps, which go to its child session. They
                    // don't belong to a turn of the session's: a background subagent works on after it.
                    if (assistantMsg.ParentToolUseId is { } subagentCall)
                    {
                        if (await ChildAsync(subagentCall, children).ConfigureAwait(false) is { } child)
                            await AddAssistantBlocksAsync(child, assistantMsg).ConfigureAwait(false);
                        continue;
                    }

                    JoinTurn(processManager);
                    await EndRetryAsync().ConfigureAwait(false);
                    await ClaimTranscriptEntriesAsync(assistantMsg.Uuid).ConfigureAwait(false);
                    await AddAssistantBlocksAsync(_root, assistantMsg).ConfigureAwait(false);

                    if (assistantMsg.Message?.Model is not null)
                        _modelId = assistantMsg.Message.Model;

                    if (assistantMsg.Message is { Id: { } callId, Usage: { } usage } && callId != _reportedContextCallId)
                    {
                        _reportedContextCallId = callId;
                        await _eventChannel.Writer.WriteAsync(ContextUsageEvent(ClaudeCodeMapper.ToContextCall(usage)), CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                }
                else if (msg is ClaudeCodeUserMessage userMsg)
                {
                    ObserveToolResults(userMsg);
                    if (userMsg.ParentToolUseId is { } subagentCall)
                    {
                        if (await ChildAsync(subagentCall, children).ConfigureAwait(false) is { } child)
                            await AddUserLineAsync(child, userMsg).ConfigureAwait(false);
                    }
                    else if (ClaudeCodeMapper.ReadCompactionSummary(userMsg) is { } summary)
                    {
                        await ClaimTranscriptEntriesAsync(userMsg.Uuid).ConfigureAwait(false);
                        await AddCompactionSummaryAsync(summary).ConfigureAwait(false);
                    }
                    else
                    {
                        // The next tool round's request carries every notice so far: none is left for a wake turn.
                        if (userMsg.Message?.Content?.Any(block => block is ClaudeCodeToolResultBlock) == true)
                            NoteNoticeTaken();
                        await ClaimTranscriptEntriesAsync(userMsg.Uuid).ConfigureAwait(false);
                        await ApplyToolResultsAsync(_root, userMsg).ConfigureAwait(false);
                    }
                }
                else if (msg is ClaudeCodeControlResponse { Response: { } response })
                {
                    processManager.CompleteRequest(response);
                }
                else if (msg is ClaudeCodeControlRequest { RequestId: { } requestId, Request: { Subtype: "can_use_tool" } toolRequest })
                {
                    await OnToolPermissionAsync(requestId, toolRequest, processManager).ConfigureAwait(false);
                }
                else if (msg is ClaudeCodeControlRequest { RequestId: { } unknownRequestId, Request: var unknownRequest })
                {
                    await processManager.WriteLineAsync(
                        ClaudeCodeInput.Error(unknownRequestId, $"Fleet doesn't answer '{unknownRequest?.Subtype}' requests."),
                        CancellationToken.None).ConfigureAwait(false);
                }
                else if (msg is ClaudeCodeControlCancelRequest { RequestId: { } cancelledId })
                {
                    SettlePermission(cancelledId, PermissionReplies.Gone);
                    foreach (var (callId, question) in _questions)
                    {
                        if (question.RequestId == cancelledId)
                            _questions.TryRemove(callId, out _);
                    }
                }
                else if (msg is ClaudeCodeResultMessage result)
                {
                    await EndTurnAsync(result, processManager).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogPumpFailed(_logger, InstanceId, ex);
        }
        finally
        {
            await OnProcessEndedAsync(processManager, children).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// A claude.ai login's usage limits changed. A window that turns requests away is remembered with its reset, so a
    /// turn it stops says when Fleet can try again; a window that allows again clears it.
    /// </summary>
    private void ObserveRateLimit(ClaudeCodeRateLimitInfo info)
    {
        var overageAllowed = info.OverageStatus is "allowed" or "allowed_warning" || info.IsUsingOverage == true;
        if (info.Status == "rejected" && !overageAllowed)
            _rejectedResetAt = info.ResetsAt is > 0 and < 253_402_300_799 ? DateTimeOffset.FromUnixTimeSeconds(info.ResetsAt.Value) : null;
        else if (info.Status is "allowed" or "allowed_warning")
            _rejectedResetAt = null;
    }

    /// <summary>
    /// Shows where Claude Code compacted the conversation: a message of its own, a divider with the context's size
    /// before and after, saved so a reload shows it where it happened. The summary follows on its own line.
    /// </summary>
    private async Task AddCompactionDividerAsync(CompactionPart divider)
    {
        var id = AscendingMessageId.New();
        var part = divider with { PartId = $"{id}-part-0" };
        var message = new HarnessMessage { Id = id, Role = "assistant", Parts = [part], Timestamp = DateTimeOffset.UtcNow };
        _compactionDivider = message;
        await PersistMessageAsync(_fleetSessionId, message, [ClaudeCodeMapper.CreatePartUpdatedEvent(id, _fleetSessionId, part, 0)])
            .ConfigureAwait(false);
    }

    /// <summary>The summary the model goes on from after a compaction, kept behind the divider's Show summary.</summary>
    private async Task AddCompactionSummaryAsync(string summary)
    {
        if (_compactionDivider is not { Parts: [CompactionPart part] } message)
            return;

        _compactionDivider = null;
        var withSummary = part with { Summary = summary };
        message = message with { Parts = [withSummary] };
        await PersistMessageAsync(_fleetSessionId, message, [ClaudeCodeMapper.CreatePartUpdatedEvent(message.Id, _fleetSessionId, withSummary, 0)])
            .ConfigureAwait(false);
    }

    /// <summary>The model answered after a retry: the session is working again, not retrying.</summary>
    private async Task EndRetryAsync()
    {
        if (!_retrying)
            return;
        _retrying = false;
        await _eventChannel.Writer.WriteAsync(ClaudeCodeMapper.CreateSessionStatusEvent(_fleetSessionId, ActivityStatuses.Busy), CancellationToken.None)
            .ConfigureAwait(false);
    }

    /// <summary>Remembers the tool calls a line makes: which start background work, and in whose conversation.</summary>
    private void ObserveToolCalls(ClaudeCodeAssistantMessage assistantMsg)
    {
        lock (_gate)
        {
            foreach (var block in assistantMsg.Message?.Content ?? [])
            {
                if (block is ClaudeCodeToolUseBlock { Id: { } callId } toolUse)
                {
                    _tasks.ObserveToolUse(callId, toolUse.Name, toolUse.Input, assistantMsg.ParentToolUseId);
                    _tasks.ObserveScheduling(callId, toolUse.Name, toolUse.Input, Time.GetUtcNow());
                    // Its call to Fleet's MCP server comes next, naming only this id; this says whether a subagent made it.
                    if (ClaudeCodeTools.FleetTool(toolUse.Name) is not null)
                        _bridgeTokens?.NoteCall(callId, assistantMsg.ParentToolUseId);
                }
            }
        }
    }

    /// <summary>Learns from tool results where background commands write their output.</summary>
    private void ObserveToolResults(ClaudeCodeUserMessage userMsg)
    {
        lock (_gate)
        {
            foreach (var block in userMsg.Message?.Content ?? [])
            {
                if (block is ClaudeCodeToolResultBlock result)
                {
                    _tasks.ObserveToolResult(result.Content);
                    _tasks.ObserveScheduleResult(result.ToolUseId, result.Content);
                }
            }
        }
    }

    /// <summary>
    /// Tells Fleet what changed in the running work, each on the session whose conversation started it: a nested
    /// subagent's on the subagent's child session. A subagent's child session is made first, so its steps have
    /// somewhere to go, and it reads as working until its task ends.
    /// </summary>
    /// <param name="children">The process's subagent conversations; null once it has ended, when only the session's own is left.</param>
    private async Task ReportWorkAsync(IReadOnlyList<ClaudeCodeTasks.Change> changes, Dictionary<string, Conversation?>? children)
    {
        foreach (var change in changes)
        {
            var owner = change.OwnerCallId is { } ownerCall && children is not null
                ? (await ChildAsync(ownerCall, children).ConfigureAwait(false))?.FleetSessionId ?? _fleetSessionId
                : _fleetSessionId;

            Conversation? subagent = null;
            if (change.Report.ChildHarnessSessionId is { } subagentCall && children is not null)
                subagent = await ChildAsync(subagentCall, children).ConfigureAwait(false);
            else if (change.Type == EventTypes.WorkEnded && children is not null)
                subagent = children.Values.FirstOrDefault(c => c?.TaskId == change.Report.WorkId);

            if (change.Type == EventTypes.WorkStarted && subagent is not null)
            {
                subagent.TaskId = change.Report.WorkId;
                subagent.Busy = true;
                if (change.Prompt is { Length: > 0 } prompt)
                    await AddPromptAsync(subagent, prompt).ConfigureAwait(false);
                _eventChannel.Writer.TryWrite(ForSession(ClaudeCodeMapper.CreateSessionStatusEvent(subagent.FleetSessionId, "busy"), subagent.FleetSessionId));
            }

            var fleetSessionId = owner == _fleetSessionId ? null : owner;
            _eventChannel.Writer.TryWrite(change.Type switch
            {
                EventTypes.WorkStarted => WorkEvents.Started(change.Report, _fleetSessionId, fleetSessionId),
                EventTypes.WorkEnded => WorkEvents.Ended(change.Report, change.Report.EndedReason ?? WorkEndedReasons.Completed, _fleetSessionId, fleetSessionId),
                _ => WorkEvents.Updated(change.Report, _fleetSessionId, fleetSessionId),
            });

            if (change.Type == EventTypes.WorkEnded && subagent is { Busy: true })
            {
                await FailUnfinishedToolsAsync(subagent).ConfigureAwait(false);
                subagent.Busy = false;
                _eventChannel.Writer.TryWrite(ForSession(ClaudeCodeMapper.CreateSessionIdleEvent(subagent.FleetSessionId), subagent.FleetSessionId));
            }
        }
    }

    private static HarnessEvent ForSession(HarnessEvent evt, string fleetSessionId) => evt with { FleetSessionId = fleetSessionId };

    /// <summary>
    /// The conversation of the subagent called with <paramref name="callId"/>, in a hidden child session under the
    /// conversation that made the call: the session's own, or (nested) another subagent's. Made when first needed; null
    /// when it can't be.
    /// </summary>
    private async Task<Conversation?> ChildAsync(string callId, Dictionary<string, Conversation?> children)
    {
        if (children.TryGetValue(callId, out var known))
            return known;

        ClaudeCodeTasks.Call? call;
        lock (_gate)
            call = _tasks.FindCall(callId);

        // Taken before the parent is looked up, so a call can't lead back to itself.
        children[callId] = null;
        var parent = call?.ParentCallId is { } parentCall ? await ChildAsync(parentCall, children).ConfigureAwait(false) : _root;
        string? childSessionId = null;
        if (parent is not null)
        {
            try
            {
                childSessionId = await ChildSessions(parent.FleetSessionId, callId, call?.Description ?? "subagent").ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogChildFailed(_logger, _fleetSessionId, callId, ex);
            }
        }

        if (childSessionId is null)
        {
            LogChildFailed(_logger, _fleetSessionId, callId, null);
            return null;
        }

        var child = new Conversation(childSessionId);
        children[callId] = child;
        if (parent is not null)
            await LinkChildAsync(parent, callId, childSessionId).ConfigureAwait(false);
        return child;
    }

    /// <summary>
    /// The subagent call names the session its steps went to (<c>metadata.sessionId</c>), as OpenCode's do, so its row
    /// opens it wherever the conversation is read, after a reload too.
    /// </summary>
    private async Task LinkChildAsync(Conversation parent, string callId, string childSessionId)
    {
        if (!parent.ToolCallMessageIds.TryGetValue(callId, out var claudeMessageId)
            || !parent.Messages.TryGetValue(claudeMessageId, out var message))
        {
            return;
        }

        var parts = message.Parts.ToList();
        var index = parts.FindIndex(part => part is ToolUsePart tool && tool.ToolCallId == callId);
        if (index < 0)
            return;

        var linked = (ToolUsePart)parts[index] with { Metadata = ClaudeCodeTools.ChildSession(childSessionId) };
        parts[index] = linked;
        message = message with { Parts = parts };
        parent.Messages[claudeMessageId] = message;
        await PersistMessageAsync(parent.FleetSessionId, message, [ClaudeCodeMapper.CreatePartUpdatedEvent(message.Id, parent.FleetSessionId, linked, index)])
            .ConfigureAwait(false);
    }

    /// <summary>Fleet's hidden child session for a subagent, made like any delegated child (<see cref="SessionCreation.EnsureDelegatedChildSessionAsync"/>).</summary>
    private async Task<string?> MakeChildSessionAsync(string parentFleetSessionId, string callId, string title)
    {
        using var userScope = BackgroundUserContext.BeginScope(_ownerUserId);
        using var scope = _scopeFactory.CreateScope();
        if (scope.ServiceProvider.GetService<SessionCreation>() is not { } creation)
            return null;

        var child = await creation.EnsureDelegatedChildSessionAsync(parentFleetSessionId, callId, title).ConfigureAwait(false);
        return child.IsSuccess ? child.Value.Id : null;
    }

    /// <summary>A model call's size (or, with none, the model's limits), with the limits the last result line gave.</summary>
    private HarnessEvent ContextUsageEvent(ContextCall? call) => ContextEvents.Usage(
        new ContextUsageReport
        {
            Call = call,
            Limit = _contextWindow,
            CompactsAt = _contextWindow is { } window ? ClaudeCodeMapper.CompactsAt(window, _maxOutputTokens) : null,
            ModelId = _modelId,
            ProviderId = "anthropic",
        },
        _fleetSessionId);

    /// <summary>A result line: the turn is over. The process carries on, waiting for the next prompt.</summary>
    private async Task EndTurnAsync(ClaudeCodeResultMessage result, ClaudeCodeProcessManager processManager)
    {
        Turn? turn;
        lock (_gate)
            turn = _turn is { } running && (running.Process is null || ReferenceEquals(running.Process, processManager)) ? running : null;

        ForgetPermissionAsks();
        await SettleStreamingAsync(_root).ConfigureAwait(false);
        var processCostBefore = _processCost;
        await FlushTurnStepsAsync(result).ConfigureAwait(false);

        // Extract analytics
        if (_analyticsCollector is not null)
        {
            var tokenEvent = ClaudeCodeMapper.TryExtractTokenEvent(
                result,
                _fleetSessionId,
                _projectId,
                _projectName,
                _workingDirectory,
                _modelId,
                _ownerUserId,
                turnCostUsd: _processCost - processCostBefore);
            if (tokenEvent is not null)
                _analyticsCollector.AcceptTokenEvent(tokenEvent);
        }

        // The model's limits, and the last call's real output count, come with the result.
        var limits = ClaudeCodeMapper.ReadModelLimits(result, _modelId);
        var limitsChanged = limits is { } known && (known.ContextWindow != _contextWindow || known.MaxOutputTokens != _maxOutputTokens);
        if (limits is { } newLimits)
            (_contextWindow, _maxOutputTokens) = newLimits;
        var lastCall = ClaudeCodeMapper.LastCall(result);
        if (lastCall is not null || limitsChanged)
            await _eventChannel.Writer.WriteAsync(ContextUsageEvent(lastCall), CancellationToken.None).ConfigureAwait(false);

        if (result.SessionId is not null && _claudeSessionId is null)
        {
            _claudeSessionId = result.SessionId;
            // Persist resume token captured from result message (fallback)
            _ = PersistResumeTokenAsync(result.SessionId);
        }

        MarkTranscript();

        var apiErrorMessage = _apiErrorMessage;
        _apiErrorMessage = null;
        var limitFailure = _aborting
            ? null
            : ClaudeCodeMapper.ReadLimitFailure(
                result,
                apiErrorMessage?.Error,
                apiErrorMessage is null ? null : ClaudeCodeMapper.ToHarnessMessage(apiErrorMessage, Time.GetUtcNow()).Parts.OfType<TextPart>().FirstOrDefault()?.Text,
                _rejectedResetAt,
                Time.GetUtcNow());

        if (_aborting)
        {
            // An interrupted turn ends in an error result; the user asked for it, so there's nothing to say, but its
            // tool calls won't finish now.
            await FailUnfinishedToolsAsync(_root).ConfigureAwait(false);
        }
        else if (limitFailure is not null)
        {
            // A limit ended the turn: Fleet's failure card says so, and when it tries again; its tool calls won't finish.
            await FailUnfinishedToolsAsync(_root).ConfigureAwait(false);
        }
        else
        {
            // Not a limit after all (a 500, say): Claude Code's own words go in the conversation as they always did.
            if (apiErrorMessage is not null)
                await AddAssistantBlocksAsync(_root, apiErrorMessage).ConfigureAwait(false);

            if (ClaudeCodeMapper.DescribeFailedResult(result) is { } gone && gone.StartsWith(ResumeGonePrefix, StringComparison.Ordinal))
            {
                // Claude Code no longer has the transcript the session resumes: every send would fail the same way.
                // The next send starts a new conversation (and its new id replaces the saved one).
                _claudeSessionId = null;
                await PersistNoticeAsync(
                    "Claude Code no longer has this session's earlier conversation, so it starts a new one with your next message. "
                    + "The new conversation doesn't have the earlier messages.").ConfigureAwait(false);
            }
            else if (ClaudeCodeMapper.DescribeFailedResult(result) is { } failure && !TurnEndsWithText(failure))
            {
                // Claude Code writes some failures as an assistant message already, e.g. "Not logged in".
                await PersistNoticeAsync($"Claude Code stopped: {failure}").ConfigureAwait(false);
            }
        }

        if (turn is null)
            return;

        // A background task's notice came after the last tool round: Claude answers it in a turn of its own right after
        // this result. Saying idle now would tell whoever waits on this session (a parent's onComplete) the half answer.
        if (limitFailure is null && !_aborting && result.IsError != true)
        {
            lock (_gate)
            {
                if (ReferenceEquals(_turn, turn) && turn.OwesWake)
                {
                    turn.OwesWake = false;
                    turn.WakeWait?.Dispose();
                    turn.WakeWait = Time.CreateTimer(_ => _ = EndWaitingTurnAsync(turn, result), null, WakeGrace, Timeout.InfiniteTimeSpan);
                    return;
                }
            }
        }

        lock (_gate)
        {
            if (!EndTurn(turn))
                return;
        }

        // Before the idle, like every harness's failure: the idle ends the turn, this says why.
        if (limitFailure is not null)
            await _eventChannel.Writer.WriteAsync(ClaudeCodeMapper.CreateSessionErrorEvent(_fleetSessionId, limitFailure), CancellationToken.None)
                .ConfigureAwait(false);

        foreach (var evt in ClaudeCodeMapper.ToFrontendEvents(result, _fleetSessionId))
            await _eventChannel.Writer.WriteAsync(evt, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>The wake turn a result waited for never started: the turn ends as that result said.</summary>
    private async Task EndWaitingTurnAsync(Turn turn, ClaudeCodeResultMessage result)
    {
        lock (_gate)
        {
            if (turn.WakeWait is null || !EndTurn(turn))
                return;
        }

        foreach (var evt in ClaudeCodeMapper.ToFrontendEvents(result, _fleetSessionId))
            await _eventChannel.Writer.WriteAsync(evt, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// The process's output ended: it exited, or was stopped. A turn still running on it ends here; unless the user
    /// stopped it, the conversation says why, since otherwise the prompt just goes unanswered. Work it still ran is lost,
    /// and Fleet is told so.
    /// </summary>
    private async Task OnProcessEndedAsync(ClaudeCodeProcessManager processManager, Dictionary<string, Conversation?> children)
    {
        Turn? turn;
        bool current;
        string lostWork = string.Empty;
        int lostCount;
        IReadOnlyList<ClaudeCodeTasks.Change> lost = [];
        lock (_gate)
        {
            turn = _turn is { } running && ReferenceEquals(running.Process, processManager) ? running : null;
            current = _process is null || ReferenceEquals(_process, processManager);
            lostCount = current ? _tasks.Background.Count : 0;
            if (lostCount > 0)
                lostWork = DescribeBackgroundWork();
            if (current && _process is not null)
                lost = ForgetProcess();
            else if (current)
                lost = _tasks.EndAll();
        }

        var stopping = _status is HarnessSessionStatus.Stopping or HarnessSessionStatus.Stopped;
        var reason = processManager.StopReason ?? "it exited";
        LogProcessEnded(_logger, _fleetSessionId, reason, null);
        if (lostCount > 0)
            LogWorkLost(_logger, _fleetSessionId, reason, lostCount, lostWork, null);

        await ReportWorkAsync(lost, children).ConfigureAwait(false);

        // A subagent cut off with its process: its calls won't finish, and it isn't working any more.
        foreach (var child in children.Values.OfType<Conversation>())
        {
            await SettleStreamingAsync(child).ConfigureAwait(false);
            await FailUnfinishedToolsAsync(child).ConfigureAwait(false);
            if (child.Busy)
            {
                child.Busy = false;
                _eventChannel.Writer.TryWrite(ForSession(ClaudeCodeMapper.CreateSessionIdleEvent(child.FleetSessionId), child.FleetSessionId));
            }
        }

        if (turn is not null)
        {
            await SettleStreamingAsync(_root).ConfigureAwait(false);
            await FailUnfinishedToolsAsync(_root).ConfigureAwait(false);

            if (!_aborting && !stopping)
            {
                var exitCode = await processManager.WaitForExitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                await PersistNoticeAsync(DescribeEarlyExit(processManager, exitCode)).ConfigureAwait(false);
            }
        }

        if (current)
            ForgetPermissionAsks();
        RevokeBridgeToken(processManager);
        await processManager.DisposeAsync().ConfigureAwait(false);

        if (turn is null)
            return;

        bool ended;
        lock (_gate)
            ended = EndTurn(turn);

        // Without a result line nothing has said the turn is over.
        if (ended && !stopping)
            _eventChannel.Writer.TryWrite(ClaudeCodeMapper.CreateSessionIdleEvent(_fleetSessionId));
    }

    /// <summary>The process ended: its calls to Fleet's API stop working.</summary>
    private void RevokeBridgeToken(ClaudeCodeProcessManager processManager)
    {
        if (processManager.BridgeToken is { } token)
            _bridgeTokens?.Revoke(token);
    }

    /// <summary>
    /// A streaming event (<c>--include-partial-messages</c>): the model's text and thinking go out as part deltas while
    /// it writes them, under the message and part ids the finished blocks get, so the finished <c>assistant</c> line
    /// replaces what the deltas built up. Deltas aren't saved; the finished block is.
    /// </summary>
    private async Task StreamPartAsync(Conversation conversation, ClaudeCodeStreamEventBody streamed)
    {
        switch (streamed.Type)
        {
            case "message_start" when streamed.Message?.Id is { } claudeId:
                // The message before it is finished, and not the turn's last: it reports what it used now.
                if (conversation.PendingStep is { } previous && previous != claudeId)
                    await FlushStepAsync(conversation, previous, cost: 0).ConfigureAwait(false);

                // Fleet's id for the message is given now, so the deltas name the message the finished blocks go to.
                if (!conversation.Messages.ContainsKey(claudeId))
                {
                    conversation.Messages[claudeId] = new HarnessMessage
                    {
                        Id = AscendingMessageId.New(),
                        Role = "assistant",
                        Parts = [],
                        Timestamp = DateTimeOffset.UtcNow,
                        ModelId = streamed.Message.Model,
                    };
                }

                conversation.StreamingMessageId = claudeId;
                conversation.Streaming = null;
                break;

            case "content_block_start" when conversation.StreamingMessageId is { } claudeId
                                            && conversation.Messages.TryGetValue(claudeId, out var message):
                // The part the finished block will be: the message's next.
                var partId = $"{message.Id}-part-{message.Parts.Count}";
                conversation.Streaming = streamed.ContentBlock switch
                {
                    ClaudeCodeTextBlock => new StreamingBlock(claudeId, "text", partId),
                    ClaudeCodeThinkingBlock => new StreamingBlock(claudeId, "reasoning", partId),
                    _ => null,
                };
                break;

            case "content_block_delta" when conversation.Streaming is { } block
                                            && Delta(streamed.Delta, block.Kind) is { Length: > 0 } delta
                                            && conversation.Messages.TryGetValue(block.ClaudeMessageId, out var streaming):
                if (!block.Shown)
                {
                    block.Shown = true;
                    MessagePart empty = block.Kind == "text" ? new TextPart(string.Empty) { PartId = block.PartId } : new ReasoningPart(string.Empty) { PartId = block.PartId };
                    _eventChannel.Writer.TryWrite(ForSession(ClaudeCodeMapper.CreateMessageUpdatedEvent(streaming, conversation.FleetSessionId, conversation.PromptId), conversation.FleetSessionId));
                    if (ClaudeCodeMapper.CreatePartUpdatedEvent(streaming.Id, conversation.FleetSessionId, empty, streaming.Parts.Count) is { } started)
                        _eventChannel.Writer.TryWrite(ForSession(started, conversation.FleetSessionId));
                }

                block.Text.Append(delta);
                _eventChannel.Writer.TryWrite(ForSession(
                    ClaudeCodeMapper.CreatePartDeltaEvent(streaming.Id, conversation.FleetSessionId, block.PartId, delta), conversation.FleetSessionId));
                break;

            case "message_delta" when streamed.Usage is { } usage && conversation.StreamingMessageId is { } claudeId:
                // The message's final usage. The session's own reports it when it's known not to be the turn's last,
                // which carries the turn's cost; a subagent's at once, since its cost is in its parent's turn.
                conversation.Usage[claudeId] = new MessageUsage(usage, Final: true, streamed.Delta?.StopReason);
                if (conversation.FleetSessionId == _fleetSessionId)
                    conversation.PendingStep = claudeId;
                else
                    await FlushStepAsync(conversation, claudeId, cost: 0).ConfigureAwait(false);
                break;

            case "message_stop":
                conversation.Streaming = null;
                break;
        }
    }

    /// <summary>What a delta adds to a block of <paramref name="kind"/>; null for anything else (a tool's input, a signature).</summary>
    private static string? Delta(ClaudeCodeStreamDelta? delta, string kind) => (delta?.Type, kind) switch
    {
        ("text_delta", "text") => delta.Text,
        ("thinking_delta", "reasoning") => delta.Thinking,
        _ => null,
    };

    /// <summary>
    /// Adds what a message's model call used to it, as a step-finish part, once: its tokens, and (the turn's last
    /// message) the turn's cost. <paramref name="output"/> corrects a placeholder output count.
    /// </summary>
    private async Task FlushStepAsync(Conversation conversation, string claudeId, double cost, int? output = null)
    {
        if (conversation.PendingStep == claudeId)
            conversation.PendingStep = null;
        if (!conversation.Usage.TryGetValue(claudeId, out var usage)
            || !conversation.Messages.TryGetValue(claudeId, out var message)
            || !conversation.Stepped.Add(claudeId))
        {
            return;
        }

        var step = ClaudeCodeMapper.ToStepFinish(usage.Usage, usage.StopReason, cost, usage.Final ? null : output);
        message = message with { Parts = [.. message.Parts, step] };
        conversation.Messages[claudeId] = message;
        await PersistMessageAsync(
            conversation.FleetSessionId,
            message,
            [ClaudeCodeMapper.CreatePartUpdatedEvent(message.Id, conversation.FleetSessionId, step, message.Parts.Count - 1)]).ConfigureAwait(false);
    }

    /// <summary>
    /// The turn is over: every message of the session's own reports what it used, the last with what the turn cost
    /// (<paramref name="result"/>'s total for the process, less what it had cost before) and its real output count.
    /// </summary>
    private async Task FlushTurnStepsAsync(ClaudeCodeResultMessage result)
    {
        var turnCost = 0.0;
        if (result.TotalCostUsd is { } total)
        {
            turnCost = (double)Math.Max(0, total - _processCost);
            _processCost = total;
        }

        var last = _root.Usage.Keys
            .Where(_root.Messages.ContainsKey)
            .OrderBy(id => _root.Messages[id].Id, StringComparer.Ordinal)
            .LastOrDefault();
        foreach (var claudeId in _root.Usage.Keys.ToList())
        {
            if (claudeId != last)
                await FlushStepAsync(_root, claudeId, cost: 0).ConfigureAwait(false);
        }

        if (last is not null)
            await FlushStepAsync(_root, last, turnCost, ClaudeCodeMapper.LastCall(result)?.Output).ConfigureAwait(false);
    }

    /// <summary>
    /// A block whose first words went out but whose finished line never came (the turn was stopped, the process ended):
    /// it's saved as far as it got, so the conversation shows after a reload what it showed then.
    /// </summary>
    private async Task SettleStreamingAsync(Conversation conversation)
    {
        if (conversation.Streaming is not { Shown: true } block || !conversation.Messages.TryGetValue(block.ClaudeMessageId, out var message))
        {
            conversation.Streaming = null;
            return;
        }

        conversation.Streaming = null;
        var text = block.Text.ToString();
        MessagePart part = block.Kind == "text" ? new TextPart(text) { PartId = block.PartId } : new ReasoningPart(text) { PartId = block.PartId };
        var index = message.Parts.Count;
        message = message with { Parts = [.. message.Parts, part] };
        conversation.Messages[block.ClaudeMessageId] = message;
        var partEvent = ClaudeCodeMapper.CreatePartUpdatedEvent(message.Id, conversation.FleetSessionId, part, index);
        await PersistMessageAsync(conversation.FleetSessionId, message, [partEvent]).ConfigureAwait(false);
        if (partEvent is not null)
            _eventChannel.Writer.TryWrite(ForSession(partEvent, conversation.FleetSessionId));
    }

    /// <summary>Adds an assistant line's content blocks to its message in <paramref name="conversation"/> and saves it.</summary>
    private async Task AddAssistantBlocksAsync(Conversation conversation, ClaudeCodeAssistantMessage assistantMsg)
    {
        foreach (var block in assistantMsg.Message?.Content ?? [])
        {
            // Claude Code's own name and input, which say what a file tool changed once it returns.
            if (block is ClaudeCodeToolUseBlock { Id: { } callId } raw)
                conversation.ToolCalls[callId] = raw;
        }

        // Its usage, until the stream's message_delta gives the real output count. Without partial messages, the
        // output is a placeholder; the turn's result corrects the last call's.
        if (assistantMsg.Message is { Id: { } usageId, Usage: { } lineUsage }
            && (!conversation.Usage.TryGetValue(usageId, out var known) || !known.Final))
        {
            conversation.Usage[usageId] = new MessageUsage(lineUsage, Final: false, assistantMsg.Message.StopReason);
            if (conversation.FleetSessionId == _fleetSessionId)
                conversation.PendingStep = usageId;
        }

        var incoming = ClaudeCodeMapper.ToHarnessMessage(assistantMsg, DateTimeOffset.UtcNow);
        if (incoming.Parts.Count == 0)
            return;

        var message = conversation.Messages.TryGetValue(incoming.Id, out var existing)
            ? existing
            : incoming with { Id = AscendingMessageId.New(), Parts = [] };

        var parts = message.Parts.ToList();
        var partEvents = new List<HarnessEvent?>(incoming.Parts.Count);
        foreach (var part in incoming.Parts)
        {
            // Part ids are fixed when a part is first seen, so a reloaded session and later live
            // updates (a tool's result) name the same part.
            var index = parts.Count;
            var partId = $"{message.Id}-part-{index}";
            MessagePart stamped = part switch
            {
                TextPart text => text with { PartId = partId },
                ReasoningPart reasoning => reasoning with { PartId = partId },
                ToolUsePart tool => tool with { PartId = partId },
                _ => part,
            };

            if (stamped is ToolUsePart toolUse)
                conversation.ToolCallMessageIds[toolUse.ToolCallId] = incoming.Id;

            parts.Add(stamped);
            partEvents.Add(ClaudeCodeMapper.CreatePartUpdatedEvent(message.Id, conversation.FleetSessionId, stamped, index));
        }

        message = message with { Parts = parts, ModelId = message.ModelId ?? incoming.ModelId };
        conversation.Messages[incoming.Id] = message;
        await PersistMessageAsync(conversation.FleetSessionId, message, partEvents).ConfigureAwait(false);

        // The block the deltas built up is finished. Its saved event goes out after the save; this one follows the
        // deltas on their own way, so a late delta can't land after it and double the text.
        if (conversation.Streaming is { Shown: true } streamed && streamed.ClaudeMessageId == incoming.Id)
        {
            conversation.Streaming = null;
            foreach (var partEvent in partEvents)
            {
                if (partEvent is not null && PartId(partEvent) == streamed.PartId)
                    _eventChannel.Writer.TryWrite(ForSession(partEvent, conversation.FleetSessionId));
            }
        }
    }

    private static string? PartId(HarnessEvent partEvent)
        => partEvent.Payload is { ValueKind: System.Text.Json.JsonValueKind.Object } payload
           && payload.TryGetProperty("part", out var part)
           && part.ValueKind == System.Text.Json.JsonValueKind.Object
            ? PermissionEvents.String(part, "id")
            : null;

    /// <summary>
    /// A user line in a subagent's conversation: the results of its tool calls, or what it was asked, which opens its
    /// child session like a prompt.
    /// </summary>
    private async Task AddUserLineAsync(Conversation conversation, ClaudeCodeUserMessage userMsg)
    {
        var blocks = userMsg.Message?.Content ?? [];
        if (blocks.Any(block => block is ClaudeCodeToolResultBlock))
        {
            await ApplyToolResultsAsync(conversation, userMsg).ConfigureAwait(false);
            return;
        }

        var text = string.Join("\n\n", blocks.OfType<ClaudeCodeTextBlock>().Select(block => block.Text).Where(t => !string.IsNullOrEmpty(t)));
        if (text.Length > 0)
            await AddPromptAsync(conversation, text).ConfigureAwait(false);
    }

    /// <summary>
    /// Opens a subagent's child session with what it was asked: from its <c>task_started</c>, or (a foreground subagent)
    /// the user line its conversation starts with, which says the same once more.
    /// </summary>
    private async Task AddPromptAsync(Conversation conversation, string text)
    {
        if (string.Equals(conversation.Prompt, text, StringComparison.Ordinal))
            return;
        conversation.Prompt = text;

        var id = AscendingMessageId.New();
        var part = new TextPart(text) { PartId = $"{id}-part-0" };
        var message = new HarnessMessage { Id = id, Role = "user", Parts = [part], Timestamp = DateTimeOffset.UtcNow };
        await PersistMessageAsync(
            conversation.FleetSessionId,
            message,
            [ClaudeCodeMapper.CreatePartUpdatedEvent(id, conversation.FleetSessionId, part, 0)]).ConfigureAwait(false);
    }

    /// <summary>Marks the tool calls a user line answers as finished, with what they returned.</summary>
    private async Task ApplyToolResultsAsync(Conversation conversation, ClaudeCodeUserMessage userMsg)
    {
        foreach (var block in userMsg.Message?.Content ?? [])
        {
            if (block is not ClaudeCodeToolResultBlock { ToolUseId: { } callId } result
                || !conversation.ToolCallMessageIds.TryGetValue(callId, out var claudeMessageId)
                || !conversation.Messages.TryGetValue(claudeMessageId, out var message))
            {
                continue;
            }

            var parts = message.Parts.ToList();
            var index = parts.FindIndex(part => part is ToolUsePart tool && tool.ToolCallId == callId);
            if (index < 0)
                continue;

            var content = result.Content ?? string.Empty;
            var isError = result.IsError == true;
            var finished = (ToolUsePart)parts[index] with
            {
                State = isError ? ToolUseState.Error : ToolUseState.Completed,
                Error = isError ? content : null,
            };

            // What an edit changed, from the patch Claude Code reports; what the user answered a question with.
            if (!isError && conversation.ToolCalls.TryGetValue(callId, out var raw)
                && ClaudeCodeTools.Diff(raw.Name ?? string.Empty, raw.Input, userMsg.ToolUseResult) is { } diff)
            {
                finished = finished with { Metadata = ClaudeCodeTools.Metadata(diff) };
            }

            if (_answers.TryRemove(callId, out var answers))
                finished = finished with { Metadata = ClaudeCodeTools.Metadata(null, answers) };

            // One of Fleet's own tools: its card's title and what it made (a canvas, a screenshot), which Fleet's MCP
            // server kept for it, since the result Claude Code reports carries only what the model reads.
            if (conversation.ToolCalls.TryGetValue(callId, out var called) && ClaudeCodeTools.FleetTool(called.Name) is not null
                && FleetToolCalls()?.Take(callId) is { } record)
                finished = finished with { Title = record.Title, Metadata = record.Metadata };
            parts[index] = finished;
            parts.Add(new ToolResultPart(callId, content, isError));

            message = message with { Parts = parts };
            conversation.Messages[claudeMessageId] = message;
            await PersistMessageAsync(
                conversation.FleetSessionId,
                message,
                [ClaudeCodeMapper.CreatePartUpdatedEvent(message.Id, conversation.FleetSessionId, finished, index, isError ? null : content)])
                .ConfigureAwait(false);

            if (!isError && conversation.ToolCalls.TryGetValue(callId, out var call))
                await ReportToolEffectsAsync(conversation, message.Id, call, userMsg.ToolUseResult).ConfigureAwait(false);
        }
    }

    /// <summary>What a finished call changed beyond its card: the file it wrote, the agent's todo list.</summary>
    private async Task ReportToolEffectsAsync(Conversation conversation, string messageId, ClaudeCodeToolUseBlock call, System.Text.Json.JsonElement? result)
    {
        var name = call.Name ?? string.Empty;
        if (ClaudeCodeTools.WrittenFile(name, call.Input, result, _workingDirectory) is { } written)
        {
            var changes = ClaudeCodeTools.Changes(name, call.Input, result, written);
            foreach (var evt in ClaudeCodeMapper.CreateFileWrittenEvents(conversation.FleetSessionId, messageId, written, changes))
                await _eventChannel.Writer.WriteAsync(evt, CancellationToken.None).ConfigureAwait(false);
        }

        if (_todos.Apply(name, call.Input, result) is { } todos)
            await _eventChannel.Writer.WriteAsync(ClaudeCodeMapper.CreateTodosReportedEvent(_fleetSessionId, todos), CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>What Fleet's MCP server kept about its tool calls; none where Fleet doesn't run one (tests).</summary>
    private FleetToolCallRecords? FleetToolCalls()
    {
        if (_fleetToolCalls is null)
        {
            using var scope = _scopeFactory.CreateScope();
            _fleetToolCalls = scope.ServiceProvider.GetService<FleetToolCallRecords>();
        }

        return _fleetToolCalls;
    }

    /// <summary>Marks tool calls that never got a result as failed, so they don't show as running forever.</summary>
    private async Task FailUnfinishedToolsAsync(Conversation conversation)
    {
        foreach (var (claudeMessageId, message) in conversation.Messages.ToList())
        {
            var parts = message.Parts.ToList();
            var partEvents = new List<HarnessEvent?>();
            for (var i = 0; i < parts.Count; i++)
            {
                if (parts[i] is not ToolUsePart { State: ToolUseState.Pending or ToolUseState.Running } tool)
                    continue;

                var stopped = tool with { State = ToolUseState.Error, Error = "Stopped before it finished." };
                parts[i] = stopped;
                partEvents.Add(ClaudeCodeMapper.CreatePartUpdatedEvent(message.Id, conversation.FleetSessionId, stopped, i));
            }

            if (partEvents.Count == 0)
                continue;

            var updated = message with { Parts = parts };
            conversation.Messages[claudeMessageId] = updated;
            await PersistMessageAsync(conversation.FleetSessionId, updated, partEvents).ConfigureAwait(false);
        }
    }

    private bool TurnEndsWithText(string text)
        => _root.Messages.Values.LastOrDefault()?.Parts.OfType<TextPart>().LastOrDefault()?.Text.Trim() == text;

    /// <summary>
    /// Why a claude that never read the prompt is gone. Claude Code says so itself on stderr (a refused flag under an
    /// organisation's managed settings, a login it needs), so its last lines go with it.
    /// </summary>
    private static async Task<string> DescribeExitBeforePromptAsync(ClaudeCodeProcessManager process)
    {
        await process.WaitForExitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        // The session's reader may dispose the process while this waits, which ends the wait above early.
        await process.WaitForStderrAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        const string text = "Claude Code exited before it read the prompt.";
        var stderr = process.StderrTail;
        return stderr.Count > 0 ? $"{text}\n\n```\n{string.Join("\n", stderr.TakeLast(3))}\n```" : text;
    }

    private string DescribeEarlyExit(ClaudeCodeProcessManager processManager, int? exitCode)
    {
        if (processManager.TimedOut)
        {
            return $"Claude Code was stopped after {_config.ProcessTimeoutSeconds} seconds, "
                + "the limit set by Fleet:ClaudeCode:ProcessTimeoutSeconds.";
        }

        var text = exitCode is { } code
            ? $"Claude Code exited with code {code} before finishing."
            : "Claude Code stopped before finishing.";

        var stderr = processManager.StderrTail;
        return stderr.Count > 0
            ? $"{text}\n\n```\n{string.Join("\n", stderr.TakeLast(3))}\n```"
            : text;
    }

    /// <summary>Saves a note from Fleet, such as why a run failed, as an assistant message.</summary>
    private Task PersistNoticeAsync(string text)
    {
        var id = AscendingMessageId.New();
        var part = new TextPart(text) { PartId = $"{id}-part-0" };
        var message = new HarnessMessage
        {
            Id = id,
            Role = "assistant",
            Parts = [part],
            Timestamp = DateTimeOffset.UtcNow,
        };

        return PersistMessageAsync(_fleetSessionId, message, [ClaudeCodeMapper.CreatePartUpdatedEvent(id, _fleetSessionId, part, 0)]);
    }

    /// <summary>Saves the whole message in Fleet session <paramref name="sessionId"/> and publishes the parts that changed.</summary>
    private async Task PersistMessageAsync(string sessionId, HarnessMessage message, IReadOnlyList<HarnessEvent?> partEvents)
    {
        try
        {
            using var userScope = BackgroundUserContext.BeginScope(_ownerUserId);
            using var scope = _scopeFactory.CreateScope();
            var sessionActivityWriteService = scope.ServiceProvider.GetRequiredService<SessionActivityWriteService>();
            var persisted = MessagePersistenceService.ToPersistedMessage(sessionId, message);
            var outboxMessages = new List<OutboxMessage>();
            var createdAt = DateTimeOffset.UtcNow.ToString("O");

            // A reply in the session's own conversation names the prompt it answers; a subagent's, in its child session, doesn't.
            var parentId = message.Role == "assistant" && sessionId == _root.FleetSessionId ? _root.PromptId : null;
            var messageUpdatedEvent = ClaudeCodeMapper.CreateMessageUpdatedEvent(message, sessionId, parentId);
            outboxMessages.Add(CreateOutboxMessage(sessionId, messageUpdatedEvent, createdAt));

            foreach (var partEvent in partEvents)
            {
                if (partEvent is not null)
                    outboxMessages.Add(CreateOutboxMessage(sessionId, partEvent, createdAt));
            }

            await sessionActivityWriteService.WriteAsync(
                new SessionActivityWriteRequest
                {
                    MessagesToUpsert = [persisted],
                    OutboxMessages = outboxMessages
                },
                CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Silent failure — persistence must never crash the instance
            LogPersistFailed(_logger, sessionId, ex);
        }
    }

    /// <summary>
    /// Notes the transcript entries this session's own turns wrote, so a read of the transcript for turns typed in a
    /// terminal (a session started there, then continued here) doesn't import them again.
    /// </summary>
    private async Task ClaimTranscriptEntriesAsync(string? entryUuid)
    {
        if (string.IsNullOrEmpty(entryUuid))
            return;

        try
        {
            using var userScope = BackgroundUserContext.BeginScope(_ownerUserId);
            using var scope = _scopeFactory.CreateScope();
            var repo = scope.ServiceProvider.GetRequiredService<IMessageRepository>();
            await repo.ClaimTranscriptEntriesAsync(_fleetSessionId, [entryUuid]).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogPersistFailed(_logger, _fleetSessionId, ex);
        }
    }

    private async Task PersistUserPromptAsync(string text, PromptOptions? options, string messageId, bool steered)
    {
        try
        {
            using var userScope = BackgroundUserContext.BeginScope(_ownerUserId);
            using var scope = _scopeFactory.CreateScope();
            var repo = scope.ServiceProvider.GetRequiredService<IMessageRepository>();
            var message = MessagePersistenceService.CreateUserPromptMessage(
                text,
                DateTimeOffset.UtcNow,
                options?.Agent,
                messageId,
                options?.Attachments) with { Steered = steered };
            await repo.UpsertAsync(MessagePersistenceService.ToPersistedMessage(_fleetSessionId, message)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogPersistFailed(_logger, _fleetSessionId, ex);
        }
    }

    private async Task PersistResumeTokenAsync(string token)
    {
        try
        {
            using var userScope = BackgroundUserContext.BeginScope(_ownerUserId);
            using var scope = _scopeFactory.CreateScope();
            var repo = scope.ServiceProvider.GetRequiredService<ISessionRepository>();
            await repo.UpdateResumeTokenAsync(_fleetSessionId, token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogPersistFailed(_logger, _fleetSessionId, ex);
        }
    }

    private OutboxMessage CreateOutboxMessage(string sessionId, HarnessEvent harnessEvent, string createdAt)
    {
        return new OutboxMessage
        {
            Topic = $"session:{sessionId}",
            Type = harnessEvent.Type,
            Payload = harnessEvent.Payload!.Value.GetRawText(),
            UserId = _ownerUserId,
            CreatedAt = createdAt,
            AvailableAt = createdAt
        };
    }

    /// <summary>
    /// A conversation's messages by Claude's message id, and the message each tool call is in: the session's running
    /// turn, or a subagent's in its child session. Claude Code streams one content block per line and sends tool results
    /// as separate user lines, so a message is built up across lines before it is saved. Saved messages get Fleet's
    /// ascending ids: Claude's own ("msg_011C…") don't sort by time, and the conversation is ordered by id.
    /// </summary>
    private sealed class Conversation(string fleetSessionId)
    {
        public string FleetSessionId { get; } = fleetSessionId;
        public Dictionary<string, HarnessMessage> Messages { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string> ToolCallMessageIds { get; } = new(StringComparer.Ordinal);

        /// <summary>Claude Code's own tool calls, by id, for what they did once they return.</summary>
        public Dictionary<string, ClaudeCodeToolUseBlock> ToolCalls { get; } = new(StringComparer.Ordinal);

        /// <summary>The message the model is writing, by Claude's id (<c>message_start</c>).</summary>
        public string? StreamingMessageId { get; set; }

        /// <summary>The text or thinking block the model is writing now, if any.</summary>
        public StreamingBlock? Streaming { get; set; }

        /// <summary>What a subagent was asked, once its child session shows it.</summary>
        public string? Prompt { get; set; }

        /// <summary>A subagent's task, once Claude Code has said which it is.</summary>
        public string? TaskId { get; set; }

        /// <summary>A subagent's child session reads as working.</summary>
        public bool Busy { get; set; }

        /// <summary>
        /// The session's own conversation: the Fleet prompt the running turn answers, which its replies name as their
        /// parent, so a session waiting on that prompt (<c>notifyWhenDone</c>) knows which turn is its. Null for a
        /// turn Claude Code started by itself.
        /// </summary>
        public string? PromptId { get; set; }

        /// <summary>What each message's model call used, by Claude's message id.</summary>
        public Dictionary<string, MessageUsage> Usage { get; } = new(StringComparer.Ordinal);

        /// <summary>The messages that have reported what they used (a step-finish part).</summary>
        public HashSet<string> Stepped { get; } = new(StringComparer.Ordinal);

        /// <summary>The session's latest message, which reports what it used once it's known whether it ends the turn.</summary>
        public string? PendingStep { get; set; }

        public void Clear()
        {
            Usage.Clear();
            Stepped.Clear();
            PromptId = null;
            PendingStep = null;
            Messages.Clear();
            ToolCallMessageIds.Clear();
            ToolCalls.Clear();
            StreamingMessageId = null;
            Streaming = null;
        }
    }

    /// <summary>A message's usage; <paramref name="Final"/> once the stream gave its real output count.</summary>
    private sealed record MessageUsage(ClaudeCodeUsage Usage, bool Final, string? StopReason = null);

    /// <summary>An <c>AskUserQuestion</c> call waiting on the user: Claude Code's request, and what it asked.</summary>
    private sealed record PendingQuestion(string RequestId, System.Text.Json.JsonElement Input);

    /// <summary>
    /// A text or thinking block the model is writing: the part it becomes in Fleet's message, and the text so far.
    /// <see cref="Shown"/> once its first words went out.
    /// </summary>
    private sealed class StreamingBlock(string claudeMessageId, string kind, string partId)
    {
        public string ClaudeMessageId { get; } = claudeMessageId;
        public string Kind { get; } = kind;
        public string PartId { get; } = partId;
        public System.Text.StringBuilder Text { get; } = new();
        public bool Shown { get; set; }
    }

    /// <summary>What a claude process was started with, or switched to since.</summary>
    /// <param name="FleetTools">Which of Fleet's tools it has; null for none (Fleet can't be reached from it).</param>
    /// <param name="Skills">The folder of built-in skills it loads; null for none.</param>
    private sealed record ProcessSettings(
        string PermissionMode, string? Model, string? Effort, FleetToolSwitches? FleetTools = null, ClaudeCodeSkillsFolder? Skills = null, bool ReadOnly = false);

    /// <summary>The built-in skills the session's next process loads: none for a subagent's child session, which never runs one.</summary>
    private Task<ClaudeCodeSkillsFolder?> ReadSkillsAsync()
        => _readOnlyChild || _skills is null ? Task.FromResult<ClaudeCodeSkillsFolder?>(null) : _skills.ForOwnerAsync(_ownerUserId);

    /// <summary>
    /// Which of Fleet's tools the session's next process gets: none for a subagent's child session, which never runs one, or
    /// when there's no Fleet address to give it. When the settings can't be read, a process keeps the tools it has.
    /// </summary>
    private async Task<FleetToolSwitches?> ReadFleetToolsAsync(FleetToolSwitches? current)
    {
        if (_readOnlyChild || _bridgeTokens is null || string.IsNullOrEmpty(_fleetUrl()))
            return null;

        try
        {
            using var scope = _scopeFactory.CreateScope();
            return scope.ServiceProvider.GetService<FleetToolSettings>() is { } settings
                ? await settings.ForSessionAsync(_ownerUserId, _fleetSessionId).ConfigureAwait(false)
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            LogFleetToolsUnread(_logger, _fleetSessionId, ex);
            return current;
        }
    }

    /// <summary>A turn: from Fleet's prompt, or Claude Code's own <c>init</c>, to its <c>result</c>.</summary>
    private sealed class Turn
    {
        public TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The process running it; null until Fleet's prompt is sent.</summary>
        public ClaudeCodeProcessManager? Process { get; set; }

        public ITimer? Timeout { get; set; }

        /// <summary>A background task's notice came after the turn's last tool round, so Claude answers it in a turn of its own after <c>result</c>.</summary>
        public bool OwesWake { get; set; }

        /// <summary>Set while the turn's end waits to see whether that wake turn starts (<see cref="ClaudeCodeHarnessSession.WakeGrace"/>).</summary>
        public ITimer? WakeWait { get; set; }
    }
}
