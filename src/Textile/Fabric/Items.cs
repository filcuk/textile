using System.Text.Json;
using System.Text.Json.Serialization;
using Textile.Core;

namespace Textile.Fabric;

public sealed record CreateItemRequest(
    string? DisplayName,
    string? Description,
    string? Type,
    string? FolderId,
    DefinitionBody? Definition,
    JsonElement? CreationPayload,
    JsonElement? SensitivityLabelSettings,
    JsonElement? Options);

public sealed record ItemResponse(
    string Id,
    string Type,
    string DisplayName,
    string Description,
    string WorkspaceId,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? LogicalId)
{
    public static ItemResponse From(Item item) =>
        new(item.Id, item.Type, item.DisplayName, item.Description, item.WorkspaceId, item.LogicalId);
}

public sealed record ItemList(IReadOnlyList<ItemResponse> Value, string? ContinuationToken, string? ContinuationUri);

public static class Items
{
    public const int MaxDescription = 256;

    public static void MapItems(this IEndpointRouteBuilder routes)
    {
        MapCollection(routes, "items", null);
        foreach (var kind in Kinds.All)
        {
            MapCollection(routes, kind.Collection, kind);
        }
    }

    /// <summary>Validates and builds an item, for the API and for seeding.</summary>
    public static Item Build(
        string workspaceId, string? id, string type, string? name, string? description, string? logicalId)
    {
        RequestReader.CheckLength(description, MaxDescription, "description");
        return new Item(
            RequestReader.ParseOptionalId(id, "id") ?? Guid.NewGuid().ToString(),
            workspaceId,
            type,
            RequestReader.RequireName(name),
            description ?? "",
            RequestReader.ParseOptionalId(logicalId, "logicalId"));
    }

    /// <summary>Maps the generic collection, or a typed one that only sees its own kind.</summary>
    private static void MapCollection(IEndpointRouteBuilder routes, string collection, Kind? kind)
    {
        var list = $"/v1/workspaces/{{workspaceId}}/{collection}";
        var single = $"{list}/{{itemId}}";

        routes.MapGet(list, (string workspaceId, HttpRequest request, Store store, TextileOptions options) =>
        {
            request.RefuseQuery("include");
            if (!string.IsNullOrEmpty(request.Query["rootFolderId"]))
            {
                throw FolderNotFound();
            }

            var type = kind?.ItemType ?? ReadTypeFilter(request);
            var page = store.ListItems(
                RequestReader.ParseId(workspaceId, "workspaceId"), type, Paging.ReadPosition(request), options.PageSize);
            var token = Paging.Token(page.Next);
            return Results.Ok(new ItemList(
                [.. page.Rows.Select(ItemResponse.From)], token, Paging.Uri(request, token)));
        });

        routes.MapPost(list, async (string workspaceId, HttpContext context, Store store, Operations operations) =>
        {
            var workspace = store.GetWorkspace(RequestReader.ParseId(workspaceId, "workspaceId"));
            var body = await context.Request.ReadBodyAsync(TextileJsonContext.Default.CreateItemRequest);
            var itemKind = ResolveCreatableKind(body, kind);
            var item = Build(workspace.Id, null, itemKind.ItemType, body.DisplayName, body.Description, null);
            if (body.Definition is null)
            {
                store.AddItem(item);
            }
            else
            {
                var definition = DefinitionRules.Check(itemKind, body.Definition);
                if (operations.RespondsLater)
                {
                    return operations.Run(
                        context, OperationKind.CreateItem, item, () => Definitions.AddItem(store, item, definition));
                }

                item = Definitions.AddItem(store, item, definition);
            }

            return Results.Json(ItemResponse.From(item), TextileJsonContext.Default.ItemResponse, statusCode: 201);
        });

        routes.MapGet(single, (string workspaceId, string itemId, HttpRequest request, Store store) =>
        {
            request.RefuseQuery("include");
            return Results.Ok(ItemResponse.From(store.GetItem(
                RequestReader.ParseId(workspaceId, "workspaceId"), RequestReader.ParseId(itemId, "itemId"), kind?.ItemType)));
        });

        routes.MapPatch(single, async (string workspaceId, string itemId, HttpRequest request, Store store) =>
        {
            var body = await request.ReadBodyAsync(TextileJsonContext.Default.UpdateRequest);
            Workspaces.ValidateUpdate(body, MaxDescription);
            return Results.Ok(ItemResponse.From(store.UpdateItem(
                RequestReader.ParseId(workspaceId, "workspaceId"), RequestReader.ParseId(itemId, "itemId"), kind?.ItemType,
                body.DisplayName, body.Description)));
        });

        // Soft and hard deletion look the same to clients, because recovery is not emulated.
        routes.MapDelete(single, (string workspaceId, string itemId, Store store) =>
        {
            store.DeleteItem(
                RequestReader.ParseId(workspaceId, "workspaceId"), RequestReader.ParseId(itemId, "itemId"), kind?.ItemType);
            return Results.Ok();
        });
    }

    private static Kind ResolveCreatableKind(CreateItemRequest body, Kind? kind)
    {
        if (kind is null)
        {
            var type = Kinds.CanonicalType(body.Type)
                ?? throw ApiException.BadRequest("InvalidItemType", "Item type is invalid.");
            kind = Kinds.Find(type) ?? throw ApiException.NotEmulated($"creating items of type {type}");
        }

        if (!string.IsNullOrEmpty(body.FolderId))
        {
            throw FolderNotFound();
        }

        const string Action = "creating items";
        RefuseField(body.CreationPayload, "creationPayload", Action);
        RefuseField(body.SensitivityLabelSettings, "sensitivityLabelSettings", Action);
        RefuseField(body.Options, "options", Action);
        return kind.RequiresDefinition && body.Definition is null
            ? throw ApiException.BadRequest("InvalidRequest", $"A definition is required to create a {kind.ItemType}.")
            : kind;
    }

    /// <summary>Refuses a field whose effect textile would otherwise silently drop.</summary>
    public static void RefuseField(JsonElement? value, string name, string action)
    {
        if (value is { ValueKind: not JsonValueKind.Null })
        {
            throw ApiException.NotEmulated($"'{name}' when {action}");
        }
    }

    private static string? ReadTypeFilter(HttpRequest request)
    {
        var type = request.Query["type"].ToString();
        return type.Length == 0
            ? null
            : Kinds.CanonicalType(type) ?? throw ApiException.BadRequest("InvalidItemType", "Invalid item type.");
    }

    private static ApiException FolderNotFound() =>
        ApiException.NotFound("FolderNotFound", "Could not find the requested folder.");
}
