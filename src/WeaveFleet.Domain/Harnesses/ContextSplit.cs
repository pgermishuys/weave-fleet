namespace WeaveFleet.Domain.Harnesses;

/// <summary>
/// What a harness says fills a session's context, when it can say more than the total. The answer to
/// <see cref="IHarnessSession.GetContextSplitAsync"/>; Fleet fills in whatever the harness leaves out.
/// </summary>
public sealed record ContextSplit
{
    /// <summary>The parts the harness measured, each by its key: <c>user</c>, <c>agent</c>, <c>tools</c> and <c>summary</c>.</summary>
    public IReadOnlyDictionary<string, int> Parts { get; init; } = new Dictionary<string, int>();

    /// <summary>
    /// Everything the harness counts in the conversation without saying whose it is (Claude Code's "Messages"). Fleet
    /// divides it among <see cref="Parts"/>' keys by the transcript, and says it's about so much.
    /// </summary>
    public int? Messages { get; init; }

    /// <summary>The setup, by what it is (system prompt, MCP tools, skills, project files). Their sum is the setup.</summary>
    public IReadOnlyList<ContextSetupRow> Setup { get; init; } = [];

    /// <summary>
    /// The part that takes up what the parts leave of the context's total (the last reply the harness hadn't counted yet,
    /// or a reserve): <c>setup</c> or <c>agent</c>.
    /// </summary>
    public string Remainder { get; init; } = "setup";

    /// <summary>The biggest single things the harness measured (a tool result, an attachment), each by the message part it is.</summary>
    public IReadOnlyList<ContextSplitItem> Items { get; init; } = [];
}

/// <summary>One thing the harness measured exactly, found in the transcript by <see cref="PartId"/> (or its message).</summary>
public sealed record ContextSplitItem(string? MessageId, string? PartId, int Tokens);

/// <summary>One named piece of a session's setup, such as "System prompt" or "MCP tools".</summary>
public sealed record ContextSetupRow(string Name, int Tokens);
