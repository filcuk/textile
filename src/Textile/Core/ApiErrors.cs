namespace Textile.Core;

/// <summary>Error body in the Fabric REST API shape.</summary>
public sealed record ApiError(string RequestId, string ErrorCode, string Message);

public static class ApiErrors
{
    public const string NotEmulatedCode = "TextileNotEmulated";

    /// <summary>Unknown routes fail loudly instead of faking success.</summary>
    public static IResult NotEmulated(HttpContext context)
    {
        var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Textile.NotEmulated");
        logger.LogWarning("Not emulated: {Method} {Path}", context.Request.Method, context.Request.Path);

        return Results.Json(
            new ApiError(
                Guid.NewGuid().ToString(),
                NotEmulatedCode,
                $"textile does not emulate {context.Request.Method} {context.Request.Path}."),
            TextileJsonContext.Default.ApiError,
            statusCode: StatusCodes.Status501NotImplemented);
    }
}
