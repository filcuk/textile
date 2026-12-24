using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Textile.Tests;

public sealed class OperationTests() : ApiTestBase(new TextileOptions { OperationDuration = TimeSpan.FromMinutes(10) })
{
    [Fact]
    public async Task Create_get_and_update_run_as_operations()
    {
        var root = $"/v1/workspaces/{await CreateWorkspaceAsync()}";
        var operation = await StartAsync($"{root}/items",
            Payloads.Create("OrgApp", "App", Payloads.Definition(null, Payloads.Parts("OrgApp"))));

        using (var running = await Client.GetAsync(operation, Cancellation))
        {
            Assert.Equal(operation, running.Headers.Location!.ToString());
            Assert.Equal("1", running.Headers.GetValues("Retry-After").Single());
            var state = JsonElement.Parse(await running.Content.ReadAsStringAsync(Cancellation));
            Assert.Equal("Running", state.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, state.GetProperty("percentComplete").ValueKind);
            Assert.Equal(JsonValueKind.Null, state.GetProperty("error").ValueKind);
        }

        await AssertErrorAsync(HttpStatusCode.BadRequest, "OperationNotComplete", "GET", $"{operation}/result");

        var created = await FinishAsync(operation, hasResult: true);
        var item = $"{root}/orgApps/{created.GetProperty("id").GetString()}";
        Assert.Equal("App", created.GetProperty("displayName").GetString());

        var definition = await FinishAsync(await StartAsync($"{item}/getDefinition"), hasResult: true);
        Assert.Equal(2, definition.GetProperty("definition").GetProperty("parts").GetArrayLength());

        var update = Payloads.Update(Payloads.Definition(null, Payloads.Parts("OrgApp")));
        await FinishAsync(await StartAsync($"{item}/updateDefinition", update), hasResult: false);
    }

    [Fact]
    public async Task Invalid_requests_fail_immediately()
    {
        var root = $"/v1/workspaces/{await CreateWorkspaceAsync()}";
        await AssertErrorAsync(HttpStatusCode.BadRequest, "CorruptedPayload", "POST", $"{root}/items",
            Payloads.Create("OrgApp", "App", Payloads.Definition(null, ("other.json", "{}"))));
        await AssertErrorAsync(HttpStatusCode.NotFound, "OperationNotFound", "GET", $"/v1/operations/{Guid.NewGuid()}");
    }

    [Fact]
    public async Task Reset_forgets_operations()
    {
        var root = $"/v1/workspaces/{await CreateWorkspaceAsync()}";
        var operation = await StartAsync($"{root}/items",
            Payloads.Create("OrgApp", "App", Payloads.Definition(null, Payloads.Parts("OrgApp"))));
        await SendAsync(HttpStatusCode.NoContent, "POST", "/_textile/reset");
        await AssertErrorAsync(HttpStatusCode.NotFound, "OperationNotFound", "GET", operation);
    }

    private async Task<string> StartAsync(string path, string? json = null)
    {
        using var content = new StringContent(json ?? "", Encoding.UTF8, "application/json");
        using var response = await Client.PostAsync(path, content, Cancellation);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync(Cancellation));
        var location = response.Headers.Location!.ToString();
        Assert.EndsWith($"/v1/operations/{response.Headers.GetValues("x-ms-operation-id").Single()}", location);
        return location;
    }

    private async Task<JsonElement> FinishAsync(string operation, bool hasResult)
    {
        await SendAsync(HttpStatusCode.OK, "POST", "/_textile/clock/advance", """{"seconds":600}""");
        using var response = await Client.GetAsync(operation, Cancellation);
        var state = JsonElement.Parse(await response.Content.ReadAsStringAsync(Cancellation));
        Assert.Equal("Succeeded", state.GetProperty("status").GetString());
        Assert.Equal(100, state.GetProperty("percentComplete").GetInt32());
        Assert.Equal(hasResult ? $"{operation}/result" : null, response.Headers.Location?.ToString());
        return await GetAsync($"{operation}/result");
    }
}
