using Kentops.Bff.Domain.Model;

namespace Kentops.Bff.Services;

/// <summary>Parses the ?status= query value (case-insensitive, contract values only). Invalid values are a 400.</summary>
public static class StatusFilter
{
    public static IncidentStatus? Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var text = raw.Trim();
        if (!char.IsLetter(text[0])
            || !Enum.TryParse<IncidentStatus>(text, ignoreCase: true, out var status)
            || !Enum.IsDefined(status))
        {
            throw ApiException.Validation(new Dictionary<string, string[]>
            {
                ["status"] = ["status must be one of open, analyzing, mitigating, resolved."],
            });
        }

        return status;
    }
}
