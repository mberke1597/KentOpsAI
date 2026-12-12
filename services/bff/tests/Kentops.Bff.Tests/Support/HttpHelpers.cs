using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Kentops.Bff.Auth;
using Kentops.Bff.Domain.Json;

namespace Kentops.Bff.Tests.Support;

/// <summary>HTTP helpers. Requests use the production JSON conventions (lowercase enums, UTC timestamps).</summary>
/// <summary>Body of POST /internal/incidents/{id}/analysis (camelCase on the wire).</summary>
public sealed record AnalysisRequest(
    string Hypothesis,
    string PlainSummaryTr,
    double Confidence,
    bool NeedsReview,
    string[] EvidenceIds,
    string Model,
    string? AgentRunId);

public static class HttpHelpers
{
    public static JsonContent Body(object value) => JsonContent.Create(value, options: KentOpsJson.Http);

    public static async Task<JsonElement> JsonAsync(this HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    public static HttpRequestMessage WithAgent(this HttpRequestMessage request, string agent)
    {
        request.Headers.Add(InternalOptions.AgentHeader, agent);
        return request;
    }

    public static HttpRequestMessage WithToken(this HttpRequestMessage request, string token)
    {
        request.Headers.Add(InternalOptions.TokenHeader, token);
        return request;
    }

    /// <summary>Alertmanager v4 webhook body with one alert.</summary>
    public static object AlertmanagerBody(
        string status,
        string fingerprint,
        string startsAt,
        string? endsAt = null,
        string service = "odeme-api",
        string severity = "critical",
        string team = "odeme")
    {
        return new
        {
            version = "4",
            status,
            receiver = "kentops-bff",
            groupKey = "{}:{alertname=\"OdemeDbPoolSaturation\"}",
            alerts = new object[]
            {
                new
                {
                    status,
                    labels = new Dictionary<string, string>
                    {
                        ["alertname"] = "OdemeDbPoolSaturation",
                        ["service"] = service,
                        ["team"] = team,
                        ["severity"] = severity,
                        ["service_type"] = "api",
                    },
                    annotations = new Dictionary<string, string>
                    {
                        ["summary"] = "Ödeme API veritabanı bağlantı havuzu doldu",
                        ["runbook_id"] = "RB-ODEME-001",
                    },
                    startsAt,
                    endsAt = endsAt ?? "0001-01-01T00:00:00Z",
                    generatorURL = "http://prometheus/graph",
                    fingerprint,
                },
            },
        };
    }

    public static bool IsProblemJson(HttpResponseMessage response) =>
        response.Content.Headers.ContentType?.MediaType == "application/problem+json";

    public static Guid GuidOf(JsonElement element, string property) => Guid.Parse(element.GetProperty(property).GetString()!);

    public static HttpStatusCode Status(this HttpResponseMessage response) => response.StatusCode;
}
