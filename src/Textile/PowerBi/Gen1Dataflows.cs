using System.Text.Json.Serialization;
using Textile.Core;

namespace Textile.PowerBi;

public sealed record Gen1DataflowResponse(string ObjectId, string Name, string Description, string ModelUrl);

public sealed record Gen1DataflowList(
    [property: JsonPropertyName("@odata.context")] string Context, IReadOnlyList<Gen1DataflowResponse> Value);

/// <summary>Gen1 dataflows. They are created through <see cref="Imports"/>.</summary>
public static class Gen1Dataflows
{
    public static void MapGen1Dataflows(this IEndpointRouteBuilder routes)
    {
        const string List = $"{Groups.Root}/groups/{{groupId}}/dataflows";
        const string Single = $"{List}/{{dataflowId}}";

        routes.MapGet(List, (string groupId, HttpRequest request, Store store) =>
        {
            var group = Groups.Find(store, groupId);
            return Results.Ok(new Gen1DataflowList(
                Groups.Context(request, group.Id, "dataflows"),
                [.. store.ListItems(group.Id, Kinds.Gen1Dataflow, 0, int.MaxValue).Rows.Select(item => new Gen1DataflowResponse(
                    item.Id, item.DisplayName, item.Description, $"{Groups.Url(request, group.Id)}/dataflows/{item.Id}"))]));
        });

        routes.MapGet(Single, (string groupId, string dataflowId, Store store) =>
            Results.Bytes(store.GetDefinition(Find(store, groupId, dataflowId).Id)!.Parts[0].Content, "application/json"));

        routes.MapDelete(Single, (string groupId, string dataflowId, Store store) =>
        {
            var dataflow = Find(store, groupId, dataflowId);
            store.DeleteItem(dataflow.WorkspaceId, dataflow.Id, dataflow.Type);
            return Results.Ok();
        });
    }

    private static Item Find(Store store, string groupId, string dataflowId) =>
        Groups.FindItem(store, groupId, dataflowId, "Dataflow", Kinds.Gen1Dataflow);
}
