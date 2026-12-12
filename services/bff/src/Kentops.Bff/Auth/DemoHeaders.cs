using Microsoft.AspNetCore.Http;

namespace Kentops.Bff.Auth;

/// <summary>
/// Demo identity of the web UI: X-KentOps-Role (yonetici | operator) and X-KentOps-Team. There is no real auth in v0/v1;
/// the values are recorded in audit_log and as the actor of operator feedback and chat messages.
/// </summary>
public static class DemoHeaders
{
    public const string RoleHeader = "X-KentOps-Role";
    public const string TeamHeader = "X-KentOps-Team";
    private const string Missing = "-";

    /// <summary>"role/team" with "-" for a missing header. Values are trimmed; the caller truncates to its column length.</summary>
    public static string Actor(IHeaderDictionary headers)
    {
        var role = Value(headers, RoleHeader);
        var team = Value(headers, TeamHeader);
        return $"{role ?? Missing}/{team ?? Missing}";
    }

    public static string? Value(IHeaderDictionary headers, string name)
    {
        var raw = headers[name].ToString().Trim();
        return raw.Length == 0 ? null : raw;
    }

    public static string Truncate(string value, int maxLength) =>
        value.Length > maxLength ? value[..maxLength] : value;
}
