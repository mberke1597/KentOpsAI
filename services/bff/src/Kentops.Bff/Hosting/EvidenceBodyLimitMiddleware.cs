using Microsoft.AspNetCore.Http.Features;

namespace Kentops.Bff.Hosting;

/// <summary>
/// Caps the body of POST /internal/incidents/{id}/evidence at 64 KB. A declared Content-Length above the cap is answered
/// with 413 before the body is read; for chunked requests the Kestrel body-size feature is lowered to the same cap, so
/// Kestrel rejects the read. Runs before routing, so it matches the path shape directly.
/// </summary>
public sealed class EvidenceBodyLimitMiddleware(RequestDelegate next)
{
    public const long MaxBodyBytes = 64 * 1024;

    public async Task InvokeAsync(HttpContext context)
    {
        if (IsEvidencePost(context.Request))
        {
            var limit = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (limit is { IsReadOnly: false })
            {
                limit.MaxRequestBodySize = MaxBodyBytes;
            }

            if (context.Request.ContentLength is { } length && length > MaxBodyBytes)
            {
                context.Response.Clear();
                await Results.Problem(
                    statusCode: StatusCodes.Status413PayloadTooLarge,
                    title: "Payload too large",
                    detail: $"The evidence body must be at most {MaxBodyBytes} bytes.").ExecuteAsync(context);
                return;
            }
        }

        await next(context);
    }

    internal static bool IsEvidencePost(HttpRequest request)
    {
        if (!HttpMethods.IsPost(request.Method))
        {
            return false;
        }
        var segments = request.Path.Value?.Split('/', StringSplitOptions.RemoveEmptyEntries) ?? [];
        return segments.Length == 4
            && segments[0].Equals("internal", StringComparison.OrdinalIgnoreCase)
            && segments[1].Equals("incidents", StringComparison.OrdinalIgnoreCase)
            && Guid.TryParse(segments[2], out _)
            && segments[3].Equals("evidence", StringComparison.OrdinalIgnoreCase);
    }
}
