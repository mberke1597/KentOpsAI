using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Kentops.Bff.Domain.Knowledge;

/// <summary>Stored skill card status (skill-card.schema.json, $defs/status).</summary>
public static class SkillCardStatus
{
    public const string Draft = "draft";
    public const string Approved = "approved";
    public const string Rejected = "rejected";
    public const string Superseded = "superseded";

    public static readonly string[] All = [Draft, Approved, Rejected, Superseded];
}

/// <summary>
/// Rules of skill-card.schema.json applied by the BFF at runtime. The schema is the source of truth; this mirror is
/// checked against it by the test suite (JsonSchema.Net), so the BFF needs no schema library at runtime.
/// The card is handled as a JsonNode so the stored body keeps exactly the fields the agent sent.
/// </summary>
public static partial class SkillCardRules
{
    private static readonly HashSet<string> RootKeys = new(StringComparer.Ordinal)
    {
        "id", "version", "title", "team", "serviceType", "signature", "rootCause", "fixSteps", "fixKind", "fixExample",
        "verification", "sourceIncidentId", "status", "createdBy", "approvedBy", "approvedAt", "embeddingText",
    };

    private static readonly string[] Required =
    [
        "id", "version", "title", "team", "serviceType", "signature", "rootCause", "fixSteps", "fixKind", "status", "createdBy",
    ];

    private static readonly string[] ServiceTypes = ["web", "api", "db", "worker", "gateway"];
    private static readonly string[] FixKinds = ["image_revert", "config_change", "scale", "manual"];
    private const int MaxText = 4000;

    [GeneratedRegex("^[a-z0-9][a-z0-9-]*$", RegexOptions.CultureInvariant)]
    private static partial Regex IdPattern();

    /// <summary>Returns the field errors of a card body. Empty when the body is valid.</summary>
    public static List<(string Field, string Message)> Validate(JsonNode? node)
    {
        var errors = new List<(string, string)>();
        if (node is not JsonObject obj)
        {
            errors.Add(("body", "The card must be a JSON object."));
            return errors;
        }

        foreach (var key in obj.Select(p => p.Key).Where(k => !RootKeys.Contains(k)))
        {
            errors.Add((key, $"{key} is not a known skill card field."));
        }
        foreach (var key in Required.Where(k => obj[k] is null))
        {
            errors.Add((key, $"{key} is required."));
        }

        CheckPattern(obj, "id", IdPattern(), errors);
        CheckInteger(obj, "version", 1, errors);
        CheckText(obj, "title", true, errors);
        CheckText(obj, "team", true, errors);
        CheckText(obj, "rootCause", true, errors);
        CheckText(obj, "createdBy", true, errors);
        CheckEnum(obj, "serviceType", ServiceTypes, errors);
        CheckEnum(obj, "fixKind", FixKinds, errors);
        CheckEnum(obj, "status", SkillCardStatus.All, errors);
        CheckStringArray(obj, "fixSteps", errors, minItems: 1);
        CheckStringArray(obj, "verification", errors);
        CheckNullableText(obj, "fixExample", errors);
        CheckNullableText(obj, "approvedBy", errors);
        CheckNullableText(obj, "embeddingText", errors);
        CheckNullableGuid(obj, "sourceIncidentId", errors);
        CheckNullableDate(obj, "approvedAt", errors);
        CheckSignature(obj["signature"], errors);
        return errors;
    }

    /// <summary>Text for embedding: title, symptoms and root cause, each a sentence (the example in approved.json).</summary>
    public static string BuildEmbeddingText(JsonObject card)
    {
        var parts = new List<string> { card["title"]!.GetValue<string>() };
        if (card["signature"] is JsonObject signature && signature["symptoms"] is JsonArray symptoms)
        {
            parts.AddRange(symptoms.Select(s => s!.GetValue<string>()));
        }
        parts.Add(card["rootCause"]!.GetValue<string>());
        return string.Join(' ', parts.Select(Sentence));
    }

    /// <summary>Reads the status of a card body (null when absent or not a string).</summary>
    public static string? StatusOf(JsonNode? node) => node?["status"]?.GetValue<string>();

    /// <summary>Reads the version of a card body (validated before storage, so it is always present).</summary>
    public static int VersionOf(JsonNode node) => node["version"]!.GetValue<int>();

    /// <summary>Reads the id of a card body (validated before storage, so it is always present).</summary>
    public static string IdOf(JsonNode node) => node["id"]!.GetValue<string>();

    /// <summary>Title, team, service type and author of a validated card body.</summary>
    public static string TitleOf(JsonNode node) => node["title"]!.GetValue<string>();

    public static string TeamOf(JsonNode node) => node["team"]!.GetValue<string>();

    public static string ServiceTypeOf(JsonNode node) => node["serviceType"]!.GetValue<string>();

    public static string CreatedByOf(JsonNode node) => node["createdBy"]!.GetValue<string>();

    /// <summary>Clones the body and sets the status (superseded and approved transitions keep the body in step).</summary>
    public static JsonObject WithStatus(JsonNode body, string status, string? approvedBy = null, DateTimeOffset? approvedAt = null, string? embeddingText = null)
    {
        var copy = JsonNode.Parse(body.ToJsonString())!.AsObject();
        copy["status"] = status;
        if (approvedBy is not null)
        {
            copy["approvedBy"] = approvedBy;
        }
        if (approvedAt is not null)
        {
            copy["approvedAt"] = approvedAt.Value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        }
        if (embeddingText is not null)
        {
            copy["embeddingText"] = embeddingText;
        }
        return copy;
    }

    /// <summary>Compares two bodies without the BFF-owned fields (status, approvedBy, approvedAt, embeddingText).</summary>
    public static bool SameAuthoredContent(JsonNode a, JsonNode b) => Canonical(a) == Canonical(b);

    private static string Canonical(JsonNode node)
    {
        var copy = JsonNode.Parse(node.ToJsonString())!.AsObject();
        foreach (var key in new[] { "status", "approvedBy", "approvedAt", "embeddingText" })
        {
            copy.Remove(key);
        }
        return copy.ToJsonString(new JsonSerializerOptions { WriteIndented = false });
    }

    private static string Sentence(string text)
    {
        var trimmed = text.Trim();
        return trimmed.EndsWith('.') || trimmed.EndsWith(':') || trimmed.EndsWith('!') || trimmed.EndsWith('?')
            ? trimmed
            : trimmed + ".";
    }

    private static void CheckPattern(JsonObject obj, string field, Regex pattern, List<(string, string)> errors)
    {
        if (obj[field] is not JsonValue value || value.GetValueKind() != JsonValueKind.String
            || !pattern.IsMatch(value.GetValue<string>()))
        {
            errors.Add((field, $"{field} must be a lowercase slug (a-z, 0-9, hyphen)."));
        }
    }

    private static void CheckInteger(JsonObject obj, string field, int minimum, List<(string, string)> errors)
    {
        if (obj[field] is not JsonValue value || value.GetValueKind() != JsonValueKind.Number
            || !value.TryGetValue<int>(out var number) || number < minimum)
        {
            errors.Add((field, $"{field} must be an integer of at least {minimum}."));
        }
    }

    private static void CheckText(JsonObject obj, string field, bool required, List<(string, string)> errors)
    {
        if (obj[field] is null)
        {
            return;
        }
        if (obj[field] is not JsonValue value || value.GetValueKind() != JsonValueKind.String)
        {
            errors.Add((field, $"{field} must be a string."));
            return;
        }
        var text = value.GetValue<string>();
        if (required && string.IsNullOrWhiteSpace(text))
        {
            errors.Add((field, $"{field} must not be empty."));
        }
        else if (text.Length > MaxText)
        {
            errors.Add((field, $"{field} must be at most {MaxText} characters."));
        }
    }

    private static void CheckNullableText(JsonObject obj, string field, List<(string, string)> errors)
    {
        if (obj[field] is null || obj[field] is JsonValue { } v && v.GetValueKind() == JsonValueKind.Null)
        {
            return;
        }
        CheckText(obj, field, false, errors);
    }

    private static void CheckEnum(JsonObject obj, string field, string[] allowed, List<(string, string)> errors)
    {
        if (obj[field] is null)
        {
            return;
        }
        if (obj[field] is not JsonValue value || value.GetValueKind() != JsonValueKind.String || !allowed.Contains(value.GetValue<string>()))
        {
            errors.Add((field, $"{field} must be one of: {string.Join(", ", allowed)}."));
        }
    }

    private static void CheckStringArray(JsonObject obj, string field, List<(string, string)> errors, int minItems = 0)
    {
        if (obj[field] is null)
        {
            return;
        }
        if (obj[field] is not JsonArray array)
        {
            errors.Add((field, $"{field} must be an array."));
            return;
        }
        if (array.Count < minItems)
        {
            errors.Add((field, $"{field} needs at least {minItems} item(s)."));
        }
        if (array.Any(item => item is not JsonValue v || v.GetValueKind() != JsonValueKind.String))
        {
            errors.Add((field, $"{field} must contain only strings."));
        }
    }

    private static void CheckNullableGuid(JsonObject obj, string field, List<(string, string)> errors)
    {
        if (obj[field] is null || obj[field] is JsonValue { } v && v.GetValueKind() == JsonValueKind.Null)
        {
            return;
        }
        if (obj[field] is not JsonValue value || value.GetValueKind() != JsonValueKind.String
            || !Guid.TryParse(value.GetValue<string>(), out _))
        {
            errors.Add((field, $"{field} must be a UUID or null."));
        }
    }

    private static void CheckNullableDate(JsonObject obj, string field, List<(string, string)> errors)
    {
        if (obj[field] is null || obj[field] is JsonValue { } v && v.GetValueKind() == JsonValueKind.Null)
        {
            return;
        }
        if (obj[field] is not JsonValue value || value.GetValueKind() != JsonValueKind.String
            || !DateTimeOffset.TryParse(value.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _))
        {
            errors.Add((field, $"{field} must be a date-time or null."));
        }
    }

    private static void CheckSignature(JsonNode? node, List<(string, string)> errors)
    {
        if (node is not JsonObject signature)
        {
            if (node is not null)
            {
                errors.Add(("signature", "signature must be an object."));
            }
            return;
        }
        var allowed = new[] { "symptoms", "errorPatterns", "metrics", "alertnames", "serviceTypes" };
        foreach (var key in signature.Select(p => p.Key).Where(k => !allowed.Contains(k)))
        {
            errors.Add(("signature." + key, $"signature.{key} is not a known field."));
        }
        if (signature["symptoms"] is null)
        {
            errors.Add(("signature.symptoms", "signature.symptoms is required."));
        }
        CheckStringArray(signature, "symptoms", errors, prefix: "signature.");
        CheckStringArray(signature, "errorPatterns", errors, prefix: "signature.");
        CheckStringArray(signature, "alertnames", errors, prefix: "signature.");
        if (signature["serviceTypes"] is JsonArray types && types.Any(t => t is not JsonValue v || !ServiceTypes.Contains(v.GetValue<string>())))
        {
            errors.Add(("signature.serviceTypes", $"signature.serviceTypes must be among: {string.Join(", ", ServiceTypes)}."));
        }
        if (signature["metrics"] is JsonArray metrics)
        {
            foreach (var metric in metrics)
            {
                if (metric is not JsonObject m || m["name"] is not JsonValue n || n.GetValueKind() != JsonValueKind.String
                    || m["direction"] is not JsonValue d || d.GetValueKind() != JsonValueKind.String
                    || d.GetValue<string>() is not ("up" or "down")
                    || m.Any(p => p.Key is not ("name" or "direction")))
                {
                    errors.Add(("signature.metrics", "each metric needs a name and a direction of up or down."));
                    break;
                }
            }
        }
        else if (signature["metrics"] is not null)
        {
            errors.Add(("signature.metrics", "signature.metrics must be an array."));
        }
    }

    private static void CheckStringArray(JsonObject obj, string field, List<(string, string)> errors, string prefix)
    {
        var local = new List<(string, string)>();
        CheckStringArray(obj, field, local);
        errors.AddRange(local.Select(e => (prefix + field, e.Item2)));
    }
}
