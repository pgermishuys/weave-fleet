namespace WeaveFleet.E2E.Infrastructure;

/// <summary>
/// A second Fleet in the same test run, standing in for another machine ("B"): its own Kestrel port, temp databases,
/// machine identity and scripted agent. It asks for its access token, as a machine reached from another browser does.
/// </summary>
public sealed class NodeFleetWebApplicationFactory : FleetWebApplicationFactory
{
    protected override bool RequireToken => true;
}
