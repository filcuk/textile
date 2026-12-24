namespace Textile;

public sealed record TextileOptions
{
    /// <summary>SQLite file; null keeps all state in memory.</summary>
    public string? DataPath { get; init; }

    /// <summary>Entries per list page. Real page sizes are undocumented.</summary>
    public int PageSize { get; init; } = 100;

    /// <summary>"demo" or a path to a seed file, applied when the store is empty.</summary>
    public string? Seed { get; init; }

    /// <summary>Emulated time a long-running operation takes. Zero finishes by the first poll.</summary>
    public TimeSpan OperationDuration { get; init; } = TimeSpan.Zero;

    /// <summary>Emulated time a job takes. Zero finishes by the first poll.</summary>
    public TimeSpan JobDuration { get; init; } = TimeSpan.Zero;

    /// <summary>Answer definition calls directly instead of through long-running operations.</summary>
    public bool Synchronous { get; init; }
}
