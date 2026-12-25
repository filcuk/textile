using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Textile.Core;

namespace Textile.PowerBi;

public sealed record RefreshRequest
{
    public string? NotifyOption { get; init; }

    /// <summary>Anything else asks for an enhanced refresh.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Enhanced { get; set; }
}

public sealed record RefreshAttempt(int AttemptId, string StartTime, string EndTime, string Type);

/// <summary>A refresh. While it runs, its status is <c>Unknown</c> and it has no end time.</summary>
public sealed record RefreshResponse(
    string RequestId,
    string RefreshType,
    string StartTime,
    string? EndTime,
    string Status,
    IReadOnlyList<RefreshAttempt>? RefreshAttempts);

public sealed record RefreshList(
    [property: JsonPropertyName("@odata.context")] string Context, IReadOnlyList<RefreshResponse> Value);

/// <summary>Simulated semantic model refreshes. No data is loaded.</summary>
public static class Refreshes
{
    private const string JobType = "Refresh";
    private const int DefaultTop = 60;
    private static readonly string[] NotifyOptions = ["NoNotification", "MailOnFailure", "MailOnCompletion"];

    public static void MapRefreshes(this IEndpointRouteBuilder routes)
    {
        const string List = $"{Groups.Root}/groups/{{groupId}}/datasets/{{datasetId}}/refreshes";

        routes.MapPost(List, async (
            string groupId, string datasetId, HttpContext context, Store store, TextileClock clock, TextileOptions options) =>
        {
            var model = Find(store, groupId, datasetId);
            CheckRequest(await context.Request.ReadOptionalBodyAsync(TextileJsonContext.Default.RefreshRequest));
            var now = clock.GetUtcNow();
            var id = Guid.NewGuid().ToString();
            store.InTransaction(() =>
            {
                if (store.IsJobRunning(model.Id, JobType, now))
                {
                    throw ApiException.BadRequest(
                        "InvalidRequest", "Invalid dataset refresh request. Another refresh request is already executing.");
                }

                store.AddJob(
                    new Job(id, model.Id, JobType, id, JobOutcome.Completed, now, now + options.JobDuration), [], skipIfRunning: false);
            });
            context.Response.Headers["x-ms-request-id"] = id;
            context.Response.Headers.Location =
                $"{Groups.Url(context.Request, model.WorkspaceId)}/datasets/{model.Id}/refreshes/{id}";
            return Results.StatusCode(StatusCodes.Status202Accepted);
        });

        routes.MapGet(List, (string groupId, string datasetId, HttpRequest request, Store store, TextileClock clock) =>
        {
            var model = Find(store, groupId, datasetId);
            var now = clock.GetUtcNow();
            return Results.Ok(new RefreshList(
                Groups.Context(request, model.WorkspaceId, "refreshes"),
                [.. store.ListLatestJobs(model.Id, ReadTop(request)).Select(job => Render(job, now))]));
        });
    }

    private static Item Find(Store store, string groupId, string datasetId) =>
        Groups.FindItem(store, groupId, datasetId, "Dataset", "SemanticModel");

    private static void CheckRequest(RefreshRequest? body)
    {
        if (body?.Enhanced?.Keys.FirstOrDefault() is { } field)
        {
            throw ApiException.NotEmulated($"enhanced refresh ('{field}')");
        }

        if (body is not null && !NotifyOptions.Contains(body.NotifyOption))
        {
            throw ApiException.BadRequest(
                "InvalidRequest", $"notifyOption must be one of {string.Join(", ", NotifyOptions)}.");
        }
    }

    private static int ReadTop(HttpRequest request)
    {
        var text = request.Query["$top"].ToString();
        return text.Length == 0
            ? DefaultTop
            : int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var top) && top > 0
                ? top
                : throw ApiException.BadRequest("InvalidRequest", "$top must be a positive number.");
    }

    private static RefreshResponse Render(Job job, DateTimeOffset now)
    {
        var start = Groups.FormatTime(job.StartedAt);
        var end = now < job.EndsAt ? null : Groups.FormatTime(job.EndsAt);
        return new RefreshResponse(
            job.Id, "ViaApi", start, end, end is null ? "Unknown" : job.Outcome.ToString(),
            end is null ? null : [new RefreshAttempt(1, start, end, "Data")]);
    }
}
