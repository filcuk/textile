using System.Text.Json;
using Textile.Core;

namespace Textile.Fabric;

/// <summary>
/// Starts jobs. Scheduled ones are not started by a timer, but recorded with their due time as soon as
/// anyone looks at the item's jobs, so advancing the clock is enough to see them.
/// </summary>
public sealed class Scheduler(Store store, TextileClock clock, TextileOptions options)
{
    /// <summary>Limits what a large jump of the clock can create.</summary>
    private const int MaxRunsAtOnce = 100;

    /// <summary>Finds an item whose jobs are about to be used, after starting those that are due.</summary>
    public Item FindItem(string workspaceId, string itemId, string? itemType = null)
    {
        var item = store.GetItem(
            RequestReader.ParseId(workspaceId, "workspaceId"), RequestReader.ParseId(itemId, "itemId"), itemType);

        // Model refreshes are stored as jobs, but whether Fabric lists them here is unknown.
        if (item.Type == "SemanticModel")
        {
            throw ApiException.NotEmulated("Fabric jobs for semantic models");
        }

        RunDue(item);
        return item;
    }

    /// <summary>Records a job and what it will do. Fails if the item cannot run.</summary>
    public string Start(Item item, JobType type, DateTimeOffset now, FaultOutcome? fault = null, string? compute = null, bool scheduled = false)
    {
        var end = FaultOutcome.EndsAt(now, options.JobDuration, fault);
        var waves = item.Type == "DataPipeline" ? PipelinePlan.Read(store.GetDefinition(item.Id)) : [];
        var job = new Job(
            Guid.NewGuid().ToString(), item.Id, type.Name, Guid.NewGuid().ToString(),
            fault?.Failure is null ? JobOutcome.Completed : JobOutcome.Failed, now, end, fault?.Failure)
        {
            Scheduled = scheduled,
            Compute = item.Type == "Notebook" ? compute ?? NotebookCompute.Read(store.GetDefinition(item.Id)) ?? NotebookCompute.Spark : null,
        };
        store.AddJob(job, PipelinePlan.Schedule(waves, now, end - now), type.SkipIfRunning);
        return job.Id;
    }

    /// <summary>Starts the job of a schedule, which fails if the item cannot run.</summary>
    public void StartScheduled(Item item, Schedule schedule, DateTimeOffset due)
    {
        var type = Kinds.Find(item.Type)!.JobTypes.Single(type => type.Name == schedule.JobType);
        try
        {
            Start(item, type, due, scheduled: true);
        }
        catch (ApiException error)
        {
            store.AddJob(
                new Job(Guid.NewGuid().ToString(), item.Id, type.Name, Guid.NewGuid().ToString(), JobOutcome.Failed, due, due,
                    new Failure(error.Code, error.Message))
                { Scheduled = true },
                [],
                skipIfRunning: false);
        }
    }

    private void RunDue(Item item) => store.InTransaction(() =>
    {
        var now = clock.GetUtcNow();
        var due = store.ListSchedules(item.Id)
            .Where(schedule => schedule.Enabled)
            .SelectMany(schedule => new ScheduleTimes(JsonElement.Parse(schedule.Configuration))
                .Between(schedule.CheckedUntil, now)
                .Take(MaxRunsAtOnce)
                .Select(time => (Time: time, Schedule: schedule)))
            .OrderBy(run => run.Time)
            .ToList();
        foreach (var (time, schedule) in due)
        {
            StartScheduled(item, schedule, time);
        }

        foreach (var schedule in due.Select(run => run.Schedule).Distinct())
        {
            store.UpdateSchedule(schedule with { CheckedUntil = now });
        }
    });
}
