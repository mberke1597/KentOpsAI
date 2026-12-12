namespace Kentops.Bff.Endpoints;

/// <summary>
/// Public API for the web UI (/bff/*). Exposed through ingress at /bff. Each area maps its own routes in its own file
/// (for example <see cref="IncidentReadEndpoints"/> for incidents, alerts, fix PRs and chat).
/// </summary>
public static class BffEndpoints
{
    public static IEndpointRouteBuilder MapBffEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGroup("/bff").WithTags("BFF");
        return app;
    }
}
