using System.Text.Json;
using Textile.Core;

namespace Textile.Fabric;

public sealed record ScheduleRequest(bool? Enabled, JsonElement? Configuration, JsonElement? ExecutionData);

public sealed record PrincipalResponse(string Id, string Type);

public sealed record ScheduleResponse(
    string Id,
    bool Enabled,
    string CreatedDateTime,
    JsonElement Configuration,
    JsonElement? ExecutionData,
    PrincipalResponse Owner);

public sealed record ScheduleList(IReadOnlyList<ScheduleResponse> Value, string? ContinuationToken, string? ContinuationUri);

public static class Schedules
{
    private const int MaxPerItem = 20;

    public static void MapSchedules(this IEndpointRouteBuilder routes)
    {
        const string Workspace = "/v1/workspaces/{workspaceId}";
        const string Generic = $"{Workspace}/items/{{itemId}}/jobs/{{jobType}}/schedules";
        const string Pipelines = $"{Workspace}/dataPipelines/{{itemId}}/jobs/execute/schedules";

        MapCreate(routes, Generic, null, null);
        MapCreate(routes, Pipelines, "DataPipeline", "Pipeline");
        MapCreate(routes, $"{Workspace}/dataflows/{{itemId}}/jobs/execute/schedules", "Dataflow", "Refresh");
        MapCreate(routes, $"{Workspace}/dataflows/{{itemId}}/jobs/applyChanges/schedules", "Dataflow", "ApplyChanges");
        MapOthers(routes, Generic, null, null);
        MapOthers(routes, Pipelines, "DataPipeline", "Pipeline");
    }

    private static void MapCreate(IEndpointRouteBuilder routes, string path, string? itemType, string? jobType) =>
        routes.MapPost(path, async (
            string workspaceId, string itemId, HttpContext context, Store store, Scheduler scheduler, TextileClock clock) =>
        {
            var item = scheduler.FindItem(workspaceId, itemId, itemType);
            var type = Jobs.ResolveType(item, jobType ?? RouteValue(context, "jobType"));
            var now = clock.GetUtcNow();
            var (schedule, times) = Read(
                item, type, await context.Request.ReadBodyAsync(TextileJsonContext.Default.ScheduleRequest), itemType);
            schedule = schedule with { Id = Guid.NewGuid().ToString(), CreatedAt = now, CheckedUntil = now };
            store.InTransaction(() =>
            {
                if (store.ListSchedules(item.Id).Count >= MaxPerItem)
                {
                    throw ApiException.BadRequest(
                        "ScheduleExceedsLimit", $"An item cannot have more than {MaxPerItem} schedules.");
                }

                store.AddSchedule(schedule);
                if (schedule.Enabled && times.StartsAtOnce(now))
                {
                    scheduler.StartScheduled(item, schedule, now);
                }
            });
            context.Response.Headers.Location =
                $"{Paging.BaseUrl(context.Request)}{context.Request.Path.ToString().TrimEnd('/')}/{schedule.Id}";
            return Results.Json(Render(schedule, itemType), TextileJsonContext.Default.ScheduleResponse, statusCode: 201);
        });

    private static void MapOthers(IEndpointRouteBuilder routes, string path, string? itemType, string? jobType)
    {
        var single = $"{path}/{{scheduleId}}";

        routes.MapGet(path, (
            string workspaceId, string itemId, HttpContext context, Store store, Scheduler scheduler, TextileOptions options) =>
        {
            var item = scheduler.FindItem(workspaceId, itemId, itemType);
            var type = Jobs.ResolveType(item, jobType ?? RouteValue(context, "jobType"));
            var page = store.ListSchedules(item.Id, type.Name, Paging.ReadPosition(context.Request), options.PageSize);
            var token = Paging.Token(page.Next);
            return Results.Ok(new ScheduleList(
                [.. page.Rows.Select(schedule => Render(schedule, itemType))], token, Paging.Uri(context.Request, token)));
        });

        routes.MapGet(single, (
            string workspaceId, string itemId, string scheduleId, HttpContext context, Store store, Scheduler scheduler) =>
        {
            var item = scheduler.FindItem(workspaceId, itemId, itemType);
            return Results.Ok(Render(Find(store, item, jobType, scheduleId, context), itemType));
        });

        routes.MapPatch(single, async (
            string workspaceId, string itemId, string scheduleId, HttpContext context, Store store, Scheduler scheduler,
            TextileClock clock) =>
        {
            var item = scheduler.FindItem(workspaceId, itemId, itemType);
            var current = Find(store, item, jobType, scheduleId, context);
            var type = Jobs.ResolveType(item, current.JobType);
            var (update, _) = Read(
                item, type, await context.Request.ReadBodyAsync(TextileJsonContext.Default.ScheduleRequest), itemType);
            update = update with { Id = current.Id, CreatedAt = current.CreatedAt, CheckedUntil = clock.GetUtcNow() };
            store.UpdateSchedule(update);
            return Results.Ok(Render(update, itemType));
        });

        routes.MapDelete(single, (
            string workspaceId, string itemId, string scheduleId, HttpContext context, Store store, Scheduler scheduler) =>
        {
            var item = scheduler.FindItem(workspaceId, itemId, itemType);
            store.DeleteSchedule(Find(store, item, jobType, scheduleId, context).Id);
            return Results.Ok();
        });
    }

    /// <summary>Checks a request. The ID and times of the result are for the caller to fill in.</summary>
    private static (Schedule Schedule, ScheduleTimes Times) Read(Item item, JobType type, ScheduleRequest body, string? itemType)
    {
        if (body.Enabled is not { } enabled)
        {
            throw ApiException.BadRequest("InvalidRequest", "enabled is required.");
        }

        var data = body.ExecutionData is { ValueKind: not JsonValueKind.Null } value ? value : (JsonElement?)null;
        if (itemType == "DataPipeline")
        {
            // The specification has no such field here, unlike for the other addresses.
            Items.RefuseField(data, "executionData", "scheduling through the pipeline address");
        }

        JobRequests.CheckData(item, type, data);
        var times = new ScheduleTimes(body.Configuration ?? default);
        return (new Schedule("", item.Id, type.Name, enabled, times.Json, data?.GetRawText(), default, default), times);
    }

    private static Schedule Find(Store store, Item item, string? jobType, string scheduleId, HttpContext context) =>
        store.GetSchedule(
            item.Id, Jobs.ResolveType(item, jobType ?? RouteValue(context, "jobType")).Name,
            RequestReader.ParseId(scheduleId, "scheduleId"));

    private static string RouteValue(HttpContext context, string name) => context.GetRouteValue(name) as string ?? "";

    private static ScheduleResponse Render(Schedule schedule, string? itemType) => new(
        schedule.Id,
        schedule.Enabled,
        TextileClock.Format(schedule.CreatedAt),
        JsonElement.Parse(schedule.Configuration),
        schedule.ExecutionData is { } data && itemType != "DataPipeline" ? JsonElement.Parse(data) : null,
        new PrincipalResponse(FakeToken.DefaultUser.ToString(), "User"));
}
