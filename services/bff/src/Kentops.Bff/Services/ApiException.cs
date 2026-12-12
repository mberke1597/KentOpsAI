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
}

/// <summary>Converts <see cref="ApiException"/> to problem+json; other exceptions are left to the default 500 handler.</summary>
public sealed class ApiExceptionHandler : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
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
