using System.Text.Json.Serialization;
using Textile.Core;

namespace Textile.PowerBi;

public sealed record DatasetResponse(
    string Id,
    string Name,
    string? Description,
    bool AddRowsAPIEnabled,
    string ConfiguredBy,
    bool IsRefreshable,
    bool IsEffectiveIdentityRequired,
    bool IsEffectiveIdentityRolesRequired,
    bool IsOnPremGatewayRequired,
    string TargetStorageMode,
    string WebUrl);

public sealed record DatasetList(
    [property: JsonPropertyName("@odata.context")] string Context, IReadOnlyList<DatasetResponse> Value);

/// <summary>Semantic models, which the Power BI API calls datasets.</summary>
public static class Datasets
{
    private const string ItemType = "SemanticModel";

    public static void MapDatasets(this IEndpointRouteBuilder routes)
    {
        foreach (var root in Groups.Scopes)
        {
            var list = $"{root}/datasets";
            var single = $"{list}/{{datasetId}}";

            routes.MapGet(list, (HttpRequest request, Store store) =>
            {
                var group = Groups.Find(store, request);
                return Results.Ok(new DatasetList(
                    Groups.Context(request, "datasets"),
                    [.. store.ListItems(group.Id, ItemType, 0, int.MaxValue).Rows.Select(item => Render(request, store, item))]));
            });

            routes.MapGet(single, (string datasetId, HttpRequest request, Store store) =>
                Results.Ok(Render(request, store, Find(store, request, datasetId))));

            // Its reports go with it.
            routes.MapDelete(single, (string datasetId, HttpRequest request, Store store) =>
            {
                var model = Find(store, request, datasetId);
                store.DeleteItem(model.WorkspaceId, model.Id, ItemType);
                return Results.Ok();
            });
        }
    }

    public static Item Find(Store store, HttpRequest request, string datasetId) =>
        Groups.FindItem(store, request, datasetId, "Dataset", ItemType);

    public static string WebUrl(HttpRequest request, string groupId, string id) =>
        $"{Paging.BaseUrl(request)}/groups/{groupId}/datasets/{id}";

    private static DatasetResponse Render(HttpRequest request, Store store, Item model)
    {
        var hasRoles = store.ListRoles(model.Id).Count > 0;
        return new DatasetResponse(
            model.Id,
            model.DisplayName,
            model.Description.Length > 0 ? model.Description : null,
            false,
            FakeToken.UserName,
            true,
            hasRoles,
            hasRoles,
            false,
            "Abf",
            WebUrl(request, model.WorkspaceId, model.Id));
    }
}
