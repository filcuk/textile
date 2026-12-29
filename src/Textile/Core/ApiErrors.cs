using Textile.Control;
using Textile.OneLake;

namespace Textile.Core;

/// <summary>Error body in the Fabric REST API shape.</summary>
public sealed record ApiError(string RequestId, string ErrorCode, string Message);

/// <summary>Error body in the shape of the Power BI REST API, and of OneLake.</summary>
public sealed record PowerBiError(PowerBiErrorDetail Error);

public sealed record PowerBiErrorDetail(string Code, string Message);

/// <summary>An API failure; the middleware renders it in the shape of the API being called.</summary>
public sealed class ApiException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;

    public string Code { get; } = code;

    public static ApiException BadRequest(string code, string message) => new(400, code, message);

    public static ApiException NotFound(string code, string message) => new(404, code, message);

    public static ApiException Conflict(string code, string message) => new(409, code, message);

    /// <summary>A real feature that textile knows about but does not support.</summary>
    public static ApiException NotEmulated(string what) =>
        new(501, ApiErrors.NotEmulatedCode, $"textile does not emulate {what}.");
}

public static class ApiErrors
{
    public const string NotEmulatedCode = "TextileNotEmulated";

    /// <summary>Unknown routes fail loudly instead of faking success.</summary>
    public static void NotEmulated(HttpContext context) =>
        throw ApiException.NotEmulated($"{context.Request.Method} {context.Request.Path}");

    public static Task WriteAsync(HttpContext context, int status, string code, string message)
    {
        RequestLog.NoteError(context, code);
        context.Response.StatusCode = status;
        if (context.Request.Path.StartsWithSegments(OneLakeApi.Root))
        {
            return OneLakeApi.WriteErrorAsync(context, code, message);
        }

        return context.Request.Path.StartsWithSegments("/v1.0")
            ? context.Response.WriteAsJsonAsync(
                new PowerBiError(new PowerBiErrorDetail(code, message)), TextileJsonContext.Default.PowerBiError)
            : context.Response.WriteAsJsonAsync(
                new ApiError(Guid.NewGuid().ToString(), code, message), TextileJsonContext.Default.ApiError);
    }
}

public sealed class ApiErrorMiddleware(RequestDelegate next, ILogger<ApiErrorMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (ApiException error) when (!context.Response.HasStarted)
        {
            if (error.Code == ApiErrors.NotEmulatedCode)
            {
                logger.LogWarning("Not emulated: {Method} {Path}", context.Request.Method, context.Request.Path);
            }

            await ApiErrors.WriteAsync(context, error.Status, error.Code, error.Message);
        }
        catch (BadHttpRequestException error) when (!context.Response.HasStarted)
        {
            await ApiErrors.WriteAsync(context, error.StatusCode, "InvalidRequest", error.Message);
        }
        catch (Exception error) when (!context.Response.HasStarted && !context.RequestAborted.IsCancellationRequested)
        {
            logger.LogError(error, "Unhandled error in {Method} {Path}", context.Request.Method, context.Request.Path);
            await ApiErrors.WriteAsync(context, 500, "UnknownError", "textile failed unexpectedly; see its log.");
        }
    }
}
