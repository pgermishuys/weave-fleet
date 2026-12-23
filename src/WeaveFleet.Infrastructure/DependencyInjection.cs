using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using WeaveFleet.Application.Analytics;
using WeaveFleet.Application.Automations;
using WeaveFleet.Application.Boards;
using WeaveFleet.Application.Browser;
using WeaveFleet.Application.Canvases;
using WeaveFleet.Application.Configuration;
using WeaveFleet.Application.Credentials;
using WeaveFleet.Application.Data;
using WeaveFleet.Application.Events;
using WeaveFleet.Application.Git;
using WeaveFleet.Application.GitHub;
using WeaveFleet.Application.Harnesses;
using WeaveFleet.Application.Pages;
using WeaveFleet.Application.Plugins;
using WeaveFleet.Application.Recaps;
using WeaveFleet.Application.Sessions;
using WeaveFleet.Application.SessionSources;
using WeaveFleet.Application.Skills;
using WeaveFleet.Application.Terminals;
using WeaveFleet.Application.Tools;
using WeaveFleet.Application.Users;
using WeaveFleet.Application.Workspaces;
using WeaveFleet.Domain.Repositories;
using WeaveFleet.Infrastructure.Analytics;
using WeaveFleet.Infrastructure.Runtimes;
using WeaveFleet.Infrastructure.Automations;
using WeaveFleet.Infrastructure.Boards;
using WeaveFleet.Infrastructure.Browser;
using WeaveFleet.Infrastructure.Credentials;
using WeaveFleet.Infrastructure.Data;
using WeaveFleet.Infrastructure.Data.Repositories;
using WeaveFleet.Infrastructure.EventBus;
using WeaveFleet.Infrastructure.Events;
using WeaveFleet.Infrastructure.GitHub;
using WeaveFleet.Infrastructure.Harnesses;
using WeaveFleet.Infrastructure.Harnesses.ClaudeCode;
using WeaveFleet.Infrastructure.Harnesses.Copilot;
using WeaveFleet.Infrastructure.Harnesses.OpenCode;
using WeaveFleet.Infrastructure.Harnesses.OpenCode.Pooling;
using WeaveFleet.Infrastructure.Harnesses.OpenCode2;
using WeaveFleet.Infrastructure.Harnesses.Pi;
using WeaveFleet.Infrastructure.Pages;
using WeaveFleet.Infrastructure.Plugins;
using WeaveFleet.Infrastructure.Plugins.BuiltIn.GitHub;
using WeaveFleet.Infrastructure.Recaps;
using WeaveFleet.Infrastructure.Sessions;
using WeaveFleet.Infrastructure.SessionSources;
using WeaveFleet.Infrastructure.Skills;
using WeaveFleet.Infrastructure.Terminals;
using WeaveFleet.Infrastructure.Tools;
using WeaveFleet.Infrastructure.Updates;
using WeaveFleet.Infrastructure.Users;

namespace WeaveFleet.Infrastructure;

/// <summary>
/// Extension methods for registering infrastructure services with the DI container.
/// </summary>
public static class DependencyInjection
{
    public static IServiceCollection AddBuiltInPlugin<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TPlugin>(this IServiceCollection services)
        where TPlugin : class, IBackendPlugin
    {
        services.AddSingleton<TPlugin>();
        services.AddSingleton<IBackendPlugin>(serviceProvider => serviceProvider.GetRequiredService<TPlugin>());
        return services;
    }

    /// <summary>
    /// Adds the startup service that imports legacy local sessions when the host enables it.
    /// </summary>
    public static IServiceCollection AddLegacySessionImportStartupService(this IServiceCollection services)
    {
        services.AddHostedService<LegacySessionImportStartupService>();
        return services;
    }

    /// <summary>
    /// Adds the startup service that self-heals the launcher script if running in installed layout.
    /// Must run before OpenCode warmup so the launcher is patched before any child processes spawn.
    /// </summary>
    public static IServiceCollection AddLauncherPatchStartupService(this IServiceCollection services)
    {
        services.AddHostedService<LauncherPatchService>();
        return services;
    }

    /// <summary>
    /// Adds the best-effort startup warmup service for the pooled OpenCode harness.
    /// In auth-enabled mode the service no-ops immediately; in local mode it pre-warms
    /// one pooled process using the deterministic <c>"local-user"</c> owner identity.
    /// Must be registered after startup recovery so the database is in a consistent state.
    /// Post-login and post-preference warmup is covered by the runtime warmup API
    /// (<c>POST /api/harnesses/opencode/warmup</c>).
    /// </summary>
    public static IServiceCollection AddOpenCodeWarmupStartupService(this IServiceCollection services)
    {
        services.AddHostedService<OpenCodeWarmupHostedService>();
        return services;
    }

    /// <summary>
    /// Checks every harness once at startup, so the first harness list is served from
    /// <see cref="HarnessAvailabilityCache"/> instead of waiting for each harness to run.
    /// </summary>
    public static IServiceCollection AddHarnessAvailabilityStartupService(this IServiceCollection services)
    {
        services.AddHostedService<HarnessAvailabilityWarmupHostedService>();
        return services;
    }

    /// <summary>
    /// Fleet's Bun: the release it wants (the manifest on its update schedule, else the one built in) and the installer
    /// that downloads it. One <see cref="BunManifestReleases"/> serves both the interface and the schedule.
    /// </summary>
    internal static IServiceCollection AddBunRuntime(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<BunManifestReleases>();
        services.AddSingleton<WeaveFleet.Application.Runtimes.IBunReleases>(sp => sp.GetRequiredService<BunManifestReleases>());
        services.AddHostedService(sp => sp.GetRequiredService<BunManifestReleases>());
        services.AddSingleton<WeaveFleet.Application.Runtimes.IBunRuntime, BunRuntimeInstaller>();
        return services;
    }

    /// <summary>
    /// Adds the bundled skills deployment service that ensures bundled skills are registered
    /// in the manifest and synced to harness paths on startup.
    /// In auth-enabled mode the service no-ops immediately; in local mode it deploys bundled
    /// skills to the deterministic <c>"local-user"</c> owner identity.
    /// Must be registered after skill infrastructure is available.
    /// </summary>
    public static IServiceCollection AddBundledSkillsStartupService(this IServiceCollection services)
    {
        services.AddHostedService<BundledSkillsHostedService>();
        return services;
    }

    /// <summary>Starts the mod host service with Fleet: it follows <c>mods.changed</c> and shuts every host down when Fleet stops.</summary>
    public static IServiceCollection AddModHostStartupService(this IServiceCollection services)
    {
        services.AddHostedService(sp => sp.GetRequiredService<WeaveFleet.Application.Mods.Host.ModHostService>());
        return services;
    }

    /// <summary>
    /// Adds the startup service that moves skills and tools installed by older Fleet versions to
    /// where OpenCode reads them. Local mode only. Register before the bundled skills service.
    /// </summary>
    public static IServiceCollection AddLegacyInstallMigrationStartupService(this IServiceCollection services)
    {
        services.AddHostedService<LegacyInstallMigrationHostedService>();
        return services;
    }

    /// <summary>
    /// Adds all infrastructure services (database, repositories, external clients) to the service collection.
    /// </summary>
    public static IServiceCollection AddFleetInfrastructure(
        this IServiceCollection services,
        FleetOptions options)
    {
        // Register FleetOptions so singleton services (e.g. OpenCodeHarness) can inject it.
        services.AddSingleton(options);

        // Database connection factory (singleton — thread-safe, creates new connections per call)
        services.AddSingleton<IDbConnectionFactory>(_ => new SqliteConnectionFactory(options));

        // Migration runner (singleton)
        services.AddSingleton<MigrationRunner>();

        // Repositories (scoped — one per request)
        services.AddScoped<IProjectRepository, ProjectRepository>();
        services.AddScoped<IWorkspaceRepository, WorkspaceRepository>();
        services.AddScoped<ISessionSourceUsageRepository, SessionSourceUsageRepository>();
        services.AddScoped<IInstanceRepository, InstanceRepository>();
        services.AddScoped<ISessionRepository, SessionRepository>();
        services.AddScoped<IHarnessProfileRepository, HarnessProfileRepository>();
        services.AddScoped<IWeaveConfigRepository, WeaveConfigRepository>();
        services.AddScoped<ISessionCallbackRepository, SessionCallbackRepository>();
        services.AddScoped<IDelegationRepository, DelegationRepository>();
        services.AddScoped<IWorkspaceRootRepository, WorkspaceRootRepository>();
        services.AddScoped<IMessageRepository, MessageRepository>();
        services.AddScoped<IOutboxRepository, OutboxRepository>();
        services.AddScoped<ISessionSnapshotBuilder, SessionSnapshotBuilder>();
        services.AddScoped<ISessionMessageProxy, SessionMessageProxy>();
        services.AddScoped<IUserRepository, UserRepository>();
        services.AddScoped<IBoardRepository, BoardRepository>();
        services.AddScoped<ISmartLinkRepository, SmartLinkRepository>();
        services.AddScoped<ISessionProgressRepository, SessionProgressRepository>();
        services.AddScoped<ISessionContextRepository, SessionContextRepository>();
        services.AddScoped<ICanvasRepository, CanvasRepository>();
        services.AddScoped<IAppRunRepository, AppRunRepository>();
        services.AddScoped<IAutomationRepository, AutomationRepository>();
        services.AddSingleton<IEventAutomationIndex, EventAutomationIndex>();
        services.AddScoped<IAutomationEventLedgerRepository, AutomationEventLedgerRepository>();
        services.AddScoped<IAutomationRunRepository, AutomationRunRepository>();

        // Credential storage — user-scoped repositories and application services
        services.AddScoped<IUserPreferenceRepository, DapperUserPreferenceRepository>();
        services.AddScoped<IUserCredentialRepository, UserCredentialRepository>();
        services.AddScoped<ICredentialStore, CredentialStore>();
        services.AddScoped<ICredentialProtector, DataProtectionCredentialProtector>();

        // Application services (scoped)
        services.AddScoped<ProjectService>();
        services.AddScoped<SessionService>();
        services.AddScoped<WeaveFleet.Application.Sessions.Tree.SessionTreeService>();
        services.AddScoped<WeaveFleet.Application.Progress.SessionProgressReader>();
        services.AddScoped<WeaveFleet.Application.Workspaces.Worktrees.WorktreeNamingService>();
        services.AddScoped<WorkspaceService>();
        services.AddScoped<WorktreeCleanup>();
        services.AddScoped<WorkspaceRootService>();
        services.AddScoped<InstanceService>();
        services.AddScoped<SessionSourceResolutionService>();
        services.AddScoped<GitDiffService>();
        services.AddScoped<WeaveFleet.Application.Sessions.Files.SessionFiles>();
        services.AddScoped<WeaveFleet.Application.Sessions.Files.SessionAttachments>();
        services.AddScoped<WeaveFleet.Application.Sessions.Activation.SessionActivation>();
        services.AddSingleton<WeaveFleet.Application.Sessions.Prompting.PromptReceipts>();
        services.AddScoped<WeaveFleet.Application.Sessions.Prompting.SessionPrompting>();
        services.AddScoped<WeaveFleet.Application.Sessions.Asks.SessionAsks>();
        services.AddScoped<WeaveFleet.Application.Sessions.Catalog.SessionCatalog>();
        services.AddScoped<WeaveFleet.Application.Sessions.History.SessionHistory>();
        services.AddScoped<WeaveFleet.Application.Sessions.Compaction.SessionCompaction>();
        services.AddScoped<WeaveFleet.Application.Sessions.Shell.SessionShellCommands>();
        services.AddScoped<WeaveFleet.Application.Sessions.Work.SessionWork>();
        services.AddScoped<WeaveFleet.Application.Sessions.Creation.SessionCreation>();
        services.AddScoped<WeaveFleet.Application.Sessions.Retention.SessionRetention>();
        services.AddScoped<WeaveFleet.Application.Sessions.Forking.SessionForking>();
        services.AddScoped<WeaveFleet.Application.Sessions.Side.SessionSideConversations>();
        services.AddScoped<SessionOrchestrator>();
        services.AddScoped<HarnessProfileService>();
        services.AddScoped<WeaveFleet.Application.Weave.WeaveConfigService>();
        services.AddSingleton<WeaveFleet.Application.Weave.WeaveDetectionCache>();
        services.AddSingleton<WeaveFleet.Application.Weave.IWeavePackageVersions, WeaveFleet.Infrastructure.Weave.NpmWeavePackageVersions>();
        services.AddSingleton<IBuiltInSkillCatalog, BuiltInSkillCatalog>();
        services.AddScoped<BuiltInSkillService>();
        services.AddSingleton<ISkillVersionStore>(sp => new WeaveFleet.Infrastructure.Skills.FileSkillVersionStore(sp.GetRequiredService<FleetOptions>()));
        services.AddSingleton<WeaveFleet.Application.Mods.IModVersionStore>(sp => new WeaveFleet.Infrastructure.Mods.FileModVersionStore(sp.GetRequiredService<FleetOptions>()));
        // The static check is the mod host's, so Keep and /check show its report (and refuse while no host can run).
        services.AddScoped<WeaveFleet.Application.Mods.IModChecker, WeaveFleet.Application.Mods.Host.HostModChecker>();
        // The mod host: one Bun process per user, started when one of their mods should run (docs/mods/api.md, "The protocol").
        services.AddSingleton(new WeaveFleet.Application.Mods.Host.ModHostOptions());
        services.AddSingleton<WeaveFleet.Application.Mods.ModCanvasKinds>();
        services.AddSingleton<WeaveFleet.Application.Mods.Host.ModHostService>();
        services.AddSingleton<WeaveFleet.Application.Mods.Host.IModHost>(sp => sp.GetRequiredService<WeaveFleet.Application.Mods.Host.ModHostService>());
        services.AddSingleton<WeaveFleet.Application.Mods.Host.IModHostConnectionFactory, WeaveFleet.Infrastructure.Mods.Host.ModHostConnectionFactory>();
        services.AddSingleton<WeaveFleet.Application.Mods.Host.IModUserGate, WeaveFleet.Application.Mods.Host.ScopedModUserGate>();
        services.AddSingleton<WeaveFleet.Application.Mods.Host.IModHostBun, WeaveFleet.Application.Mods.Host.BunModHostBun>();
        services.AddSingleton<WeaveFleet.Application.Mods.Host.IModStrikeRecorder, WeaveFleet.Application.Mods.Host.ScopedModStrikeRecorder>();
        // Redraws reach the browser as mod.ui; the rest of $.ui succeeds and goes nowhere until panes and toasts land.
        services.TryAddSingleton<WeaveFleet.Application.Mods.Host.IModHostUi, WeaveFleet.Application.Mods.Host.BroadcastingModHostUi>();
        services.AddSingleton<WeaveFleet.Application.Mods.Host.IModHostFiles>(new WeaveFleet.Infrastructure.Mods.Host.ModHostFiles(AppContext.BaseDirectory));
        services.AddScoped<SkillImprover>();
        services.AddScoped<ISessionActivator>(sp => sp.GetRequiredService<WeaveFleet.Application.Sessions.Activation.SessionActivation>());
        services.AddScoped<SessionCallbackService>();
        services.AddScoped<DelegationService>();
        services.AddScoped<SmartLinkService>();
        services.AddScoped<ICanvasService, CanvasService>();
        services.AddSingleton(CanvasKindRegistry.Default);
        services.AddScoped<WeaveFleet.Application.Canvases.CanvasKindsFeature>();
        services.AddScoped<CanvasBridge>();
        services.AddScoped<CanvasActionService>();
        services.AddScoped<CanvasActionGate>();
        services.AddScoped<SessionMessagesFeature>();
        services.AddSingleton<WeaveFleet.Application.Memory.IMemoryStore, WeaveFleet.Infrastructure.Memory.FileMemoryStore>();
        services.AddScoped<WeaveFleet.Application.Memory.AgentMemoryFeature>();
        services.AddScoped<WeaveFleet.Application.Memory.AgentMemorySearchFeature>();
        services.AddSingleton<WeaveFleet.Application.Memory.AgentMemorySessions>();
        services.AddScoped<WeaveFleet.Application.Memory.AgentMemoryService>();
        services.AddScoped<WeaveFleet.Application.Memory.AgentMemoryBridge>();
        services.AddScoped<WeaveFleet.Application.Memory.Dreaming.ReadOnlyRunGuard>();
        services.AddSingleton<WeaveFleet.Application.Memory.Dreaming.IDreamStore, WeaveFleet.Infrastructure.Memory.FileDreamStore>();
        services.AddSingleton<WeaveFleet.Application.Memory.Dreaming.DreamSessions>();
        services.AddSingleton<WeaveFleet.Application.Memory.Dreaming.DreamFinisher>();
        services.AddScoped<WeaveFleet.Application.Memory.Dreaming.DreamingFeature>();
        services.AddScoped<WeaveFleet.Application.Memory.Dreaming.DreamService>();
        services.AddScoped<WeaveFleet.Application.Memory.Dreaming.IDreamStarter>(sp => sp.GetRequiredService<WeaveFleet.Application.Memory.Dreaming.DreamService>());
        services.AddScoped<WeaveFleet.Application.Memory.Dreaming.IDreamStopper>(sp => sp.GetRequiredService<WeaveFleet.Application.Memory.Dreaming.DreamService>());
        services.AddScoped<WeaveFleet.Application.Memory.Dreaming.DreamingAutomation>();
        services.AddScoped<IBuiltinAutomations>(sp => sp.GetRequiredService<WeaveFleet.Application.Memory.Dreaming.DreamingAutomation>());
        services.AddScoped<WeaveFleet.Application.Memory.Dreaming.NightlyDreaming>();
        // Help → Report a problem. The log location comes from AddFleetDiagnosticLogging; without it, no log is attached.
        services.TryAddSingleton(FleetLogLocation.Disabled);
        services.AddScoped<WeaveFleet.Application.Reports.ProblemReportService>();
        services.AddHttpClient(WeaveFleet.Application.Reports.ProblemReportService.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
            client.DefaultRequestHeaders.UserAgent.ParseAdd("fleet-reports/1.0");
        });
        services.AddScoped<SessionMessageDelivery>();
        services.AddScoped<WeaveFleet.Application.Machines.AgentHandoffFeature>();
        services.AddSingleton<WeaveFleet.Application.Machines.RecentSessionStarts>();
        services.AddSingleton<WeaveFleet.Application.Machines.MachineHandoffAsks>();
        services.AddScoped<WeaveFleet.Application.Machines.MachineHandoffBridge>();
        services.AddScoped<SessionMessageBridge>();
        // @ sessions in the composer: the block a message's references become, and fleet_session_read.
        services.AddScoped<SessionReferenceExpander>();
        services.AddScoped<SessionReadBridge>();
        services.AddScoped<ISessionUpdateSender, SessionUpdateSender>();
        // Singleton: holds which messages a session asked to hear back about, until the turn handling them ends.
        services.AddSingleton<SessionUpdates>();
        services.AddSingleton<SessionTurnOutcomes>();
        // Singleton: holds the text of the replies streaming now, until their turn ends; snapshots read it.
        services.AddSingleton<StreamingReplies>();
        services.AddScoped<IQueuedPromptRepository, QueuedPromptRepository>();
        services.AddScoped<IScheduledRetryRepository, ScheduledRetryRepository>();
        services.AddScoped<ISessionInterruptionRepository, SessionInterruptionRepository>();
        services.AddScoped<ITurnFileStatsRepository, TurnFileStatsRepository>();
        services.AddScoped<WeaveFleet.Application.Prompts.IRepeatPromptIndex, RepeatPromptIndex>();
        services.AddScoped<WeaveFleet.Application.Prompts.RepeatPromptDetector>();
        services.AddScoped<ITurnFileStatsSource, GitTurnFileStatsSource>();
        services.AddScoped<SessionInterruptions>();
        // Singleton: the sessions Fleet continues by itself after a restart, and the pace it does it at.
        services.AddSingleton<RestartContinuer>();
        services.AddHostedService<RestartContinueStartup>();
        // Singleton: harness sessions read the rules outside any request, and the API shares their in-memory copy.
        services.AddSingleton<ISessionPermissionRuleRepository, SessionPermissionRuleRepository>();
        services.AddSingleton<SessionPermissionRules>();
        services.AddSingleton<TurnFlagger>();
        // Singleton: devices belong to the machine, not a user, and the auth handler reads them on every request.
        services.AddSingleton<IDeviceRepository, DeviceRepository>();
        services.AddSingleton<WeaveFleet.Application.Devices.DeviceTokenService>();
        services.AddSingleton<WeaveFleet.Application.Devices.PairingCodeStore>();
        // Web Push: subscriptions, the machine's VAPID keys, and one sender per channel (webpush now).
        services.AddSingleton<IPushSubscriptionRepository, PushSubscriptionRepository>();
        services.AddSingleton(sp => new WeaveFleet.Application.Configuration.VapidKeyStore(sp.GetRequiredService<FleetOptions>().DatabasePath));
        services.AddHttpClient(WeaveFleet.Infrastructure.Push.WebPushSender.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(15))
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler { AllowAutoRedirect = false });
        services.AddSingleton<WeaveFleet.Application.Push.IPushSender, WeaveFleet.Infrastructure.Push.WebPushSender>();
        // Other machines, kept server-side: the phone's home machine watches them and gets the phone a token on each.
        services.AddSingleton<IRemoteMachineRepository, RemoteMachineRepository>();
        services.AddSingleton<WeaveFleet.Application.Machines.RemoteMachineService>();
        services.AddHttpClient(WeaveFleet.Application.Machines.RemoteMachineService.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(5))
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler { AllowAutoRedirect = false });
        // Which of a machine's addresses to use; the watcher moves between them. Its probes log requests at Debug: a dead
        // address is asked every minute.
        services.AddSingleton<WeaveFleet.Application.Machines.MachineRoutes>();
        services.TryAddSingleton<WeaveFleet.Infrastructure.Machines.MachineProbeRequestLogger>();
        services.AddHttpClient(WeaveFleet.Application.Machines.MachineRoutes.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(5))
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler { AllowAutoRedirect = false })
            .RemoveAllLoggers()
            .AddLogger<WeaveFleet.Infrastructure.Machines.MachineProbeRequestLogger>();
        services.AddSingleton<WeaveFleet.Application.Machines.DeviceGrantService>();
        // Your Fleet: every machine keeps the list, and machines are introduced to each other.
        services.AddSingleton<WeaveFleet.Application.Machines.FleetRemovals>();
        services.AddSingleton<WeaveFleet.Application.Machines.FleetRoster>();
        // A machine joining with a one-time code from its terminal (install.sh --join). The inviting machine contacts the
        // joining one while the joiner waits, so the wait is longer than for other machine calls.
        services.AddSingleton<WeaveFleet.Application.Machines.JoinCodeStore>();
        services.AddSingleton<WeaveFleet.Application.Machines.FleetJoin>();
        services.AddHttpClient(WeaveFleet.Application.Machines.FleetJoin.JoinHttpClientName, client => client.Timeout = TimeSpan.FromSeconds(60))
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(8) });
        services.AddSingleton<WeaveFleet.Application.Machines.FleetScreens>();
        services.AddSingleton<WeaveFleet.Infrastructure.Machines.FleetRosterSync>();
        services.AddHostedService(sp => sp.GetRequiredService<WeaveFleet.Infrastructure.Machines.FleetRosterSync>());
        // Scoped: it counts the caller's own sessions.
        services.AddScoped<WeaveFleet.Application.Machines.MachineCapabilitiesReader>();
        // Automations that run on another machine start their sessions and workflow runs there.
        services.AddSingleton<WeaveFleet.Application.Machines.RemoteAutomationRuns>();
        services.AddHttpClient(WeaveFleet.Application.Machines.RemoteAutomationRuns.HttpClientName, client => client.Timeout = TimeSpan.FromMinutes(2))
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(5) });
        // Machines added Over SSH: the user's own ssh, one tunnel each. Registered before the watcher, which connects through them.
        // FLEET_SSH_EXECUTABLE / FLEET_SSH_NODE_PORT: another ssh, or a node that listens on another port than 6262.
        services.AddSingleton(_ => new WeaveFleet.Infrastructure.Machines.SshOptions
        {
            Executable = Environment.GetEnvironmentVariable("FLEET_SSH_EXECUTABLE") is { Length: > 0 } ssh ? ssh : "ssh",
            RemotePort = int.TryParse(Environment.GetEnvironmentVariable("FLEET_SSH_NODE_PORT"), out var nodePort) && nodePort is > 0 and < 65536
                ? nodePort
                : WeaveFleet.Application.Machines.SshMachineService.NodePort,
        });
        services.AddSingleton<WeaveFleet.Application.Machines.ISshRunner, WeaveFleet.Infrastructure.Machines.SshProcessRunner>();
        services.AddSingleton<WeaveFleet.Infrastructure.Machines.SshTunnels>(sp => new WeaveFleet.Infrastructure.Machines.SshTunnels(
            sp.GetRequiredService<WeaveFleet.Infrastructure.Machines.SshOptions>(),
            sp.GetRequiredService<WeaveFleet.Application.Machines.RemoteMachineService>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<WeaveFleet.Infrastructure.Machines.SshTunnels>>()));
        services.AddSingleton<WeaveFleet.Application.Machines.ISshTunnels>(sp => sp.GetRequiredService<WeaveFleet.Infrastructure.Machines.SshTunnels>());
        services.AddHostedService(sp => sp.GetRequiredService<WeaveFleet.Infrastructure.Machines.SshTunnels>());
        services.AddSingleton<WeaveFleet.Application.Machines.SshMachineService>();
        services.AddSingleton<WeaveFleet.Application.Machines.SshSetupJobs>();
        // FLEET_TAILSCALE_EXECUTABLE: another tailscale than the one on the PATH.
        services.AddSingleton<WeaveFleet.Application.Machines.ITailscale>(_ => new WeaveFleet.Infrastructure.Machines.TailscaleProcess(
            Environment.GetEnvironmentVariable("FLEET_TAILSCALE_EXECUTABLE") is { Length: > 0 } tailscale ? tailscale : "tailscale"));
        services.AddSingleton<WeaveFleet.Application.Machines.TailnetName>(sp => new WeaveFleet.Application.Machines.TailnetName(
            sp.GetRequiredService<WeaveFleet.Application.Machines.ITailscale>()));
        services.AddSingleton<WeaveFleet.Application.Machines.MachineCandidates>(sp => new WeaveFleet.Application.Machines.MachineCandidates(
            sp.GetRequiredService<WeaveFleet.Application.Machines.ITailscale>()));
        // Found (Add a machine): a machine waiting to be added announces itself on the home network and over Tailscale; this one looks.
        services.AddSingleton(_ => WeaveFleet.Infrastructure.Machines.LanAnnouncementOptions.FromEnvironment());
        services.AddSingleton<WeaveFleet.Application.Machines.WaitingMachine>();
        services.AddSingleton<WeaveFleet.Application.Machines.ILanListener, WeaveFleet.Infrastructure.Machines.UdpLanListener>();
        services.AddSingleton<WeaveFleet.Application.Machines.FoundMachines>();
        services.AddHostedService<WeaveFleet.Infrastructure.Machines.LanAnnouncer>();
        services.AddSingleton<WeaveFleet.Infrastructure.Machines.RemoteMachineWatcher>();
        // Sessions there that a session here waits to hear from are followed over the watcher's connections.
        services.AddSingleton<WeaveFleet.Application.Machines.RemoteSessionTurns>();
        services.AddSingleton<WeaveFleet.Application.Machines.IRemoteSessionEvents>(sp => sp.GetRequiredService<WeaveFleet.Infrastructure.Machines.RemoteMachineWatcher>());
        services.AddHostedService(sp => sp.GetRequiredService<WeaveFleet.Infrastructure.Machines.RemoteMachineWatcher>());
        // Agents that hand work to another machine start, message and read sessions there through this Fleet.
        services.AddSingleton<WeaveFleet.Application.Machines.RemoteSessions>();
        services.AddHttpClient(WeaveFleet.Application.Machines.RemoteSessions.HttpClientName, client => client.Timeout = TimeSpan.FromMinutes(2))
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler { AllowAutoRedirect = false, ConnectTimeout = TimeSpan.FromSeconds(5) });
        services.AddSingleton<PromptQueueGate>();
        services.AddScoped<PromptQueueService>();
        // Singleton: the relay hands it every event; it sends a session's next queued message when its turn ends.
        services.AddSingleton<PromptQueueDispatcher>();
        // Singleton: the relay hands it every event; it fires completion callbacks (onComplete) when their source is done.
        services.AddSingleton<SessionCallbackDispatcher>();
        services.AddHostedService<SessionCallbackPoller>();
        // Singleton: the relay hands it every event; it keeps each failed turn's failure so a reload still shows it.
        services.AddSingleton<TurnFailureRecorder>();
        services.AddSingleton<TurnFileStatsRecorder>();
        services.AddScoped<TurnRetryService>();
        // Singleton: the relay hands it every event; it tries a turn a model provider's limit stopped again when it resets.
        services.AddSingleton<TurnRetryScheduler>();
        services.AddHostedService(sp => sp.GetRequiredService<TurnRetryScheduler>());
        // The asks waiting on the user, kept by the relay and read when a session opens.
        services.AddSingleton<PendingPermissionStore>();
        services.AddSingleton<RunningWorkRecorder>();
        services.AddScoped<SessionContextService>();
        services.AddSingleton<WeaveFleet.Application.Sessions.SessionContextBreakdownCache>();
        services.AddScoped<WeaveFleet.Application.Sessions.SessionContextBreakdownReader>();
        services.AddScoped<SessionBranchService>();
        // Singleton: the relay hands it every context report and every event; it keeps how full each session's context is.
        services.AddSingleton<SessionContextRecorder>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<HarnessUsageLimits>();
        // Usage limits: readers of the sign-ins already here, the service that gates them, a tick for busy sessions.
        services.AddHttpClient(WeaveFleet.Infrastructure.Usage.UsageSources.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(8));
        services.AddSingleton(_ => WeaveFleet.Infrastructure.Usage.UsageSources.FromEnvironment());
        services.AddSingleton<WeaveFleet.Application.Usage.IUsageProvider, WeaveFleet.Infrastructure.Usage.ClaudeUsageProvider>();
        services.AddSingleton<WeaveFleet.Application.Usage.IUsageProvider, WeaveFleet.Infrastructure.Usage.CodexUsageProvider>();
        services.AddSingleton<WeaveFleet.Application.Usage.IUsageProvider, WeaveFleet.Infrastructure.Usage.OpenRouterUsageProvider>();
        services.AddSingleton<WeaveFleet.Application.Usage.IUsageProvider>(sp => new WeaveFleet.Infrastructure.Usage.CopilotUsageProvider(
            sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<WeaveFleet.Infrastructure.Usage.UsageSources>(),
            async ct => (await sp.GetRequiredService<WeaveFleet.Application.Harnesses.HarnessAvailabilityCache>().GetAsync(false, ct)).Harnesses.Any(h => h.Type == "copilot" && h.Available),
            ct => sp.GetRequiredService<CopilotHarnessRuntime>().RequestUsageAsync(ct),
            async ct =>
            {
                // The GitHub token Fleet keeps for Pi (the same credential Pi's sessions are handed).
                using var user = WeaveFleet.Infrastructure.Users.BackgroundUserContext.BeginScope("local-user");
                using var scope = sp.GetRequiredService<IServiceScopeFactory>().CreateScope();
                var found = await scope.ServiceProvider.GetRequiredService<WeaveFleet.Domain.Repositories.IUserCredentialRepository>()
                    .ListByUserNamespaceAndKindAsync("github", "oauth-access-token").ConfigureAwait(false);
                if (found.Count == 0)
                    return null;
                try { return scope.ServiceProvider.GetRequiredService<WeaveFleet.Application.Credentials.ICredentialProtector>().Decrypt(found[0].EncryptedValue); }
                catch (System.Security.Cryptography.CryptographicException) { return null; }
            }));
        services.AddSingleton<WeaveFleet.Application.Usage.UsageLimitsService>();
        services.AddHostedService<WeaveFleet.Infrastructure.Usage.UsagePollingService>();
        services.AddSingleton<IPendingPermissions>(sp => sp.GetRequiredService<PendingPermissionStore>());
        services.AddScoped<WeaveFleet.Application.Workflows.WorkflowsFeature>();
        // Jobs: one queue that free seats on any machine pick up. The dispatcher idles unless a user has jobs and has them on.
        services.AddSingleton<IJobRepository, JobRepository>();
        services.AddScoped<WeaveFleet.Application.Jobs.JobsFeature>();
        services.AddSingleton<WeaveFleet.Application.Jobs.JobMachineCache>();
        services.AddScoped<WeaveFleet.Application.Jobs.IJobMachines, WeaveFleet.Application.Jobs.JobMachines>();
        services.AddScoped<WeaveFleet.Application.Jobs.IJobSessions, WeaveFleet.Application.Jobs.JobSessions>();
        services.AddScoped<WeaveFleet.Application.Jobs.JobService>();
        services.AddSingleton<WeaveFleet.Application.Jobs.JobDispatcher>();
        services.AddHostedService<WeaveFleet.Application.Jobs.JobDispatcherService>();
        // Safe mode ("Start without mods") lives in memory, shared by every request and by the mod host.
        services.AddSingleton<WeaveFleet.Application.Mods.ModsSafeMode>();
        services.AddScoped<WeaveFleet.Application.Mods.ModsFeature>();
        services.AddScoped<WeaveFleet.Application.TerminalSessions.TerminalSessionsFeature>();
        services.AddScoped<WeaveFleet.Application.TerminalSessions.ITerminalSessions, WeaveFleet.Application.TerminalSessions.TerminalSessionService>();
        services.AddSingleton<WeaveFleet.Application.TerminalSessions.ITerminalTranscripts, WeaveFleet.Infrastructure.Harnesses.ClaudeCode.ClaudeCodeTranscripts>();
        services.AddSingleton<WeaveFleet.Application.TerminalSessions.TerminalSessionPresence>(sp => new WeaveFleet.Application.TerminalSessions.TerminalSessionPresence(TimeProvider.System));
        services.AddHostedService<WeaveFleet.Infrastructure.Harnesses.ClaudeCode.TerminalSessionWatcher>();
        services.AddScoped<WeaveFleet.Application.Mods.ModService>();
        // The mod runtime (Bun): installs it in the background and tells clients how it's going.
        services.AddSingleton<WeaveFleet.Application.Mods.IModsRuntime, WeaveFleet.Application.Mods.ModsRuntime>();
        services.AddScoped<WeaveFleet.Application.Mods.ModRenderService>();
        services.AddSingleton<WeaveFleet.Application.Mods.ModPromptHook>();
        services.AddSingleton<WeaveFleet.Application.Mods.ModFollowUps>();
        services.AddSingleton<WeaveFleet.Application.Mods.ModTurnHook>();
        services.AddSingleton<WeaveFleet.Application.Mods.IModPermissionHook, WeaveFleet.Application.Mods.ModPermissionHook>();
        services.AddSingleton<WeaveFleet.Application.Mods.ModKeepRequests>();
        services.AddScoped<WeaveFleet.Application.Mods.ModBridge>();
        services.AddScoped<WeaveFleet.Application.Workflows.WorkflowModelRoles>();
        services.AddScoped<WeaveFleet.Application.Workflows.WorkflowService>();
        services.AddScoped<WeaveFleet.Application.Workflows.WorkflowDrafter>();
        services.AddScoped<WeaveFleet.Application.Workflows.WorkflowSkills>();
        services.AddScoped<WeaveFleet.Application.Workflows.IAutomationWorkflows, WeaveFleet.Application.Workflows.AutomationWorkflows>();
        services.AddScoped<WeaveFleet.Application.Workflows.WorkflowStepBridge>();
        services.AddScoped<WeaveFleet.Application.Workflows.IWorkflowStepSessions, WeaveFleet.Application.Workflows.WorkflowStepSessions>();
        services.AddScoped<WeaveFleet.Application.Workflows.IWorkflowRunEvents, WeaveFleet.Application.Workflows.WorkflowRunEvents>();
        services.AddSingleton<WeaveFleet.Application.Workflows.IWorkflowFiles, WeaveFleet.Application.Workflows.WorkflowFiles>();
        services.AddScoped<IWorkflowRunRepository, WorkflowRunRepository>();
        // Singleton: holds each run's lock and which step sessions it's watching for the end of their turn.
        services.AddSingleton<WeaveFleet.Application.Workflows.WorkflowRunner>();
        services.AddHostedService<WeaveFleet.Application.Workflows.WorkflowRunRecovery>();
        services.AddSingleton<IPtyFactory, PortaPtyFactory>();
        services.AddSingleton<ITerminalHistoryStore>(sp => new TerminalHistoryStore(sp.GetRequiredService<FleetOptions>().ResolvedTerminalHistoryDirectory));
        services.AddSingleton<TerminalManager>();
        services.AddSingleton<ISessionTerminalCleanup>(sp => sp.GetRequiredService<TerminalManager>());
        services.AddScoped<TerminalService>();
        services.AddHostedService<TerminalShutdownService>();
        services.AddSingleton<AppRunner>();
        services.AddSingleton<IAppRunner>(sp => sp.GetRequiredService<AppRunner>());
        services.AddSingleton<ISessionAppCleanup>(sp => sp.GetRequiredService<AppRunner>());
        services.AddScoped<AppRunService>();
        services.AddScoped<AppRunRecorder>();
        services.AddHostedService<AppRunRecorderService>();
        services.AddSingleton<ChromeHost>();
        services.AddSingleton<IScreenshotter>(sp => new HeadlessChromeScreenshotter(
            sp.GetRequiredService<ChromeHost>(),
            sp.GetRequiredService<ILogger<HeadlessChromeScreenshotter>>()));
        services.AddSingleton<IPageChecker>(sp => new HeadlessChromePageChecker(
            sp.GetRequiredService<ChromeHost>(),
            sp.GetRequiredService<ILogger<HeadlessChromePageChecker>>()));
        services.AddSingleton(sp => new SessionScreenshotStore(
            sp.GetRequiredService<FleetOptions>().ResolvedScreenshotDirectory,
            sp.GetRequiredService<ILogger<SessionScreenshotStore>>()));
        services.AddSingleton<ISessionScreenshotStore>(sp => sp.GetRequiredService<SessionScreenshotStore>());
        services.AddHostedService<SessionScreenshotCleanupService>();
        services.AddSingleton<IPageStore>(sp => new PageStore(
            sp.GetRequiredService<FleetOptions>().ResolvedPageDirectory,
            sp.GetRequiredService<ILogger<PageStore>>()));
        services.AddScoped<PageBridge>();
        services.AddSingleton<WeaveFleet.Application.McpViews.IMcpViewStore>(sp => new WeaveFleet.Infrastructure.McpViews.McpViewStore(
            sp.GetRequiredService<FleetOptions>().ResolvedMcpViewDirectory,
            sp.GetRequiredService<ILogger<WeaveFleet.Infrastructure.McpViews.McpViewStore>>()));
        services.AddScoped<WeaveFleet.Application.McpViews.McpViewsFeature>();
        services.AddScoped<WeaveFleet.Application.McpViews.McpViewGate>();
        services.AddScoped<WeaveFleet.Application.McpViews.McpViewService>();
        services.AddSingleton<FleetSessionEvents>();
        services.AddSingleton<PageChoices>();
        services.AddScoped<WeaveFleet.Application.Walkthroughs.WalkthroughBridge>();
        services.AddHostedService<SideConversationSweeper>();
        services.AddHostedService<ArchivedAttachmentsCleanupService>();
        services.AddScoped<BrowserPreviews>();
        services.AddScoped<BrowserBridge>();
        services.AddSingleton<IAgentBrowserSteps, AgentBrowserStepStore>();
        services.AddSingleton<AgentBrowserSettingsChanges>();
        services.AddSingleton<AgentBrowserCalls>();
        services.AddScoped<AgentBrowserAccess>();
        services.AddScoped<AgentBrowserCanvas>();
        services.AddScoped<AgentBrowserBridge>();
        // Fleet's own tools over MCP, for harnesses that take tools that way (Claude Code).
        services.AddScoped<WeaveFleet.Application.FleetTools.FleetToolSettings>();
        services.AddScoped<WeaveFleet.Application.FleetTools.FleetToolCalls>();
        services.AddSingleton<WeaveFleet.Application.FleetTools.FleetToolCallRecords>();
        services.AddSingleton<CdpAgentBrowser>(sp => new CdpAgentBrowser(
            sp.GetRequiredService<ChromeHost>(),
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<IBackgroundUserScope>(),
            sp.GetRequiredService<ILogger<CdpAgentBrowser>>(),
            sp.GetService<IAgentBrowserSteps>(),
            sp.GetService<ISessionScreenshotStore>(),
            sp.GetService<AgentBrowserCalls>()));
        services.AddSingleton<IAgentBrowser>(sp => sp.GetRequiredService<CdpAgentBrowser>());
        services.AddSingleton<IBackgroundUserScope, BackgroundUserScope>();
        services.AddScoped<AutomationService>();
        services.AddScoped<AutomationExecutionService>();
        services.AddScoped<IAutomationExecutor>(sp => sp.GetRequiredService<AutomationExecutionService>());
        services.AddScoped<AutomationRunService>();
        services.AddScoped<AutomationDraftService>();
        services.AddScoped<HarnessCatalogService>();
        services.AddScoped<HarnessSignInService>();
        services.AddSingleton<HarnessCatalogChanges>();
        services.AddScoped<EventTriggerMatcher>();
        services.AddScoped<SessionActivityWriteService>();
        services.AddScoped<ILegacySessionImporter, LegacySessionImporter>();
        services.AddScoped<UserService>();
        services.AddScoped<IBoardSyncService, BoardSyncService>();
        services.AddScoped<ISessionSourceProvider, LocalDirectorySessionSourceProvider>();
        services.AddSingleton<ISessionSourceProvider, RepositorySessionSourceProvider>();
        services.AddScoped<ISessionSourceProvider, GitHubSessionSourceProvider>();
        services.AddScoped<ISessionSourceProvider, AutomationSessionSourceProvider>();
        services.AddSingleton<ISessionSourceProvider, QuickChatSessionSourceProvider>();
        services.AddScoped<SystemUserContext>();


        // DirectoryService — scoped (depends on scoped WorkspaceRootService)
        services.AddScoped<DirectoryService>();
        services.AddScoped<NewFolderService>();

        // RepositoryService — singleton, owns the in-memory scan cache
        services.AddSingleton<RepositoryService>();

        // Integration store — singleton, file-backed
        services.AddSingleton<IIntegrationStore, FileIntegrationStore>();
        services.AddSingleton<IPluginStateStore, PluginStateStore>();
        services.AddSingleton<IPluginCatalog, BuiltInPluginCatalog>();

        // HttpClient factory for GitHub API calls
        services.AddHttpClient();
        services.AddHttpClient("GitHubApi", client =>
        {
            client.DefaultRequestHeaders.UserAgent.ParseAdd("fleet/1.0");
            client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        });

        // Auto-update services
        services.AddSingleton<UpdateStateHolder>();
        services.AddSingleton<WeaveFleet.Application.Updates.UserActivityClock>();
        services.AddSingleton<UpdateFiles>();
        services.AddSingleton<WeaveFleet.Application.Updates.UpdateRestartGate>();
        services.AddSingleton<UpdateRestartService>();
        services.AddHostedService(sp => sp.GetRequiredService<UpdateRestartService>());
        services.TryAddSingleton(sp => new WeaveFleet.Application.Updates.UpdateRuleStore(WeaveFleet.Application.Updates.UpdateRuleStore.GetFilePath(sp.GetRequiredService<FleetOptions>().DatabasePath)));
        services.AddSingleton<SelfUpdateService>();
        services.AddHostedService(sp => sp.GetRequiredService<SelfUpdateService>());
        services.AddSingleton<UpdateRulePushService>();
        services.AddHostedService(sp => sp.GetRequiredService<UpdateRulePushService>());
        services.AddSingleton<IUpdateNodes, HttpUpdateNodes>();
        services.AddSingleton<UpdateRolloutService>();
        services.AddSingleton<UpdateDownloadService>();
        services.AddSingleton<ReleaseNotesStore>();
        services.AddSingleton<UpdateCheckService>();
        services.AddHostedService(sp => sp.GetRequiredService<UpdateCheckService>());

        // GitHub services — singleton
        services.AddScoped<GitHubService>();
        services.AddScoped<IGitHubTokenSource>(sp => sp.GetRequiredService<GitHubService>());
        services.AddSingleton<GitHubApiProxy>();
        services.AddBuiltInPlugin<GitHubBackendPlugin>();

        // Smart links: the relay and the outbox dispatcher feed the detector; the watcher stores, enriches and pushes them.
        services.AddSingleton<SmartLinkDetector>();
        services.AddSingleton<WeaveFleet.Infrastructure.Plugins.BuiltIn.GitHub.SmartLinkWatcherService>();
        services.AddSingleton<ISmartLinkWatcher>(sp => sp.GetRequiredService<WeaveFleet.Infrastructure.Plugins.BuiltIn.GitHub.SmartLinkWatcherService>());
        services.AddHostedService(sp => sp.GetRequiredService<WeaveFleet.Infrastructure.Plugins.BuiltIn.GitHub.SmartLinkWatcherService>());

        // Session progress: the relay feeds the observer; the service stores progress and pushes changes.
        services.AddSingleton<WeaveFleet.Infrastructure.Progress.SessionProgressObserver>();
        services.AddSingleton<WeaveFleet.Application.Progress.ISessionProgressObserver>(sp => sp.GetRequiredService<WeaveFleet.Infrastructure.Progress.SessionProgressObserver>());
        services.AddHostedService<WeaveFleet.Infrastructure.Progress.SessionProgressService>();

        // Where harnesses read skills, tools and config: ~/.config/opencode, <repo>/.opencode, …
        services.AddSingleton(_ => HarnessInstallPaths.FromEnvironment());

        // Skill services
        services.AddSingleton<ISkillCatalogService, GitHubSkillCatalogService>();
        services.AddSingleton<ISkillManifestStore, JsonSkillManifestStore>();
        services.AddSingleton<ISkillSyncEngine>(sp => new SkillSyncEngine(
            sp.GetRequiredService<ISkillManifestStore>(),
            sp.GetRequiredService<HarnessInstallPaths>(),
            sp.GetRequiredService<ILogger<SkillSyncEngine>>(),
            sp.GetService<IHarnessPoolRecycler>()));
        services.AddSingleton<IGitHubSkillFetcher, GitHubSkillFetcher>();
        services.AddSingleton<SkillManifestMigrator>();

        // Tool services
        services.AddSingleton<IToolCatalogService, GitHubToolCatalogService>();
        services.AddSingleton<IToolManifestStore, JsonToolManifestStore>();
        services.AddSingleton<IToolInstaller>(sp => new ToolInstaller(
            sp.GetRequiredService<HarnessInstallPaths>(),
            sp.GetRequiredService<ILogger<ToolInstaller>>(),
            sp.GetService<IHarnessPoolRecycler>()));

        // InstanceTracker is singleton — holds live in-process handles across requests
        services.AddSingleton<InstanceTracker>();

        // SessionActivityTracker is singleton — tracks ephemeral busy/idle state per session
        // for initial-state snapshots on WebSocket subscribe (page refresh support).
        services.AddSingleton<SessionActivityTracker>();
        services.AddSingleton<SessionCapabilitiesResolver>();

        // What each session is doing this second, for mission control. Keeps nothing until the first request for it.
        services.AddSingleton<SessionNowTracker>();

        // Which tabs are looking at which session: the recap waits on it, notifications keep quiet about it.
        services.AddSingleton<SessionFocusTracker>();

        // SessionRecapService is singleton — owns per-session recap timers.
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IRecapPreference, RecapPreference>();
        services.AddSingleton<SessionRecapService>();

        // SessionNotifier is singleton — remembers each session's last activity status between events. It hands what
        // it decides to send to every sink: the open tabs, and phones through the push dispatcher.
        services.AddSingleton<DeskPresenceTracker>();
        services.AddSingleton<ISessionNotificationSink, BroadcastNotificationSink>();
        services.AddSingleton<WeaveFleet.Application.Push.PushNotificationDispatcher>();
        services.AddSingleton<ISessionNotificationSink>(sp => sp.GetRequiredService<WeaveFleet.Application.Push.PushNotificationDispatcher>());
        services.AddSingleton<SessionNotifier>();

        // EventBroadcaster is singleton — pub/sub hub shared across all requests
        services.AddSingleton<IEventBroadcaster, InMemoryEventBroadcaster>();
        services.AddTransient<DomainEventTranslator>();
        services.AddSingleton<InProcessOutboxDispatcher>();
        services.AddSingleton<IOutboxDispatcher>(sp => sp.GetRequiredService<InProcessOutboxDispatcher>());

        // In-process event bus — pure .NET, no child process.
        services.AddInProcessEventBus();


        // HarnessEventRelay is transport-agnostic (depends on IEventPublisher only).
        services.AddHostedService<HarnessEventRelay>();

        // InstanceShutdownService stops all tracked harness instances on shutdown.
        // Registered after HarnessEventRelay so it stops first (reverse order), giving
        // relay pumps a chance to observe process exit and flush buffered deltas.
        services.AddHostedService<InstanceShutdownService>();

        services.AddHostedService<OutboxDispatchBackgroundService>();
        services.AddHostedService<OutboxCleanupBackgroundService>();

        // Automation background services
        services.AddHostedService<AutomationSchedulerService>();
        services.AddHostedService<AutomationEventDispatcherService>();

        // ── Analytics ─────────────────────────────────────────────────────────
        if (options.AnalyticsEnabled)
        {
            // Analytics connection factory (singleton — one pool per process)
            var analyticsDbPath = options.ResolvedAnalyticsDatabasePath;
            services.AddSingleton<IAnalyticsDbConnectionFactory>(
                _ => new AnalyticsSqliteConnectionFactory(analyticsDbPath));

            // Analytics migration runner (singleton — applied once at startup)
            services.AddSingleton<AnalyticsMigrationRunner>();

            // Analytics collector (singleton — owns the bounded channel)
            services.AddSingleton<AnalyticsCollector>();
            services.AddSingleton<IAnalyticsCollector>(sp => sp.GetRequiredService<AnalyticsCollector>());

            // Analytics repository (scoped — follows repository pattern)
            services.AddScoped<IAnalyticsReader, AnalyticsRepository>();

            // Background services (same pattern as HarnessEventRelay)
            services.AddHostedService<AnalyticsWriterService>();
            services.AddHostedService<AnalyticsRollupService>();
        }
        else
        {
            // When analytics disabled, provide a no-op collector so DI never fails
            services.AddSingleton<IAnalyticsCollector, NullAnalyticsCollector>();
        }

        // HarnessRegistry is Singleton — any IHarness registrations MUST also be
        // Singleton to avoid a captive-dependency runtime failure.
        services.AddSingleton<IHarnessRegistry, HarnessRegistry>();
        services.AddSingleton<HarnessAvailabilityCache>();
        services.AddSingleton<IHarnessUpdateService>(sp => new HarnessUpdateService(
            sp.GetRequiredService<IHarnessRegistry>(),
            sp.GetRequiredService<SessionActivityTracker>(),
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<WeaveFleet.Application.Updates.UpdateRuleStore>(),
            sp.GetRequiredService<ILogger<HarnessUpdateService>>()));
        services.AddHostedService<HarnessSelfUpdateService>();
        services.AddBunRuntime();

        // OpenCode harness — singleton to match HarnessRegistry lifetime.
        // PortAllocator is a standalone singleton seeded from FleetOptions.
        services.AddSingleton(new PortAllocator(options.HarnessPortRangeStart, options.HarnessPortRangeEnd));

        // Named HttpClient used by OpenCodeHarnessRuntime.SpawnAsync to create per-instance clients.
        services.AddLoopbackHttpClient("OpenCode");

        // A new OpenCode process's first request can take over the default 100 s while OpenCode installs its plugin
        // packages; OpenCodeFirstRunPreparation applies its own limit.
        services.AddLoopbackHttpClient(OpenCodeHarnessRuntime.PreparationHttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan);

        // Register OpenCodeHarness (descriptor) and OpenCodeHarnessRuntime (provisioning) as separate singletons.
        services.AddSingleton<OpenCodeHarness>();
        services.AddSingleton<IHarness>(sp => sp.GetRequiredService<OpenCodeHarness>());
        services.AddSingleton<OpenCodeHarnessRuntime>(sp => new OpenCodeHarnessRuntime(
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<PortAllocator>(),
            sp.GetRequiredService<FleetOptions>(),
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<ILogger<OpenCodeHarnessRuntime>>(),
            sp.GetRequiredService<ILoggerFactory>(),
            sp.GetService<IAnalyticsCollector>(),
            sp.GetRequiredService<IEventBroadcaster>(),
            sp.GetRequiredService<SessionActivityTracker>()));
        services.AddSingleton<IHarnessRuntime>(sp => sp.GetRequiredService<OpenCodeHarnessRuntime>());
        services.AddSingleton<IHarnessPoolRecycler>(sp => new OpenCodeHarnessPoolRecycler(sp.GetRequiredService<OpenCodeHarnessRuntime>()));
        services.AddSingleton<IOpenCodePoolHealthCheck, PoolHealthCheck>();
        services.AddSingleton<IHarnessCanvasCallerResolver>(sp => new OpenCodeCanvasCallerResolver(
            sp.GetRequiredService<OpenCodeHarnessRuntime>(),
            sp.GetRequiredService<ILogger<OpenCodeCanvasCallerResolver>>()));
        services.AddSingleton<IHarnessBridgeTokens>(sp => new OpenCodeBridgeTokens(sp.GetRequiredService<OpenCodeHarnessRuntime>()));

        // Register ClaudeCodeHarness (descriptor) and ClaudeCodeHarnessRuntime (provisioning) as separate singletons.
        services.AddSingleton<ClaudeCodeHarness>();
        services.AddSingleton<IHarness>(sp => sp.GetRequiredService<ClaudeCodeHarness>());
        services.AddSingleton<ClaudeCodeHarnessRuntime>();
        services.AddSingleton<IHarnessRuntime>(sp => sp.GetRequiredService<ClaudeCodeHarnessRuntime>());
        services.AddSingleton<IHarnessBridgeTokens>(sp => new ClaudeCodeBridgeTokens(sp.GetRequiredService<ClaudeCodeHarnessRuntime>().BridgeTokens));
        services.AddSingleton<IHarnessCanvasCallerResolver>(sp => new ClaudeCodeCanvasCallerResolver(sp.GetRequiredService<ClaudeCodeHarnessRuntime>().BridgeTokens));
        services.AddSingleton<WeaveFleet.Application.FleetTools.IHarnessMcpCalls>(sp => new ClaudeCodeMcpCalls(sp.GetRequiredService<ClaudeCodeHarnessRuntime>().BridgeTokens));

        // Register PiHarness (descriptor) and PiHarnessRuntime (provisioning) as separate singletons.
        services.AddSingleton<PiHarness>();
        services.AddSingleton<IHarness>(sp => sp.GetRequiredService<PiHarness>());
        services.AddSingleton<PiHarnessRuntime>();
        services.AddSingleton<IHarnessRuntime>(sp => sp.GetRequiredService<PiHarnessRuntime>());

        // GitHub Copilot through weave-copilot (ACP), which Fleet installs from Settings → Harnesses.
        services.AddSingleton<CopilotHarness>();
        services.AddSingleton<IHarness>(sp => sp.GetRequiredService<CopilotHarness>());
        services.AddSingleton<CopilotHarnessRuntime>();
        services.AddSingleton<IHarnessRuntime>(sp => sp.GetRequiredService<CopilotHarnessRuntime>());
        services.AddSingleton<IHarnessBridgeTokens>(sp => new CopilotBridgeTokens(sp.GetRequiredService<CopilotHarnessRuntime>().FleetTools));
        services.AddSingleton<IHarnessCanvasCallerResolver>(sp => new CopilotCanvasCallerResolver(sp.GetRequiredService<CopilotHarnessRuntime>().FleetTools));
        services.AddSingleton<WeaveFleet.Application.FleetTools.IHarnessMcpCalls>(sp => new CopilotMcpCalls(sp.GetRequiredService<CopilotHarnessRuntime>().FleetTools));

        // OpenCode 2: a harness of its own next to OpenCode, off until the user turns it on (opencode2.enabled).
        services.AddLoopbackHttpClient(OpenCode2HarnessRuntime.HttpClientName);
        services.AddHttpClient(OpenCode2HarnessRuntime.SignInCallbackHttpClientName, client => client.Timeout = TimeSpan.FromSeconds(15))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
            .RemoveAllLoggers();
        services.AddSingleton<OpenCode2Harness>();
        services.AddSingleton<IHarness>(sp => sp.GetRequiredService<OpenCode2Harness>());
        services.AddSingleton<OpenCode2HarnessRuntime>(sp => new OpenCode2HarnessRuntime(
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<FleetOptions>(),
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<ILogger<OpenCode2HarnessRuntime>>(),
            sp.GetRequiredService<ILoggerFactory>(),
            sp.GetService<IAnalyticsCollector>()));
        services.AddSingleton<IHarnessRuntime>(sp => sp.GetRequiredService<OpenCode2HarnessRuntime>());
        services.AddSingleton<IHarnessBridgeTokens>(sp => new OpenCode2BridgeTokens(sp.GetRequiredService<OpenCode2HarnessRuntime>()));
        services.AddSingleton<IHarnessCanvasCallerResolver>(sp => new OpenCode2CanvasCallerResolver(
            sp.GetRequiredService<OpenCode2HarnessRuntime>(),
            sp.GetRequiredService<ILogger<OpenCode2CanvasCallerResolver>>()));

        return services;
    }
}
