using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Textile.Tests;

public sealed class FaultTests() : ApiTestBase(new TextileOptions
{
    OperationDuration = TimeSpan.FromMinutes(1),
    JobDuration = TimeSpan.FromMinutes(1),
})
{
    private const string Failed = """ "outcome":"Failed","errorCode":"Broken","message":"It broke" """;

    [Fact]
    public async Task Error_faults_answer_a_limited_number_of_matching_requests()
    {
        var workspace = await CreateWorkspaceAsync();
        var fault = await AddFaultAsync("""{"method":"get","path":"/v1/workspaces/*","times":2,"status":429,"retryAfter":7}""");
        Assert.Equal(2, fault.GetProperty("remaining").GetInt32());

        await GetAsync("/v1/workspaces");
        await GetAsync($"/v1/workspaces/{workspace}/items");
        await SendAsync(HttpStatusCode.OK, "PATCH", $"/v1/workspaces/{workspace}", """{"displayName":"New"}""");
        for (var i = 0; i < 2; i++)
        {
            using var response = await Client.GetAsync($"/v1/Workspaces/{workspace}/", Cancellation);
            Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
            Assert.Equal("7", response.Headers.GetValues("Retry-After").Single());
            var body = JsonElement.Parse(await response.Content.ReadAsStringAsync(Cancellation));
            Assert.Equal("RequestBlocked", body.GetProperty("errorCode").GetString());
        }

        await GetAsync($"/v1/workspaces/{workspace}");
        Assert.Equal(0, (await GetAsync("/_textile/faults")).GetProperty("value")[0].GetProperty("remaining").GetInt32());
    }

    [Fact]
    public async Task Errors_take_the_shape_of_the_api_and_stop_the_request()
    {
        var workspace = await CreateWorkspaceAsync();
        await AddFaultAsync("""{"path":"/v1/**","status":503,"errorCode":"Down","message":"Later"}""");
        await AddFaultAsync("""{"path":"/v1.0/myorg/**","status":500}""");
        await AssertErrorAsync(HttpStatusCode.ServiceUnavailable, "Down", "DELETE", $"/v1/workspaces/{workspace}");
        var body = await SendAsync(HttpStatusCode.InternalServerError, "GET", $"/v1.0/myorg/groups/{workspace}");
        Assert.Equal("SimulatedFailure", body.GetProperty("error").GetProperty("code").GetString());
        await GetAsync($"/v1/workspaces/{workspace}");
    }

    [Fact]
    public async Task Failed_operations_change_nothing()
    {
        var root = $"/v1/workspaces/{await CreateWorkspaceAsync()}";
        var create = Payloads.Create("OrgApp", "App", Payloads.Definition(null, Payloads.Parts("OrgApp")));
        await AddFaultAsync($$"""{"path":"/v1/workspaces/*/items",{{Failed}}}""");
        var operation = await StartAsync($"{root}/items", create);
        Assert.Equal("Running", (await GetAsync(operation)).GetProperty("status").GetString());
        await AdvanceAsync(60);
        var state = await GetAsync(operation);
        Assert.Equal("Failed", state.GetProperty("status").GetString());
        Assert.Equal("Broken", state.GetProperty("error").GetProperty("errorCode").GetString());
        Assert.Equal("It broke", state.GetProperty("error").GetProperty("message").GetString());
        await AssertErrorAsync(HttpStatusCode.BadRequest, "OperationNotComplete", "GET", $"{operation}/result");
        Assert.Empty(Names(await GetAsync($"{root}/items")));

        await StartAsync($"{root}/items", create);
        var item = $"{root}/items/{(await GetAsync($"{root}/items")).GetProperty("value")[0].GetProperty("id").GetString()}";
        await AddFaultAsync("""{"path":"/v1/**/updateDefinition","outcome":"Stuck"}""");
        var stuck = await StartAsync($"{item}/updateDefinition",
            Payloads.Update(Payloads.Definition(null, ("definition.json", """{"elements":[1]}"""))));
        await AdvanceAsync(86400 * 365);
        Assert.Equal("Running", (await GetAsync(stuck)).GetProperty("status").GetString());

        var read = await StartAsync($"{item}/getDefinition");
        await AdvanceAsync(60);
        var part = (await GetAsync($"{read}/result")).GetProperty("definition").GetProperty("parts")[0];
        Assert.Equal("""{"elements":[]}""", Encoding.UTF8.GetString(part.GetProperty("payload").GetBytesFromBase64()));
    }

    [Fact]
    public async Task Outcomes_wait_for_a_request_that_starts_work()
    {
        var root = $"/v1/workspaces/{await CreateWorkspaceAsync()}";
        await AddFaultAsync($$"""{"path":"/v1/**",{{Failed}}}""");
        await GetAsync($"{root}/items");
        await CreateAsync($"{root}/items", """{"displayName":"N","type":"Notebook"}""");
        await AssertErrorAsync(HttpStatusCode.BadRequest, "CorruptedPayload", "POST", $"{root}/items",
            Payloads.Create("OrgApp", "App", Payloads.Definition(null, ("other.json", "{}"))));
        Assert.Equal(1, (await GetAsync("/_textile/faults")).GetProperty("value")[0].GetProperty("remaining").GetInt32());
    }

    [Fact]
    public async Task Failed_pipeline_blames_its_last_activity()
    {
        var (root, run) = await StartPipelineAsync($$"""{"path":"/v1/**/jobs/**",{{Failed}}}""");
        var running = await GetAsync(run);
        Assert.Equal("InProgress", running.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, running.GetProperty("failureReason").ValueKind);
        await AdvanceAsync(60);
        var done = await GetAsync(run);
        Assert.Equal("Failed", done.GetProperty("status").GetString());
        Assert.Equal("Broken", done.GetProperty("failureReason").GetProperty("errorCode").GetString());

        var runs = await ActivitiesAsync(root, run);
        Assert.Equal(["Succeeded", "Failed"], runs.Select(entry => entry.GetProperty("status").GetString()));
        Assert.Equal("Broken", runs[1].GetProperty("error").GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task Stuck_pipeline_stays_on_its_first_activity_until_cancelled()
    {
        var (root, run) = await StartPipelineAsync("""{"path":"/v1/**/jobs/**","outcome":"Stuck"}""");
        await AdvanceAsync(86400 * 365);
        Assert.Equal("InProgress", (await GetAsync(run)).GetProperty("status").GetString());
        Assert.Equal("InProgress", Assert.Single(await ActivitiesAsync(root, run)).GetProperty("status").GetString());
        await SendAsync(HttpStatusCode.Accepted, "POST", $"{run}/cancel");
        Assert.Equal("Cancelled", (await GetAsync(run)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task Failed_import_creates_nothing_and_failed_refresh_reports_why()
    {
        var workspace = await CreateWorkspaceAsync();
        var group = $"/v1.0/myorg/groups/{workspace}";
        await AddFaultAsync($$"""{"method":"POST","path":"/v1.0/myorg/groups/*/imports",{{Failed}}}""");
        using var form = new MultipartFormDataContent
        {
            { new StringContent("""{"name":"Flow"}"""), "file", "model.json" },
        };
        using var response = await Client.PostAsync(
            $"{group}/imports?datasetDisplayName=model.json&nameConflict=Abort", form, Cancellation);
        var id = JsonElement.Parse(await response.Content.ReadAsStringAsync(Cancellation)).GetProperty("id").GetString();
        Assert.Equal("Publishing", (await GetAsync($"{group}/imports/{id}")).GetProperty("importState").GetString());
        await AdvanceAsync(60);
        var import = await GetAsync($"{group}/imports/{id}");
        Assert.Equal("Failed", import.GetProperty("importState").GetString());
        Assert.Equal("Broken", import.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal("It broke", import.GetProperty("error").GetProperty("details")[0].GetProperty("message").GetString());
        Assert.Equal(0, (await GetAsync($"{group}/dataflows")).GetProperty("value").GetArrayLength());

        await StartAsync($"/v1/workspaces/{workspace}/items",
            Payloads.Create("SemanticModel", "Model", Payloads.Definition(null, Payloads.Parts("SemanticModel"))));
        var model = (await GetAsync($"/v1/workspaces/{workspace}/items")).GetProperty("value")[0].GetProperty("id").GetString();
        await AddFaultAsync($$"""{"path":"/v1.0/myorg/groups/*/datasets/*/refreshes",{{Failed}}}""");
        await StartAsync($"{group}/datasets/{model}/refreshes");
        await AdvanceAsync(60);
        var refresh = (await GetAsync($"{group}/datasets/{model}/refreshes")).GetProperty("value")[0];
        Assert.Equal("Failed", refresh.GetProperty("status").GetString());
        Assert.Equal("Broken",
            JsonElement.Parse(refresh.GetProperty("serviceExceptionJson").GetString()!).GetProperty("errorCode").GetString());
    }

    [Theory]
    [InlineData("Request", 0)]
    [InlineData("Answer", 1)]
    public async Task Dropped_requests_get_no_answer_but_may_have_worked(string drop, int created)
    {
        var fault = (await AddFaultAsync($$"""{"method":"POST","path":"/v1/workspaces","drop":"{{drop}}"}"""))
            .GetProperty("id").GetString();
        await Assert.ThrowsAnyAsync<Exception>(() => CreateWorkspaceAsync());
        var entry = Assert.Single((await GetAsync("/_textile/requests")).GetProperty("value").EnumerateArray());
        Assert.Equal(fault, entry.GetProperty("faultId").GetString());
        Assert.False(entry.TryGetProperty("status", out _));
        Assert.Equal(created, Names(await GetAsync("/v1/workspaces")).Length);
    }

    [Fact]
    public async Task Slow_answers_can_succeed_or_fail()
    {
        await AddFaultAsync("""{"path":"/v1/workspaces","delaySeconds":0.3}""");
        await AddFaultAsync("""{"path":"/v1/workspaces","delaySeconds":0.3,"status":503}""");
        var watch = Stopwatch.StartNew();
        await GetAsync("/v1/workspaces");
        Assert.InRange(watch.Elapsed.TotalSeconds, 0.25, 30);
        watch.Restart();
        await AssertErrorAsync(HttpStatusCode.ServiceUnavailable, "SimulatedFailure", "GET", "/v1/workspaces");
        Assert.InRange(watch.Elapsed.TotalSeconds, 0.25, 30);
    }

    [Fact]
    public async Task Requests_abandoned_during_a_delay_do_nothing()
    {
        await AddFaultAsync("""{"method":"POST","path":"/v1/workspaces","delaySeconds":600}""");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        timeout.CancelAfter(200);
        using var content = new StringContent("""{"displayName":"Dev"}""", Encoding.UTF8, "application/json");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Client.PostAsync("/v1/workspaces", content, timeout.Token));
        Assert.Empty(Names(await GetAsync("/v1/workspaces")));
    }

    [Theory]
    [InlineData("""{"path":"/v1/**"}""")]
    [InlineData("""{"path":"/v1/**","status":500,"outcome":"Failed"}""")]
    [InlineData("""{"path":"/v1/**","status":200}""")]
    [InlineData("""{"path":"/v1/**","status":500,"times":0}""")]
    [InlineData("""{"path":"/v1/**","outcome":"Failed","retryAfter":1}""")]
    [InlineData("""{"path":"/v1/**","outcome":"Stuck","errorCode":"A"}""")]
    [InlineData("""{"path":"/v1/**","outcome":"failed"}""")]
    [InlineData("""{"path":"/v1/**","status":500,"typo":1}""")]
    [InlineData("""{"path":"/v1/a?b=c","status":500}""")]
    [InlineData("""{"path":"/_textile/reset","status":500}""")]
    [InlineData("""{"path":"/xmla/*","outcome":"Stuck"}""")]
    [InlineData("""{"path":"/v1/**","drop":"request"}""")]
    [InlineData("""{"path":"/v1/**","drop":"Request","status":500}""")]
    [InlineData("""{"path":"/v1/**","drop":"Request","message":"Unused"}""")]
    [InlineData("""{"path":"/v1/**","delaySeconds":0}""")]
    [InlineData("""{"path":"/v1/**","delaySeconds":601}""")]
    [InlineData("""{"path":"/v1/**","delaySeconds":1,"outcome":"Failed"}""")]
    [InlineData("""{"path":"/v1/**","delaySeconds":1,"retryAfter":1}""")]
    [InlineData("""{"status":500}""")]
    public async Task Invalid_faults_are_refused(string json)
    {
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidRequest", "POST", "/_textile/faults", json);
        Assert.Equal(0, (await GetAsync("/_textile/faults")).GetProperty("value").GetArrayLength());
    }

    [Fact]
    public async Task Faults_can_be_deleted_and_reset()
    {
        const string Fault = """{"path":"/v1/**","status":500}""";
        var id = (await AddFaultAsync(Fault)).GetProperty("id").GetString();
        await SendAsync(HttpStatusCode.NoContent, "DELETE", $"/_textile/faults/{id}");
        await AssertErrorAsync(HttpStatusCode.NotFound, "FaultNotFound", "DELETE", $"/_textile/faults/{id}");
        await AddFaultAsync(Fault);
        await SendAsync(HttpStatusCode.NoContent, "DELETE", "/_textile/faults");
        await AddFaultAsync(Fault);
        await SendAsync(HttpStatusCode.NoContent, "POST", "/_textile/reset");
        await GetAsync("/v1/workspaces");
    }

    [Fact]
    public async Task Request_log_shows_calls_without_secrets()
    {
        var fault = (await AddFaultAsync("""{"path":"/v1/workspaces","status":500}""")).GetProperty("id").GetString();
        await SendAsync(HttpStatusCode.InternalServerError, "GET", "/v1/workspaces?access_token=hunter2&roles=Admin");
        await SendAsync(HttpStatusCode.NotImplemented, "GET", "/v1/unknown");
        await CreateWorkspaceAsync();

        var text = (await GetAsync("/_textile/requests")).ToString();
        Assert.DoesNotContain("hunter2", text, StringComparison.Ordinal);
        Assert.DoesNotContain("anything", text, StringComparison.Ordinal);
        var rows = JsonElement.Parse(text).GetProperty("value");
        Assert.Equal(3, rows.GetArrayLength());
        Assert.Equal("?access_token=hidden&roles=Admin", rows[0].GetProperty("query").GetString());
        Assert.Equal(500, rows[0].GetProperty("status").GetInt32());
        Assert.Equal(fault, rows[0].GetProperty("faultId").GetString());
        Assert.Equal("TextileNotEmulated", rows[1].GetProperty("errorCode").GetString());
        Assert.Equal("POST", rows[2].GetProperty("method").GetString());
        Assert.Equal(201, rows[2].GetProperty("status").GetInt32());
        Assert.False(rows[2].TryGetProperty("errorCode", out _));

        await SendAsync(HttpStatusCode.NoContent, "DELETE", "/_textile/requests");
        Assert.Equal(0, (await GetAsync("/_textile/requests")).GetProperty("value").GetArrayLength());
    }

    [Fact]
    public async Task Request_log_keeps_the_latest_entries()
    {
        for (var i = 0; i < 1002; i++)
        {
            await GetAsync("/v1/workspaces");
        }

        var rows = (await GetAsync("/_textile/requests")).GetProperty("value");
        Assert.Equal(1000, rows.GetArrayLength());
        Assert.Equal(3, rows[0].GetProperty("number").GetInt64());
    }

    private Task<JsonElement> AddFaultAsync(string json) => SendAsync(HttpStatusCode.OK, "POST", "/_textile/faults", json);

    private async Task<(string Root, string Run)> StartPipelineAsync(string fault)
    {
        var root = $"/v1/workspaces/{await CreateWorkspaceAsync()}";
        const string Content = """
            {"properties":{"activities":[{"name":"A","type":"Wait"},{"name":"B","type":"Wait","dependsOn":[{"activity":"A"}]}]}}
            """;
        await StartAsync($"{root}/items",
            Payloads.Create("DataPipeline", "P", Payloads.Definition(null, ("pipeline-content.json", Content))));
        var id = (await GetAsync($"{root}/items")).GetProperty("value")[0].GetProperty("id").GetString();
        await AddFaultAsync(fault);
        return (root, await StartAsync($"{root}/items/{id}/jobs/Pipeline/instances"));
    }

    private async Task<JsonElement[]> ActivitiesAsync(string root, string run) =>
        [.. (await SendAsync(HttpStatusCode.OK, "POST", $"{root}/datapipelines/pipelineruns/{run.Split('/')[^1]}/queryactivityruns",
            """{"lastUpdatedAfter":"2000-01-01T00:00:00Z","lastUpdatedBefore":"2100-01-01T00:00:00Z"}""")).EnumerateArray()];

    private async Task<string> StartAsync(string path, string? json = null)
    {
        using var content = json is null ? null : new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await Client.PostAsync(path, content, Cancellation);
        Assert.True(response.StatusCode == HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync(Cancellation));
        return response.Headers.Location!.ToString();
    }

    private Task AdvanceAsync(int seconds) =>
        SendAsync(HttpStatusCode.OK, "POST", "/_textile/clock/advance", $$"""{"seconds":{{seconds}}}""");
}
