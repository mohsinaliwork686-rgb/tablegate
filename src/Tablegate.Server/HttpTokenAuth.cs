using System.Security.Cryptography;
using System.Text;

namespace Tablegate.Server;

/// <summary>
/// Every HTTP request but the health check must carry "Authorization: Bearer &lt;token&gt;". The token is
/// compared as SHA-256 hashes in constant time, so neither its length nor its prefix leaks through timing.
/// </summary>
public static class HttpTokenAuth
{
    public const int MinimumLength = 24;

    public static void Validate(string? token)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Trim().Length < MinimumLength)
        {
            throw new InvalidOperationException(
                $"Tablegate:HttpToken must be set to a random value of at least {MinimumLength} characters before tablegate serves HTTP.");
        }
    }

    public static IApplicationBuilder UseBearerToken(this IApplicationBuilder app, string token, PathString open)
    {
        var expected = SHA256.HashData(Encoding.UTF8.GetBytes(token.Trim()));
        return app.Use(async (context, next) =>
        {
            if (context.Request.Path.Equals(open, StringComparison.Ordinal) || IsAuthorised(context.Request.Headers.Authorization.ToString(), expected))
            {
                await next(context);
                return;
            }

            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.Headers.WWWAuthenticate = "Bearer";
            await context.Response.WriteAsync("A bearer token is required.");
        });
    }

    private static bool IsAuthorised(string header, byte[] expected)
    {
        const string scheme = "Bearer ";
        var presented = header.StartsWith(scheme, StringComparison.OrdinalIgnoreCase) ? header[scheme.Length..].Trim() : "";
        return CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(presented)), expected);
    }
}
