using System.Net;
using System.Text;
using Xunit;

namespace Textile.Tests;

public sealed class WorkspaceTests() : ApiTestBase(new TextileOptions { PageSize = 2 })
{
    [Fact]
    public async Task Create_returns_location_and_can_be_read_back()
    {
        using var content = new StringContent(
            """{"displayName":"Dev","capacityId":"C0000000-0000-4000-8000-000000000001"}""", Encoding.UTF8, "application/json");
        using var response = await Client.PostAsync("/v1/workspaces", content, Cancellation);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);

        var body = await GetAsync(response.Headers.Location!.ToString());
        Assert.Equal("Dev", body.GetProperty("displayName").GetString());
        Assert.Equal("", body.GetProperty("description").GetString());
        Assert.Equal("Workspace", body.GetProperty("type").GetString());
        Assert.Equal("c0000000-0000-4000-8000-000000000001", body.GetProperty("capacityId").GetString());
        Assert.Equal("Completed", body.GetProperty("capacityAssignmentProgress").GetString());
    }

    [Fact]
    public async Task Update_changes_only_given_fields()
    {
        var id = await CreateAsync("/v1/workspaces", """{"displayName":"Dev","description":"Old"}""");
        var body = await SendAsync(HttpStatusCode.OK, "PATCH", $"/v1/workspaces/{id}", """{"displayName":"DEV"}""");

        Assert.Equal("DEV", body.GetProperty("displayName").GetString());
        Assert.Equal("Old", body.GetProperty("description").GetString());
    }

    [Fact]
    public async Task Names_are_unique_ignoring_case()
    {
        await CreateWorkspaceAsync();
        var other = await CreateWorkspaceAsync("Test");

        await AssertErrorAsync(HttpStatusCode.Conflict, "WorkspaceNameAlreadyExists", "POST", "/v1/workspaces", """{"displayName":"dev"}""");
        await AssertErrorAsync(HttpStatusCode.Conflict, "WorkspaceNameAlreadyExists", "PATCH", $"/v1/workspaces/{other}", """{"displayName":"dev"}""");
    }

    [Fact]
    public async Task Delete_removes_the_workspace_and_its_items()
    {
        var id = await CreateWorkspaceAsync();
        await CreateAsync($"/v1/workspaces/{id}/notebooks", """{"displayName":"N"}""");
        await SendAsync(HttpStatusCode.OK, "DELETE", $"/v1/workspaces/{id}");

        await AssertErrorAsync(HttpStatusCode.NotFound, "WorkspaceNotFound", "GET", $"/v1/workspaces/{id}");
        await AssertErrorAsync(HttpStatusCode.NotFound, "WorkspaceNotFound", "GET", $"/v1/workspaces/{id}/items");
    }

    [Fact]
    public async Task Paging_follows_uri_or_token_and_survives_deletes()
    {
        var first = await CreateWorkspaceAsync("A");
        foreach (var name in new[] { "B", "C", "D", "E" })
        {
            await CreateWorkspaceAsync(name);
        }

        var page = await GetAsync("/v1/workspaces?roles=Admin");
        Assert.Equal(["A", "B"], Names(page));
        await SendAsync(HttpStatusCode.OK, "DELETE", $"/v1/workspaces/{first}");

        var uri = page.GetProperty("continuationUri").GetString()!;
        Assert.Contains("roles=Admin", uri);
        page = await GetAsync(uri);
        Assert.Equal(["C", "D"], Names(page));

        page = await GetAsync($"/v1/workspaces?continuationToken={page.GetProperty("continuationToken").GetString()}");
        Assert.Equal(["E"], Names(page));
        Assert.False(page.TryGetProperty("continuationToken", out _));
        Assert.False(page.TryGetProperty("continuationUri", out _));
    }

    [Fact]
    public async Task A_full_last_page_has_no_token()
    {
        await CreateWorkspaceAsync("A");
        await CreateWorkspaceAsync("B");
        Assert.False((await GetAsync("/v1/workspaces")).TryGetProperty("continuationToken", out _));
    }

    [Fact]
    public async Task Role_filter_treats_the_caller_as_admin()
    {
        await CreateWorkspaceAsync();
        Assert.Single(Names(await GetAsync("/v1/workspaces?roles=Viewer,Admin")));
        Assert.Empty(Names(await GetAsync("/v1/workspaces?roles=Viewer")));
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidParameter", "GET", "/v1/workspaces?roles=Owner");
    }

    [Theory]
    [InlineData("InvalidRequest", "POST", "/v1/workspaces", "{}")]
    [InlineData("InvalidRequest", "POST", "/v1/workspaces", """{"displayName":" "}""")]
    [InlineData("InvalidRequest", "POST", "/v1/workspaces", """{"displayName":"Admin monitoring"}""")]
    [InlineData("InvalidRequest", "POST", "/v1/workspaces", "")]
    [InlineData("InvalidParameter", "POST", "/v1/workspaces", """{"displayName":"X","capacityId":"nope"}""")]
    [InlineData("InvalidParameter", "GET", "/v1/workspaces/nope", null)]
    [InlineData("InvalidParameter", "GET", "/v1/workspaces?continuationToken=nope", null)]
    [InlineData("InvalidParameter", "GET", "/v1/workspaces?continuationToken=%21%21", null)]
    public Task Bad_requests_are_refused(string code, string method, string path, string? json) =>
        AssertErrorAsync(HttpStatusCode.BadRequest, code, method, path, json);
}
