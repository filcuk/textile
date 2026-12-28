using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Textile.Tests;

public sealed class FolderTests() : ApiTestBase(new TextileOptions { PageSize = 2 })
{
    private const string Unknown = "f0000000-0000-4000-8000-00000000000f";
    private string _workspace = "";

    private string Folders => $"/v1/workspaces/{_workspace}/folders";

    private string Items => $"/v1/workspaces/{_workspace}/items";

    [Fact]
    public async Task Folders_can_be_created_read_renamed_and_deleted()
    {
        await StartAsync();
        var top = await FolderAsync("Sales");
        var inner = await FolderAsync("Raw", top);
        Assert.False((await GetAsync($"{Folders}/{top}")).TryGetProperty("parentFolderId", out _));
        Assert.Equal(top, (await GetAsync($"{Folders}/{inner}")).GetProperty("parentFolderId").GetString());

        var renamed = await SendAsync(HttpStatusCode.OK, "PATCH", $"{Folders}/{inner}", """{"displayName":"RAW"}""");
        Assert.Equal("RAW", renamed.GetProperty("displayName").GetString());

        await AssertErrorAsync(HttpStatusCode.BadRequest, "FolderNotEmpty", "DELETE", $"{Folders}/{top}");
        var item = await ItemAsync("N", inner);
        await AssertErrorAsync(HttpStatusCode.BadRequest, "FolderNotEmpty", "DELETE", $"{Folders}/{inner}");
        await SendAsync(HttpStatusCode.OK, "DELETE", $"{Items}/{item}");
        await SendAsync(HttpStatusCode.OK, "DELETE", $"{Folders}/{inner}");
        await SendAsync(HttpStatusCode.OK, "DELETE", $"{Folders}/{top}");
        await AssertErrorAsync(HttpStatusCode.NotFound, "FolderNotFound", "GET", $"{Folders}/{top}");
    }

    [Fact]
    public async Task Lists_can_cover_one_folder_or_everything_below_it()
    {
        await StartAsync();
        var a = await FolderAsync("A");
        var b = await FolderAsync("B", a);
        var c = await FolderAsync("C", b);
        await FolderAsync("D");
        await ItemAsync("top", null);
        await ItemAsync("in A", a);
        await ItemAsync("in C", c);

        Assert.Equal(["A", "B", "C", "D"], await AllAsync(Folders));
        Assert.Equal(["A", "D"], await AllAsync($"{Folders}?recursive=false"));
        Assert.Equal(["B", "C"], await AllAsync($"{Folders}?rootFolderId={a}"));
        Assert.Equal(["B"], await AllAsync($"{Folders}?rootFolderId={a}&recursive=False"));

        Assert.Equal(["top", "in A", "in C"], await AllAsync(Items));
        Assert.Equal(["top"], await AllAsync($"{Items}?recursive=false"));
        Assert.Equal(["in A", "in C"], await AllAsync($"/v1/workspaces/{_workspace}/notebooks?rootFolderId={a}"));
        Assert.Equal(["in A"], await AllAsync($"{Items}?rootFolderId={a}&recursive=false&type=Notebook"));
        Assert.Empty(await AllAsync($"{Items}?rootFolderId={b}&recursive=false"));

        foreach (var list in new[] { Folders, Items })
        {
            await AssertErrorAsync(HttpStatusCode.NotFound, "FolderNotFound", "GET", $"{list}?rootFolderId={Unknown}");
            await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidParameter", "GET", $"{list}?recursive=maybe");
        }
    }

    [Fact]
    public async Task Names_are_unique_within_a_folder()
    {
        await StartAsync();
        var a = await FolderAsync("A");
        var inner = await FolderAsync("A", a);
        await AssertErrorAsync(HttpStatusCode.Conflict, "FolderDisplayNameAlreadyInUse", "POST", Folders, """{"displayName":"a"}""");
        await AssertErrorAsync(HttpStatusCode.Conflict, "FolderDisplayNameAlreadyInUse", "POST", $"{Folders}/{inner}/move", "{}");
        var b = await FolderAsync("B");
        await AssertErrorAsync(HttpStatusCode.Conflict, "FolderDisplayNameAlreadyInUse", "PATCH", $"{Folders}/{b}", """{"displayName":"A"}""");
    }

    [Theory]
    [InlineData("a.b")]
    [InlineData("a/b")]
    [InlineData("a|b")]
    [InlineData(" a")]
    [InlineData("a ")]
    [InlineData("a\\u0001")]
    [InlineData("Recycled")]
    [InlineData("$recycle.bin")]
    public async Task Invalid_names_are_refused(string name)
    {
        await StartAsync();
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidFolderDisplayName", "POST", Folders, $$"""{"displayName":"{{name}}"}""");
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidFolderDisplayName", "POST", Folders,
            $$"""{"displayName":"{{new string('x', 256)}}"}""");
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidRequest", "POST", Folders, "{}");
    }

    [Fact]
    public async Task Folders_move_with_everything_inside()
    {
        await StartAsync();
        var a = await FolderAsync("A");
        var b = await FolderAsync("B", a);
        var c = await FolderAsync("C");
        await ItemAsync("N", b);

        var moved = await SendAsync(HttpStatusCode.OK, "POST", $"{Folders}/{a}/move", Target(c));
        Assert.Equal(c, moved.GetProperty("parentFolderId").GetString());
        Assert.Equal(["N"], await AllAsync($"{Items}?rootFolderId={c}"));

        foreach (var target in new[] { a, b })
        {
            await AssertErrorAsync(HttpStatusCode.BadRequest, "InfiniteFolderHierarchyLoop", "POST", $"{Folders}/{a}/move", Target(target));
        }

        await AssertErrorAsync(HttpStatusCode.NotFound, "FolderNotFound", "POST", $"{Folders}/{a}/move", Target(Unknown));
        moved = await SendAsync(HttpStatusCode.OK, "POST", $"{Folders}/{a}/move");
        Assert.False(moved.TryGetProperty("parentFolderId", out _));
    }

    [Fact]
    public async Task Folders_are_at_most_ten_levels_deep()
    {
        await StartAsync();
        string? parent = null;
        for (var level = 1; level <= 10; level++)
        {
            parent = await FolderAsync($"L{level}", parent);
        }

        await AssertErrorAsync(HttpStatusCode.BadRequest, "FolderDepthOutOfRange", "POST", Folders,
            $$"""{"displayName":"X","parentFolderId":"{{parent}}"}""");

        // A tree of two levels fits below the eighth level, but not below the ninth.
        var tree = await FolderAsync("Tree");
        await FolderAsync("Leaf", tree);
        var ninth = (await GetAsync($"{Folders}/{parent}")).GetProperty("parentFolderId").GetString()!;
        var eighth = (await GetAsync($"{Folders}/{ninth}")).GetProperty("parentFolderId").GetString()!;
        await AssertErrorAsync(HttpStatusCode.BadRequest, "FolderDepthOutOfRange", "POST", $"{Folders}/{tree}/move", Target(ninth));
        await SendAsync(HttpStatusCode.OK, "POST", $"{Folders}/{tree}/move", Target(eighth));
    }

    [Fact]
    public async Task Items_move_alone_or_together()
    {
        await StartAsync();
        var folder = await FolderAsync("A");
        var one = await ItemAsync("1", null);
        var two = await ItemAsync("2", null);

        var moved = await SendAsync(HttpStatusCode.OK, "POST", $"{Items}/{one}/move", Target(folder));
        Assert.Equal(folder, moved.GetProperty("value")[0].GetProperty("folderId").GetString());

        // Nothing moves if one of the items does not exist.
        await AssertErrorAsync(HttpStatusCode.NotFound, "ItemNotFound", "POST", $"{Items}/bulkMove", Bulk(folder, two, Unknown));
        Assert.Equal(["2"], await AllAsync($"{Items}?recursive=false"));
        moved = await SendAsync(HttpStatusCode.OK, "POST", $"{Items}/bulkMove", Bulk(folder, one, two));
        Assert.Equal(["1", "2"], Names(moved));

        await SendAsync(HttpStatusCode.OK, "POST", $"{Items}/{one}/move", "{}");
        Assert.False((await GetAsync($"{Items}/{one}")).TryGetProperty("folderId", out _));
        await AssertErrorAsync(HttpStatusCode.NotFound, "FolderNotFound", "POST", $"{Items}/{one}/move", Target(Unknown));
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidRequest", "POST", $"{Items}/bulkMove", Bulk(folder));
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidRequest", "POST", $"{Items}/bulkMove",
            Bulk(folder, [.. Enumerable.Repeat(one, 51)]));
    }

    [Fact]
    public async Task A_folder_of_another_workspace_is_unknown()
    {
        await StartAsync();
        var folder = await FolderAsync("A");
        _workspace = await CreateWorkspaceAsync("Other");
        await AssertErrorAsync(HttpStatusCode.NotFound, "FolderNotFound", "GET", $"{Folders}/{folder}");
        await AssertErrorAsync(HttpStatusCode.NotFound, "FolderNotFound", "POST", Items,
            $$"""{"displayName":"N","type":"Notebook","folderId":"{{folder}}"}""");
        var item = await ItemAsync("N", null);
        await AssertErrorAsync(HttpStatusCode.NotFound, "FolderNotFound", "POST", $"{Items}/{item}/move", Target(folder));
    }

    [Fact]
    public async Task Deleting_a_workspace_deletes_nested_folders()
    {
        await StartAsync();
        await ItemAsync("N", await FolderAsync("B", await FolderAsync("A")));
        await SendAsync(HttpStatusCode.OK, "DELETE", $"/v1/workspaces/{_workspace}");
        await AssertErrorAsync(HttpStatusCode.NotFound, "WorkspaceNotFound", "GET", Folders);
    }

    [Fact]
    public async Task Seeded_items_name_their_folder()
    {
        var body = await SendAsync(HttpStatusCode.OK, "POST", "/_textile/seed",
            """
            {"workspaces":[{"displayName":"W","items":[
                {"type":"Notebook","displayName":"1","folder":"Sales/Raw"},{"type":"Notebook","displayName":"2","folder":"sales/raw"}]}]}
            """);
        _workspace = body.GetProperty("workspaces")[0].GetProperty("id").GetString()!;
        Assert.Equal(["Sales", "Raw"], await AllAsync(Folders));
        Assert.Single(body.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("folderId").GetString()).Distinct());
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidFolderDisplayName", "POST", "/_textile/seed",
            """{"workspaces":[{"displayName":"X","items":[{"type":"Notebook","displayName":"1","folder":"a.b"}]}]}""");
        await AssertErrorAsync(HttpStatusCode.BadRequest, "WorkspaceNotSupported", "POST", "/_textile/seed",
            """{"workspaces":[{"displayName":"X","type":"Personal","items":[{"type":"Notebook","displayName":"1","folder":"a"}]}]}""");
    }

    [Fact]
    public async Task Files_can_be_imported_into_a_folder()
    {
        await StartAsync();
        var folder = await FolderAsync("A");
        await ImportAsync(HttpStatusCode.Accepted, "Paginated.rdl", folder);
        var item = (await GetAsync($"{Items}?rootFolderId={folder}")).GetProperty("value")[0];
        Assert.Equal("Paginated", item.GetProperty("displayName").GetString());
        await ImportAsync(HttpStatusCode.NotFound, "Other.rdl", Unknown);
        await ImportAsync(HttpStatusCode.BadRequest, "model.json", folder);
    }

    private async Task ImportAsync(HttpStatusCode status, string file, string folder)
    {
        using var content = new MultipartFormDataContent();
        content.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(
            """<Report xmlns="http://schemas.microsoft.com/sqlserver/reporting/2016/01/reportdefinition" />""")), "file", file);
        using var response = await Client.PostAsync(
            $"/v1.0/myorg/groups/{_workspace}/imports?datasetDisplayName={file}&nameConflict=Abort&subfolderObjectId={folder}",
            content, Cancellation);
        Assert.Equal(status, response.StatusCode);
    }

    private async Task StartAsync() => _workspace = await CreateWorkspaceAsync();

    private Task<string> FolderAsync(string name, string? parent = null) => CreateAsync(Folders,
        parent is null ? $$"""{"displayName":"{{name}}"}""" : $$"""{"displayName":"{{name}}","parentFolderId":"{{parent}}"}""");

    private Task<string> ItemAsync(string name, string? folder) => CreateAsync(Items,
        $$"""{"displayName":"{{name}}","type":"Notebook","folderId":{{JsonSerializer.Serialize(folder)}}}""");

    private async Task<string[]> AllAsync(string? uri)
    {
        var names = new List<string>();
        while (uri is not null)
        {
            var page = await GetAsync(uri);
            names.AddRange(Names(page));
            uri = page.TryGetProperty("continuationUri", out var next) ? next.GetString() : null;
        }

        return [.. names];
    }

    private static string Target(string folder) => $$"""{"targetFolderId":"{{folder}}"}""";

    private static string Bulk(string folder, params string[] items) =>
        $$"""{"targetFolderId":"{{folder}}","items":{{JsonSerializer.Serialize(items)}}}""";
}
