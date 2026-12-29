using Textile.Core;

namespace Textile.Fabric;

/// <summary>One item on both sides, and how each side changed since they were last in sync.</summary>
public sealed record GitChange(GitBase? Base, GitItem? Workspace, GitItem? Remote)
{
    public const string Added = "Added";
    public const string Deleted = "Deleted";
    public const string Modified = "Modified";
    public const string NoConflict = "None";
    public const string Conflict = "Conflict";
    public const string SameChanges = "SameChanges";

    public string Type => Workspace?.Type ?? Remote?.Type ?? Base!.Type;

    public string Name => Workspace?.Name ?? Remote?.Name ?? Base!.Name;

    public string? LogicalId => Workspace?.LogicalId ?? Remote?.LogicalId ?? Base?.LogicalId;

    public string? WorkspaceChange { get; } = Compare(Base?.Workspace, Workspace);

    public string? RemoteChange { get; } = Compare(Base?.Remote, Remote);

    public string ConflictType => WorkspaceChange is null || RemoteChange is null
        ? NoConflict
        : Paths.All(path => GitItems.AreEquivalent(path, Workspace?.Files.GetValueOrDefault(path), Remote?.Files.GetValueOrDefault(path)))
            ? SameChanges
            : Conflict;

    private IEnumerable<string> Paths => new[] { Base?.Workspace.Keys, Base?.Remote.Keys, Workspace?.Files.Keys, Remote?.Files.Keys }
        .SelectMany(paths => paths ?? []).Distinct();

    public IReadOnlyList<GitFileChange> ListFiles() =>
    [
        .. from path in Paths.Where(path => path != GitItems.FolderEntry).Order(StringComparer.Ordinal)
           let workspace = Workspace?.Files.GetValueOrDefault(path)
           let remote = Remote?.Files.GetValueOrDefault(path)
           let here = Compare(Base?.Workspace.GetValueOrDefault(path), workspace?.Hash)
           let there = Compare(Base?.Remote.GetValueOrDefault(path), remote?.Hash)
           where here is not null || there is not null
           select new GitFileChange(path, here, there,
               here is null || there is null ? NoConflict : GitItems.AreEquivalent(path, workspace, remote) ? SameChanges : Conflict),
    ];

    /// <summary>The state in which one side is as it is now, and the other still has to take over its content.</summary>
    /// <param name="fromRemote">Whether the workspace has to take over the content of Git.</param>
    public GitBase? StartSync(bool fromRemote)
    {
        var (source, target) = fromRemote ? (Remote, Workspace) : (Workspace, Remote);
        if (target is null)
        {
            return null;
        }

        // What the source changes is what differs in meaning, so equivalent files count as unchanged.
        var current = target.Files.ToDictionary(file => file.Key, file => file.Value.Hash);
        var expected = target.Files.ToDictionary(
            file => file.Key,
            file => source?.Files.GetValueOrDefault(file.Key) is { } other && GitItems.AreEquivalent(file.Key, file.Value, other)
                ? other.Hash
                : file.Value.Hash);
        var place = Remote ?? target;
        return new GitBase(
            Workspace?.ItemId, Remote?.LogicalId ?? Workspace?.LogicalId, target.Type, place.Name, place.Directory,
            fromRemote ? current : expected, fromRemote ? expected : current);
    }

    private static string? Compare(IReadOnlyDictionary<string, string>? before, GitItem? now)
    {
        // A side without files did not have the item.
        var existed = before is { Count: > 0 };
        return (existed, now) switch
        {
            (false, null) => null,
            (false, _) => Added,
            (true, null) => Deleted,
            _ => before!.Count == now.Files.Count && before.All(file => now.Files.GetValueOrDefault(file.Key)?.Hash == file.Value) ? null : Modified,
        };
    }

    private static string? Compare(string? before, string? now) =>
        before == now ? null : before is null ? Added : now is null ? Deleted : Modified;
}

/// <summary>Compares a workspace with the branch it is connected to.</summary>
/// <param name="RemoteHead">The latest commit of the branch.</param>
/// <param name="Items">All items of both sides.</param>
public sealed record GitComparison(GitConnection Connection, string RemoteHead, IReadOnlyList<GitChange> Items)
{
    /// <summary>Items that changed on either side.</summary>
    public IReadOnlyList<GitChange> Changes { get; } =
        [.. Items.Where(item => item.WorkspaceChange is not null || item.RemoteChange is not null)];

    public static GitComparison Of(Store store, GitConnection connection)
    {
        GitComparison? result = null;
        store.InTransaction(() =>
        {
            var (head, remote) = ReadRemote(store, connection);
            var bases = store.ListGitBases(connection.WorkspaceId);
            var workspace = GitItems.FromWorkspace(store, connection.WorkspaceId, bases, remote);
            result = new GitComparison(connection, head, Match(bases, workspace, remote));
        });
        return result!;
    }

    public static (string Head, List<GitItem> Items) ReadRemote(Store store, GitConnection connection)
    {
        var branch = store.FindGitBranch(connection.Repository, connection.Branch)
            ?? throw new InvalidOperationException("A connected branch cannot disappear.");
        return (branch.Head, GitItems.FromFiles(store.ReadGitFiles(branch.Head), connection.Directory));
    }

    /// <summary>
    /// Finds out which items are the same. Those that were in sync are known; new ones match by logical ID,
    /// and otherwise by type and name.
    /// </summary>
    public static List<GitChange> Match(IReadOnlyList<GitBase> bases, IReadOnlyList<GitItem> workspace, IReadOnlyList<GitItem> remote)
    {
        var here = workspace.ToList();
        var there = remote.ToList();
        var matches = new List<GitChange>();
        foreach (var entry in bases)
        {
            matches.Add(new GitChange(
                entry,
                Take(here, item => item.ItemId == entry.ItemId) ?? Take(here, item => item.LogicalId is not null && item.LogicalId == entry.LogicalId),
                Take(there, item => item.LogicalId == entry.LogicalId)));
        }

        var known = here.Select(item => item.LogicalId).ToHashSet();
        matches.AddRange(here.Select(item => new GitChange(
            null,
            item,
            Take(there, other => other.LogicalId == item.LogicalId)
                ?? Take(there, other => !known.Contains(other.LogicalId) && IsNamesake(item, other)))));
        matches.AddRange(there.Select(item => new GitChange(null, null, item)));
        return matches;
    }

    public static bool IsNamesake(GitItem a, GitItem b) =>
        a.Type == b.Type && a.Name.Equals(b.Name, StringComparison.OrdinalIgnoreCase);

    private static GitItem? Take(List<GitItem> items, Predicate<GitItem> match)
    {
        var index = items.FindIndex(match);
        if (index < 0)
        {
            return null;
        }

        var found = items[index];
        items.RemoveAt(index);
        return found;
    }
}
