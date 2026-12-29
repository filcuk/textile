using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Textile.Tests;

public sealed class RoleAssignmentTests() : ApiTestBase(new TextileOptions { PageSize = 2 })
{
    private const string Caller = "00000000-0000-4000-8000-0000000000bb";
    private const string Ann = "a0000000-0000-4000-8000-000000000001";
    private const string Team = "a0000000-0000-4000-8000-000000000002";

    [Fact]
    public async Task The_creator_is_admin()
    {
        var roles = await RolesAsync();
        var only = Assert.Single((await GetAsync(roles)).GetProperty("value").EnumerateArray());
        Assert.Equal(Caller, only.GetProperty("id").GetString());
        Assert.Equal("Admin", only.GetProperty("role").GetString());
        Assert.Equal("developer@textile.invalid",
            only.GetProperty("principal").GetProperty("userDetails").GetProperty("userPrincipalName").GetString());
    }

    [Fact]
    public async Task Assignments_can_be_added_read_changed_and_deleted()
    {
        var roles = await RolesAsync();
        using var content = new StringContent(Body(Ann, "User", "member"), Encoding.UTF8, "application/json");
        using var response = await Client.PostAsync(roles, content, Cancellation);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var added = await GetAsync(response.Headers.Location!.ToString());
        Assert.Equal(Ann, added.GetProperty("id").GetString());
        Assert.Equal("Member", added.GetProperty("role").GetString());

        var changed = await SendAsync(HttpStatusCode.OK, "PATCH", $"{roles}/{Ann}", """{"role":"Viewer"}""");
        Assert.Equal("Viewer", changed.GetProperty("role").GetString());

        await SendAsync(HttpStatusCode.OK, "DELETE", $"{roles}/{Ann}");
        await AssertErrorAsync(HttpStatusCode.NotFound, "RoleAssignmentNotFound", "GET", $"{roles}/{Ann}");
    }

    [Fact]
    public async Task Lists_are_paged_and_show_group_types()
    {
        var roles = await RolesAsync();
        await SendAsync(HttpStatusCode.Created, "POST", roles, Body(Ann, "ServicePrincipal", "Contributor"));
        await SendAsync(HttpStatusCode.Created, "POST", roles,
            $$$"""{"principal":{"id":"{{{Team}}}","type":"Group","groupDetails":{"groupType":"SecurityGroup"}},"role":"Viewer"}""");
        var page = await GetAsync(roles);
        Assert.Equal([Caller, Ann], Ids(page));
        page = await GetAsync(page.GetProperty("continuationUri").GetString()!);
        Assert.Equal([Team], Ids(page));
        Assert.Equal("SecurityGroup",
            page.GetProperty("value")[0].GetProperty("principal").GetProperty("groupDetails").GetProperty("groupType").GetString());
    }

    [Fact]
    public async Task The_last_admin_stays()
    {
        var roles = await RolesAsync();
        await SendAsync(HttpStatusCode.Created, "POST", roles, Body(Ann, "User", "Member"));
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidRequest", "PATCH", $"{roles}/{Caller}", """{"role":"Viewer"}""");
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidRequest", "DELETE", $"{roles}/{Caller}");
        await SendAsync(HttpStatusCode.OK, "PATCH", $"{roles}/{Caller}", """{"role":"Admin"}""");

        await SendAsync(HttpStatusCode.OK, "PATCH", $"{roles}/{Ann}", """{"role":"Admin"}""");
        await SendAsync(HttpStatusCode.OK, "PATCH", $"{roles}/{Caller}", """{"role":"Viewer"}""");
    }

    [Fact]
    public async Task The_role_filter_uses_the_role_of_the_caller()
    {
        var roles = await RolesAsync();
        await SendAsync(HttpStatusCode.Created, "POST", roles, Body(Ann, "User", "Admin"));
        await SendAsync(HttpStatusCode.OK, "PATCH", $"{roles}/{Caller}", """{"role":"Viewer"}""");
        await CreateWorkspaceAsync("Other");
        Assert.Equal(["Dev"], Names(await GetAsync("/v1/workspaces?roles=viewer")));
        Assert.Equal(["Other"], Names(await GetAsync("/v1/workspaces?roles=Member,Admin")));
        Assert.Equal(["Dev", "Other"], Names(await GetAsync("/v1/workspaces")));
    }

    [Fact]
    public async Task Bad_requests_are_refused()
    {
        var roles = await RolesAsync();
        await AssertErrorAsync(HttpStatusCode.Conflict, "PrincipalAlreadyHasWorkspaceRolePermissions", "POST", roles, Body(Caller, "User", "Viewer"));
        foreach (var body in new[] { "{}", """{"role":"Admin"}""", Body(Ann, "User", "Owner"), Body(Ann, "Robot", "Viewer"), Body(Ann, "User", "") })
        {
            await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidRequest", "POST", roles, body);
        }

        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidParameter", "POST", roles, Body("nope", "User", "Viewer"));
        await AssertErrorAsync(HttpStatusCode.NotImplemented, "TextileNotEmulated", "POST", roles,
            $$$"""{"principal":{"id":"{{{Ann}}}","type":"ServicePrincipalProfile","servicePrincipalProfileDetails":{}},"role":"Viewer"}""");
        await AssertErrorAsync(HttpStatusCode.NotFound, "WorkspaceNotFound", "GET", $"/v1/workspaces/{Ann}/roleAssignments");
    }

    [Fact]
    public async Task A_workspace_has_at_most_1000_assignments()
    {
        var roles = await RolesAsync();
        for (var number = 1; number < 1000; number++)
        {
            await SendAsync(HttpStatusCode.Created, "POST", roles, Body(Guid.NewGuid().ToString(), "User", "Viewer"));
        }

        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidRequest", "POST", roles, Body(Ann, "User", "Viewer"));
    }

    private async Task<string> RolesAsync() => $"/v1/workspaces/{await CreateWorkspaceAsync()}/roleAssignments";

    private static string Body(string id, string type, string role) =>
        $$$"""{"principal":{"id":"{{{id}}}","type":"{{{type}}}"},"role":"{{{role}}}"}""";

    private static string[] Ids(JsonElement list) =>
        [.. list.GetProperty("value").EnumerateArray().Select(entry => entry.GetProperty("id").GetString()!)];
}
