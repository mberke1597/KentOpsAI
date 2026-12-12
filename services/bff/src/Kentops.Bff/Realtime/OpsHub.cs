using Microsoft.AspNetCore.SignalR;

namespace Kentops.Bff.Realtime;

/// <summary>
/// SignalR hub at /bff/hubs/ops. The server sends "incidentEvent" to every client with one argument: the
/// incidents.events envelope (v0, always). v1 typed methods (incidentCreated, analysisReady, ...) go to the groups
/// incident:{id} and team:{team}; clients join them with JoinGroup. resourceChanged goes to every client. The hub is
/// stateless; clients refetch the REST resources when they need full state.
/// </summary>
public sealed class OpsHub : Hub
{
    public const string IncidentEventMethod = "incidentEvent";
    public const string ResourceChangedMethod = "resourceChanged";
    public const string Route = "/bff/hubs/ops";

    /// <summary>Joins "incident:{uuid}" or "team:{id}". Any other name is a hub error.</summary>
    public async Task JoinGroup(string group)
    {
        var normalized = IncidentHubRouting.NormalizeGroup(group)
            ?? throw new HubException("Group must be incident:{id} or team:{team}.");
        await Groups.AddToGroupAsync(Context.ConnectionId, normalized);
    }

    public async Task LeaveGroup(string group)
    {
        var normalized = IncidentHubRouting.NormalizeGroup(group)
            ?? throw new HubException("Group must be incident:{id} or team:{team}.");
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, normalized);
    }
}
