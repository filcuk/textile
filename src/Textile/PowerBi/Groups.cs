using System.Globalization;
using Textile.Core;

namespace Textile.PowerBi;

public sealed record GroupResponse(
    string Id, string Name, bool IsReadOnly, bool IsOnDedicatedCapacity, string? CapacityId, string? DefaultDatasetStorageFormat);

/// <summary>Workspaces as the Power BI API shows them, and lookups shared by its other endpoints.</summary>
public static class Groups
{
    public const string Root = "/v1.0/myorg";

    public static void MapGroups(this IEndpointRouteBuilder routes) =>
        routes.MapGet($"{Root}/groups/{{groupId}}", (string groupId, Store store) =>
        {
            var group = Find(store, groupId);
            return Results.Ok(new GroupResponse(
                group.Id, group.DisplayName, false, group.CapacityId is not null, group.CapacityId,
                group.CapacityId is null ? null : "Small"));
        });

    /// <summary>Finds a workspace. My workspace is refused, because it is not a group.</summary>
    public static Workspace Find(Store store, string groupId)
    {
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

        return group.Type == "Personal"
            ? throw new ApiException(403, "GroupNotAccessible", "My workspace is not accessible through the group APIs.")
            : group;
    }

    public static Item FindItem(Store store, string groupId, string itemId, string what, params ReadOnlySpan<string> types)
    {
        var group = Find(store, groupId);
        var id = RequestReader.ParseId(itemId, "id");
        return store.FindItem(id) is { } item && item.WorkspaceId == group.Id && types.Contains(item.Type)
            ? item
            : throw NotFound(what, id);
    }

    public static ApiException NotFound(string what, string id) =>
        ApiException.NotFound("PowerBIEntityNotFound", $"{what} {id} was not found.");

    public static string Url(HttpRequest request, string groupId) => $"{Paging.BaseUrl(request)}{Root}/groups/{groupId}";

    public static string Context(HttpRequest request, string groupId, string collection) =>
        $"{Url(request, groupId)}/$metadata#{collection}";

    public static string FormatTime(DateTimeOffset time) =>
        time.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
}
