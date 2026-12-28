using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Textile.Core;

namespace Textile.Control;

/// <summary>
/// One of <c>status</c>, to answer with an error, <c>drop</c>, to close the connection without an answer,
/// or <c>outcome</c>, to change how started work ends. <c>delaySeconds</c> makes the answer slow; it can
/// stand alone or go with the first two.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FaultRequest(
    string? Method,
    string? Path,
    int? Times,
    int? Status,
    int? RetryAfter,
    string? Drop,
    double? DelaySeconds,
    string? Outcome,
    string? ErrorCode,
    string? Message);

public sealed record FaultResponse(
    string Id,
    string? Method,
    string Path,
    int Remaining,
    int? Status,
    int? RetryAfter,
    string? Drop,
    double? DelaySeconds,
    string? Outcome,
    string? ErrorCode,
    string? Message);

public sealed record FaultList(IReadOnlyList<FaultResponse> Value);

/// <summary>Failures requested by tests. They live in memory only.</summary>
public sealed class Faults
{
    public const string Failed = "Failed";
    public const string Stuck = "Stuck";

    /// <summary>The connection closes before the request is handled.</summary>
    public const string DropRequest = "Request";

    /// <summary>The request is handled, but its answer is lost.</summary>
    public const string DropAnswer = "Answer";

    private const int MaxDelaySeconds = 600;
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

    /// <summary>Uses up one matching fault that affects the answer itself, if there is any.</summary>
    public FaultResponse? TakeAnswer(HttpContext context) => Take(context, fault => fault.Outcome is null);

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
        var xmla = path.StartsWith("/xmla/", StringComparison.OrdinalIgnoreCase);
        if (path.Length > MaxPath || path.Contains('?')
            || !(xmla
                || path.StartsWith("/v1/", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("/v1.0/", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("/onelake/", StringComparison.OrdinalIgnoreCase)))
        {
            throw Invalid("path must start with /v1/, /v1.0/, /onelake/ or /xmla/ and have no query. Use * for one segment and ** for any number.");
        }

        if (request.Times is < 1)
        {
            throw Invalid("times must be at least 1.");
        }

        var effects = new object?[] { request.Status, request.Drop, request.Outcome }.Count(effect => effect is not null);
        if (effects > 1 || (effects == 0 && request.DelaySeconds is null))
        {
            throw Invalid("Provide one of status, drop or outcome, or only delaySeconds.");
        }

        if (request.Drop is not (null or DropRequest or DropAnswer))
        {
            throw Invalid($"drop must be {DropRequest} or {DropAnswer}.");
        }

        if (request.DelaySeconds is not (null or (> 0 and <= MaxDelaySeconds)))
        {
            throw Invalid($"delaySeconds must be more than 0 and at most {MaxDelaySeconds}.");
        }

        if (request.DelaySeconds is not null && request.Outcome is not null)
        {
            throw Invalid("delaySeconds does not go with outcome. Add a second fault for the delay.");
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

        if (request.Outcome == Stuck && xmla)
        {
            throw Invalid($"{Stuck} does not apply to XMLA, whose requests are answered at once. Use delaySeconds.");
        }

        var hasError = request.Status is not null || request.Outcome == Failed;
        if (!hasError && (request.ErrorCode ?? request.Message) is not null)
        {
            throw Invalid($"errorCode and message need a status or the outcome {Failed}.");
        }

        var state = new FaultResponse(
            Guid.NewGuid().ToString(),
            string.IsNullOrWhiteSpace(request.Method) ? null : request.Method.Trim().ToUpperInvariant(),
            path,
            request.Times ?? 1,
            request.Status,
            request.RetryAfter,
            request.Drop,
            request.DelaySeconds,
            request.Outcome,
            hasError ? request.ErrorCode ?? (request.Status == 429 ? "RequestBlocked" : "SimulatedFailure") : null,
            hasError ? request.Message ?? "This failure was simulated by textile." : null);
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

/// <summary>Delays, drops or replaces an answer when a fault asks for it.</summary>
public sealed class FaultMiddleware(RequestDelegate next, Faults faults, IHostApplicationLifetime lifetime)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (faults.TakeAnswer(context) is not { } fault)
        {
            await next(context);
            return;
        }

        if (fault.DelaySeconds is { } delay && !await WaitAsync(context, delay))
        {
            Drop(context);
            return;
        }

        if (fault.Drop == Faults.DropRequest)
        {
            Drop(context);
        }
        else if (fault.Drop == Faults.DropAnswer)
        {
            // Without this, the start of the answer could still reach the client.
            context.Response.Body = Stream.Null;
            try
            {
                await next(context);
            }
            finally
            {
                Drop(context);
            }
        }
        else if (fault.Status is { } status)
        {
            if (fault.RetryAfter is { } seconds)
            {
                context.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
            }

            throw new ApiException(status, fault.ErrorCode!, fault.Message!);
        }
        else
        {
            await next(context);
        }
    }

    /// <summary>
    /// Waits in real time, because clients measure their timeouts that way. Returns false if the
    /// client gives up or textile stops first.
    /// </summary>
    private async Task<bool> WaitAsync(HttpContext context, double seconds)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, lifetime.ApplicationStopping);
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(seconds), stop.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private static void Drop(HttpContext context)
    {
        RequestLog.NoteDropped(context);
        context.Abort();
    }
}
