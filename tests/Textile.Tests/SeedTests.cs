using System.Net;
using System.Text.Json;
using Xunit;

namespace Textile.Tests;

public sealed class SeedTests() : ApiTestBase(new TextileOptions { Seed = "demo" })
{
    [Fact]
    public async Task Demo_seed_loads_and_reset_clears_it()
    {
        Assert.Equal(["Demo Dev", "Demo Test", "My workspace"], Names(await GetAsync("/v1/workspaces")));
        await SendAsync(HttpStatusCode.NoContent, "POST", "/_textile/reset");
        Assert.Empty(Names(await GetAsync("/v1/workspaces")));
    }

    [Fact]
    public async Task Seeding_returns_ids_and_allows_types_the_api_cannot_create()
    {
        var body = await SendAsync(HttpStatusCode.OK, "POST", "/_textile/seed",
            """{"workspaces":[{"displayName":"W","items":[{"type":"Lakehouse","displayName":"L"}]}]}""");
        var workspace = body.GetProperty("workspaces")[0].GetProperty("id").GetString();
        var item = body.GetProperty("items")[0].GetProperty("id").GetString();

        Assert.Equal("Lakehouse", (await GetAsync($"/v1/workspaces/{workspace}/items/{item}")).GetProperty("type").GetString());
    }

    [Theory]
    [InlineData(400, "InvalidItemType", """{"workspaces":[{"displayName":"W","items":[{"type":"Nope","displayName":"L"}]}]}""")]
    [InlineData(400, "InvalidRequest", """{"workspaces":[{"displayName":"W"},{"displayName":"X","typo":1}]}""")]
    [InlineData(409, "WorkspaceNameAlreadyExists", """{"workspaces":[{"displayName":"W"},{"displayName":"demo dev"}]}""")]
    [InlineData(409, "IdAlreadyInUse", """{"workspaces":[{"displayName":"W"},{"id":"10000000-0000-4000-8000-000000000001","displayName":"X"}]}""")]
    public async Task A_bad_seed_changes_nothing(int status, string code, string json)
    {
        await AssertErrorAsync((HttpStatusCode)status, code, "POST", "/_textile/seed", json);
        Assert.Equal(3, Names(await GetAsync("/v1/workspaces")).Length);
    }

    [Fact]
    public void File_storage_persists_and_is_not_seeded_twice()
    {
        var folder = Directory.CreateTempSubdirectory("textile-test-");
        try
        {
            var path = Path.Combine(folder.FullName, "state.db");
            using (var store = new Core.Store(path))
            {
                Control.Seeder.ApplyAtStartup(store, "demo");
            }

            using (var store = new Core.Store(path))
            {
                Control.Seeder.ApplyAtStartup(store, "demo");
                Assert.Equal(3, store.ListWorkspaces(0, 10).Rows.Count);
            }
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }
}
