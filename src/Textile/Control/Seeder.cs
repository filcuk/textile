using System.Text.Json;
using System.Text.Json.Serialization;
using Textile.Core;
using Textile.Fabric;

namespace Textile.Control;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SeedDocument(IReadOnlyList<SeedWorkspace>? Workspaces, IReadOnlyList<SeedCapacity>? Capacities);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SeedCapacity(string? Id, string? DisplayName, string? Sku, string? Region, string? State);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SeedWorkspace(
    string? Id, string? DisplayName, string? Description, string? Type, string? CapacityId, IReadOnlyList<SeedItem>? Items);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SeedItem(string? Id, string? Type, string? DisplayName, string? Description, string? LogicalId, DefinitionBody? Definition,
    string? Folder);

/// <summary>The created objects in document order, so callers can learn generated IDs.</summary>
public sealed record SeedResponse(
    IReadOnlyList<WorkspaceResponse> Workspaces, IReadOnlyList<ItemResponse> Items, IReadOnlyList<CapacityResponse> Capacities);

public static class Seeder
{
    private static readonly string[] WorkspaceTypes = ["Workspace", "Personal", "AdminWorkspace"];

    public static void ApplyAtStartup(Store store, string? seed)
    {
        if (seed is null || !store.IsEmpty)
        {
            return;
        }

        using var stream = seed == "demo"
            ? typeof(Seeder).Assembly.GetManifestResourceStream("demo.json")!
            : File.OpenRead(seed);
        Apply(store, JsonSerializer.Deserialize(stream, TextileJsonContext.Default.SeedDocument)
            ?? throw new JsonException("The seed file is empty."));
    }

    /// <summary>Adds everything in the document, or nothing if any part is invalid.</summary>
    public static SeedResponse Apply(Store store, SeedDocument document)
    {
        var workspaces = new List<WorkspaceResponse>();
        var items = new List<ItemResponse>();
        var capacities = new List<CapacityResponse>();
        store.InTransaction(() =>
        {
            foreach (var seed in document.Capacities ?? [])
            {
                var capacity = Capacities.Build(seed.Id, seed.DisplayName, seed.Sku, seed.Region, seed.State);
                store.AddCapacity(capacity);
                capacities.Add(CapacityResponse.From(capacity));
            }

            foreach (var seed in document.Workspaces ?? [])
            {
                var type = seed.Type ?? "Workspace";
                if (!WorkspaceTypes.Contains(type))
                {
                    throw ApiException.BadRequest("InvalidRequest", $"Unknown workspace type '{type}'.");
                }

                var workspace = Workspaces.Build(seed.Id, seed.DisplayName, seed.Description, type, seed.CapacityId);
                store.AddWorkspace(workspace);
                workspaces.Add(WorkspaceResponse.From(workspace));
                foreach (var entry in seed.Items ?? [])
                {
                    // Any published type may be seeded, including ones the API cannot create.
                    var itemType = Kinds.CanonicalType(entry.Type)
                        ?? throw ApiException.BadRequest("InvalidItemType", $"Unknown item type '{entry.Type}'.");
                    var item = Items.Build(
                        workspace.Id, entry.Id, itemType, entry.DisplayName, entry.Description, entry.LogicalId,
                        Folders.Ensure(store, workspace.Id, entry.Folder));
                    if (entry.Definition is null)
                    {
                        store.AddItem(item);
                    }
                    else
                    {
                        var kind = Kinds.Find(itemType)
                            ?? throw ApiException.NotEmulated($"definitions for items of type {itemType}");
                        item = Definitions.AddItem(store, item, DefinitionRules.Check(kind, entry.Definition));
                    }

                    items.Add(ItemResponse.From(item));
                }
            }
        });
        return new SeedResponse(workspaces, items, capacities);
    }
}
