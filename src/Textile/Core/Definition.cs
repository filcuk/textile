namespace Textile.Core;

public sealed record DefinitionPart(string Path, byte[] Content);

/// <summary>A stored item definition. The generated <c>.platform</c> part is never stored.</summary>
public sealed record Definition(string? Format, IReadOnlyList<DefinitionPart> Parts);

public enum OperationKind
{
    CreateItem,
    GetDefinition,
    UpdateDefinition,
    InitializeGitConnection,
    GetGitStatus,
    CommitToGit,
    UpdateFromGit,
    Deploy,
}

/// <summary>A long-running operation. Its status follows from the clock.</summary>
/// <param name="WorkspaceId">For a deployment, the pipeline.</param>
/// <param name="ItemId">For a deployment, its entry in the history of the pipeline. Empty for an operation on the whole workspace.</param>
/// <param name="Format">What the result should contain, for kinds that offer a choice.</param>
public sealed record Operation(
    string Id,
    OperationKind Kind,
    string WorkspaceId,
    string ItemId,
    string? Format,
    DateTimeOffset CreatedAt,
    DateTimeOffset CompletesAt,
    Failure? Failure = null);
