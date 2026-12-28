using System.Security.Cryptography;
using System.Text;

namespace Textile.Core;

/// <summary>A repository, addressed as the Git providers do. The parts never contain a slash.</summary>
/// <param name="Owner">The organization for Azure DevOps, the owner for GitHub.</param>
public sealed record GitRepository(string Provider, string Owner, string? Project, string? Domain, string Name)
{
    public const string AzureDevOps = "AzureDevOps";
    public const string GitHub = "GitHub";

    /// <summary>The form in which the store keeps it.</summary>
    public string Key => string.Join('/', Provider, Domain, Owner, Project, Name);

    public static GitRepository Parse(string key)
    {
        var parts = key.Split('/');
        return new GitRepository(
            parts[0], parts[2], parts[3].Length > 0 ? parts[3] : null, parts[1].Length > 0 ? parts[1] : null, parts[4]);
    }
}

/// <param name="Head">ID of the latest commit. Every branch has one, because it starts with an empty commit.</param>
public sealed record GitBranch(GitRepository Repository, string Name, string Head);

public sealed record GitCommit(string Id, string? Parent, string Message, DateTimeOffset CreatedAt);

/// <param name="Hash">Tells whether two files have the same content.</param>
public sealed record GitFile(string Hash, byte[] Content)
{
    public static GitFile Of(byte[] content) => new(Convert.ToHexStringLower(SHA256.HashData(content)), content);

    public static GitFile Of(string text) => Of(Encoding.UTF8.GetBytes(text));
}

/// <summary>The connection of a workspace to a folder of a branch.</summary>
/// <param name="Directory">As the caller wrote it. Empty for the whole repository.</param>
/// <param name="Credentials">Where the credentials of textile's user come from.</param>
/// <param name="Head">The commit that the workspace is synced to; null while it still has to be updated from Git.</param>
public sealed record GitConnection(
    string WorkspaceId, GitRepository Repository, string Branch, string Directory, string Credentials, string? ConnectionId,
    bool Initialized = false, string? Head = null, DateTimeOffset? SyncedAt = null);

/// <summary>
/// What an item looked like on both sides when they were last in sync. Later differences are the changes of
/// each side. A side without files did not have the item.
/// </summary>
/// <param name="Name">The display name that belongs to the directory.</param>
/// <param name="Directory">Name of the directory of the item, without the folders above it.</param>
/// <param name="Workspace">Hash of each file, by path in the directory of the item.</param>
public sealed record GitBase(
    string? ItemId, string? LogicalId, string Type, string Name, string Directory,
    IReadOnlyDictionary<string, string> Workspace, IReadOnlyDictionary<string, string> Remote);
