using WeaveFleet.Application.Harnesses;
using WeaveFleet.Domain.Harnesses;
using WeaveFleet.Infrastructure.Harnesses.Acp;

namespace WeaveFleet.Infrastructure.Harnesses.Copilot;

/// <summary>
/// GitHub Copilot, through weave-copilot: an ACP agent built on GitHub's Copilot SDK that runs the Copilot CLI. Fleet
/// installs both from Settings → Harnesses.
/// </summary>
public sealed class CopilotHarness : IHarness
{
    /// <summary>The harness type, as sessions and preferences name it.</summary>
    public const string TypeName = "copilot";

    /// <summary>Copilot as its ACP sessions name it.</summary>
    internal static readonly AcpAgentIdentity Identity = new(TypeName, "copilot", "GitHub Copilot");

    /// <summary>The preference behind the HydraFusion switch in the harness's settings (off unless turned on).</summary>
    public const string HydraFusionPreferenceKey = "copilot.hydrafusion";

    /// <inheritdoc />
    public string Type => TypeName;

    /// <inheritdoc />
    public string DisplayName => Identity.DisplayName;

    /// <inheritdoc />
    public HarnessCapabilities Capabilities { get; } = new()
    {
        SupportsModelSelection = true,
        SupportsResume = true,
        SupportsStreaming = true,
        // Fleet's MCP server gives the agent Fleet's tools (CopilotFleetTools).
        SupportsFleetTools = true,
        SupportsSteering = true,
        // Copilot reads a steer at its next step, in the turn that's running.
        SteersByDefault = true,
        SteerDelivery = SteerDeliveries.NextStep,
        SupportsPermissionLevels = true,
        ReportsFileWrites = true,
        HistoryLivesInHarness = true,
        SupportsForking = true,
        SupportsOffTheRecordPrompt = true,
        SupportsShellCommands = true,
        // /btw: a fork (_fleet/fork) Fleet runs beside the session, whose prompts carry model notes (TakesModelNotes).
        SupportsSideConversations = true,
        SupportsImageAttachments = true,
        ReportsTodos = true,
        SupportsProviderSignIn = true,
        SupportsCommands = true,
        SupportsAgents = true,
        TakesSkills = true,
        // Fleet's browser tools and the step tool come over Fleet's MCP server, which lists them per session.
        SupportsAgentBrowser = true,
        SupportsWorkflowSteps = true,
        SupportsCompaction = true,
        TakesModelNotes = true,
        // A subagent's conversation is its own hidden child session, read through the parent's session.
        SupportsChildSessions = true,
        ChildSessionsResumable = false,
        ReportsBackgroundWork = true,
    };

    /// <inheritdoc />
    public HarnessPresentation Presentation { get; } = new()
    {
        // Third, after OpenCode 2 (and OpenCode) and Claude Code, before Pi.
        Order = 3,
        Eyebrow = "CLI harness",
        Pitch = "GitHub's coding agent. Needs a GitHub Copilot subscription.",
        Description = "GitHub Copilot through weave-copilot, with HydraFusion's passes when you turn them on.",
        Icon = HarnessIcons.Hexagon,
        AgentBrowser = "Fleet's browser tools: read the page, act on it.",
        PermissionModes = new(
            Ask: "Fleet allows reading and asks you about edits and commands",
            Edits: "Fleet allows reading and edits, and asks you about commands",
            All: "Fleet allows everything Copilot asks about"),
    };

    /// <inheritdoc />
    public IReadOnlyList<HarnessSetting> Settings { get; } =
    [
        new(
            HydraFusionPreferenceKey,
            "HydraFusion (research preview)",
            "Let Copilot choose a model or combine work from multiple models for your task. Try HydraFusion instead of "
                + "choosing a single model yourself. Research preview: experimental behavior may change. This uses GitHub's "
                + "experimental HydraFusion flag, and what a prompt costs varies a lot from one to the next. Applies to sessions "
                + "started afterwards.",
            false),
    ];
}
