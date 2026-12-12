using System.Text.Json.Serialization;

namespace Kentops.Bff.Domain.Model;

/// <summary>Severity as defined in contracts/schemas/alert.v1.json. Ordinal order is used for "max severity".</summary>
public enum Severity
{
    Info = 0,
    Warning = 1,
    Critical = 2,
}

/// <summary>Incident lifecycle (internal-api.openapi.yaml, IncidentStatus).</summary>
public enum IncidentStatus
{
    Open,
    Analyzing,
    Mitigating,
    Resolved,
}

/// <summary>Alert status (alert.v1 and the Alertmanager webhook).</summary>
public enum AlertStatus
{
    Firing,
    Resolved,
}

/// <summary>Service type as defined in contracts/schemas/topology.schema.json.</summary>
public enum ServiceType
{
    Web,
    Api,
    Db,
    Worker,
    Gateway,
}

/// <summary>Deployment source (internal-api.openapi.yaml, CreateDeployment).</summary>
public enum DeploymentSource
{
    Argocd,
    Chaos,
    Manual,
}

/// <summary>Evidence kind (internal-api.openapi.yaml, EvidenceKind). Wire values are snake_case.</summary>
public enum EvidenceKind
{
    [JsonStringEnumMemberName("log")]
    Log,

    [JsonStringEnumMemberName("metric")]
    Metric,

    [JsonStringEnumMemberName("deploy")]
    Deploy,

    [JsonStringEnumMemberName("trace")]
    Trace,

    [JsonStringEnumMemberName("infra_event")]
    InfraEvent,

    [JsonStringEnumMemberName("change_event")]
    ChangeEvent,

    [JsonStringEnumMemberName("past_incident")]
    PastIncident,
}

/// <summary>Fix PR kind (CreateFixPr.kind).</summary>
public enum FixPrKind
{
    [JsonStringEnumMemberName("image_revert")]
    ImageRevert,

    [JsonStringEnumMemberName("config_change")]
    ConfigChange,
}

/// <summary>Stored fix PR status. The public API shows Open as "waiting" (internal-api.openapi.yaml mapping notes).</summary>
public enum FixPrStatus
{
    Open,
    Merged,
    Closed,
}

/// <summary>Agent run outcome (CreateAgentRun.outcome).</summary>
public enum AgentOutcome
{
    [JsonStringEnumMemberName("success")]
    Success,

    [JsonStringEnumMemberName("failure")]
    Failure,

    [JsonStringEnumMemberName("needs_review")]
    NeedsReview,
}
