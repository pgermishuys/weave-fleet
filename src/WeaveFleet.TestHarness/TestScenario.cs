using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using WeaveFleet.Domain.Harnesses;

namespace WeaveFleet.TestHarness;

/// <summary>
/// A configured test scenario that defines the mock harness behaviour for a single test.
/// </summary>
public sealed class TestScenario
{
    /// <summary>Pre-loaded messages returned by <c>GetMessagesAsync</c>.</summary>
    public IReadOnlyList<HarnessMessage> Messages { get; init; } = [];

    /// <summary>
    /// Sequences of events to emit when a prompt is received.
    /// Each call to <c>SendPromptAsync</c> dequeues the next response sequence.
    /// </summary>
    public Queue<IReadOnlyList<ScenarioEvent>> PromptResponses { get; init; } = new();

    /// <summary>
    /// When true, <c>SpawnAsync</c> throws <see cref="InvalidOperationException"/>.
    /// </summary>
    public bool ThrowOnSpawn { get; init; }

    /// <summary>
    /// When true, <c>SendPromptAsync</c> throws <see cref="InvalidOperationException"/>.
    /// </summary>
    public bool ThrowOnSendPrompt { get; init; }

    /// <summary>
    /// Initial lifecycle status of the spawned instance. Defaults to <see cref="HarnessSessionStatus.Idle"/>.
    /// </summary>
    public HarnessSessionStatus InitialStatus { get; init; } = HarnessSessionStatus.Idle;
}

/// <summary>
/// A single event in a scenario response sequence.
/// </summary>
public sealed record ScenarioEvent
{
    /// <summary>The harness event to emit.</summary>
    public required HarnessEvent Event { get; init; }

    /// <summary>Optional delay before emitting this event (simulates streaming latency).</summary>
    public TimeSpan Delay { get; init; } = TimeSpan.Zero;

    /// <summary>Optional gate: the event is held back until this task completes (deterministic "turn stays busy until the test says so").</summary>
    public Task? Gate { get; init; }

    /// <summary>
    /// A real Fleet tool call instead of a canned event: the session emits the running tool card, calls the tool through
    /// Fleet's bridge endpoints, then emits the finished card with what Fleet answered. <see cref="Event"/> is unused then.
    /// </summary>
    public FleetToolCall? FleetCall { get; init; }
}

internal static class TestHarnessPromptTokens
{
    internal const string UserPromptPlaceholder = "_user_prompt_";
}

/// <summary>
/// Fluent builder for <see cref="TestScenario"/>.
/// </summary>
public sealed class TestScenarioBuilder
{
    private readonly List<HarnessMessage> _messages = [];
    private readonly Queue<IReadOnlyList<ScenarioEvent>> _promptResponses = new();
    private bool _throwOnSpawn;
    private bool _throwOnSendPrompt;
    private HarnessSessionStatus _initialStatus = HarnessSessionStatus.Idle;

    // ── Pre-loaded messages ──────────────────────────────────────────────────

    /// <summary>Add a pre-loaded user message to the scenario.</summary>
    public TestScenarioBuilder WithUserMessage(string id, string text, DateTimeOffset? timestamp = null)
    {
        _messages.Add(new HarnessMessage
        {
            Id = id,
            Role = "user",
            Parts = [new TextPart(text)],
            Timestamp = timestamp ?? DateTimeOffset.UtcNow
        });
        return this;
    }

    /// <summary>Add a pre-loaded assistant message to the scenario.</summary>
    public TestScenarioBuilder WithAssistantMessage(
        string id,
        string text,
        DateTimeOffset? timestamp = null)
    {
        _messages.Add(new HarnessMessage
        {
            Id = id,
            Role = "assistant",
            Parts = [new TextPart(text)],
            Timestamp = timestamp ?? DateTimeOffset.UtcNow
        });
        return this;
    }

    /// <summary>Add a pre-loaded assistant message with custom parts.</summary>
    public TestScenarioBuilder WithAssistantMessageParts(
        string id,
        IReadOnlyList<MessagePart> parts,
        DateTimeOffset? timestamp = null)
    {
        _messages.Add(new HarnessMessage
        {
            Id = id,
            Role = "assistant",
            Parts = parts,
            Timestamp = timestamp ?? DateTimeOffset.UtcNow
        });
        return this;
    }

    // ── Prompt responses ─────────────────────────────────────────────────────

    /// <summary>
    /// Enqueue a response for the next prompt. The events will be emitted in order
    /// via <c>SubscribeAsync</c> when the harness receives a prompt.
    /// </summary>
    public TestScenarioBuilder WithPromptResponse(
        Action<PromptResponseBuilder> configure)
    {
        var builder = new PromptResponseBuilder();
        configure(builder);
        _promptResponses.Enqueue(builder.Build());
        return this;
    }

    /// <summary>
    /// Enqueue a simple text response for the next prompt.
    /// Emits: session.status(busy) → message.updated → message.part.updated → session.status(idle) → session.idle
    /// Payload structure matches the OpenCode SSE contract so the frontend can parse them.
    /// See tests/contracts/opencode-to-fleet-events.json for the canonical format.
    /// </summary>
    public TestScenarioBuilder WithSimpleTextResponse(
        string sessionId,
        string messageId,
        string text,
        TimeSpan? delay = null)
    {
        var partId = $"{messageId}-part-1";
        var userPartId = $"{messageId}-user-part-1";
        var responseDelay = delay ?? TimeSpan.FromMilliseconds(10);
        var userCreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var assistantCreatedAt = userCreatedAt + 1;

        return WithPromptResponse(b => b
            .AddEvent(MakeEvent(sessionId, "session.status",
                new { sessionId, status = new { type = "busy" } }))
            // User message echo — matches the real harness event flow
            .AddEvent(MakeEvent(sessionId, "message.updated",
                new { info = new { id = $"{messageId}-user", sessionID = sessionId, role = "user", time = new { created = userCreatedAt } } }))
            .AddEvent(MakeEvent(sessionId, "message.part.updated",
                new { sessionID = sessionId, part = new { type = "text", id = userPartId, sessionID = sessionId, messageID = $"{messageId}-user", text = TestHarnessPromptTokens.UserPromptPlaceholder } }))
            // Assistant response
            .AddEvent(MakeEvent(sessionId, "message.updated",
                new { info = new { id = messageId, sessionID = sessionId, role = "assistant", time = new { created = assistantCreatedAt } } }),
                responseDelay)
            .AddEvent(MakeEvent(sessionId, "message.part.updated",
                new { sessionID = sessionId, part = new { type = "text", id = partId, sessionID = sessionId, messageID = messageId, text } }),
                responseDelay)
            .AddEvent(MakeEvent(sessionId, "session.status",
                new { sessionId, status = new { type = "idle" } }),
                responseDelay)
            .AddEvent(MakeEvent(sessionId, "session.idle",
                new { sessionId }),
                responseDelay)
        );
    }

    /// <summary>
    /// Enqueue a tool response for the next prompt.
    /// Emits: session.status(busy) → user echo → assistant message.updated → message.part.updated (tool) → session.idle.
    /// </summary>
    public TestScenarioBuilder WithToolResponse(
        string sessionId,
        string messageId,
        string toolPartId,
        string toolCallId,
        string toolName,
        object toolState)
    {
        return WithToolResponse(sessionId, messageId, toolPartId, toolCallId, toolName, toolState, TimeSpan.FromMilliseconds(10));
    }

    /// <summary>
    /// Enqueue a tool response for the next prompt with a custom assistant delay.
    /// </summary>
    public TestScenarioBuilder WithToolResponse(
        string sessionId,
        string messageId,
        string toolPartId,
        string toolCallId,
        string toolName,
        object toolState,
        TimeSpan delay)
    {
        var userPartId = $"{messageId}-user-part-1";
        var userCreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var assistantCreatedAt = userCreatedAt + 1;

        return WithPromptResponse(b => b
            .AddEvent(MakeEvent(sessionId, "session.status",
                new { sessionId, status = new { type = "busy" } }))
            .AddEvent(MakeEvent(sessionId, "message.updated",
                new { info = new { id = $"{messageId}-user", sessionID = sessionId, role = "user", time = new { created = userCreatedAt } } }))
            .AddEvent(MakeEvent(sessionId, "message.part.updated",
                new { sessionID = sessionId, part = new { type = "text", id = userPartId, sessionID = sessionId, messageID = $"{messageId}-user", text = TestHarnessPromptTokens.UserPromptPlaceholder } }))
            .AddEvent(MakeEvent(sessionId, "message.updated",
                new { info = new { id = messageId, sessionID = sessionId, role = "assistant", time = new { created = assistantCreatedAt } } }),
                delay)
            .AddEvent(MakeEvent(sessionId, "message.part.updated",
                new
                {
                    sessionID = sessionId,
                    part = new
                    {
                        type = "tool",
                        id = toolPartId,
                        callID = toolCallId,
                        tool = toolName,
                        sessionID = sessionId,
                        messageID = messageId,
                        state = toolState,
                    }
                }),
                delay)
            .AddEvent(MakeEvent(sessionId, "session.idle",
                new { sessionId, status = new { type = "idle" } }),
                delay));
    }

    /// <summary>
    /// Enqueue a response that presents a question tool form to the user.
    /// Emits: session.status(busy) → message.updated → message.part.updated (tool/question pending) → stays busy.
    /// The session remains busy until the user answers or dismisses the question.
    /// </summary>
    public TestScenarioBuilder WithQuestionToolResponse(
        string sessionId,
        string messageId,
        string toolCallId,
        object questionsInput,
        TimeSpan? delay = null)
    {
        var partId = $"{toolCallId}-part";
        var userPartId = $"{messageId}-user-part-1";
        var responseDelay = delay ?? TimeSpan.FromMilliseconds(10);

        return WithPromptResponse(b => b
            .AddEvent(MakeEvent(sessionId, "session.status",
                new { sessionId, status = new { type = "busy" } }))
            // User message echo
            .AddEvent(MakeEvent(sessionId, "message.updated",
                new { info = new { id = $"{messageId}-user", sessionID = sessionId, role = "user" } }))
            .AddEvent(MakeEvent(sessionId, "message.part.updated",
                new { sessionID = sessionId, part = new { type = "text", id = userPartId, sessionID = sessionId, messageID = $"{messageId}-user", text = TestHarnessPromptTokens.UserPromptPlaceholder } }))
            // Assistant message with question tool part
            .AddEvent(MakeEvent(sessionId, "message.updated",
                new { info = new { id = messageId, sessionID = sessionId, role = "assistant" } }),
                responseDelay)
            .AddEvent(MakeEvent(sessionId, "message.part.updated",
                new
                {
                    sessionID = sessionId,
                    part = new
                    {
                        type = "tool",
                        id = partId,
                        callID = toolCallId,
                        tool = "question",
                        sessionID = sessionId,
                        messageID = messageId,
                        state = new
                        {
                            status = "running",
                            input = questionsInput
                        }
                    }
                }),
                responseDelay)
        );
    }

    /// <summary>
    /// Enqueue a turn in which the scripted agent calls Fleet's real tools, in order (<c>fleet_page_show</c>,
    /// <c>fleet_app_start</c>, <c>fleet_canvas_focus</c>, …). Each call goes through the bridge endpoints with a bridge token, as
    /// a harness's does, and shows as a tool card in the conversation. The turn ends when the last call has answered; a
    /// page shown with <c>waitForChoice</c> keeps it busy until the user picks.
    /// </summary>
    public TestScenarioBuilder WithFleetToolCalls(params FleetToolCall[] calls)
        => WithPromptResponse(b =>
        {
            b.AddEvent(MakeEvent("_placeholder_", "session.status", new { sessionId = "_placeholder_", status = new { type = "busy" } }));
            foreach (var call in calls)
                b.AddFleetToolCall(call);
            b.AddEvent(MakeEvent("_placeholder_", "session.status", new { sessionId = "_placeholder_", status = new { type = "idle" } }), TimeSpan.FromMilliseconds(50));
            b.AddEvent(MakeEvent("_placeholder_", "session.idle", new { sessionId = "_placeholder_" }), TimeSpan.FromMilliseconds(20));
        });

    /// <summary>One call of <see cref="WithFleetToolCalls"/>, for the common case.</summary>
    public TestScenarioBuilder WithFleetToolCall(string toolName, string argsJson = "{}", string? callId = null)
        => WithFleetToolCalls(new FleetToolCall(toolName, argsJson, callId));

    // ── Error scenarios ──────────────────────────────────────────────────────

    /// <summary>Configure the harness to throw when <c>SpawnAsync</c> is called.</summary>
    public TestScenarioBuilder WithSpawnFailure()
    {
        _throwOnSpawn = true;
        return this;
    }

    /// <summary>Configure the harness to throw when <c>SendPromptAsync</c> is called.</summary>
    public TestScenarioBuilder WithSendPromptFailure()
    {
        _throwOnSendPrompt = true;
        return this;
    }

    // ── Status ───────────────────────────────────────────────────────────────

    /// <summary>Set the initial lifecycle status of the spawned instance.</summary>
    public TestScenarioBuilder WithInitialStatus(HarnessSessionStatus status)
    {
        _initialStatus = status;
        return this;
    }

    // ── Build ────────────────────────────────────────────────────────────────

    public TestScenario Build()
    {
        return new TestScenario
        {
            Messages = _messages.ToList(),
            PromptResponses = _promptResponses,
            ThrowOnSpawn = _throwOnSpawn,
            ThrowOnSendPrompt = _throwOnSendPrompt,
            InitialStatus = _initialStatus
        };
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    [UnconditionalSuppressMessage("AOT", "IL2026", Justification = "Test infrastructure only")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Test infrastructure only")]
    private static HarnessEvent MakeEvent(string sessionId, string type, object payload)
    {
        return new HarnessEvent
        {
            Type = type,
            SessionId = sessionId,
            Timestamp = DateTimeOffset.UtcNow,
            Payload = JsonSerializer.SerializeToElement(payload)
        };
    }
}

/// <summary>Fluent builder for a single prompt response sequence.</summary>
public sealed class PromptResponseBuilder
{
    private readonly List<ScenarioEvent> _events = [];

    public PromptResponseBuilder AddEvent(HarnessEvent evt, TimeSpan? delay = null, Task? gate = null)
    {
        _events.Add(new ScenarioEvent
        {
            Event = evt,
            Delay = delay ?? TimeSpan.Zero,
            Gate = gate
        });
        return this;
    }

    /// <summary>A real Fleet tool call at this point of the turn; see <see cref="ScenarioEvent.FleetCall"/>.</summary>
    public PromptResponseBuilder AddFleetToolCall(FleetToolCall call)
    {
        _events.Add(new ScenarioEvent
        {
            Event = new HarnessEvent { Type = "fleet.call", SessionId = "_placeholder_", Timestamp = DateTimeOffset.UtcNow },
            FleetCall = call,
        });
        return this;
    }

    internal IReadOnlyList<ScenarioEvent> Build() => _events.ToList();
}
