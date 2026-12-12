using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace Kentops.Bff.Auth;

/// <summary>Configuration for /internal. An empty Token disables the check (dev only).</summary>
public sealed class InternalOptions
{
    public const string SectionName = "Internal";
    public const string TokenHeader = "X-KentOps-Internal-Token";
    public const string AgentHeader = "X-KentOps-Agent";

    public string Token { get; set; } = string.Empty;
}

/// <summary>Requires X-KentOps-Internal-Token to match Internal:Token (constant-time compare) when a token is configured.</summary>
public sealed class InternalTokenFilter(IOptions<InternalOptions> options) : IEndpointFilter
{
    public ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var expected = options.Value.Token;
        if (string.IsNullOrEmpty(expected))
        {
            return next(context);
        }

        var provided = context.HttpContext.Request.Headers[InternalOptions.TokenHeader].ToString();
        if (!TokenComparer.Matches(provided, expected))
        {
            return ValueTask.FromResult<object?>(Results.Problem(
                statusCode: StatusCodes.Status401Unauthorized,
                title: "Unauthorized",
                detail: $"Missing or invalid {InternalOptions.TokenHeader} header."));
        }

        return next(context);
    }
}

public static class TokenComparer
{
    /// <summary>Compares SHA-256 digests in constant time, so neither the content nor the length of the secret leaks through timing.</summary>
    public static bool Matches(string provided, string expected)
    {
        var a = SHA256.HashData(Encoding.UTF8.GetBytes(provided));
        var b = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
        return CryptographicOperations.FixedTimeEquals(a, b);
    }
}
