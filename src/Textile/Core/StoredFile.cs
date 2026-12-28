namespace Textile.Core;

/// <summary>Headers that are stored with a file and returned when it is read.</summary>
public sealed record ContentHeaders(
    string? Type = null, string? Encoding = null, string? Language = null, string? Disposition = null, string? CacheControl = null, string? Md5 = null);

/// <summary>A file or folder in OneLake. The path starts at the item, such as <c>Files/sales.csv</c>.</summary>
public sealed record StoredFile(
    string ItemId,
    string Path,
    bool IsDirectory,
    long Length,
    string ETag,
    DateTimeOffset CreatedAt,
    DateTimeOffset ModifiedAt,
    ContentHeaders Headers,
    string? Properties);
