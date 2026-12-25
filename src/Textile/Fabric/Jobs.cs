using System.Text.Json;
using System.Text.Json.Serialization;
using Textile.Control;
using Textile.Core;

namespace Textile.Fabric;

public sealed record RunJobRequest(JsonElement? ExecutionData, JsonElement? Parameters);

/// <summary>A job instance. The nullable fields are sent as null, never omitted.</summary>
public sealed record JobResponse(
    string Id,
    string ItemId,
    string JobType,
    string InvokeType,
    string Status,
    string RootActivityId,
    string StartTimeUtc,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? EndTimeUtc,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] ApiError? FailureReason);

public sealed record JobList(IReadOnlyList<JobResponse> Value, string? ContinuationToken, string? ContinuationUri);

/// <summary>Starts and reports simulated item jobs. Nothing really runs.</summary>
public static class Jobs
{
    private const string InProgress = "InProgress";

    public static void MapJobs(this IEndpointRouteBuilder routes)
    {
        const string Root = "/v1/workspaces/{workspaceId}/items/{itemId}/jobs";
        const string Single = $"{Root}/instances/{{jobInstanceId}}";

        routes.MapPost($"{Root}/{{jobType}}/instances", (string workspaceId, string itemId, string jobType, HttpContext context) =>
            StartAsync(context, workspaceId, itemId, null, jobType));

        // The older form, which Microsoft still supports.
        routes.MapPost($"{Root}/instances", (string workspaceId, string itemId, HttpContext context) =>
            StartAsync(context, workspaceId, itemId, null, context.Request.Query["jobType"].ToString()));

        MapTyped(routes, "dataPipelines", "DataPipeline", "execute");
        MapTyped(routes, "dataflows", "Dataflow", "execute");
        MapTyped(routes, "dataflows", "Dataflow", "applyChanges");

        routes.MapGet($"{Root}/instances", (
            string workspaceId, string itemId, HttpRequest request, Store store, TextileClock clock, TextileOptions options) =>
        {
            var item = Find(store, workspaceId, itemId);
            var page = store.ListJobs(item.Id, Paging.ReadPosition(request), options.PageSize);
            var token = Paging.Token(page.Next);
            var now = clock.GetUtcNow();
            return Results.Ok(new JobList([.. page.Rows.Select(job => Render(job, now))], token, Paging.Uri(request, token)));
        });

        routes.MapGet(Single, (
            string workspaceId, string itemId, string jobInstanceId, HttpContext context, Store store, TextileClock clock) =>
        {
            var item = Find(store, workspaceId, itemId);
            var job = store.GetJob(item.Id, RequestReader.ParseId(jobInstanceId, "jobInstanceId"));
            var now = clock.GetUtcNow();
            if (now < job.EndsAt)
            {
                context.Response.Headers.RetryAfter = "1";
            }

            return Results.Ok(Render(job, now));
        });

        routes.MapPost($"{Single}/cancel", (
            string workspaceId, string itemId, string jobInstanceId, HttpContext context, Store store, TextileClock clock) =>
        {
            var item = Find(store, workspaceId, itemId);
            var job = store.CancelJob(item.Id, RequestReader.ParseId(jobInstanceId, "jobInstanceId"), clock.GetUtcNow());
            return Accept(context, item, job.Id);
        });
    }

    public static string Status(Job job, DateTimeOffset now) => now < job.EndsAt ? InProgress : job.Outcome.ToString();

    private static void MapTyped(IEndpointRouteBuilder routes, string collection, string itemType, string jobType) =>
        routes.MapPost($"/v1/workspaces/{{workspaceId}}/{collection}/{{itemId}}/jobs/{jobType}/instances", (
            string workspaceId, string itemId, HttpContext context) =>
            StartAsync(context, workspaceId, itemId, itemType, jobType));

    private static async Task<IResult> StartAsync(
        HttpContext context, string workspaceId, string itemId, string? itemType, string jobType)
    {
        var services = context.RequestServices;
        var store = services.GetRequiredService<Store>();
        var item = Find(store, workspaceId, itemId, itemType);
        var type = ResolveType(item, jobType);
        var body = await context.Request.ReadOptionalBodyAsync(TextileJsonContext.Default.RunJobRequest);
        CheckRequest(item, type, body);

        var now = services.GetRequiredService<TextileClock>().GetUtcNow();
        var duration = services.GetRequiredService<TextileOptions>().JobDuration;
        var job = new Job(
            Guid.NewGuid().ToString(), item.Id, type.Name, Guid.NewGuid().ToString(), JobOutcome.Completed, now, now + duration);
        var waves = item.Type == "DataPipeline" ? PipelinePlan.Read(store.GetDefinition(item.Id)) : [];
        if (!(type.SkipIfRunning && store.IsJobRunning(item.Id, type.Name, now))
            && services.GetRequiredService<Faults>().TakeOutcome(context) is { } fault)
        {
            job = job with
            {
                Outcome = fault.Failure is null ? JobOutcome.Completed : JobOutcome.Failed,
                EndsAt = FaultOutcome.EndsAt(now, duration, fault),
                Failure = fault.Failure,
            };
        }

        var activities = PipelinePlan.Schedule(waves, now, job.EndsAt - now);
        store.AddJob(job, activities, type.SkipIfRunning);
        return Accept(context, item, job.Id);
    }

    private static JobType ResolveType(Item item, string name)
    {
        var types = Kinds.Find(item.Type)?.JobTypes ?? [];
        return types.Count == 0
            ? throw ApiException.NotEmulated($"jobs for items of type {item.Type}")
            : types.FirstOrDefault(type => name.Equals(type.Name, StringComparison.OrdinalIgnoreCase)
                    || name.Equals(type.Alias, StringComparison.OrdinalIgnoreCase))
                ?? throw ApiException.BadRequest("InvalidJobType", $"'{name}' is not a job type of a {item.Type}.");
    }

    private static void CheckRequest(Item item, JobType type, RunJobRequest? body)
    {
        Items.RefuseField(body?.Parameters, "parameters", "running jobs");
        if (body?.ExecutionData is not { ValueKind: not JsonValueKind.Null } data)
        {
            return;
        }

        if (data.ValueKind != JsonValueKind.Object)
        {
            throw ApiException.BadRequest("InvalidRequest", "executionData must be an object.");
        }

        if (item.Type == "Dataflow" && type.Name == "Refresh"
            && data.TryGetProperty("executeOption", out var option)
            && !(option.ValueKind == JsonValueKind.String
                && option.GetString() is "SkipApplyChanges" or "ApplyChangesIfNeeded"))
        {
            throw ApiException.BadRequest(
                "InvalidRequest", "executeOption must be SkipApplyChanges or ApplyChangesIfNeeded.");
        }
    }

    private static IResult Accept(HttpContext context, Item item, string jobId)
    {
        context.Response.Headers.Location =
            $"{Paging.BaseUrl(context.Request)}/v1/workspaces/{item.WorkspaceId}/items/{item.Id}/jobs/instances/{jobId}";
        context.Response.Headers.RetryAfter = "1";
        return Results.StatusCode(StatusCodes.Status202Accepted);
    }

    private static JobResponse Render(Job job, DateTimeOffset now) => new(
        job.Id,
        job.ItemId,
        job.JobType,
        "Manual",
        Status(job, now),
        job.RootActivityId,
        TextileClock.Format(job.StartedAt),
        now < job.EndsAt ? null : TextileClock.Format(job.EndsAt),
        now >= job.EndsAt && job.Failure is { } failure
            ? new ApiError(job.RootActivityId, failure.Code, failure.Message)
            : null);

    private static Item Find(Store store, string workspaceId, string itemId, string? itemType = null)
    {
        var item = store.GetItem(
            RequestReader.ParseId(workspaceId, "workspaceId"), RequestReader.ParseId(itemId, "itemId"), itemType);

        // Model refreshes are stored as jobs, but whether Fabric lists them here is unknown.
        return item.Type == "SemanticModel" ? throw ApiException.NotEmulated("Fabric jobs for semantic models") : item;
    }
}
