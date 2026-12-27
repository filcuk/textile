using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Textile.Core;
using Textile.Fabric;

namespace Textile.PowerBi;

public sealed record GroupResponse(
    string Id, string Name, bool IsReadOnly, bool IsOnDedicatedCapacity, string? CapacityId, string? DefaultDatasetStorageFormat);

public sealed record GroupList(
    [property: JsonPropertyName("@odata.context")] string Context, IReadOnlyList<GroupResponse> Value);

public sealed record GroupRequest
{
    public string? Name { get; init; }

    public string? DefaultDatasetStorageFormat { get; init; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Other { get; set; }
}

/// <summary>Workspaces as the Power BI API shows them, and lookups shared by its other endpoints.</summary>
public static partial class Groups
{
    public const string Root = "/v1.0/myorg";

    private const string Personal = "Personal";
    private const string MyWorkspace = "My workspace";

    /// <summary>The two places items are addressed: in a workspace, or in My workspace, which is not a group.</summary>
    public static IReadOnlyList<string> Scopes { get; } = [$"{Root}/groups/{{groupId}}", Root];

    public static void MapGroups(this IEndpointRouteBuilder routes)
    {
        const string List = $"{Root}/groups";
        const string Single = $"{List}/{{groupId}}";

        routes.MapGet(List, (HttpRequest request, Store store) =>
        {
            if (request.Query.Keys.FirstOrDefault(key => key.StartsWith('$') && key is not ("$filter" or "$top" or "$skip")) is { } option)
            {
                throw ApiException.NotEmulated($"the '{option}' query option");
            }

            var matches = ReadFilter(request.Query["$filter"].ToString());
            return Results.Ok(new GroupList(
                Context(request, "groups"),
                [.. store.ListWorkspaces(0, int.MaxValue - 1).Rows
                    .Where(group => group.Type != Personal && matches(group))
                    .Skip(ReadCount(request, "$skip", 0) ?? 0)
                    .Take(ReadCount(request, "$top", 1) ?? int.MaxValue)
                    .Select(Render)]));
        });

        routes.MapPost(List, async (HttpRequest request, Store store) =>
        {
            var body = await ReadBodyAsync(request);
            if (body.DefaultDatasetStorageFormat is not null)
            {
                throw ApiException.BadRequest("InvalidRequest", "Only the name can be given when creating a group.");
            }

            var group = Workspaces.Build(null, body.Name, null, "Workspace", null);
            store.AddWorkspace(group);
            return Results.Ok(Render(group));
        });

        routes.MapGet(Single, (HttpRequest request, Store store) => Results.Ok(Render(Find(store, request))));

        routes.MapPatch(Single, async (HttpRequest request, Store store) =>
        {
            var group = Find(store, request);
            var body = await ReadBodyAsync(request);
            CheckStorageFormat(group, body.DefaultDatasetStorageFormat);
            store.UpdateWorkspace(group.Id, body.Name is null ? null : RequestReader.RequireName(body.Name), null);
            return Results.Ok();
        });

        routes.MapDelete(Single, (HttpRequest request, Store store) =>
        {
            store.DeleteWorkspace(Find(store, request).Id);
            return Results.Ok();
        });
    }

    /// <summary>
    /// Finds the workspace a request is about. Without a group, that is My workspace, which every real
    /// user has, so it is created when first used.
    /// </summary>
    public static Workspace Find(Store store, HttpRequest request)
    {
        if (request.RouteValues["groupId"] is not string groupId)
        {
            return FindMine(store);
        }

        var id = RequestReader.ParseId(groupId, "groupId");
        Workspace group;
        try
        {
            group = store.GetWorkspace(id);
        }
        catch (ApiException error) when (error.Status == StatusCodes.Status404NotFound)
        {
            throw NotFound("Group", id);
        }

        return group.Type == Personal
            ? throw new ApiException(403, "GroupNotAccessible", "My workspace is not accessible through the group APIs.")
            : group;
    }

    public static Item FindItem(Store store, HttpRequest request, string itemId, string what, params ReadOnlySpan<string> types)
    {
        var group = Find(store, request);
        var id = RequestReader.ParseId(itemId, "id");
        return store.FindItem(id) is { } item && item.WorkspaceId == group.Id && types.Contains(item.Type)
            ? item
            : throw NotFound(what, id);
    }

    public static ApiException NotFound(string what, string id) =>
        ApiException.NotFound("PowerBIEntityNotFound", $"{what} {id} was not found.");

    /// <summary>The address of the workspace a request is about.</summary>
    public static string Url(HttpRequest request) =>
        request.RouteValues["groupId"] is string groupId
            ? $"{Paging.BaseUrl(request)}{Root}/groups/{groupId}"
            : $"{Paging.BaseUrl(request)}{Root}";

    public static string Context(HttpRequest request, string collection) => $"{Url(request)}/$metadata#{collection}";

    public static string FormatTime(DateTimeOffset time) =>
        time.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    /// <summary>Reads a number such as <c>$top</c>, or null if it is not given.</summary>
    public static int? ReadCount(HttpRequest request, string name, int min)
    {
        var text = request.Query[name].ToString();
        return text.Length == 0
            ? null
            : int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var count) && count >= min
                ? count
                : throw ApiException.BadRequest("InvalidRequest", $"{name} must be a whole number of at least {min}.");
    }

    private static Workspace FindMine(Store store)
    {
        Workspace? mine = null;
        store.InTransaction(() =>
        {
            mine = store.ListWorkspaces(0, int.MaxValue - 1).Rows.FirstOrDefault(workspace => workspace.Type == Personal);
            if (mine is null)
            {
                mine = Workspaces.Build(null, MyWorkspace, null, Personal, null);
                store.AddWorkspace(mine);
            }
        });
        return mine!;
    }

    private static GroupResponse Render(Workspace group) => new(
        group.Id, group.DisplayName, false, group.CapacityId is not null, group.CapacityId,
        group.CapacityId is null ? null : "Small");

    private static async Task<GroupRequest> ReadBodyAsync(HttpRequest request)
    {
        var body = await request.ReadBodyAsync(TextileJsonContext.Default.GroupRequest);
        return body.Other?.Keys.FirstOrDefault() is { } field
            ? throw ApiException.BadRequest("InvalidRequest", $"'{field}' cannot be set on a group.")
            : body;
    }

    private static void CheckStorageFormat(Workspace group, string? format)
    {
        if (format is null)
        {
            return;
        }

        if (group.CapacityId is null)
        {
            throw ApiException.BadRequest("InvalidRequest", "Without a capacity, only the name of a group can be updated.");
        }

        if (format != "Small")
        {
            throw format == "Large"
                ? ApiException.NotEmulated("the large dataset storage format")
                : ApiException.BadRequest("InvalidRequest", "defaultDatasetStorageFormat must be Small or Large.");
        }
    }

    /// <summary>Understands the common conditions, joined by <c>and</c>. Anything else is refused.</summary>
    private static Func<Workspace, bool> ReadFilter(string filter)
    {
        var conditions = new List<Func<Workspace, bool>>();
        for (var rest = filter.Trim(); rest.Length > 0;)
        {
            var match = ConditionPattern().Match(rest);
            if (!match.Success)
            {
                throw ApiException.NotEmulated($"the filter '{filter}'");
            }

            var text = match.Groups["text"].Value.Replace("''", "'", StringComparison.Ordinal);
            var (function, field) = (match.Groups["function"].Value, match.Groups["field"].Value);
            conditions.Add((function, field) switch
            {
                ("contains", _) => group => group.DisplayName.Contains(text, StringComparison.OrdinalIgnoreCase),
                ("startswith", _) => group => group.DisplayName.StartsWith(text, StringComparison.OrdinalIgnoreCase),
                (_, "name") => group => group.DisplayName.Equals(text, StringComparison.OrdinalIgnoreCase),
                (_, "id") => group => group.Id.Equals(text, StringComparison.OrdinalIgnoreCase),
                _ => group => (group.CapacityId is not null) == (match.Groups["flag"].Value == "true"),
            });
            rest = rest[match.Length..];
        }

        return group => conditions.TrueForAll(condition => condition(group));
    }

    [GeneratedRegex("""
        ^(?:
            (?<function>contains|startswith)\(\s*name\s*,\s*'(?<text>(?:[^']|'')*)'\s*\)
          | (?<field>name)\s+eq\s+'(?<text>(?:[^']|'')*)'
          | (?<field>id)\s+eq\s+'?(?<text>[0-9a-fA-F-]{36})'?
          | (?<field>isOnDedicatedCapacity)\s+eq\s+(?<flag>true|false)
        )\s*(?:$|and\s+(?=\S))
        """, RegexOptions.IgnorePatternWhitespace | RegexOptions.CultureInvariant)]
    private static partial Regex ConditionPattern();
}
