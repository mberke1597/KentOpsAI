using Microsoft.AspNetCore.SignalR;

namespace Kentops.Bff.Realtime;

/// <summary>
/// SignalR hub at /bff/hubs/ops. The server sends "incidentEvent" with one argument: the incidents.events envelope.
/// The hub is stateless; clients refetch /bff/incidents when they need full state.
/// </summary>
public sealed class OpsHub : Hub
{
    public const string IncidentEventMethod = "incidentEvent";
    public const string Route = "/bff/hubs/ops";
}
