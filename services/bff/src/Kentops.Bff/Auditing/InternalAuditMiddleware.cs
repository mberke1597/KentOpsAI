using Kentops.Bff.Auth;
using Kentops.Bff.Domain.Model;
using Kentops.Bff.Endpoints;
using Kentops.Bff.Infrastructure.Persistence;
using Microsoft.AspNetCore.Routing;

namespace Kentops.Bff.Auditing;

/// <summary>
/// Writes one audit_log row for every /internal call, including rejected (401/400/404) ones, and for every mutating
/// /bff call (POST, PUT, PATCH, DELETE). Actor = X-KentOps-Agent header on /internal (the Alertmanager webhook without a
/// header is recorded as "alertmanager"); on /bff the demo identity "role/team" from X-KentOps-Role and X-KentOps-Team.
/// Audit failures are logged and do not change the response.
/// </summary>
public sealed class InternalAuditMiddleware(RequestDelegate next, ILogger<InternalAuditMiddleware> logger)
{
    private const string AlertmanagerPath = "/internal/alerts/alertmanager";
    private const int MaxActorLength = 64;

    public async Task InvokeAsync(HttpContext context)
    {
        if (!IsAudited(context))
        {
            await next(context);
            return;
        }

        try
        {
            await next(context);
        }
        finally
        {
            await WriteAuditAsync(context);
        }
    }

    private async Task WriteAuditAsync(HttpContext context)
    {
        try
        {
            var path = context.Request.Path.Value ?? string.Empty;
            var routePattern = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? path;
            var entry = new AuditLogEntry
            {
                Ts = DateTimeOffset.UtcNow,
                Actor = ResolveActor(context),
                Action = $"{context.Request.Method} {routePattern}",
                Path = path,
                StatusCode = context.Response.StatusCode,
                IncidentId = ParseIncidentId(path),
            };

            var db = context.RequestServices.GetRequiredService<KentOpsDbContext>();
            db.AuditLog.Add(entry);
            await db.SaveChangesAsync(context.RequestAborted);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Failed to write audit_log row for {Method} {Path}", context.Request.Method, context.Request.Path);
        }
    }

    private static bool IsAudited(HttpContext context)
    {
        var path = context.Request.Path;
        if (path.StartsWithSegments("/internal", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return path.StartsWithSegments("/bff", StringComparison.OrdinalIgnoreCase)
            && !HttpMethods.IsGet(context.Request.Method)
            && !HttpMethods.IsHead(context.Request.Method)
            && !HttpMethods.IsOptions(context.Request.Method);
    }

    internal static string ResolveActor(HttpContext context)
    {
        if (context.Request.Path.StartsWithSegments("/bff", StringComparison.OrdinalIgnoreCase))
        {
            var demo = DemoHeaders.Actor(context.Request.Headers);
            return demo.Length > MaxActorLength ? demo[..MaxActorLength] : demo;
        }

        var header = context.Request.Headers[InternalOptions.AgentHeader].ToString().Trim();
        if (header.Length > 0)
        {
            return header.Length > MaxActorLength ? header[..MaxActorLength] : header;
        }
        var path = context.Request.Path;
        if (path.Equals(AlertmanagerPath, StringComparison.OrdinalIgnoreCase)) return "alertmanager";
        if (path.Equals(WebhookEndpoints.GiteaPath, StringComparison.OrdinalIgnoreCase)) return "gitea";
        if (path.Equals(WebhookEndpoints.ArgoCdPath, StringComparison.OrdinalIgnoreCase)) return "argocd";
        return "unknown";
    }

    /// <summary>Reads the incident id from /internal/incidents/{id}/... or /bff/incidents/{id}/... (path based, so it does not depend on routing state).</summary>
    internal static Guid? ParseIncidentId(string path)
    {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length >= 3
            && (segments[0].Equals("internal", StringComparison.OrdinalIgnoreCase)
                || segments[0].Equals("bff", StringComparison.OrdinalIgnoreCase))
            && segments[1].Equals("incidents", StringComparison.OrdinalIgnoreCase)
            && Guid.TryParse(segments[2], out var id)
                ? id
                : null;
    }
}
