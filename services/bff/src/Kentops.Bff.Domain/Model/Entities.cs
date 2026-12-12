namespace Kentops.Bff.Domain.Model;

/// <summary>Normalized alert row (table alerts). Unique on (Fingerprint, StartsAt).</summary>
public sealed class Alert
{
    public Guid Id { get; set; }
    public string Fingerprint { get; set; } = string.Empty;
    public AlertStatus Status { get; set; }
    public string Alertname { get; set; } = string.Empty;
    public string Service { get; set; } = string.Empty;
    public string Team { get; set; } = string.Empty;
    public Severity Severity { get; set; }
    public DateTimeOffset StartsAt { get; set; }
    public DateTimeOffset? EndsAt { get; set; }
    public Dictionary<string, string> Labels { get; set; } = new();
    public Dictionary<string, string> Annotations { get; set; } = new();
    public double? Value { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }

    public List<IncidentAlert> IncidentLinks { get; set; } = new();

    /// <summary>Marks the alert resolved. Idempotent for the caller: the caller checks the current status first.</summary>
    public void Resolve(DateTimeOffset endsAt)
    {
        Status = AlertStatus.Resolved;
        EndsAt = endsAt;
    }

    public string? Summary => Annotations.TryGetValue("summary", out var s) ? s : null;
}

/// <summary>Incident row (table incidents). Number comes from the database sequence incident_number_seq.</summary>
public sealed class Incident
{
    public Guid Id { get; set; }
    public int Number { get; set; }
    public IncidentStatus Status { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Team { get; set; } = string.Empty;
    public List<string> Services { get; set; } = new();
    public Severity Severity { get; set; }
    public Correlation? Correlation { get; set; }

    /// <summary>Idempotency key (unique, nullable). See IncidentService.CreateAsync for the formula.</summary>
    public string? DedupeKey { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>Set once, when the status first becomes resolved.</summary>
    public DateTimeOffset? ResolvedAt { get; set; }

    /// <summary>First operator action on the incident (KPI: time to first operator action). Set by the /bff surface.</summary>
    public DateTimeOffset? FirstOperatorActionAt { get; set; }

    public List<IncidentAlert> Links { get; set; } = new();
    public List<Analysis> Analyses { get; set; } = new();

    public IEnumerable<Guid> AlertIds => Links.Select(l => l.AlertId);

    public void Touch(DateTimeOffset now) => UpdatedAt = now;
}

/// <summary>Many-to-many link between incidents and alerts (table incident_alerts).</summary>
public sealed class IncidentAlert
{
    public Guid IncidentId { get; set; }
    public Guid AlertId { get; set; }

    public Incident? Incident { get; set; }
    public Alert? Alert { get; set; }
}

/// <summary>Root-cause analysis stored by the monitoring agent (table analyses).</summary>
public sealed class Analysis
{
    public Guid Id { get; set; }
    public Guid IncidentId { get; set; }
    public string Hypothesis { get; set; } = string.Empty;
    public string PlainSummaryTr { get; set; } = string.Empty;
    public double Confidence { get; set; }
    public bool NeedsReview { get; set; }
    public List<string> EvidenceIds { get; set; } = new();
    public string Model { get; set; } = string.Empty;
    public string? AgentRunId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public Incident? Incident { get; set; }
}

/// <summary>One row per /internal call (table audit_log).</summary>
public sealed class AuditLogEntry
{
    public long Id { get; set; }
    public DateTimeOffset Ts { get; set; }
    public string Actor { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public int StatusCode { get; set; }
    public Guid? IncidentId { get; set; }
}

/// <summary>
/// Transactional outbox row (table outbox_messages). Written in the same SaveChanges as the domain change.
/// <see cref="Id"/> is the streams envelope id, so the stream message and the row share it. <see cref="Payload"/> is the
/// envelope JSON written to the stream `data` field. <see cref="Seq"/> (identity) gives the publish order.
/// </summary>
public sealed class OutboxMessage
{
    public long Seq { get; set; }
    public Guid Id { get; set; }
    public string Stream { get; set; } = string.Empty;
    public string Schema { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public string Payload { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
    public int Attempts { get; set; }
}

/// <summary>Correlation block of an incident (internal-api.openapi.yaml, Correlation). Stored as jsonb.</summary>
public sealed record Correlation(string Rule, int WindowSec, string? DeployId);
