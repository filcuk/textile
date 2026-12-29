using System.Net;
using System.Text.Json;
using Xunit;

namespace Textile.Tests;

public sealed class CapacityTests() : ApiTestBase(new TextileOptions { PageSize = 2, Synchronous = true })
{
    private const string Default = "c0000000-0000-4000-8000-000000000001";
    private const string Paused = "c0000000-0000-4000-8000-000000000002";
    private const string Unknown = "c0000000-0000-4000-8000-00000000000f";

    [Fact]
    public async Task One_capacity_always_exists()
    {
        Assert.Equal(["textile"], Names(await GetAsync("/v1/capacities")));
        await SeedAsync();
        await SendAsync(HttpStatusCode.NoContent, "POST", "/_textile/reset");
        Assert.Equal(["textile"], Names(await GetAsync("/v1/capacities")));
        Assert.Equal("Active", (await GetAsync($"/v1/capacities/{Default}")).GetProperty("state").GetString());
        await AssertErrorAsync(HttpStatusCode.NotFound, "CapacityNotFound", "GET", $"/v1/capacities/{Unknown}");
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidParameter", "GET", "/v1/capacities/nope");
    }

    [Fact]
    public async Task Seeded_capacities_are_listed_in_pages()
    {
        await SeedAsync();
        var page = await GetAsync("/v1/capacities");
        Assert.Equal(["textile", "Paused"], Names(page));
        page = await GetAsync(page.GetProperty("continuationUri").GetString()!);
        Assert.Equal(["Small"], Names(page));
        Assert.Equal("F2", page.GetProperty("value")[0].GetProperty("sku").GetString());
    }

    [Fact]
    public async Task A_workspace_moves_between_capacities()
    {
        var id = await CreateWorkspaceAsync();
        Assert.False((await GetAsync($"/v1/workspaces/{id}")).TryGetProperty("capacityRegion", out _));

        await AssignAsync(id, HttpStatusCode.Accepted, Default);
        var workspace = await GetAsync($"/v1/workspaces/{id}");
        Assert.Equal(Default, workspace.GetProperty("capacityId").GetString());
        Assert.Equal("West Europe", workspace.GetProperty("capacityRegion").GetString());
        Assert.True((await GetAsync($"/v1.0/myorg/groups/{id}")).GetProperty("isOnDedicatedCapacity").GetBoolean());

        await SendAsync(HttpStatusCode.Accepted, "POST", $"/v1/workspaces/{id}/unassignFromCapacity");
        Assert.False((await GetAsync($"/v1/workspaces/{id}")).TryGetProperty("capacityId", out _));
    }

    [Fact]
    public async Task Fabric_items_keep_a_workspace_on_its_capacity()
    {
        var id = await CreateWorkspaceAsync();
        await AssignAsync(id, HttpStatusCode.Accepted, Default);
        var notebook = await CreateAsync($"/v1/workspaces/{id}/notebooks", """{"displayName":"N"}""");
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidRequest", "POST", $"/v1/workspaces/{id}/unassignFromCapacity");
        await SendAsync(HttpStatusCode.OK, "DELETE", $"/v1/workspaces/{id}/notebooks/{notebook}");
        await SendAsync(HttpStatusCode.Accepted, "POST", $"/v1/workspaces/{id}/unassignFromCapacity");
    }

    [Fact]
    public async Task Unknown_and_inactive_capacities_are_refused()
    {
        await SeedAsync();
        var id = await CreateWorkspaceAsync();
        Assert.Equal("CapacityNotFound", await AssignAsync(id, HttpStatusCode.NotFound, Unknown));
        Assert.Equal("InvalidCapacityState", await AssignAsync(id, HttpStatusCode.BadRequest, Paused));
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidRequest", "POST", $"/v1/workspaces/{id}/assignToCapacity", "{}");
        await AssertErrorAsync(HttpStatusCode.NotFound, "WorkspaceNotFound", "POST", $"/v1/workspaces/{Unknown}/unassignFromCapacity");
        await AssertErrorAsync(HttpStatusCode.NotFound, "CapacityNotFound", "POST", "/v1/workspaces",
            $$"""{"displayName":"X","capacityId":"{{Unknown}}"}""");
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidCapacityState", "POST", "/v1/workspaces",
            $$"""{"displayName":"X","capacityId":"{{Paused}}"}""");
        Assert.Equal(["Dev"], Names(await GetAsync("/v1/workspaces")));
    }

    [Theory]
    [InlineData(400, "InvalidRequest", """{"capacities":[{"displayName":"A"},{"displayName":"B","state":"Paused"}]}""")]
    [InlineData(400, "InvalidRequest", """{"capacities":[{"displayName":"A"},{}]}""")]
    [InlineData(409, "IdAlreadyInUse", $$"""{"capacities":[{"displayName":"A"},{"id":"{{Default}}","displayName":"B"}]}""")]
    [InlineData(404, "CapacityNotFound", $$"""{"capacities":[{"displayName":"A"}],"workspaces":[{"displayName":"W","capacityId":"{{Unknown}}"}]}""")]
    public async Task A_bad_seed_adds_no_capacity(int status, string code, string json)
    {
        await AssertErrorAsync((HttpStatusCode)status, code, "POST", "/_textile/seed", json);
        Assert.Equal(["textile"], Names(await GetAsync("/v1/capacities")));
    }

    private Task<JsonElement> SeedAsync() => SendAsync(HttpStatusCode.OK, "POST", "/_textile/seed",
        $$"""{"capacities":[{"id":"{{Paused}}","displayName":"Paused","state":"Inactive"},{"displayName":"Small","sku":"F2"}]}""");

    private async Task<string?> AssignAsync(string workspace, HttpStatusCode status, string capacity)
    {
        var body = await SendAsync(
            status, "POST", $"/v1/workspaces/{workspace}/assignToCapacity", $$"""{"capacityId":"{{capacity}}"}""");
        return body.ValueKind == JsonValueKind.Undefined ? null : body.GetProperty("errorCode").GetString();
    }
}
