using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;

namespace Kentops.Bff.Services;

/// <summary>An error that maps to an RFC 7807 problem response (400 with Errors, 404, ...).</summary>
public sealed class ApiException(int statusCode, string title, string? detail = null, IDictionary<string, string[]>? errors = null)
    : Exception(title)
{
    public string Title => Message;
    public int StatusCode { get; } = statusCode;
    public string? Detail { get; } = detail;
    public IDictionary<string, string[]>? Errors { get; } = errors;

    public static ApiException NotFound(string what) => new(StatusCodes.Status404NotFound, "Not found", $"{what} not found.");

    public static ApiException Validation(IDictionary<string, string[]> errors) =>
        new(StatusCodes.Status400BadRequest, "Validation failed", "The request is invalid.", errors);

    /// <summary>A write conflicts with stored state (for example a fix PR that is already registered).</summary>
    public static ApiException Conflict(string detail) => new(StatusCodes.Status409Conflict, "Conflict", detail);

    /// <summary>The request is well formed but the domain rejects it (for example an invalid status transition).</summary>
    public static ApiException Unprocessable(string title, string detail) =>
        new(StatusCodes.Status422UnprocessableEntity, title, detail);

    /// <summary>A body or header is larger than the endpoint accepts.</summary>
    public static ApiException TooLarge(string detail) => new(StatusCodes.Status413PayloadTooLarge, "Payload too large", detail);
}

/// <summary>Converts <see cref="ApiException"/> to problem+json; other exceptions are left to the default 500 handler.</summary>
public sealed class ApiExceptionHandler : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        if (exception is BadHttpRequestException)
        {
            // Malformed JSON or an unknown enum value in a body or parameter: a client error, not a server fault.
            httpContext.Response.Clear();
            await Results.Problem(
                detail: "The request body or a parameter is malformed or has an invalid value.",
                statusCode: StatusCodes.Status400BadRequest,
                title: "Bad request").ExecuteAsync(httpContext);
            return true;
        }

        if (exception is not ApiException api)
        {
            return false;
        }

        IResult result = api.Errors is { Count: > 0 }
            ? Results.ValidationProblem(api.Errors, detail: api.Detail, statusCode: api.StatusCode)
            : Results.Problem(detail: api.Detail, statusCode: api.StatusCode, title: api.Title);

        httpContext.Response.Clear();
        await result.ExecuteAsync(httpContext);
        return true;
    }
}

/// <summary>Collects field errors before a request is accepted.</summary>
public sealed class ErrorBag
{
    private readonly Dictionary<string, List<string>> _errors = new(StringComparer.Ordinal);

    public bool HasErrors => _errors.Count > 0;

    public void Add(string field, string message)
    {
        if (!_errors.TryGetValue(field, out var list))
        {
            list = [];
            _errors[field] = list;
        }
        list.Add(message);
    }

    public Dictionary<string, string[]> ToDictionary() =>
        _errors.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray(), StringComparer.Ordinal);
}
