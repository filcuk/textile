using System.Buffers.Text;
using System.Globalization;
using System.Text;

namespace Textile.Core;

/// <summary>A page of rows plus the position to continue after, if any remain.</summary>
public sealed record Page<T>(IReadOnlyList<T> Rows, long? Next);

public static class Paging
{
    private const string Prefix = "after:";

    /// <summary>Reads the opaque token. Positions survive inserts and deletes between pages.</summary>
    public static long ReadPosition(HttpRequest request)
    {
        var token = request.Query["continuationToken"].ToString();
        if (token.Length == 0)
        {
            return 0;
        }

        try
        {
            var text = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(token));
            if (text.StartsWith(Prefix, StringComparison.Ordinal)
                && long.TryParse(text.AsSpan(Prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var position))
            {
                return position;
            }
        }
        catch (FormatException)
        {
        }

        throw ApiException.BadRequest("InvalidParameter", "continuationToken is not valid.");
    }

    public static string? Token(long? next) =>
        next is null ? null : Base64Url.EncodeToString(Encoding.UTF8.GetBytes(Prefix + next.Value.ToString(CultureInfo.InvariantCulture)));

    public static string? Uri(HttpRequest request, string? token)
    {
        if (token is null)
        {
            return null;
        }

        var query = QueryString.Create(request.Query
            .Where(pair => !pair.Key.Equals("continuationToken", StringComparison.OrdinalIgnoreCase))
            .Append(new("continuationToken", token)));
        return $"{BaseUrl(request)}{request.Path.ToUriComponent()}{query.ToUriComponent()}";
    }

    public static string BaseUrl(HttpRequest request) => $"{request.Scheme}://{request.Host.ToUriComponent()}";
}
