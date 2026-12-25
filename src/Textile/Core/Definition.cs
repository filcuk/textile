namespace Textile.Core;

public sealed record DefinitionPart(string Path, byte[] Content);

/// <summary>A stored item definition. The generated <c>.platform</c> part is never stored.</summary>
public sealed record Definition(string? Format, IReadOnlyList<DefinitionPart> Parts);

public enum OperationKind
{
    CreateItem,
    GetDefinition,
    UpdateDefinition,
}

/// <summary>A long-running operation. Its status follows from the clock.</summary>
public sealed record Operation(
    string Id,
    OperationKind Kind,
    string WorkspaceId,
    string ItemId,
    string? Format,
    DateTimeOffset CreatedAt,
    DateTimeOffset CompletesAt,
    Failure? Failure = null);
