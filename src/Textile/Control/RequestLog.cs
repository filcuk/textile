using Textile.Core;

namespace Textile.Control;

/// <param name="Time">Emulated time.</param>
/// <param name="Status">Missing if no answer was sent.</param>
/// <param name="ErrorCode">The error sent, <c>TextileNotEmulated</c> for unsupported calls.</param>
/// <param name="FaultId">The last fault that applied to the request.</param>
public sealed record LoggedRequest(
    long Number, DateTimeOffset Time, string Method, string Path, string? Query, int? Status, string? ErrorCode, string? FaultId);

public sealed record LoggedRequestList(IReadOnlyList<LoggedRequest> Value);

/// <summary>The latest API requests, without headers or bodies, so that tokens and contents never end up here.</summary>
public sealed class RequestLog
{
    private const int Capacity = 1000;
    private const string Hidden = "hidden";
    private static readonly object ErrorKey = new();
    private static readonly object FaultKey = new();
    private static readonly object DroppedKey = new();

    private readonly Lock _gate = new();
    private readonly Queue<LoggedRequest> _requests = new();
    private long _count;

    public static void NoteError(HttpContext context, string code) => context.Items[ErrorKey] = code;

    public static void NoteFault(HttpContext context, string id) => context.Items[FaultKey] = id;

    public static void NoteDropped(HttpContext context) => context.Items[DroppedKey] = true;

    public void Add(HttpContext context, DateTimeOffset time)
    {
        var request = context.Request;
        var query = QueryString.Create(request.Query.Select(pair => IsSecret(pair.Key) ? new(pair.Key, Hidden) : pair));
        lock (_gate)
        {
            if (_requests.Count == Capacity)
            {
                _requests.Dequeue();
            }

            _requests.Enqueue(new LoggedRequest(
                ++_count, time, request.Method, request.Path.Value ?? "", query.HasValue ? query.Value : null,
                context.Items.ContainsKey(DroppedKey) ? null : context.Response.StatusCode, context.Items[ErrorKey] as string, context.Items[FaultKey] as string));
        }
    }

    public LoggedRequestList List()
    {
        lock (_gate)
        {
            return new LoggedRequestList([.. _requests]);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _requests.Clear();
            _count = 0;
        }
    }

    private static bool IsSecret(string name) =>
        !name.Equals("continuationToken", StringComparison.OrdinalIgnoreCase)
        && new[] { "token", "secret", "password", "sig" }.Any(word => name.Contains(word, StringComparison.OrdinalIgnoreCase));
}

public sealed class RequestLogMiddleware(RequestDelegate next, RequestLog log, TextileClock clock)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (context.Request.Path.StartsWithSegments("/_textile"))
        {
            await next(context);
            return;
        }

        var time = clock.GetUtcNow();
        try
        {
            await next(context);
        }
        finally
        {
            log.Add(context, time);
        }
    }
}
