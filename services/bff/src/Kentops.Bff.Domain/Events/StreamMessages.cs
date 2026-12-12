using Kentops.Bff.Domain.Model;

namespace Kentops.Bff.Domain.Events;

/// <summary>Stream names (contracts/streams.md).</summary>
public static class StreamNames
{
    public const string AlertsIn = "alerts.in";
    public const string IncidentsEvents = "incidents.events";
    public const string AgentTasks = "agent.tasks";
    /// <summary>The single field every stream message carries.</summary>
    public const string DataField = "data";
    public const int MaxLength = 10000;
}

/// <summary>Schema and type identifiers used in the streams envelope.</summary>
public static class StreamSchemas
{
    public const string Alert = "kentops.alert.v1";
    public const string IncidentEvent = "kentops.incident-event.v1";

    public const string AlertFiring = "alert.firing";
    public const string AlertResolved = "alert.resolved";
    public const string IncidentCreated = "incident.created";
    public const string IncidentUpdated = "incident.updated";
    public const string AnalysisReady = "analysis.ready";
    public const string IncidentResolved = "incident.resolved";
    public const string SuggestionReady = "suggestion.ready";
    public const string FixPrOpened = "fixpr.opened";
    public const string FixPrMerged = "fixpr.merged";
    public const string SyncCompleted = "sync.completed";
    public const string ChatMessage = "chat.message";
}

/// <summary>Streams envelope (contracts/schemas/streams-envelope.json). Serialized into the single `data` field.</summary>
public sealed record StreamEnvelope<TPayload>(
    string Schema,
    Guid Id,
    DateTimeOffset Ts,
    string Type,
    TPayload Payload);

/// <summary>Payload of alerts.in messages (contracts/schemas/alert.v1.json).</summary>
public sealed record AlertV1(
    Guid AlertId,
    string Fingerprint,
    AlertStatus Status,
    string Alertname,
    string Service,
    string Team,
    Severity Severity,
    DateTimeOffset StartsAt,
    DateTimeOffset? EndsAt,
    IReadOnlyDictionary<string, string> Labels,
    IReadOnlyDictionary<string, string> Annotations,
    double? Value)
{
    public static AlertV1 From(Alert alert) => new(
        alert.Id,
        alert.Fingerprint,
        alert.Status,
        alert.Alertname,
        alert.Service,
        alert.Team,
        alert.Severity,
        alert.StartsAt,
        alert.EndsAt,
        alert.Labels,
        alert.Annotations,
        alert.Value);
}

/// <summary>Analysis block of an analysis.ready event (contracts/schemas/incident-event.v1.json).</summary>
public sealed record AnalysisBlock(Guid AnalysisId, string PlainSummaryTr, double Confidence, bool NeedsReview)
{
    public static AnalysisBlock From(Analysis analysis) =>
        new(analysis.Id, analysis.PlainSummaryTr, analysis.Confidence, analysis.NeedsReview);
}

/// <summary>Suggestion block of a suggestion.ready event (contracts/schemas/incident-event.v1.json).</summary>
public sealed record SuggestionBlock(Guid SuggestionId, int StepCount, IReadOnlyList<string>? SimilarSkillCardIds);

/// <summary>Fix PR block of a fixpr.opened event. State is the public value ("waiting" for a stored open PR).</summary>
public sealed record FixPrBlock(int Number, string Url, string State, string? Approver = null);

/// <summary>Sync block of a sync.completed event (contracts/schemas/incident-event.v1.json, `sync`).</summary>
public sealed record SyncBlock(string App, string Revision, string? Health);

/// <summary>Chat block of a chat.message event.</summary>
public sealed record ChatMessageBlock(
    string SessionId,
    string MessageId,
    string Text,
    string? Model,
    int? Tokens,
    int? LatencyMs);

/// <summary>
/// Payload of incidents.events messages (contracts/schemas/incident-event.v1.json). The base fields are always set; at
/// most one optional section is set for a given event type (the others stay null and are omitted from the JSON).
/// </summary>
public sealed record IncidentEventV1(
    Guid IncidentId,
    int Number,
    IncidentStatus Status,
    string Title,
    string Team,
    IReadOnlyList<string> Services,
    Severity Severity,
    DateTimeOffset UpdatedAt,
    AnalysisBlock? Analysis,
    SuggestionBlock? Suggestion = null,
    FixPrBlock? FixPr = null,
    ChatMessageBlock? ChatMessage = null,
    SyncBlock? Sync = null)
{
    public static IncidentEventV1 From(Incident incident, Analysis? analysis = null) => new(
        incident.Id,
        incident.Number,
        incident.Status,
        incident.Title,
        incident.Team,
        incident.Services,
        incident.Severity,
        incident.UpdatedAt,
        analysis is null ? null : AnalysisBlock.From(analysis));
}
