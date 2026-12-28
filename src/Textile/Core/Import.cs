namespace Textile.Core;

/// <summary>
/// A finished or still publishing Power BI import. It keeps the IDs of what it created, because
/// those stay in the import even after the content is deleted.
/// </summary>
public sealed record Import(
    string Id,
    string WorkspaceId,
    string Name,
    string? ReportId,
    string? ReportType,
    string? SemanticModelId,
    DateTimeOffset CreatedAt,
    DateTimeOffset CompletesAt,
    Failure? Failure = null)
{
    /// <summary>Where new items go. Only needed while importing, so it is not stored.</summary>
    public string? FolderId { get; init; }
}
