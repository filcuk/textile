using Textile.Core;
using Textile.Models;
using Textile.PowerBi;

namespace Textile.Fabric;

public sealed record UpdateDefinitionRequest(DefinitionBody? Definition, System.Text.Json.JsonElement? Options);

public sealed record DefinitionResponse(DefinitionBody Definition);

public static class Definitions
{
    public static void MapDefinitions(this IEndpointRouteBuilder routes)
    {
        MapCollection(routes, "items", null);
        foreach (var kind in Kinds.All)
        {
            MapCollection(routes, kind.Collection, kind.ItemType);
        }
    }

    /// <summary>Stores a new item together with its definition.</summary>
    public static Item AddItem(Store store, Item item, CheckedDefinition definition)
    {
        item = item with
        {
            Description = item.Description.Length > 0 ? item.Description : definition.Platform?.Description ?? "",
            LogicalId = item.LogicalId ?? definition.Platform?.LogicalId,
        };
        RequestReader.CheckLength(item.Description, Items.MaxDescription, "description");
        store.InTransaction(() =>
        {
            store.AddItem(item);
            store.SetDefinition(item.Id, definition.Definition, definition.SemanticModelId, definition.Roles);
        });
        return item;
    }

    /// <summary>Renders a definition, refusing conversions textile cannot do faithfully.</summary>
    public static DefinitionResponse Render(Store store, string workspaceId, string itemId, string? format)
    {
        var item = store.GetItem(workspaceId, itemId);
        var definition = Read(store, item, format);
        return new DefinitionResponse(new DefinitionBody(
            definition.Format,
            [.. definition.Parts.Append(DefinitionRules.BuildPlatform(item)).Select(part =>
                new DefinitionPartBody(part.Path, Convert.ToBase64String(part.Content), DefinitionRules.PayloadType))]));
    }

    /// <summary>Reads a definition in the wanted or the default format, without <c>.platform</c>.</summary>
    public static Definition Read(Store store, Item item, string? format)
    {
        var kind = RequireKind(item);
        var wanted = DefinitionRules.ResolveFormat(kind, format) ?? kind.DefaultFormat;
        var definition = store.GetDefinition(item.Id)
            ?? DefaultDefinitions.For(item, wanted)
            ?? throw ApiException.NotEmulated($"the definition of a {item.Type} seeded without one");
        if (definition.Format is Pbix.Format or Pbix.WorkbookFormat)
        {
            throw ApiException.NotEmulated($"unpacking an imported file into the definition of a {item.Type}");
        }

        if (wanted is not null && wanted != definition.Format)
        {
            definition = item.Type switch
            {
                "Notebook" => NotebookFormats.Convert(definition, wanted),
                "SemanticModel" => ModelFormats.Convert(definition, wanted),
                _ => throw ApiException.NotEmulated($"converting a {item.Type} definition from {definition.Format} to {wanted}"),
            };
        }

        return definition;
    }

    private static void MapCollection(IEndpointRouteBuilder routes, string collection, string? itemType)
    {
        var single = $"/v1/workspaces/{{workspaceId}}/{collection}/{{itemId}}";

        routes.MapPost($"{single}/getDefinition", (
            string workspaceId, string itemId, HttpContext context, Store store, Operations operations) =>
        {
            var item = Find(store, workspaceId, itemId, itemType);
            var format = context.Request.Query["format"].ToString();
            var response = Render(store, item.WorkspaceId, item.Id, format);
            return operations.RespondsLater
                ? operations.Run(context, OperationKind.GetDefinition, item, format: format)
                : Results.Ok(response);
        });

        routes.MapPost($"{single}/updateDefinition", async (
            string workspaceId, string itemId, HttpContext context, Store store, Operations operations) =>
        {
            var item = Find(store, workspaceId, itemId, itemType);
            var body = await context.Request.ReadBodyAsync(TextileJsonContext.Default.UpdateDefinitionRequest);
            Items.RefuseField(body.Options, "options", "updating definitions");
            var definition = DefinitionRules.Check(
                RequireKind(item),
                body.Definition ?? throw ApiException.BadRequest("InvalidRequest", "definition is required."));
            var platform = string.Equals(context.Request.Query["updateMetadata"], "true", StringComparison.OrdinalIgnoreCase)
                ? definition.Platform
                : null;
            if (platform is { DisplayName: not null } or { Description: not null })
            {
                Workspaces.ValidateUpdate(new UpdateRequest(platform.DisplayName, platform.Description), Items.MaxDescription);
            }

            Lakehouses.CheckName(item.Type, platform?.DisplayName);
            if (item.Type == Lakehouses.ItemType
                && (Lakehouses.DefaultSchema(store.GetDefinition(item.Id)) is null) != (Lakehouses.DefaultSchema(definition.Definition) is null))
            {
                throw ApiException.BadRequest("InvalidRequest", "Schemas of a lakehouse can only be enabled when it is created.");
            }

            void Update()
            {
                store.SetDefinition(item.Id, definition.Definition, definition.SemanticModelId, definition.Roles);
                store.UpdateItem(item.WorkspaceId, item.Id, item.Type, platform?.DisplayName, platform?.Description);
            }

            if (operations.RespondsLater)
            {
                return operations.Run(context, OperationKind.UpdateDefinition, item, Update);
            }

            store.InTransaction(Update);
            return itemType == Lakehouses.ItemType
                ? Results.Ok(ItemResponse.From(store.GetItem(item.WorkspaceId, item.Id)))
                : Results.Ok();
        });
    }

    private static Item Find(Store store, string workspaceId, string itemId, string? itemType) => store.GetItem(
        RequestReader.ParseId(workspaceId, "workspaceId"), RequestReader.ParseId(itemId, "itemId"), itemType);

    private static Kind RequireKind(Item item) => Kinds.Find(item.Type)
        ?? throw ApiException.BadRequest(
            "OperationNotSupportedForItem", $"textile does not support definitions for items of type {item.Type}.");
}
