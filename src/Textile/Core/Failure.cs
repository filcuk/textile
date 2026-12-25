namespace Textile.Core;

/// <summary>Why simulated work failed.</summary>
public sealed record Failure(string Code, string Message);

/// <summary>How work started by a request ends, when a fault changes that.</summary>
/// <param name="Failure">The reason it fails; null when it never finishes.</param>
public sealed record FaultOutcome(Failure? Failure)
{
    /// <summary>When stuck work would finish.</summary>
    public static readonly DateTimeOffset Never = new(DateTime.MaxValue.Ticks, TimeSpan.Zero);

    /// <summary>When work ends that normally takes <paramref name="duration"/>.</summary>
    public static DateTimeOffset EndsAt(DateTimeOffset start, TimeSpan duration, FaultOutcome? outcome) =>
        outcome is { Failure: null } ? Never : start + duration;
}
