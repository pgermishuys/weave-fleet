using System.Text.Json;
using WeaveFleet.Application.Git;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using WeaveFleet.Application.DTOs;
using WeaveFleet.Domain.DTOs;
using WeaveFleet.Domain.Entities;
using WeaveFleet.Domain.Harnesses;

namespace WeaveFleet.Api.Endpoints;

// ── Shared ─────────────────────────────────────────────────────────────────

/// <summary>General-purpose error envelope used in 4xx/5xx responses.</summary>
public sealed record ApiErrorResponse(string Error);

// ── Version / Profile ───────────────────────────────────────────────────────

public sealed record VersionResponse(string Version, string Commit);
public sealed record ProfileResponse(string Profile);

// ── Update ──────────────────────────────────────────────────────────────────

public sealed record UpdateStatusResponse(
    string CurrentVersion,
    string Status,
    string? LatestVersion,
    string? CheckedAt,
    string? Error,
    long? DownloadBytesReceived = null,
    long? DownloadBytesTotal = null,
    bool CanRestart = false,
    string? RestartUnavailableReason = null,
    WeaveFleet.Infrastructure.Updates.UpdateFailure? RolledBack = null,
    string Channel = "stable");

/// <summary>This Fleet agreed to restart into <paramref name="To"/>.</summary>
public sealed record RestartingResponse(string? To);

/// <summary>Which machines to roll an update out to; empty or absent is all of them.</summary>
public sealed record RolloutRequest(IReadOnlyList<string>? MachineIds);

/// <summary>Fleet's recent releases, newest first, for What's new in Settings → Updates & about.</summary>
public sealed record ReleaseNotesResponse(
    IReadOnlyList<ReleaseNoteResponse> Releases,
    string? FetchedAt,
    string? Error);

public sealed record ReleaseNoteResponse(string Version, string? PublishedAt, string Body, string Url);

// ── Desktop ─────────────────────────────────────────────────────────────────

/// <summary>What the desktop app needs to know before it closes: how many of your sessions are working.</summary>
/// <param name="UpdateChannel"><c>stable</c> or <c>dev</c>: which releases the desktop app follows for itself.</param>
public sealed record DesktopStatusResponse(int WorkingSessions, string UpdateChannel = "stable");

// ── Repositories ────────────────────────────────────────────────────────────

public sealed record RepositoriesListResponse(
    IReadOnlyList<RepositoryListItem> Repositories,
    long ScannedAt);

public sealed record RepositoryListItem(string Path, string Name, string ParentRoot);

public sealed record RepositoryInfoResponse(RepositoryInfoDto Repository);

public sealed record RepositoryInfoDto(
    string Name,
    string Path,
    string? Branch,
    RepositoryLastCommit? LastCommit,
    IReadOnlyList<RepositoryRemote> Remotes);

public sealed record RepositoryLastCommit(string Hash, string Message, string Author, string Date);

public sealed record RepositoryRemote(string Name, string Url);

public sealed record RepositoryDetailResponse(RepositoryDetailDto Repository);

public sealed record RepositoryDetailDto(
    string Name,
    string Path,
    string? Branch,
    int UncommittedCount,
    int TotalCommitCount,
    string? FirstCommitDate,
    string? LastCommitDate,
    IReadOnlyList<RepositoryBranchItem> Branches,
    IReadOnlyList<string> Tags,
    IReadOnlyList<RepositoryCommitItem> RecentCommits,
    IReadOnlyList<RepositoryRemoteItem> Remotes,
    string? ReadmeContent,
    string? ReadmeFilename,
    // The default branch (e.g. main) and the ref a new worktree starts from when none is chosen (e.g. origin/main).
    string? DefaultBranch,
    string? DefaultBase);

public sealed record RepositoryBranchItem(
    string Name,
    string ShortHash,
    string Message,
    string Author,
    string AuthorEmail,
    string Date,
    bool IsCurrent,
    bool IsRemote);

public sealed record RepositoryCommitItem(
    string Hash,
    string ShortHash,
    string Message,
    string Author,
    string AuthorEmail,
    string Date);

public sealed record RepositoryRemoteItem(string Name, string Url, string? Github);

public sealed record RepositoryWorktreesResponse(IReadOnlyList<WorktreeItem> Worktrees);

public sealed record WorktreeItem(string Path, string? Branch, string? CommitHash);

// ── Integrations ────────────────────────────────────────────────────────────

public sealed record IntegrationsResponse(IReadOnlyList<IntegrationItem> Integrations);

public sealed record IntegrationItem(
    string Id,
    string Name,
    string Status,
    DateTimeOffset? ConnectedAt);

// ── GitHub Auth ─────────────────────────────────────────────────────────────

public sealed record GitHubConnectedResponse(bool Connected);

public sealed record GitHubDeviceFlowResponse(
    string DeviceCode,
    string UserCode,
    string VerificationUri,
    int ExpiresIn,
    int Interval);

public sealed record GitHubPollStatusResponse(string Status, int? Interval, string? Message);

// ── Instances ───────────────────────────────────────────────────────────────

public sealed record InstanceProvidersResponse(IReadOnlyList<InstanceProviderItem> Providers);

public sealed record InstanceProviderItem(
    string Id,
    string Name,
    IReadOnlyList<InstanceModelItem> Models);

public sealed record InstanceModelItem(string Id, string Name, IReadOnlyList<string>? Variants = null, string? PriceTier = null, string? Capability = null, int? ContextWindow = null);

public sealed record InstanceCommandsResponse(
    string InstanceId,
    IReadOnlyList<InstanceCommandItem> Commands);

/// <summary><c>Kind</c> is "skill" or "command" (null when the harness can't tell); <c>UserOnly</c> marks a skill the model can't load.</summary>
public sealed record InstanceCommandItem(string Name, string? Description, string? Kind = null, bool UserOnly = false);

public sealed record InstanceAgentsResponse(
    string InstanceId,
    IReadOnlyList<InstanceAgentItem> Agents);

public sealed record InstanceAgentItem(
    string Name,
    string? Description,
    string Mode,
    bool Hidden,
    InstanceAgentModelRef? Model);

public sealed record InstanceAgentModelRef(string ProviderID, string ModelID);

/// <summary>
/// What a harness offers in a folder before a session exists there. <c>Supported</c> is false when the harness
/// can't say without a session; the lists are then empty.
/// </summary>
public sealed record HarnessCatalogResponse(
    bool Supported,
    IReadOnlyList<InstanceAgentItem> Agents,
    IReadOnlyList<InstanceProviderItem> Providers,
    string? DefaultAgent,
    InstanceAgentModelRef? DefaultModel);

public sealed record InstanceFilesResponse(
    string InstanceId,
    IReadOnlyList<string> Files);

// ── Sessions ─────────────────────────────────────────────────────────────────

public sealed record GetSessionResponse(
    string Id,
    string? InstanceId,
    string? ParentSessionId,
    string WorkspaceId,
    string WorkspaceDirectory,
    string? WorkspaceDisplayName,
    string? SourceDirectory,
    string IsolationStrategy,
    string? Branch,
    string? Title,
    string CreatedAt,
    string? StoppedAt,
    string? ActivityStatus,
    string? LifecycleStatus,
    string? RetentionStatus,
    string? ArchivedAt,
    int? TotalTokens,
    double? TotalCost,
    string HarnessType,
    string? ProjectId,
    string? ProjectName,
    SessionOriginDto? Origin,
    SessionActionCapabilities Capabilities,
    string? HarnessProfileId = null,
    string? HarnessProfileName = null)
{
    /// <summary>When Clean now removed the session's worktree checkout, or null; its next wake puts it back.</summary>
    public string? CheckoutRemovedAt { get; init; }

    /// <summary>The session this one is a fork of, or null.</summary>
    public string? ForkedFromSessionId { get; init; }

    /// <summary>The session whose agent started this one ("Started by …"), or null.</summary>
    public string? SpawnedBySessionId { get; init; }

    /// <summary>How the session came to be: <c>fork</c>, <c>api</c>, <c>message</c>, <c>automation</c> or <c>workflow</c>; null when the user started it.</summary>
    public string? SpawnKind { get; init; }

    /// <summary>When the user moved it out of the session it came from, or null; it no longer nests under that one.</summary>
    public string? LineageDetachedAt { get; init; }

    /// <summary>Where it sits in the Pinned group above the projects (ascending), or null when it isn't pinned.</summary>
    public double? PinOrder { get; init; }
    /// <summary>While the harness waits to retry a failed model call: which attempt this is, out of how many.</summary>
    public int? RetryAttempt { get; init; }
    public int? RetryMaxAttempts { get; init; }

    /// <summary>While the harness waits to retry: why the call failed, and when it tries again (ISO 8601).</summary>
    public string? RetryMessage { get; init; }
    public string? RetryNext { get; init; }
}

/// <summary>
/// A page of running work's output: the text from the offset asked for, <c>nextOffset</c> to ask for next, and the
/// <c>size</c> so far (bytes). More is there while <c>nextOffset</c> &lt; <c>size</c>, or the work still runs.
/// </summary>
public sealed record WorkOutputResponse(string Output, long NextOffset, long Size, bool Truncated);

public sealed record CreateSessionApiResponse(string InstanceId, string WorkspaceId, Session Session, string? Branch)
{
    /// <summary>The harness the session runs on, so a client never has to guess it.</summary>
    public string HarnessType => Session.HarnessType;
}

public sealed record PreviewSessionResponse(SessionPreviewEnvelope Preview);

public sealed record SessionPreviewEnvelope(
    string OriginLabel,
    string Content,
    bool IsTruncated,
    int CharacterCount);

public sealed record ForkSessionApiResponse(
    string InstanceId,
    string WorkspaceId,
    Session Session,
    string ForkedFromSessionId)
{
    /// <summary>The harness the fork runs on, so a client never has to guess it.</summary>
    public string HarnessType => Session.HarnessType;
}

public sealed record GetSessionMessagesApiResponse(
    IReadOnlyList<HarnessMessage> Messages,
    SessionMessagesPagination Pagination);

public sealed record SessionMessagesPagination(
    bool HasMore,
    string? OldestMessageId,
    int TotalCount);

public sealed record GetSessionDiffsResponse(IReadOnlyList<FileDiffSummary> Diffs, bool Available, SessionDiffBase? Base,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GitFolderRefusal? Refusal = null);

/// <summary>
/// What a session's changes are compared with: "branch" is where the folder's branch left <see cref="Branch"/>
/// (the repository's main branch) at <see cref="Commit"/>; "session" is the folder as it was when the session started.
/// </summary>
public sealed record SessionDiffBase(string Kind, string? Branch, string? Commit);

/// <summary>The session's changed files as each of its turns ended, oldest first (GET /api/sessions/{id}/turn-stats).</summary>
public sealed record GetSessionTurnStatsResponse(IReadOnlyList<TurnFileStatsSnapshot> Snapshots);

/// <summary>The session's changed files as one turn ended, at <see cref="EndedAt"/> (ISO 8601, UTC).</summary>
public sealed record TurnFileStatsSnapshot(string EndedAt, IReadOnlyList<TurnFileStatResponse> Files);

public sealed record TurnFileStatResponse(string File, int Additions, int Deletions);

public sealed record FileDiffSummary(
    string File,
    string Status,
    int Additions,
    int Deletions,
    string? Before,
    string? After,
    bool IsBinary,
    bool IsTruncated)
{
    public FileDiffSummary(string file, string status, int additions, int deletions)
        : this(file, status, additions, deletions, Before: null, After: null, IsBinary: false, IsTruncated: false)
    {
    }
}

public sealed record GetSessionStatusResponse(
    string? Status,
    string? ActivityStatus,
    string LifecycleStatus,
    string? RetentionStatus,
    string? ArchivedAt);

// ── Terminals ────────────────────────────────────────────────────────────────

/// <summary>
/// A terminal tab. <c>status</c> is <c>running</c>, or <c>stopped</c> for one saved before Fleet restarted:
/// attaching to it starts a new shell under its old scrollback.
/// </summary>
public sealed record TerminalResponse(
    string Id,
    string Title,
    string Status,
    DateTimeOffset CreatedAt);

/// <summary>The size of the terminal the browser will show, so the shell starts at the right width.</summary>
public sealed record CreateTerminalRequest(int? Cols = null, int? Rows = null);

/// <summary>A text message from the browser on a terminal socket: <c>resize</c> or <c>clear</c>.</summary>
public sealed record TerminalControlMessage(string? Type, int? Cols = null, int? Rows = null);

// ── Canvases ─────────────────────────────────────────────────────────────────

/// <summary>
/// An open canvas with its full state, including positions. Named like the <c>canvas.updated</c>
/// payload so the client handles both the same way.
/// </summary>
public sealed record CanvasResponse(
    string CanvasId,
    string Kind,
    string Title,
    int Version,
    JsonElement State);

/// <summary>A kind of canvas a package declares (<c>GET /api/canvas-kinds</c>), for the client's registry.</summary>
/// <param name="Mod">The mod that declares it; null for a kind Fleet ships.</param>
/// <param name="View"><c>frame</c> (the package's page) or <c>pane</c> (the mod's Pane hook draws it).</param>
/// <param name="LocalId">The id the mod gave it; the <c>kind</c> its hooks see.</param>
public sealed record CanvasKindResponse(string Id, int Version, string Title, string Icon, string Description, string? Mod = null, string View = "frame", bool Draft = false, string? LocalId = null);

/// <summary>The user opens a canvas of a declared kind (<c>POST /api/sessions/{id}/canvases</c>).</summary>
public sealed record OpenCanvasRequest(string Kind, System.Text.Json.JsonElement? Input = null);

/// <summary>One declared action of a canvas kind (<c>GET /api/canvas-actions</c>): what the app strip draws as a button.</summary>
public sealed record CanvasActionResponse(string Name, string Title, string Description, string Icon, string When, bool Toggle, bool Asks);

/// <summary>The actions a kind declares, in the order the strip draws them.</summary>
public sealed record CanvasKindActionsResponse(string Kind, List<CanvasActionResponse> Actions);

/// <summary>The user's click on an action: its input, if it takes one.</summary>
public sealed record CanvasActRequest(JsonElement? Input = null);

/// <summary>What an action did, and the app it changed, if any (the same shape as the app routes answer).</summary>
public sealed record CanvasActResponse(string Summary, AppRunResponse? App);

/// <summary>A change the user sends to a declared canvas: a JSON Patch, and the version it was made against.</summary>
public sealed record CanvasPatchRequest(JsonElement Patch, int IfVersion);

/// <summary>What a refused write answers (409): why, and the canvas as it is now, so the caller can carry on from it.</summary>
public sealed record CanvasConflictResponse(string Error, string CanvasId, int Version, JsonElement State);

/// <summary>
/// Body of a canvas tool call from a harness process. <c>harnessSessionId</c>, the harness's own id for the session,
/// is always needed; the rest depends on the tool. <c>state</c> and <c>ops</c> stay raw JSON because models
/// sometimes send them as strings.
/// </summary>
/// <summary>What <c>fleet_walkthrough_show</c> posts: the tab's title and the agent's outline of the change.</summary>
public sealed record WalkthroughBridgeRequest(string? HarnessSessionId, string? Title = null, JsonElement? Guide = null);

public sealed record CanvasBridgeRequest(
    string? HarnessSessionId,
    string? CanvasId = null,
    string? Title = null,
    string? Command = null,
    string? Url = null,
    string? Path = null,
    string? Viewport = null,
    string? Placement = null,
    bool? WaitForChoice = null,
    string? CallId = null,
    string? Kind = null,
    JsonElement? Input = null,
    JsonElement? Patch = null,
    int? IfVersion = null,
    string? Action = null);

/// <summary>
/// Body of a <c>fleet_message</c> call from a harness process: the harness's own id for the calling session, and the
/// Fleet session to message with the text.
/// </summary>
/// <summary>What <c>fleet_step_done</c> posts: the outcome it picked and what the next step needs.</summary>
public sealed record WorkflowStepBridgeRequest(string? HarnessSessionId, string? Outcome = null, string? Summary = null);

public sealed record MemoryBridgeRequest(
    string? HarnessSessionId,
    string? List = null,
    string? Text = null,
    string? Kind = null,
    string? Replaces = null,
    string? Id = null,
    string? How = null,
    string? Query = null);

/// <summary>
/// What the <c>fleet_mod_*</c> tools post: the harness's id for the calling session and the tool's arguments. <c>Files</c>
/// stays JSON, since a model may send it as JSON text (<see cref="WeaveFleet.Application.Mods.ModBridge.ReadFiles"/>).
/// </summary>
public sealed record ModBridgeRequest(string? HarnessSessionId, string? Name = null, JsonElement? Files = null, string? Note = null);

/// <summary><c>fleet_message</c> from the harness process. <c>Machine</c> names another machine the session is on (agent hand-off).</summary>
public sealed record SessionMessageBridgeRequest(string? HarnessSessionId, string? SessionId = null, string? Text = null, bool NotifyWhenDone = false, string? Machine = null);

/// <summary>
/// <c>fleet_session_read</c> from the harness process: the session to read, and for an older page the <c>before</c> the
/// last page named (empty for the latest messages). <c>Machine</c> names another machine the session is on (agent hand-off).
/// </summary>
public sealed record SessionReadBridgeRequest(string? HarnessSessionId, string? SessionId = null, string? Before = null, int? Limit = null, string? Machine = null);

/// <summary><c>fleet_session_start</c> from the harness process: a session on another machine, and its task.</summary>
public sealed record SessionStartBridgeRequest(
    string? HarnessSessionId,
    string? Machine = null,
    string? Folder = null,
    string? Title = null,
    string? Task = null,
    string? Branch = null,
    string? Harness = null,
    bool NotifyWhenDone = false);

/// <summary>
/// What the tool returns to the harness as-is: a tool-card title, the text the model reads, metadata, and any
/// file that goes with it (a screenshot), base64 for the harness to attach however it carries images.
/// </summary>
public sealed record CanvasToolResponse(
    string Title,
    string Output,
    CanvasToolMetadata Metadata,
    // Only screenshots carry one: every other tool's answer stays the three fields it has always been.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<CanvasToolAttachmentResponse>? Attachments = null);

public sealed record CanvasToolAttachmentResponse(string Mime, string FileName, string Base64);

public sealed record CanvasToolMetadata(
    string? CanvasId,
    int? Version,
    // A screenshot Fleet kept for the conversation. The harness stores metadata with the call and never shows it
    // to the model, so the tool row finds the picture again after a reload at no cost in tokens.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CanvasToolScreenshotMetadata? Screenshot = null,
    // A page shown in the conversation, which the conversation loads under the call, as it does a screenshot.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CanvasToolPageMetadata? Page = null,
    // A page's wait for the user's pick: waiting, for the plugin to ask again, then how it ended, for the tool row.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CanvasToolChoiceMetadata? Choice = null);

/// <summary>Where a page's wait for the user's pick is: <c>Waiting</c>, or answered with a pick, or not with a reason.</summary>
public sealed record CanvasToolChoiceMetadata(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Waiting,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Answered = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Value = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Summary = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason = null);

/// <summary>The pick the user sends from the bar under a waiting page.</summary>
public sealed record PageChoiceSendRequest(string? Value, string? Summary);

/// <summary>Where the conversation fetches a screenshot: <c>GET /api/sessions/{SessionId}/screenshots/{Id}</c>.</summary>
public sealed record CanvasToolScreenshotMetadata(string SessionId, string Id, int Width, int Height);

/// <summary>Where the conversation loads a page shown in it: <c>/pages/{Id}/{Entry}</c>.</summary>
public sealed record CanvasToolPageMetadata(string Id, string Entry);

/// <summary>Ask for the preview proxy in front of a page on this machine.</summary>
public sealed record BrowserProxyRequest(string? Url);

/// <summary>
/// The preview in front of <c>Target</c>. The browser loads it at <c>Origin</c>: <c>http://{Slug}.localhost:{Port}</c>
/// on Fleet's machine, or the host the browser used to reach Fleet with the preview's port.
/// </summary>
public sealed record BrowserProxyResponse(string Slug, int Port, string Target, string Origin);

/// <summary>A command Fleet runs for a session, with its recent output.</summary>
public sealed record AppRunResponse(
    string Id,
    string Command,
    string Status,
    int? ExitCode,
    string? Url,
    IReadOnlyList<int> Ports,
    IReadOnlyList<string> PrintedUrls,
    DateTimeOffset StartedAt,
    IReadOnlyList<string> Logs);

/// <summary>Output lines after the ones the client has, and the <c>after</c> to ask with next time.</summary>
public sealed record AppOutputResponse(IReadOnlyList<string> Lines, long Next);

/// <summary>
/// A session's apps, oldest first (without output), and the command that last served a page in its project,
/// which the browser canvas's + menu offers.
/// </summary>
public sealed record SessionAppsResponse(IReadOnlyList<AppRunResponse> Apps, string? PreviewCommand);

/// <summary>Run a command in the session's folder and show it in a browser canvas, titled by the command unless given a title.</summary>
public sealed record AppStartRequest(string? Command, string? Title);

/// <summary>The app that was started (or already ran) and the canvas that shows it.</summary>
public sealed record AppPreviewResponse(AppRunResponse App, string CanvasId);

/// <summary>Show a page on this machine in a browser canvas, titled by its host and port unless given a title.</summary>
public sealed record BrowserOpenRequest(string? Url, string? Title);

public sealed record BrowserOpenResponse(string CanvasId);

// ── Session Sources ──────────────────────────────────────────────────────────

public sealed record SessionSourceCatalogResponse(
    IReadOnlyList<SessionSourceItem> Sources);

public sealed record SessionSourceItem(
    SessionSourceKey Key,
    string DisplayName,
    string Kind,
    IReadOnlyList<SessionSourceInputField> InputFields,
    bool ProducesWorkspace,
    bool ProducesContext,
    bool RequiresConfirmation);

public sealed record SessionSourceKey(
    string ProviderId,
    string SourceType,
    string ActionId,
    int ContractVersion);

public sealed record SessionSourceInputField(
    string Name,
    string ValueType,
    bool Required,
    IReadOnlyList<string>? AllowedValues,
    string? Description);

// ── Skills ──────────────────────────────────────────────────────────────────

public sealed record SkillDetailResponse(string Name, string Path, string? Prompt);
public sealed record SkillCreatedResponse(string Name, string Path);
public sealed record SkillListItem(string Name, string Path, bool HasPrompt);

// ── Workspace Roots ──────────────────────────────────────────────────────────

public sealed record WorkspaceRootsResponse(IReadOnlyList<WorkspaceRootItem> Roots);

public sealed record WorkspaceRootItem(string? Id, string Path, string Source, bool Exists);

public sealed record WorkspaceRootAddedResponse(string Id, string Path);

/// <summary>The agent's own browser in a session: its open tabs, the one it focused, and its steps, oldest first.</summary>
public sealed record AgentBrowserResponse(
    IReadOnlyList<WeaveFleet.Application.Browser.AgentTab> Tabs,
    string? FocusedTabId,
    IReadOnlyList<WeaveFleet.Domain.Events.BrowserStep> Steps);

/// <summary>Settings → Permissions: whether agents can use a browser, which pages (<c>session</c>, <c>machine</c>, <c>any</c>), and page scripts.</summary>
public sealed record AgentBrowserSettingsResponse(bool Enabled, string Pages, bool Scripts);

/// <summary>A change to Settings → Permissions; a null field stays as it is.</summary>
public sealed record AgentBrowserSettingsRequest(bool? Enabled, string? Pages, bool? Scripts);

/// <summary>A changed file that holds the searched text, by the session's own path, and how many of its lines do.</summary>
public sealed record ChangeSearchFile(string File, int Count);

/// <summary>What GET /api/sessions/{id}/diffs/search found: the changed files holding the text (any case).</summary>
public sealed record SearchSessionChangesResponse(IReadOnlyList<ChangeSearchFile> Files);
