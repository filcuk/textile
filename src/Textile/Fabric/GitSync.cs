using System.Text;
using System.Text.Json;
using Textile.Core;

namespace Textile.Fabric;

public sealed record CommitToGitRequest(
    string? Mode, string? WorkspaceHead, string? Comment, IReadOnlyList<GitItemIdentifier?>? Items, JsonElement? ItemsWithFileSelection);

public sealed record GitConflictResolution(string? ConflictResolutionType, string? ConflictResolutionPolicy);

public sealed record GitUpdateOptions(bool? AllowOverrideItems, JsonElement? ItemOptionsByLogicalId, JsonElement? DeploymentPlan);

public sealed record UpdateFromGitRequest(
    string? WorkspaceHead, string? RemoteCommitHash, GitConflictResolution? ConflictResolution, GitUpdateOptions? Options);

/// <summary>Moves changes between a workspace and Git. Each call takes effect completely or not at all.</summary>
public static class GitSync
{
    private const string All = "All";
    private const string Selective = "Selective";
    private const string FileLevelSelective = "FileLevelSelective";
    private const string Model = "SemanticModel";
    private const string Report = "Report";

    /// <summary>Checks what can be told from the request alone.</summary>
    public static void Check(CommitToGitRequest body)
    {
        RequestReader.CheckLength(body.Comment, 300, "comment");
        if (body.Mode == FileLevelSelective)
        {
            throw ApiException.NotEmulated("committing single files of an item");
        }

        if (body.Mode is not (All or Selective))
        {
            throw ApiException.BadRequest("InvalidRequest", $"mode must be {All}, {Selective} or {FileLevelSelective}.");
        }

        if (body.ItemsWithFileSelection is { ValueKind: not JsonValueKind.Null } || (body.Mode == All && body.Items is { Count: > 0 }))
        {
            throw ApiException.BadRequest("InvalidRequest", $"The mode {body.Mode} does not take this list of items.");
        }

        if (body.Mode == Selective && body.Items is not { Count: > 0 })
        {
            throw ApiException.BadRequest("InvalidRequest", $"items is required for the mode {Selective}.");
        }
    }

    public static void Check(UpdateFromGitRequest body)
    {
        Items.RefuseField(body.Options?.DeploymentPlan, "deploymentPlan", "updating from Git");
        Items.RefuseField(body.Options?.ItemOptionsByLogicalId, "itemOptionsByLogicalId", "updating from Git");
        if (string.IsNullOrEmpty(body.RemoteCommitHash))
        {
            throw ApiException.BadRequest("InvalidRequest", "remoteCommitHash is required.");
        }

        if (body.ConflictResolution is { } resolution
            && (resolution.ConflictResolutionType != "Workspace"
                || resolution.ConflictResolutionPolicy is not (Git.PreferRemote or Git.PreferWorkspace)))
        {
            throw ApiException.BadRequest(
                "InvalidRequest", $"conflictResolution needs the type Workspace, and the policy {Git.PreferRemote} or {Git.PreferWorkspace}.");
        }
    }

    public static void Commit(Store store, GitConnection connection, CommitToGitRequest body, DateTimeOffset now)
    {
        CheckHead(body.WorkspaceHead, connection.Head, "workspaceHead");
        var comparison = GitComparison.Of(store, connection);
        if (connection.Head != comparison.RemoteHead)
        {
            throw ApiException.BadRequest(
                "CommitFailedDueToIncomingChanges", "The branch has commits that the workspace does not have yet. Update the workspace from Git first.");
        }

        var wanted = body.Mode == All ? comparison.Items : Select(comparison.Items, body.Items!);
        var selected = wanted.Where(item => item.WorkspaceChange is not null).ToList();
        if (selected.Count == 0)
        {
            throw ApiException.BadRequest("NoChangesToCommit", "There are no changes to commit.");
        }

        var files = store.ReadGitFiles(comparison.RemoteHead);
        var root = GitItems.Root(connection.Directory);
        foreach (var item in selected.Where(item => item.Remote is not null))
        {
            RemoveBelow(files, $"{root}{item.Remote!.Path}/");
        }

        // The place of every item must be known before reading them again, because reports refer to their models.
        var usedIds = comparison.Items.Except(selected).Select(item => item.LogicalId).ToHashSet();
        var bases = comparison.Items.Except(selected).Select(item => item.Base).OfType<GitBase>().ToList();
        var places = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in selected.Where(item => item.Workspace is not null))
        {
            var current = item.Workspace!;
            var logicalId = item.LogicalId is { } known && usedIds.Add(known) ? known : Guid.NewGuid().ToString();
            usedIds.Add(logicalId);
            store.SetLogicalId(current.ItemId!, logicalId);
            var directory = current.Directory;
            var place = $"{root}{current.Path}/";
            if (!places.Add(place) || files.Keys.Any(path => path.StartsWith(place, StringComparison.OrdinalIgnoreCase)))
            {
                directory = $"{logicalId}.{current.Type}";
            }

            bases.Add(new GitBase(current.ItemId, logicalId, current.Type, current.Name, directory, new Dictionary<string, string>(), new Dictionary<string, string>()));
        }

        var committed = GitItems.FromWorkspace(store, connection.WorkspaceId, bases, []).ToDictionary(item => item.ItemId!);
        foreach (var (index, entry) in bases.Index().ToList())
        {
            if (entry.ItemId is null || entry.Workspace.Count > 0)
            {
                continue;
            }

            var item = committed[entry.ItemId];
            foreach (var (path, file) in item.Files.Where(file => file.Key != GitItems.FolderEntry))
            {
                files[$"{root}{item.Path}/{path}"] = file;
            }

            bases[index] = entry with { Workspace = item.Hashes, Remote = item.Hashes };
        }

        CheckNames(GitItems.FromFiles(files, connection.Directory), "DuplicateDisplayNameAndType", "in the connected Git folder");
        var branch = store.FindGitBranch(connection.Repository, connection.Branch)!;
        var commit = store.AddGitCommit(
            branch.Head,
            string.IsNullOrEmpty(body.Comment) ? $"Committing {selected.Count} {(selected.Count == 1 ? "item" : "items")} from Fabric" : body.Comment,
            now,
            files);
        store.SetGitHead(branch, commit.Id);
        store.SetGitBases(connection.WorkspaceId, bases);
        store.SetGitConnection(connection with { Head = commit.Id, SyncedAt = now });
    }

    public static void Update(Store store, GitConnection connection, UpdateFromGitRequest body, DateTimeOffset now)
    {
        CheckHead(body.WorkspaceHead ?? "", connection.Head ?? "", "workspaceHead");
        var comparison = GitComparison.Of(store, connection);
        var unnamed = comparison.Items.Where(item => item.Workspace is { LogicalId: null } && item.Remote is not null).ToList();
        if (unnamed.Count > 0)
        {
            unnamed.ForEach(item => store.SetLogicalId(item.Workspace!.ItemId!, item.Remote!.LogicalId!));
            comparison = GitComparison.Of(store, connection);
        }

        CheckHead(body.RemoteCommitHash, comparison.RemoteHead, "remoteCommitHash");

        var policy = body.ConflictResolution?.ConflictResolutionPolicy;
        var conflicts = comparison.Items.Where(item => item.ConflictType == GitChange.Conflict).ToList();
        if (conflicts.Count > 0 && policy is null)
        {
            throw ApiException.BadRequest(
                "UnresolvedConflicts",
                $"These items changed in both the workspace and Git: {List(conflicts)}. Set conflictResolution to choose a side.");
        }

        var incoming = comparison.Items
            .Where(item => item.RemoteChange is not null && item.ConflictType != GitChange.SameChanges
                && (item.ConflictType != GitChange.Conflict || policy == Git.PreferRemote))
            .ToList();
        var overridden = incoming.Where(item => item.Workspace is not null).ToList();
        if (overridden.Count > 0 && body.Options?.AllowOverrideItems != true)
        {
            throw ApiException.BadRequest(
                "OverrideItemsNotAllowed", $"The update would change or delete these items: {List(overridden)}. Allow it with options.allowOverrideItems.");
        }

        CheckNames(
            comparison.Items.Select(item => incoming.Contains(item) ? item.Remote : item.Workspace).OfType<GitItem>(),
            "PotentialDuplicateDisplayNameAndType", "in the workspace");
        var ids = Apply(store, connection.WorkspaceId, comparison.Items, incoming);
        SaveBases(store, connection, comparison.Items, incoming, ids);
        store.SetGitConnection(connection with { Head = comparison.RemoteHead, SyncedAt = now });
    }

    /// <summary>Makes the items the same as in Git. Returns the workspace item of each one that is left.</summary>
    private static Dictionary<GitChange, string> Apply(
        Store store, string workspaceId, IReadOnlyList<GitChange> all, IReadOnlyList<GitChange> incoming)
    {
        var ids = all.Where(item => item.Workspace is not null && !(incoming.Contains(item) && item.Remote is null))
            .ToDictionary(item => item, item => item.Workspace!.ItemId!);

        // Names can move from one item to another, so all old ones are given up first.
        foreach (var item in incoming.Where(item => item.Workspace is not null && item.Workspace.Name != item.Remote?.Name))
        {
            store.UpdateItem(workspaceId, item.Workspace!.ItemId!, null, $"textile_{Guid.NewGuid():N}", null);
        }

        foreach (var item in incoming.Where(item => item.Remote is not null).OrderBy(item => item.Remote!.Type == Report))
        {
            var remote = item.Remote!;
            var definition = DefinitionRules.Check(Kinds.Find(remote.Type)!, ReadParts(store, remote, all, ids));
            var folder = Folders.Ensure(store, workspaceId, remote.Folder);
            var description = GitItems.ReadDescription(remote);
            var target = Items.Build(
                workspaceId, item.Workspace?.ItemId, remote.Type, remote.Name, description, remote.LogicalId, folder);
            if (item.Workspace is null)
            {
                Definitions.AddItem(store, target, definition with { Platform = null });
            }
            else
            {
                Lakehouses.CheckSchemas(store.GetItem(workspaceId, target.Id), store.GetDefinition(target.Id), definition.Definition);
                store.SetDefinition(target.Id, definition.Definition, definition.SemanticModelId, definition.Roles);
                store.UpdateItem(workspaceId, target.Id, null, target.DisplayName, description);
                store.MoveItem(workspaceId, target.Id, folder);
                store.SetLogicalId(target.Id, remote.LogicalId!);
            }

            ids[item] = target.Id;
        }

        foreach (var item in incoming.Where(item => item.Remote is null && item.Workspace is not null).OrderBy(item => item.Workspace!.Type != Report))
        {
            if (item.Workspace!.Type == Model && store.ListBoundReports(item.Workspace.ItemId!) is { Count: > 0 } reports)
            {
                throw ApiException.BadRequest(
                    "DependencyDeletionFailed",
                    $"The semantic model '{item.Workspace.Name}' cannot be deleted, because the report '{reports[0].DisplayName}' still uses it.");
            }

            store.DeleteItem(workspaceId, item.Workspace.ItemId!, null);
        }

        return ids;
    }

    /// <summary>Remembers the new common state. What the workspace had changed before is still a change.</summary>
    private static void SaveBases(
        Store store, GitConnection connection, IReadOnlyList<GitChange> all, IReadOnlyList<GitChange> incoming, Dictionary<GitChange, string> ids)
    {
        var bases = new List<(GitBase Base, bool IsClean)>();
        foreach (var item in all)
        {
            var isIncoming = incoming.Contains(item);
            if (item.RemoteChange is not null && !isIncoming)
            {
                // The workspace keeps its version, which from now on differs from the one in Git.
                if (item.StartSync(fromRemote: false) is { } kept)
                {
                    bases.Add((kept, item.ConflictType == GitChange.SameChanges));
                }
            }
            else if (item.Remote is { } remote)
            {
                bases.Add((
                    new GitBase(
                        ids.GetValueOrDefault(item), remote.LogicalId, remote.Type, remote.Name, remote.Directory,
                        item.Base?.Workspace ?? new Dictionary<string, string>(), remote.Hashes),
                    isIncoming || item.WorkspaceChange is null));
            }
        }

        var current = GitItems.FromWorkspace(store, connection.WorkspaceId, [.. bases.Select(entry => entry.Base)], []).ToDictionary(item => item.ItemId!);
        store.SetGitBases(connection.WorkspaceId, bases.Select(entry =>
            entry.IsClean && entry.Base.ItemId is not null ? entry.Base with { Workspace = current[entry.Base.ItemId].Hashes } : entry.Base));
    }

    /// <summary>The definition of an item in Git. A report gets the ID of the model that its path leads to.</summary>
    private static List<DefinitionPart> ReadParts(Store store, GitItem item, IReadOnlyList<GitChange> all, Dictionary<GitChange, string> ids)
    {
        var parts = new List<DefinitionPart>();
        foreach (var (path, file) in item.Files.Where(file => file.Key is not (GitItems.FolderEntry or DefinitionRules.PlatformPath)))
        {
            var content = file.Content;
            if (item.Type == Report && path == GitItems.ReportConnection)
            {
                if (GitItems.ReadModelPath(content) is { } modelPath)
                {
                    var place = GitItems.Resolve(item.Path, modelPath);
                    var model = all.FirstOrDefault(other => other.Remote is { Type: Model } remote && remote.Path == place);
                    content = model is not null && ids.TryGetValue(model, out var id)
                        ? GitItems.Connect(content, "byConnection", "connectionString", $"semanticmodelid={id}")
                        : throw MissingModel(item, $"at '{modelPath}'");
                }
                else if (DefinitionRules.FindSemanticModelId(new DefinitionPart(path, content)) is { } id && store.FindItem(id) is not { Type: Model })
                {
                    throw MissingModel(item, id);
                }
            }

            parts.Add(new DefinitionPart(path, content));
        }

        return parts;
    }

    private static ApiException MissingModel(GitItem report, string model) => ApiException.BadRequest(
        "MissingDependency", $"The semantic model {model}, which the report '{report.Name}' uses, does not exist in the workspace.");

    /// <summary>Finds the items that a caller names by their IDs.</summary>
    private static List<GitChange> Select(IReadOnlyList<GitChange> all, IReadOnlyList<GitItemIdentifier?> identifiers) =>
    [
        .. identifiers.Select(identifier =>
        {
            var objectId = RequestReader.ParseOptionalId(identifier?.ObjectId, "objectId");
            var logicalId = RequestReader.ParseOptionalId(identifier?.LogicalId, "logicalId");
            if (objectId is null && logicalId is null)
            {
                throw ApiException.BadRequest("InvalidRequest", "Every entry in items needs an objectId or a logicalId.");
            }

            return all.FirstOrDefault(item =>
                    (objectId is null || (item.Workspace?.ItemId ?? item.Base?.ItemId) == objectId) && (logicalId is null || item.LogicalId == logicalId))
                ?? throw ApiException.NotFound("ItemNotFound", $"The requested item {objectId ?? logicalId} was not found.");
        }).Distinct(),
    ];

    private static void CheckHead(string? given, string? actual, string field)
    {
        if (given is not null && given != (actual ?? ""))
        {
            throw ApiException.BadRequest("WorkspaceHeadMismatch", $"{field} is '{given}', but should be '{actual}'.");
        }
    }

    private static void CheckNames(IEnumerable<GitItem> items, string code, string place)
    {
        var names = new HashSet<(string, string)>();
        foreach (var item in items)
        {
            if (!names.Add((item.Type, item.Name.ToUpperInvariant())))
            {
                throw ApiException.BadRequest(code, $"There would be two items of type {item.Type} with the name '{item.Name}' {place}.");
            }
        }
    }

    private static void RemoveBelow(SortedDictionary<string, GitFile> files, string folder)
    {
        foreach (var path in files.Keys.Where(path => path.StartsWith(folder, StringComparison.Ordinal)).ToList())
        {
            files.Remove(path);
        }
    }

    private static string List(IEnumerable<GitChange> items) =>
        string.Join(", ", items.Select(item => $"{item.Type} '{item.Name}'").Take(10));
}
