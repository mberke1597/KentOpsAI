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
