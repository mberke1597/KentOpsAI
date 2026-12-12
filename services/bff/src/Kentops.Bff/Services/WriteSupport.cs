namespace Kentops.Bff.Services;

/// <summary>
/// Result of an idempotent write. Created is false when the X-Idempotency-Key was seen before: Value is the stored
/// representation, nothing was written and no event was published (the endpoint answers 200).
/// </summary>
public sealed record WriteResult<T>(T Value, bool Created);

/// <summary>
/// Builds the stored idempotency key from the endpoint scope and the client's X-Idempotency-Key header. The scope keeps
/// keys of different endpoints (and different incidents) apart, so the unique index on the column is per table.
/// </summary>
public static class IdempotencyKeys
{
    public const int MaxClientLength = 200;

    /// <summary>Returns null when the header is absent or blank. Throws a 400 when the value is too long.</summary>
    public static string? Build(string scope, string? header)
    {
        var value = header?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            return null;
        }
        if (value.Length > MaxClientLength)
        {
            throw ApiException.Validation(new Dictionary<string, string[]>
            {
                ["X-Idempotency-Key"] = [$"header must be at most {MaxClientLength} characters."],
            });
        }
        return scope + ":" + value;
    }
}

/// <summary>Shared field checks for /internal write bodies.</summary>
public static class FieldChecks
{
    /// <summary>Adds an error when the value is null, blank or longer than <paramref name="maxLength"/>.</summary>
    public static void Required(ErrorBag errors, string field, string? value, int maxLength = 4000)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            errors.Add(field, $"{field} is required.");
        }
        else if (value.Length > maxLength)
        {
            errors.Add(field, $"{field} must be at most {maxLength} characters.");
        }
    }

    /// <summary>Throws the 400 validation problem when any error was collected.</summary>
    public static void ThrowIfInvalid(ErrorBag errors)
    {
        if (errors.HasErrors)
        {
            throw ApiException.Validation(errors.ToDictionary());
        }
    }
}
