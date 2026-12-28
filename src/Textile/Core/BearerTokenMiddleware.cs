using Textile.OneLake;

namespace Textile.Core;

/// <summary>Accepts any non-empty bearer token on the emulated APIs. Tokens are never logged or stored.</summary>
public sealed class BearerTokenMiddleware(RequestDelegate next)
{
    private const string Scheme = "Bearer ";

    public Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path;
        var oneLake = path.StartsWithSegments(OneLakeApi.Root);
        if (!path.StartsWithSegments("/v1") && !path.StartsWithSegments("/v1.0") && !oneLake)
        {
            return next(context);
        }

        var header = context.Request.Headers.Authorization.ToString();
        if (header.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(header[Scheme.Length..]))
        {
            return next(context);
        }

        context.Response.Headers.WWWAuthenticate = "Bearer";
        throw new ApiException(
            401, oneLake ? "NoAuthenticationInformation" : "Unauthorized", "A bearer token is required. textile accepts any non-empty value.");
    }
}
