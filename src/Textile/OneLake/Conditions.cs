using System.Globalization;
using Textile.Core;

namespace Textile.OneLake;

/// <summary>Request headers that make a call depend on the state of a file.</summary>
public static class Conditions
{
    /// <summary>Returns false if the caller already has this version, which is not an error for reading calls.</summary>
    public static bool Check(HttpRequest request, StoredFile? file, bool reading = false, string prefix = "")
    {
        var match = request.Headers[$"{prefix}If-Match"].ToString();
        var noneMatch = request.Headers[$"{prefix}If-None-Match"].ToString();
        if (match.Length > 0 && (file is null || !Matches(match, file)))
        {
            throw Failed(prefix);
        }

        if (noneMatch.Length > 0 && file is not null && Matches(noneMatch, file))
        {
            return reading
                ? false
                : throw (noneMatch.Trim() == "*" && prefix.Length == 0
                    ? ApiException.Conflict("PathAlreadyExists", "The specified path already exists.")
                    : Failed(prefix));
        }

        if (file is null)
        {
            return true;
        }

        // The headers have whole seconds.
        var modified = new DateTimeOffset(file.ModifiedAt.UtcTicks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, TimeSpan.Zero);
        if (Time(request, $"{prefix}If-Unmodified-Since") is { } unmodified && modified > unmodified)
        {
            throw Failed(prefix);
        }

        if (Time(request, $"{prefix}If-Modified-Since") is { } since && modified <= since)
        {
            return reading ? false : throw Failed(prefix);
        }

        return true;
    }

    private static bool Matches(string header, StoredFile file) =>
        header.Split(',', StringSplitOptions.TrimEntries).Any(tag => tag == "*" || tag.Trim('"') == file.ETag);

    private static DateTimeOffset? Time(HttpRequest request, string name)
    {
        var text = request.Headers[name].ToString();
        return text.Length == 0
            ? null
            : DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time)
                ? time
                : throw ApiException.BadRequest("InvalidHeaderValue", $"{name} is not a valid time.");
    }

    private static ApiException Failed(string prefix) => prefix.Length == 0
        ? new ApiException(412, "ConditionNotMet", "The condition specified using HTTP conditional header(s) is not met.")
        : new ApiException(412, "SourceConditionNotMet", "The source condition specified using HTTP conditional header(s) is not met.");
}
