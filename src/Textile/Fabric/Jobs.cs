using System.Text.Json.Serialization;
using Textile.Control;
using Textile.Core;

namespace Textile.Fabric;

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
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] ApiError? FailureReason,
    NotebookRun? Properties = null);

/// <summary>What the notebook-specific address adds to a job instance.</summary>
public sealed record NotebookRun(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? ExitValue, string Compute, ComputeDetails ComputeDetails);

public sealed record ComputeDetails(string? LivyId, string? ActivityId);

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
        MapTyped(routes, "lakehouses", Lakehouses.ItemType, "tableMaintenance");
        routes.MapPost("/v1/workspaces/{workspaceId}/lakehouses/{itemId}/jobs/instances", (
            string workspaceId, string itemId, HttpContext context) =>
            StartAsync(context, workspaceId, itemId, Lakehouses.ItemType, context.Request.Query["jobType"].ToString()));
        MapNotebook(routes);

        MapReading(routes, Root, null);
        MapReading(routes, "/v1/workspaces/{workspaceId}/dataPipelines/{itemId}/jobs/execute", "DataPipeline");

        routes.MapPost($"{Single}/cancel", (
            string workspaceId, string itemId, string jobInstanceId, HttpContext context, Store store, Scheduler scheduler,
            TextileClock clock) =>
        {
            var item = scheduler.FindItem(workspaceId, itemId);
            var job = store.CancelJob(item.Id, RequestReader.ParseId(jobInstanceId, "jobInstanceId"), clock.GetUtcNow());
            return Accept(context, item, job.Id);
        });
    }

    private static void MapReading(IEndpointRouteBuilder routes, string root, string? itemType)
    {
        routes.MapGet($"{root}/instances", (
            string workspaceId, string itemId, HttpRequest request, Store store, Scheduler scheduler, TextileClock clock,
            TextileOptions options) =>
        {
            var item = scheduler.FindItem(workspaceId, itemId, itemType);
            var page = store.ListJobs(item.Id, Paging.ReadPosition(request), options.PageSize);
            var token = Paging.Token(page.Next);
            var now = clock.GetUtcNow();
            return Results.Ok(new JobList([.. page.Rows.Select(job => Render(job, now))], token, Paging.Uri(request, token)));
        });

        routes.MapGet($"{root}/instances/{{jobInstanceId}}", (
            string workspaceId, string itemId, string jobInstanceId, HttpContext context, Store store, Scheduler scheduler,
            TextileClock clock) =>
        {
            var item = scheduler.FindItem(workspaceId, itemId, itemType);
            return Results.Ok(Read(context, store, item, jobInstanceId, clock.GetUtcNow()).Response);
        });
    }

    /// <summary>The addresses only notebooks have. They must say which version of the API they want.</summary>
    private static void MapNotebook(IEndpointRouteBuilder routes)
    {
        const string Instances = "/v1/workspaces/{workspaceId}/notebooks/{itemId}/jobs/execute/instances";

        routes.MapPost(Instances, (string workspaceId, string itemId, HttpContext context) =>
        {
            // The beta version, which is being retired, still works.
            RequireBeta(context.Request, "false", "true");
            return StartAsync(context, workspaceId, itemId, "Notebook", "execute");
        });

        routes.MapGet($"{Instances}/{{jobInstanceId}}", (
            string workspaceId, string itemId, string jobInstanceId, HttpContext context, Store store, Scheduler scheduler,
            TextileClock clock) =>
        {
            RequireBeta(context.Request, "true");
            var item = scheduler.FindItem(workspaceId, itemId, "Notebook");
            var (job, response) = Read(context, store, item, jobInstanceId, clock.GetUtcNow());
            var details = job.Compute switch
            {
                NotebookCompute.Spark => new ComputeDetails(job.RootActivityId, null),
                NotebookCompute.Jupyter => new ComputeDetails(null, job.RootActivityId),
                _ => new ComputeDetails(null, null),
            };
            return Results.Ok(response with { JobType = "Execute", Properties = new NotebookRun(null, job.Compute!, details) });
        });
    }

    private static void RequireBeta(HttpRequest request, params ReadOnlySpan<string> allowed)
    {
        var value = request.Query["beta"].ToString();
        foreach (var option in allowed)
        {
            if (option.Equals(value, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        throw ApiException.BadRequest("InvalidParameter", $"The query parameter 'beta' must be '{allowed[0]}'.");
    }

    private static (Job Job, JobResponse Response) Read(
        HttpContext context, Store store, Item item, string jobInstanceId, DateTimeOffset now)
    {
        var job = store.GetJob(item.Id, RequestReader.ParseId(jobInstanceId, "jobInstanceId"));
        if (now < job.EndsAt)
        {
            context.Response.Headers.RetryAfter = "1";
        }

        return (job, Render(job, now));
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
        var scheduler = services.GetRequiredService<Scheduler>();
        var item = scheduler.FindItem(workspaceId, itemId, itemType);
        var type = ResolveType(item, jobType);
        var body = await context.Request.ReadOptionalBodyAsync(TextileJsonContext.Default.RunJobRequest);
        JobRequests.Check(item, type, body);
        var compute = itemType == "Notebook" ? JobRequests.ReadCompute(body?.ExecutionData, store.GetDefinition(item.Id)) : null;

        // A run that is refused or skipped must not use up a fault.
        var now = services.GetRequiredService<TextileClock>().GetUtcNow();
        if (item.Type == "DataPipeline")
        {
            PipelinePlan.Read(store.GetDefinition(item.Id));
        }

        var fault = type.SkipIfRunning && store.IsJobRunning(item.Id, type.Name, now)
            ? null
            : services.GetRequiredService<Faults>().TakeOutcome(context);
        return Accept(context, item, scheduler.Start(item, type, now, fault, compute));
    }

    public static JobType ResolveType(Item item, string name)
    {
        var types = Kinds.Find(item.Type)?.JobTypes ?? [];
        return types.Count == 0
            ? throw ApiException.NotEmulated($"jobs for items of type {item.Type}")
            : types.FirstOrDefault(type => name.Equals(type.Name, StringComparison.OrdinalIgnoreCase)
                    || name.Equals(type.Alias, StringComparison.OrdinalIgnoreCase))
                ?? throw ApiException.BadRequest("InvalidJobType", $"'{name}' is not a job type of a {item.Type}.");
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
        job.Scheduled ? "Scheduled" : "Manual",
        Status(job, now),
        job.RootActivityId,
        TextileClock.Format(job.StartedAt),
        now < job.EndsAt ? null : TextileClock.Format(job.EndsAt),
        now >= job.EndsAt && job.Failure is { } failure
            ? new ApiError(job.RootActivityId, failure.Code, failure.Message)
            : null);
}
