using Textile.Core;

namespace Textile.Fabric;

public sealed record FolderResponse(string Id, string DisplayName, string WorkspaceId, string? ParentFolderId)
{
    public static FolderResponse From(Folder folder) => new(folder.Id, folder.DisplayName, folder.WorkspaceId, folder.ParentId);
}

public sealed record FolderList(IReadOnlyList<FolderResponse> Value, string? ContinuationToken, string? ContinuationUri);

/// <summary>Body for creating a folder, and for renaming it.</summary>
public sealed record FolderRequest(string? DisplayName, string? ParentFolderId);

/// <summary>Body for moving a folder or an item.</summary>
public sealed record MoveRequest(string? TargetFolderId);

public sealed record BulkMoveRequest(string? TargetFolderId, IReadOnlyList<string?>? Items);

public sealed record MovedItems(IReadOnlyList<ItemResponse> Value);

public static class Folders
{
    private const int MaxDepth = 10;
    private const int MaxName = 255;
    private const int MaxMovedItems = 50;
    private const string ForbiddenCharacters = "~\"#.&*:<>?/{|}";
    private static readonly string[] ReservedNames = ["$recycle.bin", "recycled", "recycler"];

    public static void MapFolders(this IEndpointRouteBuilder routes)
    {
        const string List = "/v1/workspaces/{workspaceId}/folders";
        const string Single = $"{List}/{{folderId}}";

        routes.MapGet(List, (string workspaceId, HttpRequest request, Store store, TextileOptions options) =>
        {
            var page = store.ListFolders(
                RequestReader.ParseId(workspaceId, "workspaceId"), ReadScope(request), Paging.ReadPosition(request), options.PageSize);
            var token = Paging.Token(page.Next);
            return Results.Ok(new FolderList([.. page.Rows.Select(FolderResponse.From)], token, Paging.Uri(request, token)));
        });

        routes.MapPost(List, async (string workspaceId, HttpRequest request, Store store) =>
        {
            var id = RequestReader.ParseId(workspaceId, "workspaceId");
            var body = await request.ReadBodyAsync(TextileJsonContext.Default.FolderRequest);
            var folder = Create(
                store, id, RequestReader.ParseOptionalId(body.ParentFolderId, "parentFolderId"), CheckName(body.DisplayName));
            return Results.Json(FolderResponse.From(folder), TextileJsonContext.Default.FolderResponse, statusCode: 201);
        });

        routes.MapGet(Single, (string workspaceId, string folderId, Store store) =>
            Results.Ok(FolderResponse.From(Find(store, workspaceId, folderId))));

        routes.MapPatch(Single, async (string workspaceId, string folderId, HttpRequest request, Store store) =>
        {
            var body = await request.ReadBodyAsync(TextileJsonContext.Default.FolderRequest);
            var renamed = Find(store, workspaceId, folderId) with { DisplayName = CheckName(body.DisplayName) };
            store.UpdateFolder(renamed);
            return Results.Ok(FolderResponse.From(renamed));
        });

        routes.MapDelete(Single, (string workspaceId, string folderId, Store store) =>
        {
            store.InTransaction(() =>
            {
                var folder = Find(store, workspaceId, folderId);
                var inside = new FolderScope(folder.Id, false);
                if (store.ListFolders(folder.WorkspaceId, inside, 0, 1).Rows.Count > 0
                    || store.ListItems(folder.WorkspaceId, null, 0, 1, inside).Rows.Count > 0)
                {
                    throw ApiException.BadRequest("FolderNotEmpty", "The requested folder was not empty.");
                }

                store.DeleteFolder(folder.Id);
            });
            return Results.Ok();
        });

        routes.MapPost($"{Single}/move", async (string workspaceId, string folderId, HttpRequest request, Store store) =>
        {
            var target = await ReadTargetAsync(request);
            Folder? moved = null;
            store.InTransaction(() =>
            {
                var folder = Find(store, workspaceId, folderId);
                var parents = target is null ? [] : PathTo(store, folder.WorkspaceId, target);
                if (parents.Any(parent => parent.Id == folder.Id))
                {
                    throw ApiException.BadRequest("InfiniteFolderHierarchyLoop", "A folder cannot be moved into itself or a folder inside it.");
                }

                var inside = store.ListFolders(folder.WorkspaceId, new FolderScope(folder.Id, true), 0, int.MaxValue - 1).Rows;
                CheckDepth(parents.Count + Height(folder.Id, inside));
                moved = folder with { ParentId = target };
                store.UpdateFolder(moved);
            });
            return Results.Ok(FolderResponse.From(moved!));
        });

        routes.MapPost("/v1/workspaces/{workspaceId}/items/{itemId}/move", async (
            string workspaceId, string itemId, HttpRequest request, Store store) =>
        {
            var target = await ReadTargetAsync(request);
            return MoveItems(store, workspaceId, [itemId], target);
        });

        routes.MapPost("/v1/workspaces/{workspaceId}/items/bulkMove", async (string workspaceId, HttpRequest request, Store store) =>
        {
            var body = await request.ReadBodyAsync(TextileJsonContext.Default.BulkMoveRequest);
            return body.Items is { Count: > 0 and <= MaxMovedItems } items
                ? MoveItems(store, workspaceId, items, RequestReader.ParseOptionalId(body.TargetFolderId, "targetFolderId"))
                : throw ApiException.BadRequest("InvalidRequest", $"items must contain 1 to {MaxMovedItems} IDs.");
        });
    }

    /// <summary>Reads <c>rootFolderId</c> and <c>recursive</c>, which lists of folders and items share.</summary>
    public static FolderScope ReadScope(HttpRequest request)
    {
        var recursive = request.Query["recursive"].ToString();
        return new FolderScope(
            RequestReader.ParseOptionalId(request.Query["rootFolderId"], "rootFolderId"),
            recursive.Length == 0 || (bool.TryParse(recursive, out var value)
                ? value
                : throw ApiException.BadRequest("InvalidParameter", "recursive must be true or false.")));
    }

    /// <summary>Finds a folder by its path, such as <c>Sales/Raw</c>, and creates what is missing. Returns its ID.</summary>
    public static string? Ensure(Store store, string workspaceId, string? path)
    {
        string? parent = null;
        foreach (var name in path?.Split('/', StringSplitOptions.RemoveEmptyEntries) ?? [])
        {
            var existing = store.ListFolders(workspaceId, new FolderScope(parent, false), 0, int.MaxValue - 1).Rows
                .FirstOrDefault(folder => folder.DisplayName.Equals(name, StringComparison.OrdinalIgnoreCase));
            parent = (existing ?? Create(store, workspaceId, parent, CheckName(name))).Id;
        }

        return parent;
    }

    /// <summary>The path of every folder in a workspace, such as <c>Sales/Raw</c>, by its ID.</summary>
    public static Dictionary<string, string> ListPaths(Store store, string workspaceId)
    {
        var folders = store.ListFolders(workspaceId, FolderScope.Everything, 0, int.MaxValue - 1).Rows.ToDictionary(folder => folder.Id);
        string PathOf(Folder folder) => folder.ParentId is null
            ? folder.DisplayName
            : $"{PathOf(folders[folder.ParentId])}/{folder.DisplayName}";
        return folders.Values.ToDictionary(folder => folder.Id, PathOf);
    }

    private static Folder Create(Store store, string workspaceId, string? parentId, string name)
    {
        var folder = new Folder(Guid.NewGuid().ToString(), workspaceId, parentId, name);
        store.InTransaction(() =>
        {
            if (store.GetWorkspace(workspaceId).Type != "Workspace")
            {
                throw ApiException.BadRequest("WorkspaceNotSupported", "The specified workspace type doesn't support folders.");
            }

            CheckDepth((parentId is null ? 0 : PathTo(store, workspaceId, parentId).Count) + 1);
            store.AddFolder(folder);
        });
        return folder;
    }

    private static IResult MoveItems(Store store, string workspaceId, IReadOnlyList<string?> itemIds, string? target)
    {
        var id = RequestReader.ParseId(workspaceId, "workspaceId");
        var moved = new List<ItemResponse>();
        store.InTransaction(() =>
        {
            if (target is not null)
            {
                store.GetFolder(id, target);
            }

            var ids = itemIds.Select(itemId => RequestReader.ParseId(itemId ?? "", "itemId")).Distinct().ToList();
            foreach (var itemId in ids)
            {
                var item = store.GetItem(id, itemId);
                if (item.ParentId is null)
                {
                    moved.AddRange(store.MoveItem(id, itemId, target).Select(entry => ItemResponse.From(entry)));
                }
                else if (!ids.Contains(item.ParentId))
                {
                    throw ApiException.BadRequest("CannotMoveChildOnly", "Child item can't be moved without its parent item.");
                }
            }
        });
        return Results.Ok(new MovedItems(moved));
    }

    private static async Task<string?> ReadTargetAsync(HttpRequest request) => RequestReader.ParseOptionalId(
        (await request.ReadOptionalBodyAsync(TextileJsonContext.Default.MoveRequest))?.TargetFolderId, "targetFolderId");

    private static Folder Find(Store store, string workspaceId, string folderId) => store.GetFolder(
        RequestReader.ParseId(workspaceId, "workspaceId"), RequestReader.ParseId(folderId, "folderId"));

    /// <summary>The folder and everything above it, innermost first.</summary>
    private static List<Folder> PathTo(Store store, string workspaceId, string folderId)
    {
        var path = new List<Folder>();
        for (var next = folderId; next is not null; next = path[^1].ParentId)
        {
            path.Add(store.GetFolder(workspaceId, next));
        }

        return path;
    }

    private static int Height(string folderId, IReadOnlyList<Folder> inside) => 1 + inside
        .Where(folder => folder.ParentId == folderId)
        .Select(folder => Height(folder.Id, inside))
        .DefaultIfEmpty(0)
        .Max();

    private static void CheckDepth(int depth)
    {
        if (depth > MaxDepth)
        {
            throw ApiException.BadRequest("FolderDepthOutOfRange", $"Folders can be nested at most {MaxDepth} levels deep.");
        }
    }

    private static string CheckName(string? name)
    {
        if (string.IsNullOrEmpty(name))
        {
            throw ApiException.BadRequest("InvalidRequest", "displayName is required.");
        }

        return name.Length <= MaxName
            && name == name.Trim()
            && name.IndexOfAny(ForbiddenCharacters.ToCharArray()) < 0
            && !name.Any(char.IsControl)
            && !ReservedNames.Contains(name, StringComparer.OrdinalIgnoreCase)
            ? name
            : throw ApiException.BadRequest("InvalidFolderDisplayName", "The provided folder display name is invalid.");
    }
}
