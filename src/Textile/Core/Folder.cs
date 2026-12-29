namespace Textile.Core;

/// <summary>A folder of a workspace.</summary>
/// <param name="ParentId">Null for a folder at the top level.</param>
public sealed record Folder(string Id, string WorkspaceId, string? ParentId, string DisplayName);

/// <summary>Which part of a workspace a list covers.</summary>
/// <param name="Root">The folder to look in; null for the top level.</param>
/// <param name="Recursive">Whether folders inside it are searched too.</param>
public sealed record FolderScope(string? Root, bool Recursive)
{
    public static FolderScope Everything { get; } = new(null, true);
}
