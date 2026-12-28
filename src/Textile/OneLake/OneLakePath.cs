using Textile.Core;
using Textile.Fabric;

namespace Textile.OneLake;

/// <summary>
/// A place in OneLake. <c>ItemName</c> is how the caller wrote the item, and <c>Path</c> starts at the item.
/// Workspaces and items have names or IDs, but not one of each.
/// </summary>
public sealed record OneLakePath(Item Item, string ItemName, string Path)
{
    // Every item has a fixed first level. Tables of a lakehouse with schemas are one level deeper, but only by convention.
    public static readonly string[] ManagedFolders = ["Files", "Tables"];

    private static readonly DateTimeOffset ManagedSince = new(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Whether this is the item itself or one of its fixed folders, which only Fabric can change.</summary>
    public bool IsManaged => Path.Length == 0 || ManagedFolders.Contains(Path);

    public static Workspace ParseWorkspace(Store store, string name)
    {
        if (Guid.TryParse(name, out var id))
        {
            try
            {
                return store.GetWorkspace(id.ToString());
            }
            catch (ApiException)
            {
                // Its answer is the one of the Fabric API.
            }
        }
        else if (store.FindWorkspace(name) is { } workspace)
        {
            return workspace;
        }

        throw ApiException.NotFound("WorkspaceNotFound", $"Workspace '{name}' is not found.");
    }

    /// <summary>Reads the path below a workspace, whose first part is the item.</summary>
    public static OneLakePath Parse(Store store, string workspaceName, string path)
    {
        var workspace = ParseWorkspace(store, workspaceName);
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            throw ApiException.BadRequest("OperationNotAllowedOnThePath", "Workspaces can only be changed in Fabric.");
        }

        var item = Guid.TryParse(workspaceName, out _) ? FindById(store, parts[0]) : FindByName(store, workspace, parts[0]);
        if (item is null || item.WorkspaceId != workspace.Id)
        {
            throw ApiException.NotFound(
                "ArtifactNotFound",
                $"Artifact '{parts[0]}' is not found in workspace '{workspaceName}'. Use names with the item type, or IDs, for both.");
        }

        return item.Type == Lakehouses.ItemType
            ? new OneLakePath(item, parts[0], string.Join('/', parts[1..]))
            : throw ApiException.NotEmulated($"the OneLake files of {item.Type} items");
    }

    /// <summary>The file or folder here, if there is one.</summary>
    public StoredFile? Find(Store store) => IsManaged ? Managed(Path) : store.FindFile(Item.Id, Path);

    public StoredFile Require(Store store) =>
        Find(store) ?? throw ApiException.NotFound("PathNotFound", "The specified path does not exist.");

    /// <summary>Refuses to change what belongs to Fabric.</summary>
    public OneLakePath RequireChangeable(string method) => !IsManaged && ManagedFolders.Contains(Path.Split('/')[0])
        ? this
        : throw ApiException.BadRequest(
            "OperationNotAllowedOnThePath", $"{method} call is not allowed on {(Path.Length == 0 ? "item" : Path)} path.");

    /// <summary>Everything in a folder, and in the folders in it if <paramref name="recursive"/>.</summary>
    public IEnumerable<StoredFile> List(Store store, bool recursive) => Path.Length > 0
        ? store.ListFiles(Item.Id, Path, recursive)
        : ManagedFolders.SelectMany(name => recursive ? store.ListFiles(Item.Id, name, true).Prepend(Managed(name)) : [Managed(name)]);

    /// <summary>The path as the caller would write it, starting with the item.</summary>
    public string Name(string path) => path.Length == 0 ? ItemName : $"{ItemName}/{path}";

    public static OneLakePath ForItem(Item item, bool byId) => new(item, byId ? item.Id : $"{item.DisplayName}.{item.Type}", "");

    private StoredFile Managed(string path) => new(
        Item.Id, path, true, 0, $"0x8DC0A4F{Item.Id[^8..].ToUpperInvariant()}", ManagedSince, ManagedSince, new ContentHeaders(), null);

    private static Item? FindById(Store store, string id) => Guid.TryParse(id, out var parsed) ? store.FindItem(parsed.ToString()) : null;

    private static Item? FindByName(Store store, Workspace workspace, string name)
    {
        var dot = name.LastIndexOf('.');
        return dot > 0 && Kinds.CanonicalType(name[(dot + 1)..]) is { } type ? store.FindItem(workspace.Id, type, name[..dot]) : null;
    }
}
