using System.Text.Json;
using System.Text.Json.Serialization;
using Textile.Core;

namespace Textile.Fabric;

public sealed record QueryActivityRunsRequest(
    IReadOnlyList<JsonElement>? Filters,
    IReadOnlyList<ActivityRunOrder>? OrderBy,
    DateTimeOffset? LastUpdatedAfter,
    DateTimeOffset? LastUpdatedBefore,
    string? ContinuationToken);

public sealed record ActivityRunOrder(string? OrderBy, string? Order);

public sealed record ActivityRunError(string ErrorCode, string Message, string FailureType, string Target, string Details);

/// <summary>An activity run. The nullable fields are sent as null, never omitted.</summary>
public sealed record ActivityRunResponse(
    string PipelineName,
    string PipelineRunId,
    string ActivityName,
    string ActivityType,
    string ActivityRunId,
    string LinkedServiceName,
    string Status,
    string ActivityRunStart,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? ActivityRunEnd,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] long? DurationInMs,
    EmptyResponse Input,
    EmptyResponse Output,
    ActivityRunError Error,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? RetryAttempt,
    string IterationHash,
    EmptyResponse UserProperties,
    string RecoveryStatus,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? IntegrationRuntimeNames,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? ExecutionDetails,
    string Id);

public static class ActivityRuns
{
    public static void MapActivityRuns(this IEndpointRouteBuilder routes) =>
        routes.MapPost("/v1/workspaces/{workspaceId}/datapipelines/pipelineruns/{jobInstanceId}/queryactivityruns", async (
            string workspaceId, string jobInstanceId, HttpRequest request, Store store, TextileClock clock) =>
        {
            workspaceId = RequestReader.ParseId(workspaceId, "workspaceId");
            var job = store.GetPipelineJob(workspaceId, RequestReader.ParseId(jobInstanceId, "jobInstanceId"));
            var query = await request.ReadBodyAsync(TextileJsonContext.Default.QueryActivityRunsRequest);
            var descending = ReadDescending(query);
            if (query.LastUpdatedAfter is not { } after || query.LastUpdatedBefore is not { } before)
            {
                throw ApiException.BadRequest("InvalidRequest", "lastUpdatedAfter and lastUpdatedBefore are required.");
            }

            var now = clock.GetUtcNow();
            var planned = store.ListActivityRuns(job.Id);

            // A failed pipeline is blamed on the activity that ran last.
            var failedId = job.Failure is null ? null : planned.LastOrDefault()?.Id;
            var runs = planned
                .Select(run => Clip(run, job))
                .Where(run => run.StartsAt <= now && (job.Outcome != JobOutcome.Cancelled || run.StartsAt < job.EndsAt))
                .Where(run => LastUpdated(run, now) is var updated && updated >= after && updated <= before);
            runs = descending ? runs.OrderByDescending(run => run.StartsAt) : runs.OrderBy(run => run.StartsAt);

            // The documentation shows a bare array here, not the usual paged envelope.
            return Results.Ok<ActivityRunResponse[]>([.. runs.Select(run => Render(run, job, workspaceId, now, run.Id == failedId ? job.Failure : null))]);
        });

    private static bool ReadDescending(QueryActivityRunsRequest query)
    {
        if (query.Filters is { Count: > 0 })
        {
            throw ApiException.NotEmulated("filters when querying activity runs");
        }

        if (!string.IsNullOrEmpty(query.ContinuationToken))
        {
            throw ApiException.BadRequest("InvalidParameter", "continuationToken is not valid.");
        }

        return query.OrderBy switch
        {
            null or [] => false,
            [{ OrderBy: "ActivityRunStart", Order: "ASC" }] => false,
            [{ OrderBy: "ActivityRunStart", Order: "DESC" }] => true,
            _ => throw ApiException.NotEmulated("ordering activity runs by anything but ActivityRunStart, ASC or DESC"),
        };
    }

    /// <summary>Ends an activity early when its run was cancelled.</summary>
    private static ActivityRun Clip(ActivityRun run, Job job) =>
        run.EndsAt > job.EndsAt ? run with { EndsAt = job.EndsAt } : run;

    private static DateTimeOffset LastUpdated(ActivityRun run, DateTimeOffset now) =>
        now < run.EndsAt ? run.StartsAt : run.EndsAt;

    private static ActivityRunResponse Render(
        ActivityRun run, Job job, string workspaceId, DateTimeOffset now, Failure? failure)
    {
        var ended = now >= run.EndsAt;
        var cancelled = job.Outcome == JobOutcome.Cancelled && run.EndsAt == job.EndsAt;
        return new ActivityRunResponse(
            job.ItemId,
            job.Id,
            run.Name,
            run.Type,
            run.Id,
            "",
            !ended ? "InProgress" : cancelled ? "Cancelled" : failure is null ? "Succeeded" : "Failed",
            Format(run.StartsAt),
            ended ? Format(run.EndsAt) : null,
            ended ? (long)(run.EndsAt - run.StartsAt).TotalMilliseconds : null,
            new EmptyResponse(),
            new EmptyResponse(),
            ended && failure is not null
                ? new ActivityRunError(failure.Code, failure.Message, "UserError", run.Name, "")
                : new ActivityRunError("", "", "", run.Name, ""),
            null,
            "",
            new EmptyResponse(),
            "None",
            null,
            null,
            $"/SUBSCRIPTIONS/{workspaceId}/RESOURCEGROUPS/{workspaceId}/PROVIDERS/MICROSOFT.TRIDENT/WORKSPACES/{workspaceId}"
                + $"/pipelineruns/{job.Id}/activityruns/{run.Id}");
    }

    // Unlike job instances, these times carry a Z.
    private static string Format(DateTimeOffset time) => TextileClock.Format(time) + "Z";
}
