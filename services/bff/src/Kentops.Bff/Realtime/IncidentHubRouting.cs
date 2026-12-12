using System.Text.Json;

namespace Kentops.Bff.Realtime;

/// <summary>
/// What the hub sends for one incidents.events envelope: the typed method (null when the type has none), the groups it
/// goes to, and the resources whose REST state may have changed (resourceChanged candidates, before debouncing).
/// </summary>
public sealed record HubPlan(
    string EventType,
    string? TypedMethod,
    IReadOnlyList<string> Groups,
    IReadOnlyList<string> Resources);

/// <summary>Pure routing rules for the hub (contracts/bff-api.openapi.yaml, x-signalr). Kept free of I/O for tests.</summary>
public static class IncidentHubRouting
{
    private static readonly IReadOnlyDictionary<string, string> TypedMethods = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["incident.created"] = "incidentCreated",
        ["incident.updated"] = "incidentUpdated",
        ["analysis.ready"] = "analysisReady",
        ["suggestion.ready"] = "suggestionReady",
        ["fixpr.opened"] = "fixPrOpened",
        ["fixpr.merged"] = "fixPrMerged",
        ["sync.completed"] = "syncCompleted",
        ["incident.resolved"] = "incidentResolved",
        ["skillcard.drafted"] = "skillCardDrafted",
        ["skillcard.approved"] = "skillCardApproved",
        ["chat.message"] = "chatMessage",
    };

    private static readonly IReadOnlyDictionary<string, string[]> ResourcesByType = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["incident.created"] = ["overview", "summary", "kpis", "alarms"],
        ["incident.updated"] = ["overview", "summary"],
        ["incident.resolved"] = ["overview", "summary", "kpis"],
        ["analysis.ready"] = ["overview", "summary", "agents"],
        ["suggestion.ready"] = ["overview", "summary"],
        ["fixpr.opened"] = ["fix-prs", "overview"],
        ["fixpr.merged"] = ["fix-prs", "overview"],
        ["sync.completed"] = ["fix-prs"],
    };

    /// <summary>Builds the plan from the envelope JSON (type and payload.incidentId / payload.team are read, the rest ignored).</summary>
    public static HubPlan Plan(JsonElement envelope)
    {
        var type = StringProperty(envelope, "type") ?? string.Empty;
        var payload = envelope.TryGetProperty("payload", out var p) && p.ValueKind == JsonValueKind.Object ? p : default;

        var groups = new List<string>(2);
        if (NormalizeGroup("incident:" + StringProperty(payload, "incidentId")) is { } incidentGroup)
        {
            groups.Add(incidentGroup);
        }
        if (NormalizeGroup("team:" + StringProperty(payload, "team")) is { } teamGroup)
        {
            groups.Add(teamGroup);
        }

        var method = TypedMethods.TryGetValue(type, out var typed) ? typed : null;
        var resources = ResourcesByType.TryGetValue(type, out var names) ? names : Array.Empty<string>();
        return new HubPlan(type, method, groups, resources);
    }

    /// <summary>
    /// Normalizes "incident:{uuid}" (lower case "D" form) or "team:{id}" (lower case, letters, digits and dashes, at most
    /// 64 characters). Returns null for anything else.
    /// </summary>
    public static string? NormalizeGroup(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var value = raw.Trim();
        var colon = value.IndexOf(':', StringComparison.Ordinal);
        if (colon <= 0 || colon == value.Length - 1)
        {
            return null;
        }

        var kind = value[..colon];
        var id = value[(colon + 1)..];
        if (kind.Equals("incident", StringComparison.OrdinalIgnoreCase))
        {
            return Guid.TryParse(id, out var incidentId) ? "incident:" + incidentId.ToString("D") : null;
        }
        if (kind.Equals("team", StringComparison.OrdinalIgnoreCase))
        {
            var team = id.ToLowerInvariant();
            return IsTeamId(team) ? "team:" + team : null;
        }
        return null;
    }

    private static bool IsTeamId(string team)
    {
        if (team.Length is 0 or > 64 || team[0] == '-')
        {
            return false;
        }
        foreach (var c in team)
        {
            if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-'))
            {
                return false;
            }
        }
        return true;
    }

    private static string? StringProperty(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
}
