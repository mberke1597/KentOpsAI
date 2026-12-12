using System.Text.Json;
using Kentops.Bff.Auth;
using Kentops.Bff.Contracts;
using Kentops.Bff.Services;
using Kentops.Bff.Webhooks;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Options;

namespace Kentops.Bff.Endpoints;

/// <summary>
/// Webhook receivers called by Gitea and Argo CD notifications (/internal/webhooks/*). They are not behind the
/// X-KentOps-Internal-Token filter (the contract says these callers send no token) and are protected by their own secret:
///   Gitea:  X-Gitea-Signature = HMAC-SHA256(Webhooks:GiteaSecret, raw body), lowercase hex.
///   Argo CD: X-KentOps-Webhook-Secret = Webhooks:ArgoSecret (constant-time compare).
/// With the secret unset the receiver answers 503 outside Development; in Development it accepts unsigned requests.
/// Payloads are not stored; the audit middleware records only the call.
/// </summary>
public static class WebhookEndpoints
{
    public const string GiteaPath = "/internal/webhooks/gitea";
    public const string ArgoCdPath = "/internal/webhooks/argocd";

    public static IEndpointRouteBuilder MapWebhookEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/internal/webhooks").WithTags("Internal");

        group.MapPost("/gitea", ReceiveGiteaAsync)
            .WithName("receiveGiteaWebhook")
            .WithSummary("Gitea pull request webhook (opened, merged, closed). Updates fix_prs; publishes fixpr.merged.")
            .Accepts<GiteaWebhookPayload>("application/json")
            .Produces<WebhookResultDto>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        group.MapPost("/argocd", ReceiveArgoCdAsync)
            .WithName("receiveArgoCdWebhook")
            .WithSummary("Argo CD notifications (on-deployed, on-sync-succeeded). Writes deployments; publishes sync.completed.")
            .Accepts<ArgoCdNotification>("application/json")
            .Produces<WebhookResultDto>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        return app;
    }

    private static async Task<IResult> ReceiveGiteaAsync(
        HttpContext http,
        IOptions<WebhookOptions> options,
        IHostEnvironment environment,
        GiteaWebhookService service,
        ILogger<GiteaWebhookService> logger,
        CancellationToken cancellationToken)
    {
        var secret = options.Value.GiteaSecret;
        var body = await ReadBodyAsync(http.Request, cancellationToken);

        if (string.IsNullOrEmpty(secret))
        {
            if (!environment.IsDevelopment())
            {
                return Problem503("Gitea webhook secret is not configured.", "Set Webhooks__GiteaSecret from the gitea-webhook Secret.");
            }
            logger.LogWarning("Gitea webhook accepted without signature: Webhooks:GiteaSecret is not set (Development only).");
        }
        else if (!GiteaSignature.IsValid(secret, body, http.Request.Headers[WebhookOptions.GiteaSignatureHeader].ToString()))
        {
            logger.LogWarning("Gitea webhook rejected: missing or invalid {Header}.", WebhookOptions.GiteaSignatureHeader);
            return Problem401($"Missing or invalid {WebhookOptions.GiteaSignatureHeader} header.");
        }

        var delivery = http.Request.Headers[WebhookOptions.GiteaDeliveryHeader].ToString();
        var eventName = http.Request.Headers[WebhookOptions.GiteaEventHeader].ToString();
        if (!string.Equals(eventName, GiteaWebhookService.PullRequestEvent, StringComparison.Ordinal))
        {
            logger.LogInformation("Gitea webhook ignored: event {Event} delivery {Delivery}.", eventName, delivery);
            return TypedResults.Accepted((string?)null, new WebhookResultDto("ignored", "unsupported_event"));
        }

        var payload = Deserialize<GiteaWebhookPayload>(body);
        var result = await service.HandlePullRequestAsync(payload, cancellationToken);
        logger.LogInformation("Gitea webhook delivery {Delivery}: {Outcome} {Reason}.", delivery, result.Outcome, result.Reason);
        return TypedResults.Accepted((string?)null, result);
    }

    private static async Task<IResult> ReceiveArgoCdAsync(
        HttpContext http,
        IOptions<WebhookOptions> options,
        IHostEnvironment environment,
        ArgoCdWebhookService service,
        ILogger<ArgoCdWebhookService> logger,
        CancellationToken cancellationToken)
    {
        var secret = options.Value.ArgoSecret;
        if (string.IsNullOrEmpty(secret))
        {
            if (!environment.IsDevelopment())
            {
                return Problem503("Argo CD webhook secret is not configured.", "Set Webhooks__ArgoSecret from the argocd-webhook Secret.");
            }
            logger.LogWarning("Argo CD webhook accepted without secret: Webhooks:ArgoSecret is not set (Development only).");
        }
        else if (!TokenComparer.Matches(http.Request.Headers[WebhookOptions.ArgoSecretHeader].ToString(), secret))
        {
            logger.LogWarning("Argo CD webhook rejected: missing or invalid {Header}.", WebhookOptions.ArgoSecretHeader);
            return Problem401($"Missing or invalid {WebhookOptions.ArgoSecretHeader} header.");
        }

        var body = await ReadBodyAsync(http.Request, cancellationToken);
        var notification = Deserialize<ArgoCdNotification>(body);
        var result = await service.HandleAsync(notification, cancellationToken);
        logger.LogInformation("Argo CD webhook {Event} for {App}: {Outcome} {Reason}.", notification.Event, notification.App, result.Outcome, result.Reason);
        return TypedResults.Accepted((string?)null, result);
    }

    /// <summary>Reads the raw body (the signature is over these exact bytes). Larger than the limit is a 413.</summary>
    private static async Task<byte[]> ReadBodyAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (request.ContentLength is > WebhookOptions.MaxBodyBytes)
        {
            throw ApiException.TooLarge($"webhook body must be at most {WebhookOptions.MaxBodyBytes} bytes.");
        }

        using var buffer = new MemoryStream();
        await request.Body.CopyToAsync(buffer, WebhookOptions.MaxBodyBytes + 1, cancellationToken);
        if (buffer.Length > WebhookOptions.MaxBodyBytes)
        {
            throw ApiException.TooLarge($"webhook body must be at most {WebhookOptions.MaxBodyBytes} bytes.");
        }
        return buffer.ToArray();
    }

    private static T Deserialize<T>(byte[] body)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(body, WebhookJson.Options)
                ?? throw ApiException.Validation(new Dictionary<string, string[]> { ["body"] = ["body is required."] });
        }
        catch (JsonException)
        {
            throw ApiException.Validation(new Dictionary<string, string[]> { ["body"] = ["body must be valid JSON for this event."] });
        }
    }

    private static IResult Problem401(string detail) =>
        Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Unauthorized", detail: detail);

    private static IResult Problem503(string title, string detail) =>
        Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: title, detail: detail);
}
