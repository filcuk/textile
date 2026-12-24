using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Textile.Core;

public static class RequestReader
{
    public static async Task<T> ReadBodyAsync<T>(this HttpRequest request, JsonTypeInfo<T> type)
        where T : class
    {
        try
        {
            return await JsonSerializer.DeserializeAsync(request.Body, type, request.HttpContext.RequestAborted)
                ?? throw ApiException.BadRequest("InvalidRequest", "A JSON object is required.");
        }
        catch (JsonException error)
        {
            throw ApiException.BadRequest("InvalidRequest", $"The request body is not valid: {error.Message}");
        }
    }

    /// <summary>Reads a body the caller may leave out.</summary>
    public static async Task<T?> ReadOptionalBodyAsync<T>(this HttpRequest request, JsonTypeInfo<T> type)
        where T : class
    {
        using var buffer = new MemoryStream();
        await request.Body.CopyToAsync(buffer, request.HttpContext.RequestAborted);
        if (buffer.Length == 0)
        {
            return null;
        }

        buffer.Position = 0;
        request.Body = buffer;
        return await request.ReadBodyAsync(type);
    }

    public static string ParseId(string value, string name) =>
        Guid.TryParse(value, out var id)
            ? id.ToString()
            : throw ApiException.BadRequest("InvalidParameter", $"{name} must be a GUID.");

    public static string? ParseOptionalId(string? value, string name) =>
        string.IsNullOrEmpty(value) ? null : ParseId(value, name);

    public static string RequireName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw ApiException.BadRequest("InvalidRequest", "displayName is required.");
        }

        CheckLength(value, 256, "displayName");
        return value;
    }

    public static void CheckLength(string? value, int max, string name)
    {
        if (value?.Length > max)
        {
            throw ApiException.BadRequest("InvalidRequest", $"{name} cannot exceed {max} characters.");
        }
    }

    /// <summary>Refuses a query option whose effect textile would otherwise silently drop.</summary>
    public static void RefuseQuery(this HttpRequest request, string name)
    {
        if (request.Query.TryGetValue(name, out var value) && !string.IsNullOrEmpty(value)
            && !string.Equals(value, "false", StringComparison.OrdinalIgnoreCase))
        {
            throw ApiException.NotEmulated($"the '{name}' query option");
        }
    }
}
