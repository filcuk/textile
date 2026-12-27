using System.Text.Json;
using Textile.Core;

namespace Textile.Fabric;

/// <summary>Plans which top-level activities of a pipeline run, and when.</summary>
public static class PipelinePlan
{
    private const string Succeeded = "Succeeded";
    private const string Skipped = "Skipped";
    private const string Completed = "Completed";

    /// <summary>Groups activities into waves that run together, because their dependencies are met.</summary>
    public static IReadOnlyList<IReadOnlyList<Activity>> Read(Definition? definition) =>
        definition?.Parts.FirstOrDefault(part => part.Path == "pipeline-content.json") is { } part
            ? Waves(ReadActivities(part))
            : [];

    /// <summary>Gives each wave an equal share of the time.</summary>
    public static IReadOnlyList<ActivityRun> Schedule(
        IReadOnlyList<IReadOnlyList<Activity>> waves, DateTimeOffset start, TimeSpan duration)
    {
        // Dividing first keeps stuck runs, which end at the last possible date, within range.
        DateTimeOffset At(int index) => index == waves.Count ? start + duration : start + (duration / waves.Count * index);
        return
        [
            .. waves.SelectMany((wave, index) => wave.Select(activity => new ActivityRun(
                Guid.NewGuid().ToString(), activity.Name, activity.Type, At(index), At(index + 1)))),
        ];
    }

    private static List<IReadOnlyList<Activity>> Waves(List<Activity> activities)
    {
        var known = activities.Select(activity => activity.Name).ToHashSet();
        var outcomes = new Dictionary<string, string>();
        var waiting = activities;
        var waves = new List<IReadOnlyList<Activity>>();
        while (waiting.Count > 0)
        {
            var ready = waiting.FindAll(activity =>
                activity.DependsOn.All(dependency => outcomes.ContainsKey(dependency.Name) || !known.Contains(dependency.Name)));
            if (ready.Count == 0)
            {
                throw Invalid("its activities depend on each other in a circle");
            }

            var running = new List<Activity>();
            var settled = new List<(string Name, string Outcome)>();
            foreach (var activity in ready)
            {
                var met = activity.DependsOn.All(dependency =>
                    IsMet(outcomes.GetValueOrDefault(dependency.Name) ?? throw Invalid(
                        $"activity '{activity.Name}' depends on unknown activity '{dependency.Name}'"), dependency.Conditions));
                if (met && activity.InactiveOutcome is null)
                {
                    running.Add(activity);
                }

                settled.Add((activity.Name, met ? activity.InactiveOutcome ?? Succeeded : Skipped));
            }

            foreach (var (name, outcome) in settled)
            {
                outcomes[name] = outcome;
            }

            if (running.Count > 0)
            {
                waves.Add(running);
            }

            waiting = waiting.FindAll(activity => !outcomes.ContainsKey(activity.Name));
        }

        return waves;
    }

    private static bool IsMet(string outcome, IReadOnlyList<string> conditions) =>
        conditions.Contains(outcome) || (outcome != Skipped && conditions.Contains(Completed));

    private static List<Activity> ReadActivities(DefinitionPart part)
    {
        using var document = DefinitionRules.ParseJson(part.Path, part.Content);
        var activities = new List<Activity>();
        foreach (var entry in Entries(DefinitionRules.Property(document.RootElement, "properties"), "activities"))
        {
            var name = DefinitionRules.Text(entry, "name") ?? throw Invalid("an activity has no name");
            if (activities.Exists(activity => activity.Name == name))
            {
                throw Invalid($"activity name '{name}' is used more than once");
            }

            activities.Add(new Activity(
                name,
                DefinitionRules.Text(entry, "type") ?? "",
                DefinitionRules.Text(entry, "state") == "Inactive"
                    ? DefinitionRules.Text(entry, "onInactiveMarkAs") ?? Succeeded
                    : null,
                [.. Entries(entry, "dependsOn").Select(ReadDependency)]));
        }

        return activities;
    }

    private static Dependency ReadDependency(JsonElement entry)
    {
        string[] conditions = [.. Entries(entry, "dependencyConditions")
            .Where(condition => condition.ValueKind == JsonValueKind.String).Select(condition => condition.GetString()!)];
        return new Dependency(
            DefinitionRules.Text(entry, "activity") ?? throw Invalid("a dependency names no activity"),
            conditions.Length == 0 ? [Succeeded] : conditions);
    }

    private static IEnumerable<JsonElement> Entries(JsonElement parent, string name) =>
        DefinitionRules.Property(parent, name) is { ValueKind: JsonValueKind.Array } list ? list.EnumerateArray() : [];

    private static ApiException Invalid(string reason) =>
        ApiException.BadRequest("InvalidPipeline", $"The pipeline cannot run: {reason}.");

    public sealed record Dependency(string Name, IReadOnlyList<string> Conditions);

    /// <param name="InactiveOutcome">The outcome a deactivated activity is marked with; null when active.</param>
    public sealed record Activity(string Name, string Type, string? InactiveOutcome, IReadOnlyList<Dependency> DependsOn);
}
