using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Textile.Core;

namespace Textile.Control;

/// <summary>Either <c>status</c>, to answer with an error, or <c>outcome</c>, to change how started work ends.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FaultRequest(
    string? Method, string? Path, int? Times, int? Status, int? RetryAfter, string? Outcome, string? ErrorCode, string? Message);

public sealed record FaultResponse(
    string Id,
    string? Method,
    string Path,
    int Remaining,
    int? Status,
    int? RetryAfter,
    string? Outcome,
    string? ErrorCode,
    string? Message);

public sealed record FaultList(IReadOnlyList<FaultResponse> Value);

/// <summary>Failures requested by tests. They live in memory only.</summary>
public sealed class Faults
{
    public const string Failed = "Failed";
    public const string Stuck = "Stuck";
    private const int MaxFaults = 1000;
    private const int MaxPath = 2048;

    private readonly Lock _gate = new();
    private readonly List<Fault> _faults = [];

    public FaultResponse Add(FaultRequest request)
    {
        var fault = Check(request);
        lock (_gate)
        {
            if (_faults.Count >= MaxFaults)
            {
                throw Invalid($"There are already {MaxFaults} faults. Delete some first.");
            }

            _faults.Add(fault);
        }

        return fault.State;
    }

    /// <summary>All faults, including used-up ones, so tests can tell whether a fault was hit.</summary>
    public FaultList List()
    {
        lock (_gate)
        {
            return new FaultList([.. _faults.Select(fault => fault.State)]);
        }
    }

    public void Delete(string id)
    {
        lock (_gate)
        {
            if (_faults.RemoveAll(fault => fault.State.Id == id) == 0)
            {
                throw ApiException.NotFound("FaultNotFound", $"Fault {id} was not found.");
            }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _faults.Clear();
        }
    }

    /// <summary>Uses up one matching error fault, if there is any.</summary>
    public FaultResponse? TakeError(HttpContext context) => Take(context, fault => fault.Status is not null);

    /// <summary>
    /// Uses up one matching outcome fault, if there is any. Only requests that really start work
    /// call this, so a fault is never lost on another one.
    /// </summary>
    public FaultOutcome? TakeOutcome(HttpContext context) => Take(context, fault => fault.Outcome is not null) is { } fault
        ? new FaultOutcome(fault.Outcome == Failed ? new Failure(fault.ErrorCode!, fault.Message!) : null)
        : null;

    private FaultResponse? Take(HttpContext context, Func<FaultResponse, bool> applies)
    {
        var request = context.Request;
        lock (_gate)
        {
            var fault = _faults.Find(fault => fault.State.Remaining > 0
                && applies(fault.State)
                && (fault.State.Method is null || fault.State.Method.Equals(request.Method, StringComparison.OrdinalIgnoreCase))
                && fault.Pattern.IsMatch(request.Path.Value ?? ""));
            if (fault is null)
            {
                return null;
            }

            fault.State = fault.State with { Remaining = fault.State.Remaining - 1 };
            RequestLog.NoteFault(context, fault.State.Id);
            return fault.State;
        }
    }

    private static Fault Check(FaultRequest request)
    {
        var path = request.Path?.TrimEnd('/') ?? "";
        if (path.Length > MaxPath || path.Contains('?')
            || !(path.StartsWith("/v1/", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("/v1.0/", StringComparison.OrdinalIgnoreCase)))
        {
            throw Invalid("path must start with /v1/ or /v1.0/ and have no query. Use * for one segment and ** for any number.");
        }

        if (request.Times is < 1)
        {
            throw Invalid("times must be at least 1.");
        }

        if (request.Status is null == request.Outcome is null)
        {
            throw Invalid("Provide either status or outcome.");
        }

        if (request.Status is not (null or (>= 400 and <= 599)))
        {
            throw Invalid("status must be between 400 and 599.");
        }

        if (request.RetryAfter is < 0 || (request.RetryAfter is not null && request.Status is null))
        {
            throw Invalid("retryAfter must be a number of seconds, and needs a status.");
        }

        if (request.Outcome is not (null or Failed or Stuck))
        {
            throw Invalid($"outcome must be {Failed} or {Stuck}.");
        }

        if (request.Outcome == Stuck && (request.ErrorCode ?? request.Message) is not null)
        {
            throw Invalid($"errorCode and message do not apply to {Stuck}.");
        }

        var state = new FaultResponse(
            Guid.NewGuid().ToString(),
            string.IsNullOrWhiteSpace(request.Method) ? null : request.Method.Trim().ToUpperInvariant(),
            path,
            request.Times ?? 1,
            request.Status,
            request.RetryAfter,
            request.Outcome,
            request.Outcome == Stuck ? null : request.ErrorCode ?? (request.Status == 429 ? "RequestBlocked" : "SimulatedFailure"),
            request.Outcome == Stuck ? null : request.Message ?? "This failure was simulated by textile.");
        var pattern = Regex.Escape(path).Replace(@"\*\*", ".*", StringComparison.Ordinal).Replace(@"\*", "[^/]*", StringComparison.Ordinal);
        return new Fault(state, new Regex(
            $"^{pattern}/?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking | RegexOptions.Singleline));
    }

    private static ApiException Invalid(string message) => ApiException.BadRequest("InvalidRequest", message);

    private sealed class Fault(FaultResponse state, Regex pattern)
    {
        public FaultResponse State { get; set; } = state;

        public Regex Pattern { get; } = pattern;
    }
}

/// <summary>Answers with a requested error instead of handling the request.</summary>
public sealed class FaultMiddleware(RequestDelegate next, Faults faults)
{
    public Task InvokeAsync(HttpContext context)
    {
        if (faults.TakeError(context) is not { } fault)
        {
            return next(context);
        }

        if (fault.RetryAfter is { } seconds)
        {
            context.Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        throw new ApiException(fault.Status!.Value, fault.ErrorCode!, fault.Message!);
    }
}
