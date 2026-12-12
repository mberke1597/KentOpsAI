using Kentops.Bff.Contracts;
using Kentops.Bff.Domain.Events;
using Kentops.Bff.Domain.Model;
using Kentops.Bff.Domain.Rules;
using Kentops.Bff.Infrastructure.Messaging;
using Kentops.Bff.Infrastructure.Persistence;
using Kentops.Bff.Webhooks;
using Microsoft.EntityFrameworkCore;

namespace Kentops.Bff.Services;

/// <summary>
/// Applies Gitea pull_request events to fix_prs (contracts/gitea-pr.md, step 2).
/// Only repo ibb/city-manifests is processed and only PRs registered by the agent (POST /fix-prs) are known; any other PR is
/// ignored with 202. State changes:
///   opened / reopened  -> open (a closed PR is reopened; no event)
///   closed + merged    -> merged, approver = merged_by.login; incident moves open/analyzing -> mitigating; fixpr.merged
///   closed, not merged -> closed (no event; the contract defines no event for it)
/// merged_at and merged_by.login are stored on fix_prs (merged_at, approver) and used by /bff/fix-prs and the KPIs.
/// Idempotent by state: a merge for a PR that is already merged (or a close for a closed PR) changes nothing and publishes
/// nothing, so replayed deliveries are harmless. The X-Gitea-Delivery id is logged by the caller, not stored.
/// Events go through the outbox in the same SaveChanges as the state change.
/// </summary>
public sealed class GiteaWebhookService(KentOpsDbContext db, TimeProvider clock)
{
    public const string ProcessedRepo = "ibb/city-manifests";
    public const string PullRequestEvent = "pull_request";

    public async Task<WebhookResultDto> HandlePullRequestAsync(GiteaWebhookPayload payload, CancellationToken cancellationToken)
    {
        var errors = new ErrorBag();
        var repo = payload.Repository?.FullName?.Trim();
        var pr = payload.PullRequest;
        if (pr is null)
        {
            errors.Add("pull_request", "pull_request is required.");
        }
        else if (pr.Number < 1)
        {
            errors.Add("pull_request.number", "number is required and must be 1 or higher.");
        }
        if (string.IsNullOrWhiteSpace(payload.Action))
        {
            errors.Add("action", "action is required.");
        }
        FieldChecks.ThrowIfInvalid(errors);

        if (!string.Equals(repo, ProcessedRepo, StringComparison.Ordinal))
        {
            return new WebhookResultDto("ignored", "other_repository");
        }

        var fixPr = await db.FixPrs.FirstOrDefaultAsync(f => f.Repo == repo && f.Number == pr!.Number, cancellationToken);
        if (fixPr is null)
        {
            return new WebhookResultDto("ignored", "unknown_pr");
        }

        switch (payload.Action!.Trim().ToLowerInvariant())
        {
            case "opened":
            case "reopened":
                return await ReopenAsync(fixPr, cancellationToken);
            case "closed" when pr!.Merged:
                return await MergeAsync(fixPr, pr.MergedBy?.Login?.Trim(), pr.MergedAt, cancellationToken);
            case "closed":
                return await CloseAsync(fixPr, cancellationToken);
            default:
                return new WebhookResultDto("ignored", "unsupported_action");
        }
    }

    private async Task<WebhookResultDto> ReopenAsync(FixPr fixPr, CancellationToken cancellationToken)
    {
        if (fixPr.Status != FixPrStatus.Closed)
        {
            return new WebhookResultDto("unchanged");
        }
        fixPr.Status = FixPrStatus.Open;
        fixPr.UpdatedAt = clock.GetUtcNow();
        await db.SaveChangesAsync(cancellationToken);
        return new WebhookResultDto("reopened");
    }

    private async Task<WebhookResultDto> CloseAsync(FixPr fixPr, CancellationToken cancellationToken)
    {
        if (fixPr.Status != FixPrStatus.Open)
        {
            return new WebhookResultDto("unchanged", fixPr.Status == FixPrStatus.Merged ? "already_merged" : "already_closed");
        }
        var now = clock.GetUtcNow();
        fixPr.Status = FixPrStatus.Closed;
        fixPr.UpdatedAt = now;
        // An open PR blocks auto-resolution; with it gone the incident may now be resolvable.
        var incident = await db.Incidents.FirstOrDefaultAsync(i => i.Id == fixPr.IncidentId, cancellationToken);
        if (incident is not null)
        {
            await new IncidentResolver(db).TryResolveAsync(incident, now, syncJustRecorded: false, cancellationToken);
        }
        await db.SaveChangesAsync(cancellationToken);
        return new WebhookResultDto("closed");
    }

    private async Task<WebhookResultDto> MergeAsync(FixPr fixPr, string? approver, DateTimeOffset? mergedAt, CancellationToken cancellationToken)
    {
        if (fixPr.Status == FixPrStatus.Merged)
        {
            return new WebhookResultDto("unchanged", "already_merged");
        }

        var incident = await db.Incidents.FirstOrDefaultAsync(i => i.Id == fixPr.IncidentId, cancellationToken);
        if (incident is null)
        {
            return new WebhookResultDto("ignored", "incident_missing");
        }

        var now = clock.GetUtcNow();
        fixPr.Status = FixPrStatus.Merged;
        fixPr.UpdatedAt = now;
        // Gitea's merged_at when present, else the arrival time. Never later than now (clock skew between Gitea and the BFF).
        fixPr.MergedAt = mergedAt is { } m && m <= now ? m.ToUniversalTime() : now;
        fixPr.Approver = string.IsNullOrWhiteSpace(approver) ? null : approver;

        if (incident.Status is IncidentStatus.Open or IncidentStatus.Analyzing
            && IncidentStatusRules.CanTransition(incident.Status, IncidentStatus.Mitigating))
        {
            incident.Status = IncidentStatus.Mitigating;
        }
        incident.Touch(now);

        db.Outbox.Add(OutboxMessageFactory.Create(
            StreamNames.IncidentsEvents,
            StreamSchemas.IncidentEvent,
            StreamSchemas.FixPrMerged,
            IncidentEventV1.From(incident) with
            {
                FixPr = new FixPrBlock(fixPr.Number, fixPr.Url, "merged", string.IsNullOrEmpty(approver) ? null : approver),
            },
            now));
        await db.SaveChangesAsync(cancellationToken);
        return new WebhookResultDto("merged");
    }
}
