using Textile.Core;

namespace Textile.Fabric;

public sealed record CapacityResponse(string Id, string DisplayName, string Sku, string Region, string State)
{
    public static CapacityResponse From(Capacity capacity) =>
        new(capacity.Id, capacity.DisplayName, capacity.Sku, capacity.Region, capacity.State);
}

public sealed record CapacityList(IReadOnlyList<CapacityResponse> Value, string? ContinuationToken, string? ContinuationUri);

public sealed record AssignToCapacityRequest(string? CapacityId);

public static class Capacities
{
    // Everything else needs a capacity.
    private static readonly string[] PowerBiTypes =
        ["Dashboard", "Datamart", "PaginatedReport", "Report", "SemanticModel", Kinds.Gen1Dataflow];

    public static void MapCapacities(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/v1/capacities", (HttpRequest request, Store store, TextileOptions options) =>
        {
            var page = store.ListCapacities(Paging.ReadPosition(request), options.PageSize);
            var token = Paging.Token(page.Next);
            return Results.Ok(new CapacityList([.. page.Rows.Select(CapacityResponse.From)], token, Paging.Uri(request, token)));
        });

        routes.MapGet("/v1/capacities/{capacityId}", (string capacityId, Store store) =>
            Results.Ok(CapacityResponse.From(store.GetCapacity(RequestReader.ParseId(capacityId, "capacityId")))));

        routes.MapPost("/v1/workspaces/{workspaceId}/assignToCapacity", async (string workspaceId, HttpRequest request, Store store) =>
        {
            var id = RequestReader.ParseId(workspaceId, "workspaceId");
            var body = await request.ReadBodyAsync(TextileJsonContext.Default.AssignToCapacityRequest);
            if (string.IsNullOrEmpty(body.CapacityId))
            {
                throw ApiException.BadRequest("InvalidRequest", "capacityId is required.");
            }

            var capacityId = RequestReader.ParseId(body.CapacityId, "capacityId");
            store.InTransaction(() =>
            {
                store.GetWorkspace(id);
                RequireActive(store, capacityId);
                store.SetCapacity(id, capacityId);
            });
            return Results.StatusCode(StatusCodes.Status202Accepted);
        });

        routes.MapPost("/v1/workspaces/{workspaceId}/unassignFromCapacity", (string workspaceId, Store store) =>
        {
            var id = RequestReader.ParseId(workspaceId, "workspaceId");
            store.InTransaction(() =>
            {
                if (store.ListItems(id, null, 0, int.MaxValue - 1).Rows.FirstOrDefault(item => !PowerBiTypes.Contains(item.Type)) is { } item)
                {
                    throw ApiException.BadRequest(
                        "InvalidRequest", $"The workspace contains Fabric items, such as the {item.Type} '{item.DisplayName}', which need a capacity.");
                }

                store.SetCapacity(id, null);
            });
            return Results.StatusCode(StatusCodes.Status202Accepted);
        });
    }

    public static Capacity RequireActive(Store store, string id) =>
        store.GetCapacity(id) is { State: Capacity.Active } capacity
            ? capacity
            : throw ApiException.BadRequest("InvalidCapacityState", $"Capacity {id} is not active.");

    /// <summary>Validates and builds a capacity for seeding.</summary>
    public static Capacity Build(string? id, string? name, string? sku, string? region, string? state) => new(
        RequestReader.ParseOptionalId(id, "id") ?? Guid.NewGuid().ToString(),
        RequestReader.RequireName(name),
        sku ?? Capacity.Default.Sku,
        region ?? Capacity.Default.Region,
        state is null or Capacity.Active or Capacity.Inactive
            ? state ?? Capacity.Active
            : throw ApiException.BadRequest("InvalidRequest", "The state of a capacity must be Active or Inactive."));
}
