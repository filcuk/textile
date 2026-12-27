using System.Globalization;
using System.Net;
using System.Text.Json;
using Textile.Fabric;
using Xunit;

namespace Textile.Tests;

public sealed class ScheduleTests() : ApiTestBase(new TextileOptions { Synchronous = true, PageSize = 2 })
{
    private const string Utc = """ "localTimeZoneId":"UTC" """;

    [Theory]
    // Cron counts from the start, whatever the clock does.
    [InlineData("""{"type":"Cron","interval":720,"startDateTime":"2025-03-29T00:30:00","endDateTime":"2025-03-30T23:00:00","localTimeZoneId":"W. Europe Standard Time"}""",
        "2025-03-28T23:30 2025-03-29T11:30 2025-03-29T23:30 2025-03-30T11:30")]
    // Clocks in Berlin skip 02:00 to 03:00 on 30 March 2025.
    [InlineData("""{"type":"Daily","times":["12:00","02:30"],"startDateTime":"2025-03-29T03:00:00","endDateTime":"2025-03-31T03:00:00","localTimeZoneId":"W. Europe Standard Time"}""",
        "2025-03-29T11:00 2025-03-30T01:30 2025-03-30T10:00 2025-03-31T00:30")]
    [InlineData("""{"type":"Weekly","times":["09:00"],"weekdays":["Monday","Friday"],"startDateTime":"2025-01-01T00:00:00","endDateTime":"2025-01-11T00:00:00","localTimeZoneId":"UTC"}""",
        "2025-01-03T09:00 2025-01-06T09:00 2025-01-10T09:00")]
    // There is no 31 February, and every other month is skipped.
    [InlineData("""{"type":"Monthly","recurrence":1,"occurrence":{"occurrenceType":"DayOfMonth","dayOfMonth":31},"times":["00:00"],"startDateTime":"2025-01-01T00:00:00","endDateTime":"2025-04-30T00:00:00","localTimeZoneId":"UTC"}""",
        "2025-01-31T00:00 2025-03-31T00:00")]
    [InlineData("""{"type":"Monthly","recurrence":2,"occurrence":{"occurrenceType":"OrdinalWeekday","weekIndex":"Second","weekday":"Tuesday"},"times":["08:15"],"startDateTime":"2024-12-01T00:00:00","endDateTime":"2025-04-30T00:00:00","localTimeZoneId":"UTC"}""",
        "2024-12-10T08:15 2025-02-11T08:15 2025-04-08T08:15")]
    public void Due_times_follow_the_configuration(string configuration, string expected)
    {
        var due = new ScheduleTimes(JsonElement.Parse(configuration)).Between(DateTimeOffset.MinValue, DateTimeOffset.MaxValue);
        Assert.Equal(expected, string.Join(' ', due.Reverse().Select(time =>
            time.UtcDateTime.ToString("yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture))));
    }

    [Theory]
    [InlineData("items/{0}/jobs/RunNotebook", "Notebook", "RunNotebook")]
    [InlineData("items/{0}/jobs/execute", "DataPipeline", "Pipeline")]
    [InlineData("dataPipelines/{0}/jobs/execute", "DataPipeline", "Pipeline")]
    [InlineData("dataflows/{0}/jobs/execute", "Dataflow", "Refresh")]
    [InlineData("dataflows/{0}/jobs/applyChanges", "Dataflow", "ApplyChanges")]
    public async Task Scheduled_jobs_start_as_the_clock_advances(string path, string itemType, string jobType)
    {
        var (root, item) = await CreateItemAsync(itemType);
        var start = DateTime.UtcNow.AddHours(1);
        var schedules = $"{root}/{string.Format(null, path, item)}/schedules";
        var created = await SendAsync(HttpStatusCode.Created, "POST", schedules, Body(Cron(start, 60)));
        Assert.Equal("Cron", created.GetProperty("configuration").GetProperty("type").GetString());
        Assert.Empty(await JobsAsync(root, item));

        await AdvanceAsync(3 * 3600 + 60);
        var jobs = await JobsAsync(root, item);
        Assert.Equal([60, 60], jobs.Zip(jobs.Skip(1), (first, next) => (int)Math.Round((Started(next) - Started(first)).TotalMinutes)));
        Assert.All(jobs, job =>
        {
            Assert.Equal("Scheduled", job.GetProperty("invokeType").GetString());
            Assert.Equal(jobType, job.GetProperty("jobType").GetString());
            Assert.Equal("Completed", job.GetProperty("status").GetString());
        });
        Assert.Equal(3, (await JobsAsync(root, item)).Count);
    }

    [Fact]
    public async Task Schedules_can_be_listed_changed_and_deleted()
    {
        var (root, item) = await CreateItemAsync("Notebook");
        var schedules = $"{root}/items/{item}/jobs/RunNotebook/schedules";
        var cron = Cron(DateTime.UtcNow.AddHours(1), 60);
        var ids = new List<string>();
        for (var count = 0; count < 3; count++)
        {
            ids.Add((await SendAsync(HttpStatusCode.Created, "POST", schedules, Body(cron, data: """{"a":1}""")))
                .GetProperty("id").GetString()!);
        }

        var page = await GetAsync(schedules);
        Assert.Equal(2, page.GetProperty("value").GetArrayLength());
        page = await GetAsync(page.GetProperty("continuationUri").GetString()!);
        Assert.Equal(ids[2], page.GetProperty("value")[0].GetProperty("id").GetString());

        await SendAsync(HttpStatusCode.OK, "DELETE", $"{schedules}/{ids[0]}");
        await AssertErrorAsync(HttpStatusCode.NotFound, "ScheduleNotFound", "GET", $"{schedules}/{ids[0]}");
        await SendAsync(HttpStatusCode.OK, "PATCH", $"{schedules}/{ids[1]}", Body(cron, enabled: false));
        var changed = await GetAsync($"{schedules}/{ids[1]}");
        Assert.False(changed.GetProperty("enabled").GetBoolean());
        Assert.False(changed.TryGetProperty("executionData", out _));
        Assert.Equal(1, (await GetAsync($"{schedules}/{ids[2]}")).GetProperty("executionData").GetProperty("a").GetInt32());

        // Only the untouched schedule is left to run.
        await AdvanceAsync(3660);
        Assert.Single(await JobsAsync(root, item));
    }

    [Fact]
    public async Task Past_start_runs_at_once_and_enabling_does_not_catch_up()
    {
        var (root, item) = await CreateItemAsync("Notebook");
        var schedules = $"{root}/items/{item}/jobs/RunNotebook/schedules";
        var past = Cron(DateTime.UtcNow.AddDays(-2).AddMinutes(-30), 60);
        await SendAsync(HttpStatusCode.Created, "POST", schedules, Body(past));
        Assert.Single(await JobsAsync(root, item));

        var (_, other) = (root, await CreateAsync($"{root}/items", """{"displayName":"Other","type":"Notebook"}"""));
        schedules = $"{root}/items/{other}/jobs/RunNotebook/schedules";
        var id = (await SendAsync(HttpStatusCode.Created, "POST", schedules, Body(past, enabled: false))).GetProperty("id").GetString();
        await AdvanceAsync(7200);
        await SendAsync(HttpStatusCode.OK, "PATCH", $"{schedules}/{id}", Body(past));
        Assert.Empty(await JobsAsync(root, other));
        await AdvanceAsync(3600);
        Assert.Single(await JobsAsync(root, other));
    }

    [Fact]
    public async Task Clock_jumps_create_a_limited_number_of_jobs()
    {
        var (root, item) = await CreateItemAsync("Notebook");
        await SendAsync(HttpStatusCode.Created, "POST", $"{root}/items/{item}/jobs/RunNotebook/schedules",
            Body(Cron(DateTime.UtcNow.AddMinutes(1), 1)));
        await AdvanceAsync(9 * 365 * 86400);
        var jobs = await JobsAsync(root, item);
        Assert.Equal(100, jobs.Count);
        Assert.True(Started(jobs[^1]) > DateTime.UtcNow.AddYears(8));
    }

    [Fact]
    public async Task Broken_pipelines_fail_when_scheduled()
    {
        var root = $"/v1/workspaces/{await CreateWorkspaceAsync()}";
        var item = await CreateAsync($"{root}/items", Payloads.Create("DataPipeline", "P", Payloads.Definition(null,
            ("pipeline-content.json", """{"properties":{"activities":[{"name":"A","type":"Wait","dependsOn":[{"activity":"A"}]}]}}"""))));
        await SendAsync(HttpStatusCode.Created, "POST", $"{root}/dataPipelines/{item}/jobs/execute/schedules",
            Body(Cron(DateTime.UtcNow.AddMinutes(-1), 600)));
        var job = Assert.Single(await JobsAsync(root, item));
        Assert.Equal("Failed", job.GetProperty("status").GetString());
        Assert.Equal("InvalidPipeline", job.GetProperty("failureReason").GetProperty("errorCode").GetString());
    }

    [Theory]
    [InlineData("""{"configuration":{}}""")]
    [InlineData("""{"enabled":true}""")]
    [InlineData("""{"enabled":true,"configuration":{"type":"Cron","interval":0,"startDateTime":"2030-01-01","endDateTime":"2031-01-01",UTC}}""")]
    [InlineData("""{"enabled":true,"configuration":{"type":"Hourly","startDateTime":"2030-01-01","endDateTime":"2031-01-01",UTC}}""")]
    [InlineData("""{"enabled":true,"configuration":{"type":"Cron","interval":5,"startDateTime":"2031-01-01","endDateTime":"2030-01-01",UTC}}""")]
    [InlineData("""{"enabled":true,"configuration":{"type":"Cron","interval":5,"startDateTime":"2030-01-01","endDateTime":"2031-01-01","localTimeZoneId":"Europe/Berlin"}}""")]
    [InlineData("""{"enabled":true,"configuration":{"type":"Daily","times":["25:00"],"startDateTime":"2030-01-01","endDateTime":"2031-01-01",UTC}}""")]
    [InlineData("""{"enabled":true,"configuration":{"type":"Daily","times":[],"startDateTime":"2030-01-01","endDateTime":"2031-01-01",UTC}}""")]
    [InlineData("""{"enabled":true,"configuration":{"type":"Weekly","times":["09:00"],"weekdays":["Someday"],"startDateTime":"2030-01-01","endDateTime":"2031-01-01",UTC}}""")]
    [InlineData("""{"enabled":true,"configuration":{"type":"Monthly","recurrence":1,"occurrence":{"occurrenceType":"OrdinalWeekday","weekIndex":"Last","weekday":"Monday"},"times":["09:00"],"startDateTime":"2030-01-01","endDateTime":"2031-01-01",UTC}}""")]
    public async Task Invalid_schedules_are_refused(string body)
    {
        var (root, item) = await CreateItemAsync("Notebook");
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidRequest", "POST",
            $"{root}/items/{item}/jobs/RunNotebook/schedules", body.Replace("UTC", Utc, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Schedules_are_limited_and_belong_to_a_job_type()
    {
        var (root, item) = await CreateItemAsync("Dataflow");
        var jobs = $"{root}/items/{item}/jobs";
        var body = Body(Cron(DateTime.UtcNow.AddHours(1), 60));
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidJobType", "POST", $"{jobs}/Pipeline/schedules", body);
        var id = (await SendAsync(HttpStatusCode.Created, "POST", $"{jobs}/Refresh/schedules", body)).GetProperty("id").GetString();
        await AssertErrorAsync(HttpStatusCode.NotFound, "ScheduleNotFound", "GET", $"{jobs}/ApplyChanges/schedules/{id}");
        for (var count = 1; count < 20; count++)
        {
            await SendAsync(HttpStatusCode.Created, "POST", $"{jobs}/ApplyChanges/schedules", body);
        }

        await AssertErrorAsync(HttpStatusCode.BadRequest, "ScheduleExceedsLimit", "POST", $"{jobs}/Refresh/schedules", body);
    }

    private static string Cron(DateTime start, int minutes) =>
        $$"""{"type":"Cron","interval":{{minutes}},"startDateTime":"{{start:yyyy-MM-ddTHH:mm:ss}}","endDateTime":"{{start.AddYears(10):yyyy-MM-ddTHH:mm:ss}}",{{Utc}}}""";

    private static string Body(string configuration, bool enabled = true, string data = "null") =>
        $$"""{"enabled":{{(enabled ? "true" : "false")}},"configuration":{{configuration}},"executionData":{{data}}}""";

    private static DateTime Started(JsonElement job) =>
        DateTime.Parse(job.GetProperty("startTimeUtc").GetString()!, CultureInfo.InvariantCulture);

    private async Task<(string Root, string Item)> CreateItemAsync(string type)
    {
        var root = $"/v1/workspaces/{await CreateWorkspaceAsync()}";
        return (root, await CreateAsync($"{root}/items", $$"""{"displayName":"Item","type":"{{type}}"}"""));
    }

    private async Task<List<JsonElement>> JobsAsync(string root, string item)
    {
        var jobs = new List<JsonElement>();
        for (var url = $"{root}/items/{item}/jobs/instances"; url is not null;)
        {
            var page = await GetAsync(url);
            jobs.AddRange(page.GetProperty("value").EnumerateArray());
            url = page.TryGetProperty("continuationUri", out var next) ? next.GetString() : null;
        }

        return jobs;
    }

    private Task AdvanceAsync(int seconds) =>
        SendAsync(HttpStatusCode.OK, "POST", "/_textile/clock/advance", $$"""{"seconds":{{seconds}}}""");
}
