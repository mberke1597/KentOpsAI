using System.Text.Json.Serialization;

namespace Kentops.Bff.Webhooks;

/// <summary>Gitea `pull_request` event: the fields the BFF reads (contracts/internal-api.openapi.yaml, GiteaWebhook).</summary>
public sealed record GiteaWebhookPayload(
    [property: JsonPropertyName("action")] string? Action,
    [property: JsonPropertyName("pull_request")] GiteaPullRequest? PullRequest,
    [property: JsonPropertyName("repository")] GiteaRepository? Repository);

public sealed record GiteaPullRequest(
    [property: JsonPropertyName("number")] int Number,
    [property: JsonPropertyName("html_url")] string? HtmlUrl,
    [property: JsonPropertyName("state")] string? State,
    [property: JsonPropertyName("merged")] bool Merged,
    [property: JsonPropertyName("merged_by")] GiteaUser? MergedBy,
    [property: JsonPropertyName("merged_at")] DateTimeOffset? MergedAt = null);

public sealed record GiteaUser([property: JsonPropertyName("login")] string? Login);

public sealed record GiteaRepository([property: JsonPropertyName("full_name")] string? FullName);

/// <summary>Argo CD notifications webhook body (contracts/internal-api.openapi.yaml, ArgoCdWebhook).</summary>
public sealed record ArgoCdNotification(
    [property: JsonPropertyName("event")] string? Event,
    [property: JsonPropertyName("app")] string? App,
    [property: JsonPropertyName("revision")] string? Revision,
    [property: JsonPropertyName("imageTag")] string? ImageTag,
    [property: JsonPropertyName("health")] string? Health,
    [property: JsonPropertyName("syncedAt")] DateTimeOffset? SyncedAt);
