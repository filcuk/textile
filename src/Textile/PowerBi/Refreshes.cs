using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Textile.Control;
using Textile.Core;

namespace Textile.PowerBi;

/// <summary>A request with anything besides <c>notifyOption</c> asks for an enhanced refresh.</summary>
public sealed record RefreshRequest
{
    public string? NotifyOption { get; init; }

    public string? Type { get; init; }

    public string? CommitMode { get; init; }

    public int? MaxParallelism { get; init; }

    public int? RetryCount { get; init; }

    public IReadOnlyList<RefreshObject>? Objects { get; init; }

    public bool? ApplyRefreshPolicy { get; init; }

    public string? EffectiveDate { get; init; }

    public string? Timeout { get; init; }

    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Other { get; set; }

    [JsonIgnore]
    public bool IsEnhanced =>
        Type is not null || CommitMode is not null || MaxParallelism is not null || RetryCount is not null || Objects is not null
        || ApplyRefreshPolicy is not null || EffectiveDate is not null || Timeout is not null;
}

public sealed record RefreshObject(string? Table, string? Partition);

/// <summary>What is kept of an enhanced refresh request, with defaults filled in.</summary>
public sealed record EnhancedRefresh(string Type, string CommitMode, int RetryCount, IReadOnlyList<RefreshObject>? Objects);

public sealed record RefreshAttempt(int AttemptId, string StartTime, string? EndTime, string? ServiceExceptionJson, string Type);

/// <summary>A refresh. While it runs, its status is <c>Unknown</c> and it has no end time.</summary>
public sealed record RefreshResponse(
    string RequestId,
    string RefreshType,
    string StartTime,
    string? EndTime,
    string? ServiceExceptionJson,
    string Status,
    IReadOnlyList<RefreshAttempt>? RefreshAttempts);

public sealed record RefreshList(
    [property: JsonPropertyName("@odata.context")] string Context, IReadOnlyList<RefreshResponse> Value);

public sealed record RefreshMessage(string Code, string Message, string Type);

public sealed record RefreshDetail(
    string StartTime,
    string? EndTime,
    string Type,
    string CommitMode,
    string Status,
    string ExtendedStatus,
    string CurrentRefreshType,
    int NumberOfAttempts,
    IReadOnlyList<RefreshObject>? Objects,
    IReadOnlyList<RefreshMessage>? Messages,
    IReadOnlyList<RefreshAttempt>? RefreshAttempts,
    string InitiatedBy,
    string? ServiceExceptionJson);

/// <summary>Simulated semantic model refreshes. No data is loaded.</summary>
public static partial class Refreshes
{
    private const string JobType = "Refresh";
    private const string ViaApi = "ViaApi";
    private const string ViaEnhancedApi = "ViaEnhancedApi";
    private const string Unknown = "Unknown";
    private const int DefaultTop = 60;
    private const int MaxShownRetries = 99;
    private static readonly string[] NotifyOptions = ["NoNotification", "MailOnFailure", "MailOnCompletion"];
    private static readonly string[] Types = ["Automatic", "Full", "ClearValues", "Calculate", "DataOnly", "Defragment"];
    private static readonly string[] CommitModes = ["Transactional", "PartialBatch"];

    public static void MapRefreshes(this IEndpointRouteBuilder routes)
    {
        foreach (var root in Groups.Scopes)
        {
            var list = $"{root}/datasets/{{datasetId}}/refreshes";
            var single = $"{list}/{{refreshId}}";

            routes.MapPost(list, async (
                string datasetId, HttpContext context, Store store, TextileClock clock, TextileOptions options, Faults faults) =>
            {
                var model = Datasets.Find(store, context.Request, datasetId);
                var enhanced = ReadRequest(
                    store.GetWorkspace(model.WorkspaceId),
                    await context.Request.ReadOptionalBodyAsync(TextileJsonContext.Default.RefreshRequest));
                var now = clock.GetUtcNow();
                var id = Guid.NewGuid().ToString();
                store.InTransaction(() =>
                {
                    if (store.IsJobRunning(model.Id, JobType, now))
                    {
                        throw Invalid("Invalid dataset refresh request. Another refresh request is already executing.");
                    }

                    var fault = faults.TakeOutcome(context);
                    store.AddJob(
                        new Job(
                            id, model.Id, JobType, id, fault?.Failure is null ? JobOutcome.Completed : JobOutcome.Failed,
                            now, FaultOutcome.EndsAt(now, options.JobDuration, fault), fault?.Failure)
                        {
                            Request = enhanced is null
                                ? null
                                : JsonSerializer.Serialize(enhanced, TextileJsonContext.Default.EnhancedRefresh),
                        },
                        [],
                        skipIfRunning: false);
                });
                context.Response.Headers["x-ms-request-id"] = id;
                context.Response.Headers.Location = $"{Groups.Url(context.Request)}/datasets/{model.Id}/refreshes/{id}";
                return Results.StatusCode(StatusCodes.Status202Accepted);
            });

            routes.MapGet(list, (string datasetId, HttpRequest request, Store store, TextileClock clock) =>
            {
                var model = Datasets.Find(store, request, datasetId);
                var now = clock.GetUtcNow();
                return Results.Ok(new RefreshList(
                    Groups.Context(request, "refreshes"),
                    [.. store.ListLatestJobs(model.Id, Groups.ReadCount(request, "$top", 1) ?? DefaultTop)
                        .Select(job => Render(job, now))]));
            });

            routes.MapGet(single, (string datasetId, string refreshId, HttpRequest request, Store store, TextileClock clock) =>
            {
                var job = Find(store, request, datasetId, refreshId);
                var now = clock.GetUtcNow();
                return Results.Json(
                    RenderDetail(job, now),
                    TextileJsonContext.Default.RefreshDetail,
                    statusCode: now < job.EndsAt ? StatusCodes.Status202Accepted : StatusCodes.Status200OK);
            });

            routes.MapDelete(single, (string datasetId, string refreshId, HttpRequest request, Store store, TextileClock clock) =>
            {
                var job = Find(store, request, datasetId, refreshId);
                var now = clock.GetUtcNow();
                if (job.Request is null)
                {
                    throw Invalid("Only an enhanced refresh can be cancelled.");
                }

                if (now >= job.EndsAt)
                {
                    throw Invalid("The refresh has already finished.");
                }

                store.CancelJob(job.ItemId, job.Id, now);
                return Results.Ok();
            });
        }
    }

    private static Job Find(Store store, HttpRequest request, string datasetId, string refreshId)
    {
        var model = Datasets.Find(store, request, datasetId);
        var id = RequestReader.ParseId(refreshId, "refreshId");
        return store.FindJob(model.Id, id) ?? throw Groups.NotFound("Refresh", id);
    }

    /// <summary>Checks a request, and returns null if it asks for a standard refresh.</summary>
    private static EnhancedRefresh? ReadRequest(Workspace workspace, RefreshRequest? body)
    {
        if (body?.Other?.Keys.FirstOrDefault() is { } field)
        {
            throw ApiException.NotEmulated($"'{field}' when refreshing a semantic model");
        }

        if (body?.NotifyOption is { } notify && !NotifyOptions.Contains(notify))
        {
            throw Invalid($"notifyOption must be one of {string.Join(", ", NotifyOptions)}.");
        }

        if (body is not { IsEnhanced: true })
        {
            return null;
        }

        if (body.NotifyOption is not null)
        {
            throw Invalid("notifyOption cannot be combined with the options of an enhanced refresh.");
        }

        if (workspace.CapacityId is null)
        {
            throw Invalid("Without a capacity, only notifyOption can be specified.");
        }

        var commitMode = ReadChoice(body.CommitMode, "commitMode", CommitModes);
        if (commitMode == "PartialBatch" && body.ApplyRefreshPolicy != false)
        {
            throw Invalid("applyRefreshPolicy must be false when commitMode is partialBatch.");
        }

        if (body.MaxParallelism < 1 || body.RetryCount < 0)
        {
            throw Invalid("maxParallelism must be at least 1, and retryCount at least 0.");
        }

        if (body.Objects?.Any(target => string.IsNullOrEmpty(target?.Table)) == true)
        {
            throw Invalid("Every entry of objects needs a table.");
        }

        if (body.EffectiveDate is { } date && !DateTimeOffset.TryParse(date, CultureInfo.InvariantCulture, out _))
        {
            throw Invalid("effectiveDate must be a date.");
        }

        return body.Timeout is { } timeout && !TimeoutPattern().IsMatch(timeout)
            ? throw Invalid("timeout must be in the form hh:mm:ss, and less than 24 hours.")
            : new EnhancedRefresh(ReadChoice(body.Type, "type", Types), commitMode, body.RetryCount ?? 0, body.Objects);
    }

    /// <summary>Reads one of a set of names, ignoring case as the documentation's examples do. The first is the default.</summary>
    private static string ReadChoice(string? value, string name, string[] choices) => value is null
        ? choices[0]
        : choices.FirstOrDefault(choice => choice.Equals(value, StringComparison.OrdinalIgnoreCase))
            ?? throw Invalid($"{name} must be one of {string.Join(", ", choices)}.");

    private static EnhancedRefresh? ReadStored(Job job) =>
        job.Request is null ? null : JsonSerializer.Deserialize(job.Request, TextileJsonContext.Default.EnhancedRefresh);

    private static RefreshResponse Render(Job job, DateTimeOffset now)
    {
        var done = now >= job.EndsAt;
        return new RefreshResponse(
            job.Id,
            job.Request is null ? ViaApi : ViaEnhancedApi,
            Groups.FormatTime(job.StartedAt),
            done ? Groups.FormatTime(job.EndsAt) : null,
            done ? ServiceException(job) : null,
            done ? job.Outcome.ToString() : Unknown,
            done ? Attempts(job, ReadStored(job)) : null);
    }

    private static RefreshDetail RenderDetail(Job job, DateTimeOffset now)
    {
        var done = now >= job.EndsAt;
        var enhanced = ReadStored(job);
        var type = enhanced?.Type ?? "Full";
        var attempts = done ? Attempts(job, enhanced) : null;
        return new RefreshDetail(
            Groups.FormatTime(job.StartedAt),
            done ? Groups.FormatTime(job.EndsAt) : null,
            type,
            enhanced?.CommitMode ?? CommitModes[0],

            // The specification has no "Cancelled" here, only as extended status.
            done && job.Outcome != JobOutcome.Cancelled ? job.Outcome.ToString() : Unknown,
            done ? job.Outcome.ToString() : "InProgress",
            type,
            attempts?.Count ?? 1,
            enhanced?.Objects,
            done && job.Failure is { } failure ? [new RefreshMessage(failure.Code, failure.Message, "Error")] : null,
            attempts,
            enhanced is null ? ViaApi : ViaEnhancedApi,
            done ? ServiceException(job) : null);
    }

    /// <summary>A failed refresh has used all its attempts, which share the time equally.</summary>
    private static List<RefreshAttempt> Attempts(Job job, EnhancedRefresh? enhanced)
    {
        var count = job.Failure is null ? 1 : Math.Min(enhanced?.RetryCount ?? 0, MaxShownRetries) + 1;
        var length = (job.EndsAt - job.StartedAt) / count;
        return
        [
            .. Enumerable.Range(0, count).Select(index => new RefreshAttempt(
                index + 1,
                Groups.FormatTime(job.StartedAt + (length * index)),
                Groups.FormatTime(job.StartedAt + (length * (index + 1))),
                ServiceException(job),
                "Data")),
        ];
    }

    private static string? ServiceException(Job job) => job.Failure is { } failure
        ? new JsonObject { ["errorCode"] = failure.Code, ["errorDescription"] = failure.Message }.ToJsonString()
        : null;

    private static ApiException Invalid(string message) => ApiException.BadRequest("InvalidRequest", message);

    [GeneratedRegex("^([0-1]?[0-9]|2[0-3]):[0-5][0-9]:[0-5][0-9]$", RegexOptions.CultureInvariant)]
    private static partial Regex TimeoutPattern();
}
