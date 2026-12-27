using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Textile.Tests;

public sealed class JobTests() : ApiTestBase(new TextileOptions
{
    JobDuration = TimeSpan.FromMinutes(10),
    PageSize = 2,
    Synchronous = true,
})
{
    private const string Window = """{"lastUpdatedAfter":"2000-01-01T00:00:00Z","lastUpdatedBefore":"2100-01-01T00:00:00Z"}""";

    [Theory]
    [InlineData("Notebook", "items/{0}/jobs/RunNotebook/instances", "RunNotebook")]
    [InlineData("DataPipeline", "items/{0}/jobs/pipeline/instances", "Pipeline")]
    [InlineData("DataPipeline", "dataPipelines/{0}/jobs/execute/instances", "Pipeline")]
    [InlineData("Dataflow", "items/{0}/jobs/instances?jobType=Refresh", "Refresh")]
    [InlineData("Dataflow", "dataflows/{0}/jobs/execute/instances", "Refresh")]
    [InlineData("Dataflow", "dataflows/{0}/jobs/applyChanges/instances", "ApplyChanges")]
    public async Task Job_runs_until_its_time_is_up(string itemType, string path, string jobType)
    {
        var (root, item) = await CreateItemAsync(itemType);
        var job = await StartAsync($"{root}/{string.Format(null, path, item)}");
        Assert.Contains($"{root}/items/{item}/jobs/instances/", job);

        using (var response = await Client.GetAsync(job, Cancellation))
        {
            Assert.Equal("1", response.Headers.GetValues("Retry-After").Single());
            var running = JsonElement.Parse(await response.Content.ReadAsStringAsync(Cancellation));
            Assert.Equal("InProgress", running.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, running.GetProperty("endTimeUtc").ValueKind);
        }

        await AdvanceAsync(600);
        var done = await GetAsync(job);
        Assert.Equal("Completed", done.GetProperty("status").GetString());
        Assert.Equal(jobType, done.GetProperty("jobType").GetString());
        Assert.Equal(item, done.GetProperty("itemId").GetString());
        Assert.Equal("Manual", done.GetProperty("invokeType").GetString());
        Assert.Equal(JsonValueKind.String, done.GetProperty("endTimeUtc").ValueKind);
        Assert.Equal(JsonValueKind.Null, done.GetProperty("failureReason").ValueKind);
    }

    [Fact]
    public async Task Second_dataflow_refresh_is_skipped_but_notebooks_run_together()
    {
        var (root, dataflow) = await CreateItemAsync("Dataflow");
        var refresh = $"{root}/items/{dataflow}/jobs/Refresh/instances";
        await StartAsync(refresh, """{"executionData":{"executeOption":"ApplyChangesIfNeeded"}}""");
        Assert.Equal("Deduped", await StatusAsync(await StartAsync(refresh)));
        Assert.Equal("InProgress", await StatusAsync(await StartAsync($"{root}/dataflows/{dataflow}/jobs/applyChanges/instances")));

        await AdvanceAsync(600);
        Assert.Equal("InProgress", await StatusAsync(await StartAsync(refresh)));

        var first = await GetAsync($"{root}/items/{dataflow}/jobs/instances");
        Assert.Equal(2, first.GetProperty("value").GetArrayLength());
        var second = await GetAsync(first.GetProperty("continuationUri").GetString()!);
        Assert.Equal(2, second.GetProperty("value").GetArrayLength());
        Assert.False(second.TryGetProperty("continuationToken", out _));

        var notebook = await CreateAsync($"{root}/items", """{"displayName":"N","type":"Notebook"}""");
        var run = $"{root}/items/{notebook}/jobs/RunNotebook/instances";
        await StartAsync(run);
        Assert.Equal("InProgress", await StatusAsync(await StartAsync(run)));
    }

    [Fact]
    public async Task Invalid_requests_are_refused()
    {
        var (root, dataflow) = await CreateItemAsync("Dataflow");
        var jobs = $"{root}/items/{dataflow}/jobs";
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidJobType", "POST", $"{jobs}/Pipeline/instances");
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidJobType", "POST", $"{jobs}/instances");
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidRequest", "POST", $"{jobs}/Refresh/instances",
            """{"executionData":{"executeOption":"Maybe"}}""");
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidRequest", "POST", $"{jobs}/Refresh/instances",
            """{"executionData":[]}""");
        await AssertErrorAsync(HttpStatusCode.BadRequest, "FeatureNotAvailable", "POST", $"{jobs}/Refresh/instances",
            """{"parameters":[]}""");
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidRequest", "POST", $"{jobs}/Refresh/instances",
            """{"executionData":{"parameters":[{"parameterName":"a","type":"Text","value":"1"}]}}""");
        await StartAsync($"{jobs}/ApplyChanges/instances");
        await AssertErrorAsync(HttpStatusCode.NotFound, "JobInstanceNotFound", "GET", $"{jobs}/instances/{Guid.NewGuid()}");
        await AssertErrorAsync(HttpStatusCode.NotFound, "ItemNotFound", "POST",
            $"{root}/dataPipelines/{dataflow}/jobs/execute/instances");

        var environment = await CreateAsync($"{root}/items", """{"displayName":"E","type":"Environment"}""");
        await AssertErrorAsync(HttpStatusCode.NotImplemented, "TextileNotEmulated", "POST",
            $"{root}/items/{environment}/jobs/Publish/instances");
        Assert.Equal(1, (await GetAsync($"{jobs}/instances")).GetProperty("value").GetArrayLength());
    }

    [Theory]
    [InlineData(null, """{"name":"p","type":"Text","value":"x"},{"name":"q","type":"Integer","value":3},{"name":"r","type":"Automatic","value":null}""")]
    [InlineData("InvalidRequest", """{"name":"p","type":"Text","value":"x"},{"name":"P","type":"Text","value":"y"}""")]
    [InlineData("InvalidRequest", """{"name":"p","type":"Integer","value":"3"}""")]
    [InlineData("InvalidRequest", """{"name":"p","type":"Other","value":"3"}""")]
    [InlineData("InvalidRequest", """{"type":"Text","value":"3"}""")]
    public async Task Parameters_are_checked(string? error, string parameters)
    {
        var (root, notebook) = await CreateItemAsync("Notebook");
        var run = $"{root}/items/{notebook}/jobs/RunNotebook/instances";
        var body = $$"""{"parameters":[{{parameters}}]}""";
        if (error is null)
        {
            await StartAsync(run, body);
        }
        else
        {
            await AssertErrorAsync(HttpStatusCode.BadRequest, error, "POST", run, body);
        }
    }

    [Theory]
    [InlineData("synapse_pyspark", "Spark", "livyId")]
    [InlineData("jupyter", "Jupyter", "activityId")]
    [InlineData("sqldatawarehouse", "DataWarehouse", null)]
    public async Task Notebook_addresses_report_the_engine(string kernel, string compute, string? detail)
    {
        var root = $"/v1/workspaces/{await CreateWorkspaceAsync()}";
        var definitions = new[]
        {
            Payloads.Definition(null, ("notebook-content.py",
                $"# Fabric notebook source\n\n# METADATA ********************\n\n# META {{\n# META   \"kernel_info\": {{\n# META     \"name\": \"{kernel}\"\n# META   }}\n# META }}\n")),
            Payloads.Definition("ipynb", ("artifact.content.ipynb",
                """{"nbformat":4,"cells":[],"metadata":{"kernel_info":{"name":"KERNEL"}}}""".Replace("KERNEL", kernel, StringComparison.Ordinal))),
        };
        foreach (var (index, definition) in definitions.Index())
        {
            var notebook = await CreateAsync($"{root}/items", Payloads.Create("Notebook", $"N{index}", definition));
            var instances = $"{root}/notebooks/{notebook}/jobs/execute/instances";
            var job = await StartAsync($"{instances}?beta=false", $$$"""{"executionData":{"compute":"{{{compute}}}"}}""");
            var run = await GetAsync($"{instances}/{job.Split('/')[^1]}?beta=true");
            Assert.Equal("Execute", run.GetProperty("jobType").GetString());
            Assert.Equal(compute, run.GetProperty("properties").GetProperty("compute").GetString());
            var details = run.GetProperty("properties").GetProperty("computeDetails").EnumerateObject().Select(entry => entry.Name);
            Assert.Equal(detail is null ? [] : [detail], details);

            var other = compute == "Spark" ? "Jupyter" : "Spark";
            await AssertErrorAsync(HttpStatusCode.BadRequest, "ComputeTypeMismatch", "POST", $"{instances}?beta=false",
                $$$"""{"executionData":{"compute":"{{{other}}}"}}""");
            await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidRequest", "POST", $"{instances}?beta=false",
                """{"executionData":{}}""");
            await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidParameter", "POST", instances);
            await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidParameter", "GET", $"{instances}/{Guid.NewGuid()}");
        }
    }

    [Fact]
    public async Task Pipeline_address_lists_and_reads_runs()
    {
        var (root, job) = await RunPipelineAsync("""{"name":"A","type":"Wait"}""");
        var instances = job.Replace("/items/", "/dataPipelines/", StringComparison.Ordinal)
            .Replace("/jobs/instances", "/jobs/execute/instances", StringComparison.Ordinal);
        Assert.Equal("Pipeline", (await GetAsync(instances)).GetProperty("jobType").GetString());
        Assert.Equal(1, (await GetAsync(instances[..instances.LastIndexOf('/')])).GetProperty("value").GetArrayLength());
    }

    [Fact]
    public async Task Pipeline_activities_progress_in_dependency_order()
    {
        var (root, job) = await RunPipelineAsync("""
            {"name":"Last","type":"Wait","dependsOn":[{"activity":"Copy","dependencyConditions":["Completed"]},{"activity":"Off","dependencyConditions":["Succeeded"]}]},
            {"name":"Copy","type":"Copy"},
            {"name":"OnError","type":"Wait","dependsOn":[{"activity":"Copy","dependencyConditions":["Failed"]}]},
            {"name":"AfterError","type":"Wait","dependsOn":[{"activity":"OnError","dependencyConditions":["Completed"]}]},
            {"name":"Off","type":"Wait","state":"Inactive","onInactiveMarkAs":"Succeeded"}
            """);
        var query = $"{root}/datapipelines/pipelineruns/{job.Split('/')[^1]}/queryactivityruns";

        Assert.Equal(["Copy:InProgress"], await ActivitiesAsync(query));
        await AdvanceAsync(300);
        Assert.Equal(["Copy:Succeeded", "Last:InProgress"], await ActivitiesAsync(query));
        await AdvanceAsync(300);
        Assert.Equal(["Copy:Succeeded", "Last:Succeeded"], await ActivitiesAsync(query));

        var latest = await SendAsync(HttpStatusCode.OK, "POST", query,
            Window.Insert(1, """ "filters":[],"orderBy":[{"orderBy":"ActivityRunStart","order":"DESC"}],"""));
        Assert.Equal("Last", latest[0].GetProperty("activityName").GetString());
        Assert.Equal(300_000, latest[0].GetProperty("durationInMs").GetInt64());
        Assert.Equal(JsonValueKind.Null, latest[0].GetProperty("retryAttempt").ValueKind);
        Assert.EndsWith("Z", latest[0].GetProperty("activityRunStart").GetString());

        var early = await SendAsync(HttpStatusCode.OK, "POST", query,
            """{"lastUpdatedAfter":"2000-01-01T00:00:00Z","lastUpdatedBefore":"2000-01-02T00:00:00Z"}""");
        Assert.Equal(0, early.GetArrayLength());
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidRequest", "POST", query, "{}");
        await AssertErrorAsync(HttpStatusCode.NotImplemented, "TextileNotEmulated", "POST", query,
            Window.Insert(1, """ "filters":[{}],"""));
    }

    [Fact]
    public async Task Cancelling_stops_the_run_once()
    {
        var (root, job) = await RunPipelineAsync("""
            {"name":"A","type":"Wait"},{"name":"B","type":"Wait","dependsOn":[{"activity":"A","dependencyConditions":["Succeeded"]}]}
            """);
        await AdvanceAsync(60);
        await SendAsync(HttpStatusCode.Accepted, "POST", $"{job}/cancel");
        Assert.Equal("Cancelled", await StatusAsync(job));
        await AssertErrorAsync(HttpStatusCode.Conflict, "JobAlreadyCompleted", "POST", $"{job}/cancel");

        await AdvanceAsync(600);
        Assert.Equal("Cancelled", await StatusAsync(job));
        Assert.Equal(["A:Cancelled"], await ActivitiesAsync(
            $"{root}/datapipelines/pipelineruns/{job.Split('/')[^1]}/queryactivityruns"));
    }

    [Theory]
    [InlineData("""{"name":"A","type":"Wait","dependsOn":[{"activity":"Missing"}]}""")]
    [InlineData("""{"name":"A","type":"Wait"},{"name":"A","type":"Wait"}""")]
    [InlineData("""{"name":"A","type":"Wait","dependsOn":[{"activity":"A"}]}""")]
    public async Task Broken_pipelines_do_not_start(string activities)
    {
        var (root, pipeline) = await CreatePipelineAsync(activities);
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidPipeline", "POST",
            $"{root}/items/{pipeline}/jobs/Pipeline/instances");
    }

    [Fact]
    public async Task Deleting_an_item_deletes_its_jobs()
    {
        var (root, job) = await RunPipelineAsync("""{"name":"A","type":"Wait"}""");
        await SendAsync(HttpStatusCode.OK, "DELETE", job[..job.IndexOf("/jobs/", StringComparison.Ordinal)]);
        await AssertErrorAsync(HttpStatusCode.NotFound, "ItemNotFound", "GET", job);
        await AssertErrorAsync(HttpStatusCode.NotFound, "JobInstanceNotFound", "POST",
            $"{root}/datapipelines/pipelineruns/{job.Split('/')[^1]}/queryactivityruns", Window);
    }

    private async Task<(string Root, string Item)> CreateItemAsync(string type)
    {
        var root = $"/v1/workspaces/{await CreateWorkspaceAsync()}";
        return (root, await CreateAsync($"{root}/items", $$"""{"displayName":"Item","type":"{{type}}"}"""));
    }

    private async Task<(string Root, string Item)> CreatePipelineAsync(string activities)
    {
        var root = $"/v1/workspaces/{await CreateWorkspaceAsync()}";
        var content = $$$"""{"properties":{"activities":[{{{activities}}}]}}""";
        return (root, await CreateAsync($"{root}/items",
            Payloads.Create("DataPipeline", "Item", Payloads.Definition(null, ("pipeline-content.json", content)))));
    }

    private async Task<(string Root, string Job)> RunPipelineAsync(string activities)
    {
        var (root, pipeline) = await CreatePipelineAsync(activities);
        return (root, await StartAsync($"{root}/items/{pipeline}/jobs/Pipeline/instances"));
    }

    private async Task<string> StartAsync(string path, string? json = null)
    {
        using var content = json is null ? null : new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await Client.PostAsync(path, content, Cancellation);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal("1", response.Headers.GetValues("Retry-After").Single());
        return response.Headers.Location!.ToString();
    }

    private async Task<string?> StatusAsync(string job) => (await GetAsync(job)).GetProperty("status").GetString();

    private async Task<string[]> ActivitiesAsync(string path) =>
        [.. (await SendAsync(HttpStatusCode.OK, "POST", path, Window)).EnumerateArray().Select(run =>
            $"{run.GetProperty("activityName").GetString()}:{run.GetProperty("status").GetString()}")];

    private Task AdvanceAsync(int seconds) =>
        SendAsync(HttpStatusCode.OK, "POST", "/_textile/clock/advance", $$"""{"seconds":{{seconds}}}""");
}
