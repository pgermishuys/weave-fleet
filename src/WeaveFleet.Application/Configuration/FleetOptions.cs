namespace WeaveFleet.Application.Configuration;

/// <summary>
/// Configuration options for the Weave Fleet application.
/// Bound from the "Fleet" section in appsettings.json.
/// </summary>
public sealed class FleetOptions
{
    public const string SectionName = "Fleet";

    /// <summary>TCP port the Kestrel server listens on. Default: 6262.</summary>
    public int Port { get; set; } = 6262;

    /// <summary>Host/IP address Kestrel binds to. Default: 127.0.0.1.</summary>
    public string Host { get; set; } = "127.0.0.1";

    /// <summary>
    /// Answer only requests that arrive on a loopback, private, link-local or Tailscale address, and drop the rest, so a
    /// Fleet bound to <c>0.0.0.0</c> never answers on a public one. <c>fleet node up</c> turns it on for Tailscale, which
    /// listens on the local network too as a fallback (<c>--private-networks</c>). Default: false.
    /// </summary>
    public bool PrivateNetworksOnly { get; set; }

    /// <summary>
    /// Serve the web app (<c>wwwroot</c>) next to the API. <c>fleet node</c> (<c>--node</c>) turns it off: the API, the
    /// hub and terminal sockets stay, <c>/</c> answers a short note, and other pages are 404. Default: true.
    /// </summary>
    public bool ServeUi { get; set; } = true;

    /// <summary>Path to the SQLite database file. Default: <c>&lt;LocalAppData&gt;/WeaveFleet/fleet.db</c>.</summary>
    public string DatabasePath { get; set; } = Path.Combine(FleetPaths.DefaultAppDataDirectory, "fleet.db");

    /// <summary>Enable verbose debug logging and developer-friendly error responses.</summary>
    public bool Debug { get; set; }

    /// <summary>Computed listen URL from Host and Port.</summary>
    public string ListenUrl => $"http://{Host}:{Port}";

    /// <summary>Start of the port range used for harness processes. Default: 10000.</summary>
    public int HarnessPortRangeStart { get; set; } = 10000;

    /// <summary>End of the port range used for harness processes (inclusive). Default: 10999.</summary>
    public int HarnessPortRangeEnd { get; set; } = 10999;

    /// <summary>Seconds to wait for a harness process to signal readiness. Default: 30.</summary>
    public int HarnessStartupTimeoutSeconds { get; set; } = 30;

    /// <summary>Seconds to wait for a harness process to exit gracefully before force-killing. Default: 10.</summary>
    public int HarnessShutdownTimeoutSeconds { get; set; } = 10;

    /// <summary>Harness feature flags. Defaults preserve existing per-session runtime behavior.</summary>
    public HarnessOptions Harness { get; set; } = new();

    // ─── Messages ─────────────────────────────────────────────────────────────

    /// <summary>Default page size when fetching messages from a live instance. Default: 10.</summary>
    public int LiveMessagePageSize { get; set; } = 10;

    /// <summary>Default page size when fetching messages from the database (history). Default: 10.</summary>
    public int HistoryMessagePageSize { get; set; } = 10;

    // ─── Analytics ────────────────────────────────────────────────────────────

    /// <summary>Path to the analytics SQLite database file. Default: "" (computed alongside DatabasePath).</summary>
    public string AnalyticsDatabasePath { get; set; } = "";

    /// <summary>Enable analytics collection. Default: true.</summary>
    public bool AnalyticsEnabled { get; set; } = true;

    /// <summary>Batch flush interval for analytics writes in seconds. Default: 2.</summary>
    public int AnalyticsFlushIntervalSeconds { get; set; } = 2;

    /// <summary>Maximum batch size for analytics writes. Default: 50.</summary>
    public int AnalyticsMaxBatchSize { get; set; } = 50;

    /// <summary>Rollup computation interval in minutes. Default: 5.</summary>
    public int AnalyticsRollupIntervalMinutes { get; set; } = 5;

    /// <summary>
    /// Resolved analytics database path. When <see cref="AnalyticsDatabasePath"/> is empty,
    /// defaults to "fleet-analytics.db" in the same directory as <see cref="DatabasePath"/>.
    /// </summary>
    public string ResolvedAnalyticsDatabasePath
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(AnalyticsDatabasePath))
                return AnalyticsDatabasePath;

            var dir = Path.GetDirectoryName(Path.GetFullPath(DatabasePath));
            return Path.Combine(dir ?? ".", "fleet-analytics.db");
        }
    }

    // ─── Terminals ───────────────────────────────────────────────────────────

    /// <summary>Terminal drawer configuration.</summary>
    public TerminalOptions Terminal { get; set; } = new();

    /// <summary>
    /// Where terminal scrollback is saved. When <see cref="TerminalOptions.HistoryDirectory"/> is empty,
    /// defaults to "terminals" in the same directory as <see cref="DatabasePath"/>.
    /// </summary>
    public string ResolvedTerminalHistoryDirectory
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Terminal.HistoryDirectory))
                return Terminal.HistoryDirectory;

            var dir = Path.GetDirectoryName(Path.GetFullPath(DatabasePath));
            return Path.Combine(dir ?? ".", "terminals");
        }
    }

    /// <summary>
    /// Whether the terminal drawer is on. <see cref="TerminalOptions.Enabled"/> wins when set; otherwise it's
    /// on in local mode and off when Fleet is hosted (<see cref="AuthOptions.Enabled"/>), where a shell would
    /// run as the service user on a shared machine.
    /// </summary>
    public bool TerminalEnabled => Terminal.Enabled ?? !Auth.Enabled;

    // ─── Browser canvas ──────────────────────────────────────────────────────

    /// <summary>Apps Fleet runs for browser canvases.</summary>
    public BrowserOptions Browser { get; set; } = new();

    /// <summary>Where the screenshots agents take are kept, per session: "screenshots" next to <see cref="DatabasePath"/>.</summary>
    public string ResolvedScreenshotDirectory
        => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(DatabasePath)) ?? ".", "screenshots");

    /// <summary>Where the pages agents show (<c>fleet_page_show</c>) are copied, per session: "pages" next to <see cref="DatabasePath"/>.</summary>
    public string ResolvedPageDirectory
        => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(DatabasePath)) ?? ".", "pages");

    /// <summary>Where the views MCP tools returned are kept, per session: "mcp-views" next to <see cref="DatabasePath"/>.</summary>
    public string ResolvedMcpViewDirectory
        => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(DatabasePath)) ?? ".", "mcp-views");

    // ─── Claude Code ─────────────────────────────────────────────────────────

    /// <summary>Claude Code harness configuration.</summary>
    public ClaudeCodeOptions ClaudeCode { get; set; } = new();

    // ─── Update ───────────────────────────────────────────────────────────────

    /// <summary>Automatic update configuration.</summary>
    public UpdateOptions Update { get; set; } = new();

    // ─── Desktop ──────────────────────────────────────────────────────────────

    /// <summary>Settings for a Fleet the desktop app started.</summary>
    public DesktopOptions Desktop { get; set; } = new();

    // ─── Problem reports ──────────────────────────────────────────────────────

    /// <summary>Where Help → Report a problem sends reports.</summary>
    public ReportOptions Reports { get; set; } = new();

    // ─── Auth ──────────────────────────────────────────────────────────────────

    /// <summary>Authentication configuration (Clerk/OIDC).</summary>
    public AuthOptions Auth { get; set; } = new();

    // ─── Cloud ─────────────────────────────────────────────────────────────────

    /// <summary>Cloud-mode configuration.</summary>
    public CloudOptions Cloud { get; set; } = new();

    // ─── Data Protection ──────────────────────────────────────────────────────

    /// <summary>Data Protection key persistence configuration.</summary>
    public DataProtectionOptions DataProtection { get; set; } = new();

    /// <summary>Transactional outbox polling and cleanup configuration.</summary>
    public OutboxOptions Outbox { get; set; } = new();

    /// <summary>Web Push to phones (<c>Fleet:Push:*</c>).</summary>
    public PushOptions Push { get; set; } = new();
}

/// <summary>Web Push settings.</summary>
public sealed class PushOptions
{
    /// <summary>
    /// The VAPID subject: who push services contact about this sender. A <c>mailto:</c> or <c>https:</c> URL; Apple
    /// rejects <c>localhost</c> and invalid ones, so the default is Weave's site.
    /// </summary>
    public string Subject { get; set; } = "https://tryweave.io";
}

/// <summary>Harness feature flag configuration.</summary>
public sealed class HarnessOptions
{
    /// <summary>
    /// Enables pooled OpenCode process mode for new sessions when also enabled in user preferences.
    /// Default: true.
    /// </summary>
    public bool PooledOpenCodeHarness { get; set; } = true;

    /// <summary>
    /// Seconds to keep an idle pooled OpenCode process alive after the last lease is released.
    /// Default: 60.
    /// </summary>
    public int PooledOpenCodeIdleTtlSeconds { get; set; } = 60;

    /// <summary>
    /// Seconds an OpenCode 2 server for a profile stays up with no session using it and no turn running. The next
    /// session on the profile starts it again. The server for sessions without a profile doesn't stop. Default: 300.
    /// </summary>
    public int OpenCode2ProfileServerIdleSeconds { get; set; } = 300;

    /// <summary>
    /// Lets agents message other sessions with the <c>fleet_message</c> tool, and stops them prompting sessions
    /// through the API. Experimental: a user's <c>SessionMessages</c> preference wins over this. Default: false.
    /// </summary>
    public bool SessionMessages { get; set; }

    /// <summary>
    /// Lets Fleet run workflows: a short list of steps, one session per agent step, with the <c>fleet_step_done</c>
    /// tool in step sessions only. Experimental: a user's <c>Workflows</c> preference wins over this. Default: false.
    /// </summary>
    public bool Workflows { get; set; }

    /// <summary>
    /// Lets Fleet keep a queue of jobs and start each on a machine with a free seat. Experimental: a user's <c>Jobs</c>
    /// preference wins over this. Default: false.
    /// </summary>
    public bool Jobs { get; set; }

    /// <summary>
    /// Remembers which sessions were working when Fleet stopped, and shows each a restart cut off with an Interrupted card
    /// and Continue. On unless turned off (<c>Fleet__Harness__RestartContinue=false</c>). It sends nothing by itself. Default: true.
    /// </summary>
    public bool RestartContinue { get; set; } = true;

    /// <summary>
    /// Lets the agent write mods (small TypeScript modules that change how Fleet looks and behaves for the user) and
    /// runs the ones the user kept. Experimental: a user's <c>Mods</c> preference wins over this. Default: false.
    /// </summary>
    public bool Mods { get; set; }

    /// <summary>
    /// Where Fleet records the harness processes it starts on Linux and macOS, so one left running by a Fleet that
    /// died without stopping it is stopped when a Fleet starts again. Default: "" (<c>harness-processes</c> in the
    /// user's <see cref="FleetPaths.DefaultAppDataDirectory"/>, shared by every Fleet the user runs: each stops only
    /// what a Fleet that's gone left running).
    /// </summary>
    public string ProcessRecordsDirectory { get; set; } = "";

    /// <summary><see cref="ProcessRecordsDirectory"/>, or its default when it's empty.</summary>
    public string ResolvedProcessRecordsDirectory => string.IsNullOrWhiteSpace(ProcessRecordsDirectory)
        ? Path.Combine(FleetPaths.DefaultAppDataDirectory, "harness-processes")
        : ProcessRecordsDirectory;

    /// <summary>
    /// The Bun the mod host runs on. Must be an absolute path. When set, Fleet uses it and never downloads one; when
    /// it's relative or doesn't exist, mods can't start. Default: "" (the Bun Fleet installs under <c>~/.weave/runtimes/bun/{version}/</c>).
    /// </summary>
    public string BunPath { get; set; } = "";

    /// <summary>
    /// Where Fleet downloads Bun releases from: <c>{base}/bun-v{version}/{asset}</c>. For a mirror when GitHub is
    /// blocked, and for tests. Default: "" (GitHub).
    /// </summary>
    public string BunDownloadBase { get; set; } = "";
}

/// <summary>Transactional outbox polling and retention configuration.</summary>
public sealed class OutboxOptions
{
    /// <summary>
    /// Dispatcher polling interval in milliseconds while idle.
    /// Default: 1000.
    /// </summary>
    public int PollIntervalMilliseconds { get; set; } = 1000;

    /// <summary>
    /// Dispatcher sleep interval in milliseconds after an empty poll.
    /// Default: 250.
    /// </summary>
    public int EmptyPollSleepMilliseconds { get; set; } = 250;

    /// <summary>
    /// Maximum number of outbox rows claimed per dispatch pass.
    /// Default: 100.
    /// </summary>
    public int DispatchBatchSize { get; set; } = 100;

    /// <summary>
    /// Cleanup scan interval in minutes.
    /// Default: 15.
    /// </summary>
    public int CleanupIntervalMinutes { get; set; } = 15;

    /// <summary>
    /// Retention window in hours for already-dispatched rows.
    /// Default: 24.
    /// </summary>
    public int RetentionHours { get; set; } = 24;

    /// <summary>
    /// Maximum number of dispatched rows deleted per cleanup pass.
    /// Default: 500.
    /// </summary>
    public int CleanupBatchSize { get; set; } = 500;
}

/// <summary>Authentication / OIDC configuration.</summary>
public sealed class AuthOptions
{
    /// <summary>Enable cookie + OIDC authentication. Default: false (local mode).</summary>
    public bool Enabled { get; set; }

    /// <summary>Enable local token authentication when <see cref="Enabled"/> is false. Default: true.</summary>
    public bool TokenAuthEnabled { get; set; } = true;

    /// <summary>Local authentication token populated at runtime from environment or generation.</summary>
    public string? Token { get; set; }

    /// <summary>
    /// Ask for the access token on every request in local mode, even from this machine over loopback. Turn it on
    /// when a reverse proxy such as <c>tailscale serve</c> forwards other devices to a loopback-bound Fleet.
    /// Default: false (a loopback-bound Fleet signs in its own machine automatically).
    /// </summary>
    public bool RequireToken { get; set; }

    /// <summary>OIDC authority URL (e.g. Clerk issuer). Required when <see cref="Enabled"/> is true.</summary>
    public string Authority { get; set; } = string.Empty;

    /// <summary>OIDC client ID. Required when <see cref="Enabled"/> is true.</summary>
    public string ClientId { get; set; } = string.Empty;

    /// <summary>OIDC client secret. Should be provided via environment variable.</summary>
    public string ClientSecret { get; set; } = string.Empty;

    /// <summary>Callback path for the OIDC redirect. Default: /auth/callback.</summary>
    public string CallbackPath { get; set; } = "/auth/callback";

    /// <summary>Callback path after sign-out. Default: /auth/signed-out.</summary>
    public string SignedOutCallbackPath { get; set; } = "/auth/signed-out";

    /// <summary>Origins allowed for CORS when auth is enabled.</summary>
    public string[] AllowedOrigins { get; set; } = [];

    /// <summary>Cookie name for the auth session. Default: .WeaveFleet.Auth.</summary>
    public string CookieName { get; set; } = ".WeaveFleet.Auth";

    /// <summary>
    /// Auth cookie expiry in minutes, renewed while Fleet is in use. Default: 43200 (30 days), so a token sign-in
    /// lasts as long as the browser keeps visiting. Cloud mode sets its own.
    /// </summary>
    public int CookieExpirationMinutes { get; set; } = 43200;
}

/// <summary>Terminal drawer configuration.</summary>
public sealed class TerminalOptions
{
    /// <summary>Turns the terminal drawer on or off. Unset: on in local mode, off when auth is enabled.</summary>
    public bool? Enabled { get; set; }

    /// <summary>Where scrollback is saved. Empty: "terminals" next to the database.</summary>
    public string HistoryDirectory { get; set; } = string.Empty;

    /// <summary>Lines of scrollback kept per terminal. Default: 5,000.</summary>
    public int MaxHistoryLines { get; set; } = 5_000;

    /// <summary>Bytes of scrollback kept per terminal. Default: 2 MB.</summary>
    public int MaxHistoryBytes { get; set; } = 2 * 1024 * 1024;

    /// <summary>Terminals one session can have. Default: 8.</summary>
    public int MaxTerminalsPerSession { get; set; } = 8;

    /// <summary>Shells running at once across all sessions. Default: 32.</summary>
    public int MaxLiveTerminals { get; set; } = 32;
}

/// <summary>Apps Fleet runs for browser canvases (dev servers, usually).</summary>
public sealed class BrowserOptions
{
    /// <summary>Apps one session can run at once. Default: 3.</summary>
    public int MaxAppsPerSession { get; set; } = 3;

    /// <summary>Apps running at once across all sessions. Default: 10.</summary>
    public int MaxApps { get; set; } = 10;

    /// <summary>
    /// Ports previews listen on, e.g. <c>"41000-41099"</c>, for a firewall that only lets a known range through.
    /// Empty: any free port. Previews listen on the address Fleet listens on (<see cref="FleetOptions.Host"/>).
    /// </summary>
    public string PortRange { get; set; } = string.Empty;

    /// <summary>
    /// The Chrome, Edge or Chromium binary screenshots are taken with. Empty: Fleet looks for one in the usual
    /// places for this machine, and says so when it finds nothing.
    /// </summary>
    public string ChromePath { get; set; } = string.Empty;
}

/// <summary>Cloud-mode configuration.</summary>
public sealed class CloudOptions
{
    /// <summary>Enable cloud mode. Default: false.</summary>
    public bool Enabled { get; set; }

    /// <summary>Root directory under which all user workspace directories are created. Required when <see cref="Enabled"/> is true.</summary>
    public string WorkspaceRoot { get; set; } = string.Empty;
}

/// <summary>ASP.NET Core Data Protection key persistence configuration.</summary>
public sealed class DataProtectionOptions
{
    /// <summary>
    /// File system path where Data Protection XML keys are persisted.
    /// When empty, keys are stored in memory only (not suitable for production).
    /// Default: "" (in-memory only — override in cloud/production config).
    /// </summary>
    public string KeyPath { get; set; } = string.Empty;
}

/// <summary>Configuration for automatic update checking and download.</summary>
public sealed class UpdateOptions
{
    /// <summary>GitHub repository to check for releases. Default: pgermishuys/weave-fleet.</summary>
    public string GitHubRepo { get; set; } = "pgermishuys/weave-fleet";

    /// <summary>
    /// Where Fleet looks for releases instead of GitHub, for a live check or a test. <c>{ReleasesBaseUrl}/releases</c>
    /// answers like GitHub's list-releases call, and an archive is read from
    /// <c>{ReleasesBaseUrl}/download/v{version}/{asset}</c> (with its <c>.sha256</c> beside it). Set it with
    /// <c>Fleet__Update__ReleasesBaseUrl</c>. Empty uses GitHub. Default: empty.
    /// </summary>
    public string ReleasesBaseUrl { get; set; } = "";

    /// <summary>
    /// The channel this machine starts on: <c>stable</c> (tagged releases) or <c>dev</c> (a build of every change merged to
    /// main, from the rolling <c>dev</c> release). A choice saved on the machine (<c>PUT /api/update/channel</c>) overrides
    /// it. Set it with <c>Fleet__Update__Channel</c>. Default: stable.
    /// </summary>
    public string Channel { get; set; } = "stable";

    /// <summary>Check for updates automatically on startup. Default: true.</summary>
    public bool CheckOnStartup { get; set; } = true;

    /// <summary>Interval in hours between periodic update checks while running. Default: 4. Set to 0 to disable.</summary>
    public int CheckIntervalHours { get; set; } = 4;

    /// <summary>
    /// Where Fleet reads its Bun manifest (<c>bun.json</c>: the Bun it recommends and the oldest safe version). Empty
    /// uses <c>bun/bun.json</c> on the main branch of <see cref="GitHubRepo"/> at raw.githubusercontent.com. Default: empty.
    /// </summary>
    public string BunManifestUrl { get; set; } = "";
}

/// <summary>Settings for a Fleet the desktop app started.</summary>
public sealed class DesktopOptions
{
    /// <summary>
    /// Set by the desktop app when it starts Fleet. Fleet leaves updates to the app (staging one would write
    /// inside the app bundle) and exits when its standard input closes, so a crashed app never leaves a Fleet
    /// behind holding the database lock. Default: false.
    /// </summary>
    public bool Enabled { get; set; }
}

/// <summary>Where Help → Report a problem sends reports.</summary>
public sealed class ReportOptions
{
    /// <summary>
    /// The report inbox, which files reports as private issues for the Fleet maintainers. Empty turns sending off;
    /// Save as file still works. Default: https://issues.tryweave.io/.
    /// </summary>
    public string InboxUrl { get; set; } = "https://issues.tryweave.io/";
}

/// <summary>Configuration for the Claude Code harness.</summary>
public sealed class ClaudeCodeOptions
{
    /// <summary>Path to the claude binary. Default: "claude" (assumes on PATH).</summary>
    public string BinaryPath { get; set; } = "claude";

    /// <summary>Default model to use. Null = let Claude Code choose.</summary>
    public string? DefaultModel { get; set; }

    /// <summary>Permission mode for tool execution. Default: "bypassPermissions".</summary>
    public string PermissionMode { get; set; } = "bypassPermissions";

    /// <summary>Allowed tools. Empty = use Claude Code defaults.</summary>
    public string[] AllowedTools { get; set; } = [];

    /// <summary>Maximum agentic turns per prompt. Null = no limit.</summary>
    public int? MaxTurns { get; set; }

    /// <summary>Maximum budget in USD per prompt. Null = no limit.</summary>
    public decimal? MaxBudgetUsd { get; set; }

    /// <summary>
    /// Seconds a turn may run before its process is killed. Null = no limit (the default), since an
    /// agent's turn can take much longer than a few minutes.
    /// </summary>
    public int? ProcessTimeoutSeconds { get; set; }

    /// <summary>
    /// Seconds a session's claude process is kept with no turn running and no background work before Fleet stops it.
    /// The process stays between turns so the work an agent leaves running in the background (shells, monitors,
    /// subagents) carries on; one with nothing running only holds memory, and the next prompt resumes the conversation
    /// in a new one in about a second. Default 10 minutes; 0 or less keeps it until the session stops.
    /// </summary>
    public int IdleShutdownSeconds { get; set; } = 600;
}
