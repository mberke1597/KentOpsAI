using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Kentops.Bff.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Kentops.Bff.Webhooks;

/// <summary>
/// Secrets of the two webhook receivers. Env names: Webhooks__GiteaSecret, Webhooks__ArgoSecret (from a Kubernetes Secret).
/// An empty value means "not configured": the receiver answers 503 outside Development and accepts unsigned requests
/// in Development only. The values are never logged.
/// </summary>
public sealed class WebhookOptions
{
    public const string SectionName = "Webhooks";
    public const string GiteaSignatureHeader = "X-Gitea-Signature";
    public const string GiteaEventHeader = "X-Gitea-Event";
    public const string GiteaDeliveryHeader = "X-Gitea-Delivery";
    public const string ArgoSecretHeader = "X-KentOps-Webhook-Secret";
    public const int MaxBodyBytes = 256 * 1024;

    public string GiteaSecret { get; set; } = string.Empty;
    public string ArgoSecret { get; set; } = string.Empty;
}

/// <summary>Gitea signature check: X-Gitea-Signature is the lowercase hex HMAC-SHA256 of the raw request body.</summary>
public static class GiteaSignature
{
    public static string Compute(string secret, ReadOnlySpan<byte> body) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body));

    /// <summary>Constant-time comparison of the provided hex digest with the digest of the raw body.</summary>
    public static bool IsValid(string secret, ReadOnlySpan<byte> body, string? provided)
    {
        if (string.IsNullOrWhiteSpace(provided))
        {
            return false;
        }
        var expected = Encoding.UTF8.GetBytes(Compute(secret, body));
        var actual = Encoding.UTF8.GetBytes(provided.Trim().ToLowerInvariant());
        return System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(expected, actual);
    }
}

/// <summary>JSON settings for webhook bodies. The payload records map their snake_case / camelCase names explicitly.</summary>
public static class WebhookJson
{
    public static JsonSerializerOptions Options { get; } = new(JsonSerializerDefaults.Web);
}

/// <summary>Result of a webhook call. Outcome: merged, closed, reopened, unchanged, duplicate, recorded or ignored.</summary>
public sealed record WebhookResultDto(string Outcome, string? Reason = null);

public static class WebhookRegistration
{
    public static IServiceCollection AddKentOpsWebhooks(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<WebhookOptions>(configuration.GetSection(WebhookOptions.SectionName));
        services.AddScoped<GiteaWebhookService>();
        services.AddScoped<ArgoCdWebhookService>();
        return services;
    }
}
