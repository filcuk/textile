using System.Net;
using System.Text.Json;
using Xunit;

namespace Textile.Tests;

public sealed class ItemTests() : ApiTestBase(new TextileOptions { PageSize = 2 })
{
    public static TheoryData<string, string> CreatableKinds =>
        [.. Kinds.All.Where(kind => !kind.RequiresDefinition).Select(kind => (kind.ItemType, kind.Collection))];

    [Theory]
    [MemberData(nameof(CreatableKinds))]
    public async Task Items_are_shared_between_generic_and_typed_routes(string type, string collection)
    {
        var root = $"/v1/workspaces/{await CreateWorkspaceAsync()}";
        var generic = await CreateAsync($"{root}/items", $$"""{"displayName":"One","type":"{{type}}"}""");
        var typed = await CreateAsync($"{root}/{collection}", """{"displayName":"Two","description":"D"}""");

        var body = await GetAsync($"{root}/items/{typed}");
        Assert.Equal(type, body.GetProperty("type").GetString());
        Assert.Equal("D", body.GetProperty("description").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("logicalId").ValueKind);
        Assert.Equal("One", (await GetAsync($"{root}/{collection}/{generic}")).GetProperty("displayName").GetString());
        Assert.Equal(["One", "Two"], Names(await GetAsync($"{root}/{collection}")));

        await SendAsync(HttpStatusCode.OK, "PATCH", $"{root}/{collection}/{typed}", """{"displayName":"Three"}""");
        Assert.Equal("Three", (await GetAsync($"{root}/items/{typed}")).GetProperty("displayName").GetString());

        await SendAsync(HttpStatusCode.OK, "DELETE", $"{root}/{collection}/{typed}");
        await AssertErrorAsync(HttpStatusCode.NotFound, "ItemNotFound", "GET", $"{root}/items/{typed}");
    }

    [Fact]
    public async Task Typed_routes_do_not_see_other_kinds()
    {
        var root = $"/v1/workspaces/{await CreateWorkspaceAsync()}";
        var id = await CreateAsync($"{root}/notebooks", """{"displayName":"N"}""");

        await AssertErrorAsync(HttpStatusCode.NotFound, "ItemNotFound", "GET", $"{root}/dataflows/{id}");
        await AssertErrorAsync(HttpStatusCode.NotFound, "ItemNotFound", "PATCH", $"{root}/dataflows/{id}", """{"displayName":"X"}""");
        await AssertErrorAsync(HttpStatusCode.NotFound, "ItemNotFound", "DELETE", $"{root}/dataflows/{id}");
        await GetAsync($"{root}/notebooks/{id}");
    }

    [Fact]
    public async Task Items_are_isolated_by_workspace()
    {
        var first = await CreateWorkspaceAsync("A");
        var second = await CreateWorkspaceAsync("B");
        var id = await CreateAsync($"/v1/workspaces/{first}/notebooks", """{"displayName":"N"}""");

        await AssertErrorAsync(HttpStatusCode.NotFound, "ItemNotFound", "GET", $"/v1/workspaces/{second}/items/{id}");
        await CreateAsync($"/v1/workspaces/{second}/notebooks", """{"displayName":"N"}""");
    }

    [Fact]
    public async Task Names_are_unique_per_type()
    {
        var root = $"/v1/workspaces/{await CreateWorkspaceAsync()}";
        await CreateAsync($"{root}/notebooks", """{"displayName":"Same"}""");
        await CreateAsync($"{root}/dataflows", """{"displayName":"Same"}""");
        await AssertErrorAsync(HttpStatusCode.Conflict, "ItemDisplayNameAlreadyInUse", "POST", $"{root}/notebooks", """{"displayName":"same"}""");
    }

    [Fact]
    public async Task List_filters_by_type_and_pages()
    {
        var root = $"/v1/workspaces/{await CreateWorkspaceAsync()}";
        foreach (var name in new[] { "A", "B", "C" })
        {
            await CreateAsync($"{root}/dataflows", $$"""{"displayName":"{{name}}"}""");
            await CreateAsync($"{root}/notebooks", $$"""{"displayName":"{{name}}"}""");
        }

        var page = await GetAsync($"{root}/items?type=Notebook");
        Assert.Equal(["A", "B"], Names(page));
        page = await GetAsync(page.GetProperty("continuationUri").GetString()!);
        Assert.Equal(["C"], Names(page));
        Assert.All(page.GetProperty("value").EnumerateArray(), item => Assert.Equal("Notebook", item.GetProperty("type").GetString()));
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidItemType", "GET", $"{root}/items?type=Nope");
    }

    [Theory]
    [InlineData(400, "InvalidItemType", """{"displayName":"X"}""")]
    [InlineData(400, "InvalidItemType", """{"displayName":"X","type":"Nope"}""")]
    [InlineData(400, "InvalidRequest", """{"type":"Notebook"}""")]
    [InlineData(400, "InvalidRequest", """{"displayName":"X","type":"Report"}""")]
    [InlineData(404, "FolderNotFound", """{"displayName":"X","type":"Notebook","folderId":"10000000-0000-4000-8000-00000000000f"}""")]
    [InlineData(400, "InvalidParameter", """{"displayName":"X","type":"Notebook","folderId":"x"}""")]
    [InlineData(501, "TextileNotEmulated", """{"displayName":"X","type":"Lakehouse"}""")]
    [InlineData(400, "CorruptedPayload", """{"displayName":"X","type":"Notebook","definition":{"parts":[]}}""")]
    [InlineData(501, "TextileNotEmulated", """{"displayName":"X","type":"Notebook","creationPayload":{"a":1}}""")]
    public async Task Creation_errors_are_explicit_and_create_nothing(int status, string code, string json)
    {
        var root = $"/v1/workspaces/{await CreateWorkspaceAsync()}";
        await AssertErrorAsync((HttpStatusCode)status, code, "POST", $"{root}/items", json);
        Assert.Empty(Names(await GetAsync($"{root}/items")));
    }
}
