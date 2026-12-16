using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using WeaveFleet.Application.Configuration;
using WeaveFleet.Application.Plugins;
using WeaveFleet.Application.Users;

namespace WeaveFleet.Api.Endpoints;

#pragma warning disable IL2026 // RDG intercepts MapX calls in Web SDK projects making them trim-safe

/// <summary>
/// Extension methods for registering all Fleet API endpoints.
/// </summary>
public static class EndpointExtensions
{
    public static WebApplication MapFleetEndpoints(this WebApplication app)
    {
        var fleetOptions = app.Services.GetRequiredService<FleetOptions>();

        // When cloud auth or local token auth is enabled, wrap all API + WebSocket endpoints
        // under a RequireAuthorization group.
        // Health checks (/healthz, /readyz) are registered separately in Program.cs and remain public.
        IEndpointRouteBuilder apiScope = app;

        if (RequiresFleetAuthorization(fleetOptions))
        {
            var authenticatedGroup = app.MapGroup("/")
                .RequireAuthorization("FleetUser")
                .AddEndpointFilter(async (context, next) =>
                {
                    var userContext = context.HttpContext.RequestServices.GetRequiredService<IUserContext>();
                    if (userContext.IsAuthenticated)
                    {
                        var userService = context.HttpContext.RequestServices.GetRequiredService<UserService>();
                        await userService.EnsureUserAsync(userContext);
                    }

                    return await next(context);
                });

            apiScope = authenticatedGroup;
        }

        apiScope.MapPluginEndpoints();
        apiScope.MapBoardEndpoints();
        apiScope.MapSessionEndpoints();
        apiScope.MapWorkEndpoints();
        apiScope.MapCanvasEndpoints();
        apiScope.MapTerminalEndpoints();
        apiScope.MapBrowserEndpoints();
        apiScope.MapAgentBrowserEndpoints();
        apiScope.MapProjectEndpoints();
        apiScope.MapFleetSummaryEndpoints();
        apiScope.MapUpdateEndpoints(fleetOptions);
        apiScope.MapDesktopEndpoints();
        apiScope.MapSessionSourceEndpoints();
        apiScope.MapConfigEndpoints();
        apiScope.MapDirectoryEndpoints();
        apiScope.MapOpenDirectoryEndpoints();
        apiScope.MapKeyFileEndpoints();
        apiScope.MapSkillEndpoints();
        apiScope.MapBuiltInSkillEndpoints();
        apiScope.MapModEndpoints();
        apiScope.MapModsRuntimeEndpoints();
        apiScope.MapMemoryEndpoints();
        apiScope.MapDreamEndpoints();
        apiScope.MapReportEndpoints();
        apiScope.MapWorkflowEndpoints();
        apiScope.MapJobEndpoints();
        apiScope.MapToolEndpoints();
        apiScope.MapInstanceEndpoints();
        apiScope.MapHarnessEndpoints();
        apiScope.MapUsageEndpoints();
        apiScope.MapHarnessProfileEndpoints();
        apiScope.MapWeaveConfigEndpoints();
        apiScope.MapHarnessSignInEndpoints();
        apiScope.MapWorkspaceRootEndpoints();
        apiScope.MapWorkspaceEndpoints();
        apiScope.MapWorktreeNamingEndpoints();
        apiScope.MapStorageEndpoints();
        apiScope.MapSessionEventEndpoints();
        apiScope.MapAnalyticsEndpoints();
        apiScope.MapUserEndpoints();
        apiScope.MapCredentialEndpoints();
        apiScope.MapPreferencesEndpoints();
        apiScope.MapRepeatPromptEndpoints();
        apiScope.MapClientConfigEndpoints(fleetOptions);
        apiScope.MapBackendPluginEndpoints();
        apiScope.MapSmartLinkEndpoints();
        apiScope.MapAutomationEndpoints();
        apiScope.MapTelemetryEndpoints();
        apiScope.MapAdminEndpoints();
        apiScope.MapMachineEndpoints(fleetOptions);
        apiScope.MapDeviceEndpoints(fleetOptions);
        apiScope.MapTerminalSessionEndpoints(fleetOptions);
        apiScope.MapReachEndpoints(fleetOptions);
        apiScope.MapPushEndpoints(fleetOptions);
        apiScope.MapMachinesEndpoints(fleetOptions);
        apiScope.MapMachinePeerEndpoints(fleetOptions);

        // SignalR hub
        apiScope.MapHub<WeaveFleet.Api.Hubs.SessionEventsHub>("/hubs/session-events");

        // Agent bridge: authenticated by a per-process token, not a Fleet user, so it sits outside the auth group.
        app.MapCanvasBridgeEndpoints();
        // Under a harness process's /agent/{token} prefix only; the token is its credential, as for the bridge.
        app.MapMcpEndpoints();

        // Pages agents showed: the address is the credential, since a sandboxed page's own requests carry no sign-in.
        app.MapPageEndpoints();
        app.MapMcpViewEndpoints();
        app.MapCanvasFrameEndpoints();

        return app;
    }

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "IBackendPlugin.MapEndpoints is called with known concrete plugin types whose parameter types are preserved at runtime.")]
    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "IBackendPlugin.MapEndpoints is called with known concrete plugin types whose parameter types are preserved at runtime.")]
    public static IEndpointRouteBuilder MapBackendPluginEndpoints(this IEndpointRouteBuilder builder)
    {
        foreach (var plugin in builder.ServiceProvider.GetServices<IBackendPlugin>())
        {
            plugin.MapEndpoints(builder);
        }

        return builder;
    }

    /// <summary>
    /// Creates a route group and optionally requires authorization for all routes when cloud auth or local token auth is enabled.
    /// </summary>
    public static RouteGroupBuilder MapAuthenticatedGroup(
        this IEndpointRouteBuilder builder,
        string prefix,
        FleetOptions options)
    {
        var group = builder.MapGroup(prefix);

        if (RequiresFleetAuthorization(options))
            group.RequireAuthorization("FleetUser");

        return group;
    }

    private static bool RequiresFleetAuthorization(FleetOptions options)
        => options.Auth.Enabled || (!options.Auth.Enabled && options.Auth.TokenAuthEnabled);
}
#pragma warning restore IL2026
