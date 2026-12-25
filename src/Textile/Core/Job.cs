namespace Textile.Core;

public enum JobOutcome
{
    Completed,
    Failed,
    Cancelled,
    Deduped,
}

/// <summary>A simulated item job. It is in progress until <c>EndsAt</c>, then reports its outcome.</summary>
public sealed record Job(
    string Id,
    string ItemId,
    string JobType,
    string RootActivityId,
    JobOutcome Outcome,
    DateTimeOffset StartedAt,
    DateTimeOffset EndsAt,
    Failure? Failure = null);

/// <summary>One activity of a pipeline run, planned when the run starts.</summary>
public sealed record ActivityRun(string Id, string Name, string Type, DateTimeOffset StartsAt, DateTimeOffset EndsAt);
