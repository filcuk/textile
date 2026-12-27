namespace Textile.Core;

/// <summary>A plan that starts jobs of one type for an item.</summary>
/// <param name="Configuration">The times, as JSON in the API's own form.</param>
/// <param name="ExecutionData">Data to pass to each job, as JSON.</param>
/// <param name="CheckedUntil">The time up to which due jobs have been started.</param>
public sealed record Schedule(
    string Id,
    string ItemId,
    string JobType,
    bool Enabled,
    string Configuration,
    string? ExecutionData,
    DateTimeOffset CreatedAt,
    DateTimeOffset CheckedUntil);
