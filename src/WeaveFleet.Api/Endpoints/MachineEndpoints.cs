using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using WeaveFleet.Api.Auth;
using WeaveFleet.Application.Configuration;
using WeaveFleet.Application.Diagnostics;
using WeaveFleet.Application.Machines;
using WeaveFleet.Application.Updates;
using WeaveFleet.Application.Users;
using WeaveFleet.Infrastructure.Updates;

namespace WeaveFleet.Api.Endpoints;

#pragma warning disable IL2026 // RDG intercepts MapX calls in Web SDK projects making them trim-safe

/// <summary>
/// This Fleet as a machine other devices can add: who it is, what to call it, and how to reach it.
/// <para>
/// This is the contract every client builds on, the web app today and native apps later: <c>GET /api/machine</c>
/// identifies the Fleet a URL points at, <c>apiVersion</c> says which contract it speaks, and a client presents
/// the access token as <c>Authorization: Bearer</c> (or <c>access_token</c> on a socket). See docs/machines.md.
/// </para>
/// </summary>
public static class MachineEndpoints
{
    /// <summary>
    /// The version of the machine contract. Bump it when a client talking to another machine would break: a
    /// removed field, a changed meaning, a new requirement. Adding a field doesn't need a bump.
    /// </summary>
    public const int ApiVersion = 1;

    private const int MaxNameLength = 64;

    public static IEndpointRouteBuilder MapMachineEndpoints(this IEndpointRouteBuilder app, FleetOptions fleetOptions)
    {
        var group = app.MapGroup("/api/machine").WithTags("Machine");

        group.MapGet("", async (MachineIdentityStore store, LoopbackAuthPolicy policy, MachineCapabilitiesReader capabilities, UpdateStateHolder updates, UpdateDownloadService downloads, UpdateRestartService restart, UpdateRuleStore rules, TailnetName tailnet) =>
            Results.Ok(ToResponse(store.Get(), fleetOptions, policy) with
            {
                Capabilities = await capabilities.ReadAsync(),
                Update = ToUpdate(updates.State, downloads, restart, rules, fleetOptions),
                // Where it can be reached now, so a Fleet that has it in its list learns a new LAN address on its own.
                // The tailnet name as last read: asking Tailscale can take seconds when it's down.
                Addresses = policy.IsRemoteReachable ? ReachableAddresses(fleetOptions, tailnet.Current(), policy.Reach) : null,
            }))
            .Produces<MachineResponse>(200)
            .WithName("GetMachine");

        // Who answers at this address, for anyone: a Fleet trying a machine's other addresses checks the id here before
        // it sends the token, so a device that took over an old address never sees it.
        group.MapGet("/id", (MachineIdentityStore store) => Results.Ok(new MachineIdResponse(store.Get().Id, ApiVersion)))
            .AllowAnonymous()
            .Produces<MachineIdResponse>(200)
            .WithName("GetMachineId");

        // Only local mode has an access token, and only there is whoever signs in the machine's owner. A Fleet with
        // sign-in identifies people, not devices, and its users shouldn't rename the server they share.
        if (fleetOptions.Auth.Enabled || !fleetOptions.Auth.TokenAuthEnabled)
            return app;

        // Each field left out stays as it is; an empty one goes back to the default.
        group.MapPut("", async (UpdateMachineRequest request, MachineIdentityStore store, LoopbackAuthPolicy policy, MachineCapabilitiesReader capabilities) =>
        {
            var name = request.Name?.Trim();
            if (name is { Length: > MaxNameLength })
                return Results.BadRequest(new ErrorResponse($"A machine name can be at most {MaxNameLength} characters."));

            var publicUrl = request.PublicUrl?.Trim();
            if (!string.IsNullOrEmpty(publicUrl))
            {
                publicUrl = NormalizeBaseUrl(publicUrl);
                if (publicUrl is null)
                    return Results.BadRequest(new ErrorResponse("The phone address must be a full http:// or https:// address, like https://hangar.tail9c2e.ts.net."));
            }

            var identity = store.Update(current => current with
            {
                Name = request.Name is null ? current.Name : string.IsNullOrEmpty(name) ? null : name,
                PublicUrl = request.PublicUrl is null ? current.PublicUrl : string.IsNullOrEmpty(publicUrl) ? null : publicUrl,
            });
            return Results.Ok(ToResponse(identity, fleetOptions, policy) with { Capabilities = await capabilities.ReadAsync() });
        })
        .Produces<MachineResponse>(200)
        // The phone address decides where pairing QR codes point, so only the owner changes it (or the name).
        .RequireAuthorization(FleetClaims.MachineOwnerPolicy)
        .WithName("UpdateMachine");

        group.MapGet("/access", async (ILocalTokenAuthService tokens, LoopbackAuthPolicy policy, TailnetName tailnet, CancellationToken ct) =>
            Results.Ok(ToAccessResponse(tokens, fleetOptions, policy, await tailnet.GetAsync(ct))))
            .Produces<MachineAccessResponse>(200)
            .RequireAuthorization(FleetClaims.MachineOwnerPolicy)
            .WithName("GetMachineAccess");

        group.MapPost("/access/token", async (ILocalTokenAuthService tokens, LoopbackAuthPolicy policy, TailnetName tailnet, CancellationToken ct) =>
        {
            if (!tokens.TryReplaceToken(out _))
                return Results.Conflict(new ErrorResponse(
                    "WEAVE_FLEET_AUTH_TOKEN sets this machine's token. Change the variable and restart Fleet to replace it."));

            return Results.Ok(ToAccessResponse(tokens, fleetOptions, policy, await tailnet.GetAsync(ct)));
        })
        .Produces<MachineAccessResponse>(200)
        .RequireAuthorization(FleetClaims.MachineOwnerPolicy)
        .WithName("ReplaceMachineToken");

        return app;
    }

    /// <summary>
    /// An absolute http(s) URL reduced to scheme, host, port and path, without a trailing slash, query or fragment.
    /// Null when <paramref name="value"/> isn't one.
    /// </summary>
    /// <summary>Whole seconds until <paramref name="expiresAt"/> by this machine's clock, never negative.</summary>
    internal static int SecondsLeft(DateTimeOffset expiresAt) =>
        (int)Math.Max(0, Math.Ceiling((expiresAt - DateTimeOffset.UtcNow).TotalSeconds));

    internal static string? NormalizeBaseUrl(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            || string.IsNullOrEmpty(uri.Host)
            || !string.IsNullOrEmpty(uri.UserInfo))
            return null;

        return uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }

    internal static MachineResponse ToResponse(MachineIdentity identity, FleetOptions options, LoopbackAuthPolicy policy)
    {
        var hostName = Environment.MachineName;
        return new MachineResponse(
            identity.Id,
            identity.Name ?? hostName,
            hostName,
            OperatingSystemName(),
            FleetInstrumentation.ServiceVersion.Split('+')[0],
            ApiVersion,
            options.Auth.Enabled ? "sign-in" : "token",
            policy.IsRemoteReachable,
            !policy.AllowsLoopbackAutoAuth,
            options.ServeUi,
            identity.PublicUrl);
    }

    /// <summary>What a Fleet knows about its own updates, from memory and one small file, for the Updates page.</summary>
    internal static MachineUpdate ToUpdate(UpdateState state, UpdateDownloadService downloads, UpdateRestartService restart, UpdateRuleStore rules, FleetOptions options)
    {
        var capability = restart.Capability();
        return new(
            state.Status.ToString().ToLowerInvariant(),
            state.LatestVersion,
            state.Status == UpdateStatus.Managed ? null : downloads.StagedVersion(),
            state.CheckedAt?.ToString("O"),
            capability.CanRestart,
            capability.Reason,
            restart.RolledBack(),
            rules.Rule ?? UpdateRules.Ask,
            rules.Rule is null ? "default" : "set",
            rules.Last,
            UpdateChannels.Effective(rules.Channel, options.Update.Channel),
            rules.Channel is null ? "default" : "set");
    }

    private static MachineAccessResponse ToAccessResponse(ILocalTokenAuthService tokens, FleetOptions options, LoopbackAuthPolicy policy, string? tailnetName)
        => new(
            tokens.Token,
            tokens.Source switch
            {
                LocalTokenSource.Environment => "environment",
                LocalTokenSource.Saved => "saved",
                _ => "ephemeral",
            },
            options.Host,
            options.Port,
            policy.IsRemoteReachable,
            !policy.AllowsLoopbackAutoAuth,
            policy.IsRemoteReachable ? ReachableAddresses(options, tailnetName, policy.Reach) : []);

    /// <summary>
    /// The link another Fleet pastes into Add a machine: the first address, then <c>/add-machine</c>, with the code in
    /// the fragment so it never reaches a server log. Null when there is no address.
    /// </summary>
    internal static string? PairingLink(IReadOnlyList<string> addresses, string manualCode)
        => addresses.Count == 0 ? null : $"{addresses[0].TrimEnd('/')}/add-machine#{manualCode}";

    /// <summary>
    /// Addresses another device could use, when Fleet listens beyond loopback. Tailnet first: it's the one that travels,
    /// and when Tailscale gave this machine a name, the name goes before its IP.
    /// </summary>
    internal static List<MachineAddress> ReachableAddresses(FleetOptions options, string? tailnetName = null, ReachListeners? reach = null)
    {
        // The desktop app listens on the addresses it was told to, not on every interface: list those.
        var addresses = reach is { HasListeners: true } && !IsBoundWide(options)
            ? reach.Listening.Select(address => new MachineAddress($"http://{address.Address}:{options.Port}", address.Kind)).ToList()
            : AddressesFor(options);
        if (tailnetName is not null && addresses.Any(address => address.Kind == "tailnet"))
            addresses.Insert(0, new MachineAddress($"http://{tailnetName}:{options.Port}", "tailnet"));
        return addresses;
    }

    private static bool IsBoundWide(FleetOptions options) => LoopbackAuthPolicy.IsRemoteReachableHost(options.Host);

    private static List<MachineAddress> AddressesFor(FleetOptions options)
    {
        var addresses = new List<MachineAddress>();

        if (IPAddress.TryParse(options.Host.Trim('[', ']'), out var bound) && !IsWildcard(bound))
        {
            addresses.Add(new MachineAddress(UrlFor(bound, options.Port), KindOf(bound)));
            return addresses;
        }

        try
        {
            foreach (var networkInterface in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (networkInterface.OperationalStatus != OperationalStatus.Up
                    || networkInterface.NetworkInterfaceType == NetworkInterfaceType.Loopback
                    || IsContainerBridge(networkInterface.Name))
                    continue;

                foreach (var unicast in networkInterface.GetIPProperties().UnicastAddresses)
                {
                    var address = unicast.Address;
                    if (address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(address))
                        continue;
                    if (IsLinkLocal(address))
                        continue;
                    // A Fleet that refuses public addresses doesn't list them either.
                    if (options.PrivateNetworksOnly && !MachineAddresses.IsPrivate(address))
                        continue;

                    addresses.Add(new MachineAddress(UrlFor(address, options.Port), KindOf(address)));
                }
            }
        }
        catch (NetworkInformationException)
        {
            // Some sandboxes hide the interfaces; the host name below still helps.
        }

        addresses.Add(new MachineAddress($"http://{Environment.MachineName.ToLowerInvariant()}:{options.Port}", "hostname"));

        return addresses
            .DistinctBy(address => address.Url)
            .OrderBy(address => address.Kind switch { "tailnet" => 0, "lan" => 1, _ => 2 })
            .ToList();
    }

    /// <summary>Docker's and libvirt's bridges: only this machine reaches the addresses on them.</summary>
    internal static bool IsContainerBridge(string interfaceName)
        => interfaceName.StartsWith("docker", StringComparison.Ordinal)
            || interfaceName.StartsWith("br-", StringComparison.Ordinal)
            || interfaceName.StartsWith("veth", StringComparison.Ordinal)
            || interfaceName.StartsWith("virbr", StringComparison.Ordinal)
            || interfaceName.StartsWith("cni", StringComparison.Ordinal)
            || interfaceName.StartsWith("podman", StringComparison.Ordinal);

    private static bool IsWildcard(IPAddress address)
        => address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any);

    private static bool IsLinkLocal(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return bytes[0] == 169 && bytes[1] == 254;
    }

    /// <summary>Tailscale hands out addresses from the carrier-grade NAT range, 100.64.0.0/10.</summary>
    private static string KindOf(IPAddress address) => MachineAddresses.IsTailnet(address) ? "tailnet" : "lan";

    private static string UrlFor(IPAddress address, int port)
        => address.AddressFamily == AddressFamily.InterNetworkV6 ? $"http://[{address}]:{port}" : $"http://{address}:{port}";

    internal static string OperatingSystemName()
    {
        if (OperatingSystem.IsWindows())
            return "windows";
        if (OperatingSystem.IsMacOS())
            return "macos";
        if (OperatingSystem.IsLinux())
            return "linux";
        return "other";
    }
}

/// <summary>Who a Fleet is. Any authenticated caller may read it.</summary>
/// <param name="Id">Stable id: survives restarts, port changes and renames. Clients key everything about a machine by it.</param>
/// <param name="Name">What to call the machine: the name someone gave it, otherwise the host name.</param>
/// <param name="HostName">The operating system's name for the computer.</param>
/// <param name="Os"><c>linux</c>, <c>macos</c>, <c>windows</c> or <c>other</c>.</param>
/// <param name="Version">Fleet's version.</param>
/// <param name="ApiVersion">The machine contract version; see <see cref="MachineEndpoints.ApiVersion"/>.</param>
/// <param name="AuthMode"><c>token</c> (local mode: present the access token) or <c>sign-in</c> (cloud mode).</param>
/// <param name="RemoteReachable">Whether Fleet listens on an address other devices can reach.</param>
/// <param name="RequiresToken">Whether every request needs the token, this machine's own included.</param>
/// <param name="WebApp">Whether it serves the web app at its own address; a node (<c>fleet node</c>) doesn't.</param>
/// <param name="PublicUrl">The address phones should use for this machine, when someone set one; pairing puts it in the QR code.</param>
/// <param name="Capabilities">What it can run and how busy it is; only <c>GET</c> and <c>PUT /api/machine</c> fill it in.</param>
/// <param name="Update">Where it is with Fleet updates; only <c>GET /api/machine</c> fills it in. Absent from older Fleets.</param>
/// <param name="Addresses">Where other devices can reach it now, best first, when it listens beyond loopback; only <c>GET /api/machine</c> fills it in. Absent from older Fleets.</param>
public sealed record MachineResponse(
    string Id,
    string Name,
    string HostName,
    string Os,
    string Version,
    int ApiVersion,
    string AuthMode,
    bool RemoteReachable,
    bool RequiresToken,
    bool WebApp,
    string? PublicUrl = null,
    MachineCapabilities? Capabilities = null,
    MachineUpdate? Update = null,
    IReadOnlyList<MachineAddress>? Addresses = null);

/// <summary>Who answers at an address, for anyone who asks: what a Fleet checks before it sends a machine's token there.</summary>
/// <param name="Id">The machine's id; see <see cref="MachineResponse.Id"/>.</param>
/// <param name="ApiVersion">The machine contract version.</param>
public sealed record MachineIdResponse(string Id, int ApiVersion);

/// <summary>Where a Fleet is with updating itself.</summary>
/// <param name="Status">The same words as <c>GET /api/update/status</c>: <c>unknown</c>, <c>uptodate</c>, <c>available</c>, <c>downloading</c>, <c>staged</c>, <c>error</c> or <c>managed</c> (the desktop app updates it).</param>
/// <param name="LatestVersion">The newest release the last check found.</param>
/// <param name="StagedVersion">The version downloaded and waiting for a restart, if any.</param>
/// <param name="CheckedAt">When it last checked for a release, ISO 8601.</param>
/// <param name="CanRestart">Whether it can restart itself into a staged update (<c>POST /api/update/apply</c>). Absent from older Fleets.</param>
/// <param name="RestartUnavailableReason">Why not, in words for the Updates page.</param>
/// <param name="RolledBack">An update that failed to start here and was undone, until a later one succeeds.</param>
/// <param name="Rule">When it restarts itself into an update: <c>ask</c> (waits for a click), <c>idle</c> or <c>overnight</c>. Absent from older Fleets.</param>
/// <param name="RuleSource"><c>set</c> when someone gave it the rule, <c>default</c> when it follows its own default (ask).</param>
/// <param name="LastUpdate">The update it last restarted into and what started it, kept until the next one.</param>
/// <param name="Channel">Which releases it follows: <c>stable</c> (tagged releases) or <c>dev</c> (a build of every change merged to main). Absent from older Fleets, which are on stable.</param>
/// <param name="ChannelSource"><c>set</c> when someone chose the channel, <c>default</c> when it follows the configured one (stable unless <c>Fleet:Update:Channel</c> says otherwise).</param>
public sealed record MachineUpdate(
    string Status,
    string? LatestVersion,
    string? StagedVersion,
    string? CheckedAt,
    bool CanRestart = false,
    string? RestartUnavailableReason = null,
    UpdateFailure? RolledBack = null,
    string? Rule = null,
    string? RuleSource = null,
    LastUpdate? LastUpdate = null,
    string? Channel = null,
    string? ChannelSource = null);

/// <summary>Changes this machine's name or phone address. A field left out stays; an empty one goes back to the default.</summary>
public sealed record UpdateMachineRequest(string? Name, string? PublicUrl = null);

/// <summary>How another device reaches this Fleet.</summary>
/// <param name="Token">The access token. Anyone who has it can run agents, change files and open terminals on this machine.</param>
/// <param name="TokenSource"><c>saved</c> (Fleet keeps it; it can be replaced), <c>environment</c> (WEAVE_FLEET_AUTH_TOKEN) or <c>ephemeral</c>.</param>
/// <param name="Host">The address Fleet binds to.</param>
/// <param name="Port">The port Fleet listens on.</param>
/// <param name="RemoteReachable">Whether other devices can connect at all.</param>
/// <param name="RequiresToken">Whether every request needs the token, this machine's own included.</param>
/// <param name="Addresses">URLs another device might use, best first. Empty when Fleet only listens on loopback.</param>
public sealed record MachineAccessResponse(
    string Token,
    string TokenSource,
    string Host,
    int Port,
    bool RemoteReachable,
    bool RequiresToken,
    IReadOnlyList<MachineAddress> Addresses);

/// <param name="Url">Base URL, e.g. <c>http://100.64.90.72:6262</c>.</param>
/// <param name="Kind"><c>tailnet</c>, <c>lan</c> or <c>hostname</c>.</param>
public sealed record MachineAddress(string Url, string Kind);
#pragma warning restore IL2026
