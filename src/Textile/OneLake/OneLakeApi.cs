using System.Buffers.Text;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Textile.Core;
using Textile.Fabric;

namespace Textile.OneLake;

/// <summary>Numbers and flags are text, as Azure Storage sends them.</summary>
public sealed record PathEntry(
    string Name,
    string? IsDirectory,
    string ContentLength,
    string LastModified,
    [property: JsonPropertyName("etag")] string ETag,
    string CreationTime,
    string Owner,
    string Group,
    string Permissions);

public sealed record PathList(IReadOnlyList<PathEntry> Paths);

/// <summary>
/// The Data Lake (DFS) calls of Azure Storage, as far as OneLake allows them. Microsoft's client libraries read files
/// through the Blob address, which is this one too, so reading also returns the headers of a blob.
/// </summary>
public static class OneLakeApi
{
    public const string Root = "/onelake";

    private const int MaxResults = 5000;
    private const int MaxHashedRange = 4 * 1024 * 1024;
    private const string Owner = "$superuser";
    private const string NoPermissions = "---------";

    // OneLake ignores these, and says so in its answer.
    private static readonly string[] IgnoredHeaders =
    [
        "x-ms-owner", "x-ms-group", "x-ms-permissions", "x-ms-umask", "x-ms-acl", "x-ms-acls", "x-ms-encryption-key",
        "x-ms-encryption-key-sha256", "x-ms-encryption-algorithm", "x-ms-access-tier",
    ];

    // Ignoring these without a word would change what the call means.
    private static readonly string[] RefusedHeaders =
    [
        "x-ms-lease-id", "x-ms-source-lease-id", "x-ms-lease-action", "x-ms-structured-body", "x-ms-range-get-content-crc64",
        "x-ms-expiry-option", "x-ms-expiry-time", "x-ms-encryption-context", "x-ms-encryption-scope",
    ];

    public static void MapOneLake(this IEndpointRouteBuilder routes)
    {
        const string Workspace = Root + "/{workspace}";
        const string Path = Workspace + "/{**path}";
        routes.MapGet(Workspace, GetWorkspace);
        routes.MapMethods(Workspace, ["HEAD"], GetWorkspace);
        routes.MapGet(Path, ReadAsync);
        routes.MapMethods(Path, ["HEAD"], GetProperties);
        routes.MapPut(Path, Create);
        routes.MapPatch(Path, UpdateAsync);
        routes.MapDelete(Path, Delete);
    }

    /// <summary>
    /// Writes an error. Calls to the Blob API accept XML, and expect it with the codes of that API. Without them,
    /// Microsoft's libraries fail when asked whether a file exists.
    /// </summary>
    public static Task WriteErrorAsync(HttpContext context, string code, string message)
    {
        var response = context.Response;
        var blob = context.Request.Headers.Accept.ToString().Contains("application/xml", StringComparison.OrdinalIgnoreCase);
        code = blob && code == "PathNotFound" ? "BlobNotFound" : code;
        response.Headers["x-ms-error-code"] = code;
        if (HttpMethods.IsHead(context.Request.Method))
        {
            return Task.CompletedTask;
        }

        if (!blob)
        {
            return response.WriteAsJsonAsync(new PowerBiError(new PowerBiErrorDetail(code, message)), TextileJsonContext.Default.PowerBiError);
        }

        response.ContentType = "application/xml";
        return response.WriteAsync(
            $"""<?xml version="1.0" encoding="utf-8"?><Error><Code>{WebUtility.HtmlEncode(code)}</Code><Message>{WebUtility.HtmlEncode(message)}</Message></Error>""");
    }

    /// <summary>Adds the headers that every answer has, including errors.</summary>
    public static void UseOneLakeHeaders(this IApplicationBuilder app) => app.Use((context, next) =>
    {
        if (context.Request.Path.StartsWithSegments(Root))
        {
            var request = context.Request.Headers;
            var response = context.Response.Headers;
            response["x-ms-request-id"] = Guid.NewGuid().ToString();
            response["x-ms-version"] = request.TryGetValue("x-ms-version", out var version) ? version : "2021-06-08";
            if (request.TryGetValue("x-ms-client-request-id", out var client))
            {
                response["x-ms-client-request-id"] = client;
            }

            var ignored = string.Join(',', IgnoredHeaders.Where(request.ContainsKey));
            if (ignored.Length > 0)
            {
                response["x-ms-rejected-headers"] = ignored;
            }
        }

        return next(context);
    });

    private static IResult GetWorkspace(string workspace, HttpContext context, Store store)
    {
        var query = context.Request.Query;
        var found = OneLakePath.ParseWorkspace(store, workspace);
        if (query.ContainsKey("comp") || (query["resource"] != "filesystem" && query["restype"] != "container"))
        {
            throw ApiException.NotEmulated($"{context.Request.Method} of a workspace in OneLake without resource=filesystem");
        }

        if (HttpMethods.IsHead(context.Request.Method) || query["restype"] == "container")
        {
            context.Response.Headers["x-ms-namespace-enabled"] = "true";
            return Results.Ok();
        }

        return List(context, store, workspace, found);
    }

    private static IResult List(HttpContext context, Store store, string workspaceName, Workspace workspace)
    {
        var request = context.Request;
        var query = request.Query;
        if (query.ContainsKey("beginFrom"))
        {
            throw ApiException.NotEmulated("the 'beginFrom' query option");
        }

        if (!query.ContainsKey("recursive"))
        {
            throw MissingQuery("recursive");
        }

        var recursive = Flag(request, "recursive");
        var limit = Number(request, "maxResults") ?? MaxResults;
        if (limit < 1)
        {
            throw ApiException.BadRequest("OutOfRangeQueryParameterValue", "maxResults must be at least 1.");
        }

        IEnumerable<PathEntry> entries;
        if (query["directory"].ToString().Trim('/') is { Length: > 0 } directory)
        {
            var folder = OneLakePath.Parse(store, workspaceName, directory);
            entries = folder.Require(store).IsDirectory
                ? folder.List(store, recursive).Select(file => Describe(folder, file))
                : throw ApiException.NotFound("PathNotFound", "The specified path is not a directory.");
        }
        else
        {
            entries = store.ListItems(workspace.Id, Lakehouses.ItemType, 0, int.MaxValue - 1).Rows
                .Select(item => OneLakePath.ForItem(item, Guid.TryParse(workspaceName, out _)))
                .SelectMany(item => (recursive ? item.List(store, true) : []).Prepend(item.Require(store)).Select(file => Describe(item, file)));
        }

        // Continuing after a path, not a number, survives changes between two pages.
        var after = ReadContinuation(query["continuation"].ToString());
        var page = entries.Order(PathOrder.Instance)
            .SkipWhile(entry => after is not null && PathOrder.Compare(entry.Name, after) <= 0)
            .Take((int)Math.Min(limit, MaxResults) + 1).ToList();
        if (page.Count > Math.Min(limit, MaxResults))
        {
            page.RemoveAt(page.Count - 1);
            context.Response.Headers["x-ms-continuation"] = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(page[^1].Name));
        }

        return Results.Json(new PathList(page), TextileJsonContext.Default.PathList);
    }

    private static PathEntry Describe(OneLakePath place, StoredFile file) => new(
        place.Name(file.Path), file.IsDirectory ? "true" : null, file.Length.ToString(CultureInfo.InvariantCulture), HttpTime(file.ModifiedAt),
        file.ETag, file.CreatedAt.ToFileTime().ToString(CultureInfo.InvariantCulture), Owner, Owner, NoPermissions);

    private static async Task ReadAsync(string workspace, string? path, HttpContext context, Store store)
    {
        var place = Locate(context, store, workspace, path);
        if (context.Request.Query.ContainsKey("comp") || context.Request.Query.ContainsKey("action"))
        {
            throw ApiException.NotEmulated("this way of reading a OneLake path");
        }

        if (place.Require(store).IsDirectory)
        {
            throw ApiException.Conflict("PathConflict", "The specified path is a directory, which has no content.");
        }

        var requested = context.Request.Headers["x-ms-range"].ToString() is { Length: > 0 } range ? range : context.Request.Headers.Range.ToString();
        var hashed = context.Request.Headers["x-ms-range-get-content-md5"].ToString().Equals("true", StringComparison.OrdinalIgnoreCase);
        (long Start, long End)? part = null;
        var unchanged = false;
        var (file, content) = store.ReadContent(place.Item.Id, place.Path, found =>
        {
            unchanged = !Conditions.Check(context.Request, found, reading: true);
            part = unchanged ? null : ReadRange(context.Response, requested, found.Length);
            return unchanged ? (0, 0) : part ?? (0, found.Length);
        }) ?? throw ApiException.NotFound("PathNotFound", "The specified path does not exist.");

        var length = content.Sum(piece => (long)piece.Length);
        if (hashed && !unchanged && (part is null || length > MaxHashedRange))
        {
            throw ApiException.BadRequest("InvalidHeaderValue", "x-ms-range-get-content-md5 needs a range of at most 4 MB.");
        }

        var response = context.Response;
        WriteHeaders(response, file);
        if (unchanged)
        {
            response.StatusCode = StatusCodes.Status304NotModified;
            return;
        }

        response.ContentLength = length;
        if (part is { } sent)
        {
            response.StatusCode = StatusCodes.Status206PartialContent;
            response.Headers.ContentRange = $"bytes {sent.Start}-{sent.End - 1}/{file.Length}";
            response.Headers.Remove("Content-MD5");
            if (file.Headers.Md5 is { } whole)
            {
                response.Headers["x-ms-content-md5"] = whole;
                response.Headers["x-ms-blob-content-md5"] = whole;
            }

            if (hashed)
            {
                response.Headers.ContentMD5 = Convert.ToBase64String(MD5.HashData(content.SelectMany(piece => piece.ToArray()).ToArray()));
            }
        }

        foreach (var piece in content)
        {
            await response.Body.WriteAsync(piece, context.RequestAborted);
        }
    }

    private static IResult GetProperties(string workspace, string? path, HttpContext context, Store store)
    {
        var place = Locate(context, store, workspace, path);
        var action = context.Request.Query["action"].ToString();
        if (context.Request.Query.ContainsKey("comp") || !(action is "" or "getStatus" or "getAccessControl"))
        {
            throw ApiException.NotEmulated("this way of reading the properties of a OneLake path");
        }

        var file = place.Require(store);
        if (!Conditions.Check(context.Request, file, reading: true))
        {
            WriteHeaders(context.Response, file);
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }

        WriteHeaders(context.Response, file, withProperties: action != "getStatus");
        context.Response.Headers["x-ms-owner"] = Owner;
        context.Response.Headers["x-ms-group"] = Owner;
        context.Response.Headers["x-ms-permissions"] = NoPermissions;
        if (action == "getAccessControl")
        {
            context.Response.Headers["x-ms-acl"] = "user::rwx,group::---,other::---";
        }
        else
        {
            context.Response.ContentLength = file.Length;
        }

        return Results.Empty;
    }

    private static IResult Create(string workspace, string? path, HttpContext context, Store store, TextileClock clock)
    {
        var request = context.Request;
        var place = Locate(context, store, workspace, path);
        if (request.Query.ContainsKey("comp") || request.Headers.ContainsKey("x-ms-blob-type") || request.Headers.ContainsKey("x-ms-copy-source"))
        {
            throw ApiException.NotEmulated("the Blob API of OneLake");
        }

        place.RequireChangeable("PUT");
        if (request.ContentLength > 0)
        {
            throw ApiException.BadRequest("ContentLengthMustBeZero", "The Content-Length request header must be zero.");
        }

        var source = request.Headers["x-ms-rename-source"].ToString();
        var resource = request.Query["resource"].ToString();
        if (source.Length == 0 && resource is not ("file" or "directory"))
        {
            throw resource.Length == 0 ? MissingQuery("resource") : InvalidQuery("resource");
        }

        var now = clock.GetUtcNow();
        StoredFile result = null!;
        store.InTransaction(() =>
        {
            var existing = place.Find(store);
            Conditions.Check(request, existing);
            result = source.Length > 0
                ? Rename(request, store, place, existing, source, now)
                : Add(store, place, existing, resource == "directory", ReadHeaders(request, new ContentHeaders()), ReadProperties(request), now);
        });
        WriteVersion(context.Response, result);
        return Results.StatusCode(StatusCodes.Status201Created);
    }

    private static StoredFile Add(
        Store store, OneLakePath place, StoredFile? existing, bool directory, ContentHeaders headers, string? properties, DateTimeOffset now)
    {
        if (existing is not null && existing.IsDirectory != directory)
        {
            throw Conflicting();
        }

        if (existing is { IsDirectory: true })
        {
            // Creating a folder again keeps what is in it.
            var kept = existing with { ETag = NewETag(), ModifiedAt = now, Headers = headers, Properties = properties };
            store.UpdateFile(kept);
            return kept;
        }

        if (existing is not null)
        {
            store.DeleteFile(existing);
        }

        // Missing folders on the way are created, below the first, which always exists.
        var parts = place.Path.Split('/');
        for (var depth = 2; depth < parts.Length; depth++)
        {
            var parent = string.Join('/', parts[..depth]);
            switch (store.FindFile(place.Item.Id, parent))
            {
                case null:
                    store.AddFile(new StoredFile(place.Item.Id, parent, true, 0, NewETag(), now, now, new ContentHeaders(), null));
                    break;
                case { IsDirectory: false }:
                    throw Conflicting();
            }
        }

        var file = new StoredFile(place.Item.Id, place.Path, directory, 0, NewETag(), now, now, headers, properties);
        store.AddFile(file);
        return file;
    }

    private static StoredFile Rename(
        HttpRequest request, Store store, OneLakePath target, StoredFile? existing, string source, DateTimeOffset now)
    {
        // It may end with a shared access signature, which is not checked.
        var parts = source.Split('?')[0].Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.UnescapeDataString).ToArray();
        if (parts.Length < 2)
        {
            throw ApiException.BadRequest("InvalidSourceUri", "The source URI is invalid.");
        }

        var from = OneLakePath.Parse(store, parts[0], string.Join('/', parts[1..])).RequireChangeable("PUT");
        var file = from.Find(store)
            ?? throw ApiException.NotFound("SourcePathNotFound", "The source path for a rename operation does not exist.");
        Conditions.Check(request, file, prefix: "x-ms-source-");
        if (from.Item.Id == target.Item.Id && $"{target.Path}/".StartsWith($"{from.Path}/", StringComparison.Ordinal))
        {
            throw ApiException.Conflict(
                "InvalidRenameSourcePath", "The destination cannot be the source itself, or be inside it.");
        }

        var parent = target with { Path = target.Path[..target.Path.LastIndexOf('/')] };
        if (parent.Find(store) is not { IsDirectory: true })
        {
            throw ApiException.NotFound(
                "RenameDestinationParentPathNotFound", "The parent directory of the destination path does not exist.");
        }

        if (existing is not null)
        {
            if (existing.IsDirectory != file.IsDirectory)
            {
                throw ApiException.Conflict(
                    "InvalidSourceOrDestinationResourceType", "The source and destination resource type must be identical.");
            }

            if (target.List(store, false).Any())
            {
                throw ApiException.Conflict("DirectoryNotEmpty", "The destination directory is not empty.");
            }

            store.DeleteFile(existing);
        }

        store.MoveFile(file, target.Item.Id, target.Path);
        var moved = file with
        {
            ItemId = target.Item.Id,
            Path = target.Path,
            ETag = NewETag(),
            ModifiedAt = now,
            Properties = ReadProperties(request) ?? file.Properties,
        };
        store.UpdateFile(moved);
        return moved;
    }

    private static async Task<IResult> UpdateAsync(string workspace, string? path, HttpContext context, Store store, TextileClock clock)
    {
        var request = context.Request;
        var place = Locate(context, store, workspace, path);
        var action = request.Query["action"].ToString();
        switch (action)
        {
            case "":
                throw MissingQuery("action");
            case "setAccessControl" or "setAccessControlRecursive":
                throw ApiException.BadRequest("UnsupportedQueryParameter", $"OneLake does not support action={action}. Change permissions in Fabric.");
            case not ("append" or "flush" or "setProperties"):
                throw InvalidQuery("action");
        }

        place.RequireChangeable("PATCH");
        var position = Number(request, "position");
        if (action != "setProperties" && position is null)
        {
            throw MissingQuery("position");
        }

        byte[] data;
        using (var buffer = new MemoryStream())
        {
            await request.Body.CopyToAsync(buffer, context.RequestAborted);
            data = buffer.ToArray();
        }

        if (action != "append" && data.Length > 0)
        {
            throw ApiException.BadRequest("ContentLengthMustBeZero", "The Content-Length request header must be zero.");
        }

        if (request.Headers.ContentMD5.ToString() is { Length: > 0 } hash && hash != Convert.ToBase64String(MD5.HashData(data)))
        {
            throw ApiException.BadRequest("Md5Mismatch", "The MD5 value specified in the request did not match the MD5 value calculated by the server.");
        }

        var now = clock.GetUtcNow();
        StoredFile file = null!;
        var flushed = action != "append" || Flag(request, "flush");
        store.InTransaction(() =>
        {
            file = place.Require(store);
            Conditions.Check(request, file);
            if (action == "setProperties")
            {
                file = file with { Headers = ReadHeaders(request, file.Headers), Properties = ReadProperties(request) ?? file.Properties };
            }
            else if (file.IsDirectory)
            {
                throw Conflicting();
            }
            else if (action == "append")
            {
                if (position < file.Length)
                {
                    throw BadPosition();
                }

                // Microsoft's library appends nothing to create an empty file.
                if (data.Length > 0)
                {
                    store.AddBlock(file, position!.Value, data);
                }

                file = flushed ? Flush(store, file, position!.Value + data.Length, false) : file;
            }
            else
            {
                file = Flush(store, file, position!.Value, Flag(request, "retainUncommittedData")) with { Headers = ReadHeaders(request, file.Headers with { Md5 = null }) };
            }

            if (flushed)
            {
                file = file with { ETag = NewETag(), ModifiedAt = now };
                store.UpdateFile(file);
            }
        });
        if (flushed)
        {
            WriteVersion(context.Response, file);
        }
        else
        {
            context.Response.Headers["x-ms-request-server-encrypted"] = "true";
        }

        return Results.StatusCode(action == "append" ? StatusCodes.Status202Accepted : StatusCodes.Status200OK);
    }

    /// <summary>Makes the pieces up to a position part of the file. They must have no gaps and end exactly there.</summary>
    private static StoredFile Flush(Store store, StoredFile file, long position, bool keepRest)
    {
        var end = file.Length;
        foreach (var block in store.ListNewBlocks(file))
        {
            if (end == position)
            {
                break;
            }

            if (block.Position != end)
            {
                throw BadPosition();
            }

            end += block.Length;
        }

        if (end != position)
        {
            throw BadPosition();
        }

        if (!keepRest)
        {
            store.DeleteBlocks(file, position);
        }

        return file with { Length = position };
    }

    private static IResult Delete(string workspace, string? path, HttpContext context, Store store)
    {
        var place = Locate(context, store, workspace, path).RequireChangeable("DELETE");
        store.InTransaction(() =>
        {
            var file = place.Require(store);
            Conditions.Check(context.Request, file);
            if (file.IsDirectory && !Flag(context.Request, "recursive") && place.List(store, false).Any())
            {
                throw ApiException.Conflict(
                    "DirectoryNotEmpty", "The recursive query parameter value must be true to delete a non-empty directory.");
            }

            store.DeleteFile(file);
        });
        return Results.Ok();
    }

    private static OneLakePath Locate(HttpContext context, Store store, string workspace, string? path)
    {
        foreach (var name in RefusedHeaders)
        {
            // Microsoft's Python library sends an empty one when renaming.
            if (!string.IsNullOrEmpty(context.Request.Headers[name]))
            {
                throw ApiException.NotEmulated($"the header {name}");
            }
        }

        // An encoded slash stays encoded in the path of a request.
        return OneLakePath.Parse(store, workspace, (path ?? "").Replace("%2F", "/", StringComparison.OrdinalIgnoreCase));
    }

    private static void WriteVersion(HttpResponse response, StoredFile file)
    {
        response.Headers.ETag = $"\"{file.ETag}\"";
        response.Headers.LastModified = HttpTime(file.ModifiedAt);
        response.Headers["x-ms-request-server-encrypted"] = "true";
    }

    private static void WriteHeaders(HttpResponse response, StoredFile file, bool withProperties = true)
    {
        var headers = response.Headers;
        headers.ETag = $"\"{file.ETag}\"";
        headers.LastModified = HttpTime(file.ModifiedAt);
        headers.AcceptRanges = "bytes";
        headers["x-ms-resource-type"] = file.IsDirectory ? "directory" : "file";
        headers["x-ms-server-encrypted"] = "true";
        headers["x-ms-creation-time"] = HttpTime(file.CreatedAt);
        headers["x-ms-lease-state"] = "available";
        headers["x-ms-lease-status"] = "unlocked";
        headers["x-ms-blob-type"] = "BlockBlob";
        response.ContentType = file.Headers.Type ?? "application/octet-stream";
        Set("Content-Encoding", file.Headers.Encoding);
        Set("Content-Language", file.Headers.Language);
        Set("Content-Disposition", file.Headers.Disposition);
        Set("Cache-Control", file.Headers.CacheControl);
        Set("Content-MD5", file.Headers.Md5);
        if (file.IsDirectory)
        {
            headers["x-ms-meta-hdi_isfolder"] = "true";
        }

        if (!withProperties)
        {
            return;
        }

        Set("x-ms-properties", file.Properties);
        foreach (var (name, value) in SplitProperties(file.Properties))
        {
            // The Blob form has plain text, so other values only appear above.
            var text = Encoding.UTF8.GetString(value);
            if (text.All(character => character is >= ' ' and <= '~'))
            {
                headers[$"x-ms-meta-{name}"] = text;
            }
        }

        void Set(string name, string? value)
        {
            if (value is not null)
            {
                headers[name] = value;
            }
        }
    }

    private static ContentHeaders ReadHeaders(HttpRequest request, ContentHeaders current)
    {
        string? Read(string name, string? old) => request.Headers.TryGetValue(name, out var value) ? value.ToString() : old;
        return new ContentHeaders(
            Read("x-ms-content-type", current.Type),
            Read("x-ms-content-encoding", current.Encoding),
            Read("x-ms-content-language", current.Language),
            Read("x-ms-content-disposition", current.Disposition),
            Read("x-ms-cache-control", current.CacheControl),
            Read("x-ms-content-md5", current.Md5));
    }

    private static string? ReadProperties(HttpRequest request)
    {
        if (!request.Headers.TryGetValue("x-ms-properties", out var value))
        {
            return null;
        }

        var text = value.ToString();
        _ = SplitProperties(text).Count();
        return text;
    }

    private static IEnumerable<(string Name, byte[] Value)> SplitProperties(string? properties)
    {
        foreach (var entry in (properties ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var name = entry.Split('=')[0];
            if (name.Length == 0 || !name.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-'))
            {
                throw ApiException.BadRequest("InvalidPropertyName", "The property name is empty or contains invalid characters.");
            }

            byte[] value;
            try
            {
                value = Convert.FromBase64String(name.Length == entry.Length ? "" : entry[(name.Length + 1)..]);
            }
            catch (FormatException)
            {
                throw ApiException.BadRequest("InvalidHeaderValue", $"The value of property {name} is not Base64.");
            }

            yield return (name, value);
        }
    }

    /// <summary>The requested part of a file, or null for all of it.</summary>
    private static (long Start, long End)? ReadRange(HttpResponse response, string header, long length)
    {
        if (!RangeHeaderValue.TryParse(header, out var range) || range.Unit != "bytes" || range.Ranges.Count != 1)
        {
            return null;
        }

        var asked = range.Ranges.Single();
        var start = asked.From ?? Math.Max(0, length - asked.To!.Value);
        if (start >= length)
        {
            response.Headers.ContentRange = $"bytes */{length}";
            throw new ApiException(416, "InvalidRange", "The range specified is invalid for the current size of the resource.");
        }

        return (start, asked.From is null || asked.To is null ? length : Math.Min(length, asked.To.Value + 1));
    }

    private static bool Flag(HttpRequest request, string name) => request.Query[name].ToString().ToUpperInvariant() switch
    {
        "" or "FALSE" => false,
        "TRUE" => true,
        _ => throw InvalidQuery(name),
    };

    private static long? Number(HttpRequest request, string name)
    {
        var text = request.Query[name].ToString();
        return text.Length == 0 ? null : long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : throw InvalidQuery(name);
    }

    private static string? ReadContinuation(string token)
    {
        try
        {
            return token.Length == 0 ? null : Encoding.UTF8.GetString(Base64Url.DecodeFromChars(token));
        }
        catch (FormatException)
        {
            throw InvalidQuery("continuation");
        }
    }

    private static string NewETag() => $"0x8D{Convert.ToHexString(RandomNumberGenerator.GetBytes(6))}";

    private static string HttpTime(DateTimeOffset time) => time.UtcDateTime.ToString("R", CultureInfo.InvariantCulture);

    private static ApiException Conflicting() => ApiException.Conflict(
        "PathConflict", "The specified path, or an element of the path, exists and its resource type is invalid for this operation.");

    private static ApiException BadPosition() => ApiException.BadRequest(
        "InvalidFlushPosition",
        "The uploaded data is not contiguous or the position query parameter value is not equal to the length of the file after appending the uploaded data.");

    private static ApiException MissingQuery(string name) => ApiException.BadRequest(
        "MissingRequiredQueryParameter", $"The query parameter '{name}', which is mandatory for this request, is not specified.");

    private static ApiException InvalidQuery(string name) => ApiException.BadRequest(
        "InvalidQueryParameterValue", $"The value of the query parameter '{name}' is invalid.");

    /// <summary>Puts the contents of a folder right after it, before its neighbours.</summary>
    private sealed class PathOrder : IComparer<PathEntry>
    {
        public static readonly PathOrder Instance = new();

        public static int Compare(string x, string y) =>
            string.CompareOrdinal(x.Replace('/', '\u0001'), y.Replace('/', '\u0001'));

        int IComparer<PathEntry>.Compare(PathEntry? x, PathEntry? y) => Compare(x!.Name, y!.Name);
    }
}
