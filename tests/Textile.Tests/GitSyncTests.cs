using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Textile.Tests;

public sealed class GitSyncTests : GitTestBase
{
    private const string Allow = """ "options":{"allowOverrideItems":true} """;

    [Fact]
    public async Task A_workspace_can_be_copied_through_Git()
    {
        await StartAsync();
        var folder = await CreateAsync($"/v1/workspaces/{Workspace}/folders", """{"displayName":"Reports"}""");
        var model = await CreateAsync(Items, Payloads.Create("SemanticModel", "Sales", Payloads.Definition(null, Payloads.Parts("SemanticModel"))));
        var report = JsonNode.Parse(Payloads.Create("Report", "R", Payloads.Definition(null, Payloads.Parts("Report", model))))!;
        report["folderId"] = folder;
        await CreateAsync(Items, report.ToJsonString());
        await CreateAsync(Items, """{"displayName":"L","type":"Lakehouse","description":"Raw data"}""");
        foreach (var type in new[] { "DataPipeline", "Dataflow", "Environment", "Notebook", "OrgApp", "UserDataFunction", "VariableLibrary" })
        {
            await CreateAsync(Items, $$"""{"displayName":"{{type}}","type":"{{type}}"}""");
        }

        await InitializeAsync();
        await CommitAllAsync("First");
        Assert.Empty(await ChangesAsync());
        var files = await FilesAsync();
        Assert.Contains("../../Sales.SemanticModel", files["Reports/R.Report/definition.pbir"], StringComparison.Ordinal);
        Assert.Equal("First", (await GetAsync($"{Commits}?{Query}")).GetProperty("value")[0].GetProperty("message").GetString());
        var before = await DefinitionsAsync();

        var source = Workspace;
        Workspace = await CreateAsync("/v1/workspaces", $$"""{"displayName":"Test","capacityId":"{{Capacity}}"}""");
        await ConnectAsync("");
        await InitializeAsync();
        await UpdateAsync();
        Assert.Empty(await ChangesAsync());
        var copy = await DefinitionsAsync();
        Assert.Equal(before.Keys, copy.Keys);
        var newModel = copy["SemanticModel Sales"].Id;
        Assert.NotEqual(model, newModel);
        Assert.All(before.Where(item => item.Key != "Report R"), item => Assert.Equal(item.Value.Parts, copy[item.Key].Parts));
        Assert.Equal(newModel, (await GetAsync($"/v1.0/myorg/groups/{Workspace}/reports")).GetProperty("value")[0].GetProperty("datasetId").GetString());
        Assert.Equal("Raw data", (await GetAsync($"{Items}?type=Lakehouse")).GetProperty("value")[0].GetProperty("description").GetString());

        // A change in the repository reaches both workspaces.
        await CommitAsync(("Notebook.Notebook/notebook-content.py", "# Fabric notebook source\n# new"));
        await UpdateAsync(Allow);
        var changed = (await DefinitionsAsync())["Notebook Notebook"].Parts;
        Workspace = source;
        await UpdateAsync(Allow);
        Assert.Empty(await ChangesAsync());
        Assert.Equal(changed, (await DefinitionsAsync())["Notebook Notebook"].Parts);
    }

    [Fact]
    public async Task Selected_items_can_be_committed()
    {
        var (a, b) = await SyncedAsync();
        await WriteAsync(a, "2");
        await WriteAsync(b, "2");
        var c = await NotebookAsync("C", "1");
        await SendAsync(HttpStatusCode.OK, "POST", $"{Git}/commitToGit", $$"""{"mode":"Selective","items":[{"objectId":"{{c}}"},{"logicalId":"{{LogicalA}}"}]}""");
        Assert.Equal(["Notebook B: Modified/-/None"], await ChangesAsync());
        Assert.Equal("2", (await FilesAsync())["A.Notebook/notebook-content.py"]);
        Assert.Equal("1", (await FilesAsync())["B.Notebook/notebook-content.py"]);
        Assert.NotEqual(JsonValueKind.Null, (await GetAsync($"{Items}/{c}")).GetProperty("logicalId").ValueKind);

        await AssertErrorAsync(HttpStatusCode.BadRequest, "NoChangesToCommit", "POST", $"{Git}/commitToGit", $$"""{"mode":"Selective","items":[{"objectId":"{{a}}"}]}""");
        await AssertErrorAsync(HttpStatusCode.NotFound, "ItemNotFound", "POST", $"{Git}/commitToGit",
            """{"mode":"Selective","items":[{"objectId":"f0000000-0000-4000-8000-00000000000f"}]}""");
        await CommitAllAsync();
        await AssertErrorAsync(HttpStatusCode.BadRequest, "NoChangesToCommit", "POST", $"{Git}/commitToGit", """{"mode":"All"}""");
    }

    [Fact]
    public async Task Commits_follow_names_and_folders()
    {
        var (a, b) = await SyncedAsync();
        await CommitAsync(("README.md", "x"), ("A.Notebook/extra.txt", "x"));
        await UpdateAsync(Allow);
        var folder = await CreateAsync($"/v1/workspaces/{Workspace}/folders", """{"displayName":"Sales"}""");
        await SendAsync(HttpStatusCode.OK, "POST", $"{Items}/{a}/move", $$"""{"targetFolderId":"{{folder}}"}""");
        await SendAsync(HttpStatusCode.OK, "PATCH", $"{Items}/{a}", """{"displayName":"A: 1"}""");
        await SendAsync(HttpStatusCode.OK, "DELETE", $"{Items}/{b}");
        await CommitAllAsync();
        Assert.Equal(
            ["README.md", "Sales/A&#58; 1.Notebook/.platform", "Sales/A&#58; 1.Notebook/extra.txt", "Sales/A&#58; 1.Notebook/notebook-content.py"],
            (await FilesAsync()).Keys);

        // A directory that is in use already leads to one with the logical ID.
        await CommitAsync(("N.Notebook/other.txt", "x"));
        await UpdateAsync();
        var notebook = await NotebookAsync("N", "1", LogicalB);
        await CommitAllAsync();
        Assert.Contains($"{LogicalB}.Notebook/.platform", (await FilesAsync()).Keys);
        await WriteAsync(notebook, "2");
        await CommitAllAsync();
        Assert.Equal("2", (await FilesAsync())[$"{LogicalB}.Notebook/notebook-content.py"]);
        Assert.Empty(await ChangesAsync());
    }

    [Fact]
    public async Task Directories_with_their_own_name_keep_it()
    {
        await StartAsync();
        await CommitAsync([.. Notebook("x/custom", "N", LogicalA, "1")]);
        await SendAsync(HttpStatusCode.OK, "POST", $"{Git}/disconnect");
        await ConnectAsync("x");
        await InitializeAsync();
        await UpdateAsync();
        var item = (await GetAsync(Items)).GetProperty("value")[0].GetProperty("id").GetString()!;
        await SendAsync(HttpStatusCode.OK, "PATCH", $"{Items}/{item}", """{"displayName":"M"}""");
        await CommitAllAsync();
        Assert.Equal(["x/custom/.platform", "x/custom/notebook-content.py"], (await FilesAsync()).Keys);
    }

    [Fact]
    public async Task Heads_must_match()
    {
        var (a, _) = await SyncedAsync();
        await WriteAsync(a, "2");
        var old = (await GetAsync($"{Git}/status")).GetProperty("workspaceHead").GetString();
        await AssertErrorAsync(HttpStatusCode.BadRequest, "WorkspaceHeadMismatch", "POST", $"{Git}/commitToGit", """{"mode":"All","workspaceHead":"x"}""");
        var head = await CommitAsync(("README.md", "x"));
        await AssertErrorAsync(HttpStatusCode.BadRequest, "CommitFailedDueToIncomingChanges", "POST", $"{Git}/commitToGit",
            $$"""{"mode":"All","workspaceHead":"{{old}}"}""");

        await AssertErrorAsync(HttpStatusCode.BadRequest, "WorkspaceHeadMismatch", "POST", $"{Git}/updateFromGit", $$"""{"remoteCommitHash":"{{head}}"}""");
        await AssertErrorAsync(HttpStatusCode.BadRequest, "WorkspaceHeadMismatch", "POST", $"{Git}/updateFromGit",
            $$"""{"workspaceHead":"{{old}}","remoteCommitHash":"{{old}}"}""");
        await UpdateAsync();
        Assert.Equal(head, (await GetAsync($"{Git}/connection")).GetProperty("gitSyncDetails").GetProperty("head").GetString());
        Assert.Equal(["Notebook A: Modified/-/None"], await ChangesAsync());
        await CommitAllAsync();
    }

    [Theory]
    [InlineData("commitToGit", "{}")]
    [InlineData("commitToGit", """{"mode":"Selective"}""")]
    [InlineData("commitToGit", """{"mode":"Selective","items":[{}]}""")]
    [InlineData("commitToGit", """{"mode":"All","items":[{"objectId":"a0000000-0000-4000-8000-00000000000a"}]}""")]
    [InlineData("updateFromGit", "{}")]
    [InlineData("updateFromGit", """{"remoteCommitHash":"x","conflictResolution":{"conflictResolutionType":"Workspace"}}""")]
    public async Task Invalid_requests_are_refused(string call, string body)
    {
        await SyncedAsync();
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidRequest", "POST", $"{Git}/{call}", body);
    }

    [Fact]
    public async Task What_is_not_emulated_is_reported()
    {
        await StartAsync();
        await AssertErrorAsync(HttpStatusCode.BadRequest, "GitConnectionNotInitialized", "POST", $"{Git}/commitToGit", """{"mode":"All"}""");
        await SendAsync(HttpStatusCode.NotImplemented, "POST", $"{Git}/commitToGit", """{"mode":"FileLevelSelective"}""");
        await SendAsync(HttpStatusCode.NotImplemented, "POST", $"{Git}/updateFromGit", """{"remoteCommitHash":"x","options":{"deploymentPlan":{}}}""");
    }

    [Theory]
    [InlineData("PreferRemote", "there", "Notebook B: -", new string[0])]
    [InlineData("PreferWorkspace", "here", "", new[] { "Notebook A: Modified/-/None", "Notebook B: Deleted/-/None" })]
    public async Task Conflicts_need_a_decision(string policy, string content, string restored, string[] left)
    {
        var (a, b) = await SyncedAsync();
        await WriteAsync(a, "here");
        await SendAsync(HttpStatusCode.OK, "DELETE", $"{Items}/{b}");
        await CommitAsync([("A.Notebook/notebook-content.py", "there"), ("B.Notebook/notebook-content.py", "2"), .. Notebook("New.Notebook", "New", "c0000000-0000-4000-8000-00000000000c", "1")]);
        await AssertUpdateFailsAsync("UnresolvedConflicts", Allow);
        var resolution = $$""" "conflictResolution":{"conflictResolutionType":"Workspace","conflictResolutionPolicy":"{{policy}}"} """;
        if (policy == "PreferRemote")
        {
            await AssertUpdateFailsAsync("OverrideItemsNotAllowed", resolution);
        }

        await UpdateAsync($"{resolution},{Allow}");
        Assert.Equal(content, (await DefinitionsAsync())["Notebook A"].Parts["notebook-content.py"]);
        Assert.Equal(restored.Length > 0, (await DefinitionsAsync()).ContainsKey("Notebook B"));
        Assert.True((await DefinitionsAsync()).ContainsKey("Notebook New"));
        Assert.Equal(left, await ChangesAsync());
        if (left.Length > 0)
        {
            await CommitAllAsync();
            Assert.Equal("here", (await FilesAsync())["A.Notebook/notebook-content.py"]);
            Assert.DoesNotContain("B.Notebook/.platform", (await FilesAsync()).Keys);
        }
    }

    [Fact]
    public async Task The_same_change_on_both_sides_needs_no_decision()
    {
        var (a, b) = await SyncedAsync();
        await WriteAsync(a, "2");
        await SendAsync(HttpStatusCode.OK, "DELETE", $"{Items}/{b}");
        await NotebookAsync("C", "1");
        await CommitAsync([("A.Notebook/notebook-content.py", "2"), .. Notebook("C.Notebook", "C", "c0000000-0000-4000-8000-00000000000c", "1")]);
        await SendAsync(HttpStatusCode.OK, "POST", Commits, Files("""{"path":"B.Notebook","deleted":true}"""));
        await UpdateAsync();
        Assert.Empty(await ChangesAsync());
        Assert.Equal(["Notebook A", "Notebook C"], (await DefinitionsAsync()).Keys);
    }

    [Fact]
    public async Task Updates_rename_move_and_delete()
    {
        var (a, b) = await SyncedAsync();

        // Two items swap their names, and one of them moves.
        await SendAsync(HttpStatusCode.OK, "POST", Commits, Files("""{"path":"A.Notebook","deleted":true},{"path":"B.Notebook","deleted":true}"""));
        await CommitAsync([.. Notebook("New folder/B.Notebook", "B", LogicalA, "1"), .. Notebook("A.Notebook", "A", LogicalB, "1")]);
        await UpdateAsync(Allow);
        var moved = await GetAsync($"{Items}/{a}");
        Assert.Equal("B", moved.GetProperty("displayName").GetString());
        Assert.True(moved.TryGetProperty("folderId", out _));
        Assert.Equal("A", (await GetAsync($"{Items}/{b}")).GetProperty("displayName").GetString());
        Assert.Empty(await ChangesAsync());

        // A new item can take the name of a deleted one.
        await SendAsync(HttpStatusCode.OK, "POST", Commits, Files("""{"path":"A.Notebook","deleted":true}"""));
        await CommitAsync(Notebook("A.Notebook", "A", "c0000000-0000-4000-8000-00000000000c", "1"));
        await UpdateAsync(Allow);
        await SendAsync(HttpStatusCode.NotFound, "GET", $"{Items}/{b}");
        Assert.Equal(["Notebook A", "Notebook B"], (await DefinitionsAsync()).Keys);
        Assert.Empty(await ChangesAsync());
    }

    [Fact]
    public async Task Names_must_stay_unique()
    {
        var (a, b) = await SyncedAsync();
        await SendAsync(HttpStatusCode.OK, "PATCH", $"{Items}/{a}", """{"displayName":"X"}""");
        await CommitAsync(("B.Notebook/.platform", Payloads.Platform("Notebook", "x", null, LogicalB)));
        await AssertUpdateFailsAsync("PotentialDuplicateDisplayNameAndType", Allow);
        await SendAsync(HttpStatusCode.OK, "PATCH", $"{Items}/{a}", """{"displayName":"A"}""");
        await UpdateAsync(Allow);

        await SendAsync(HttpStatusCode.OK, "PATCH", $"{Items}/{b}", """{"displayName":"B"}""");
        await SendAsync(HttpStatusCode.OK, "PATCH", $"{Items}/{a}", """{"displayName":"X"}""");
        await AssertErrorAsync(HttpStatusCode.BadRequest, "DuplicateDisplayNameAndType", "POST", $"{Git}/commitToGit",
            $$"""{"mode":"Selective","items":[{"objectId":"{{a}}"}]}""");
        await CommitAllAsync();
    }

    [Fact]
    public async Task Models_and_reports_depend_on_each_other()
    {
        await StartAsync();
        var model = await CreateAsync(Items, Payloads.Create("SemanticModel", "M", Payloads.Definition(null, Payloads.Parts("SemanticModel"))));
        await CreateAsync(Items, Payloads.Create("Report", "R", Payloads.Definition(null, Payloads.Parts("Report", model))));
        await InitializeAsync();
        await CommitAllAsync();
        await SendAsync(HttpStatusCode.OK, "POST", Commits, Files("""{"path":"M.SemanticModel","deleted":true}"""));
        await AssertUpdateFailsAsync("DependencyDeletionFailed", Allow);

        await SendAsync(HttpStatusCode.OK, "POST", $"{Git}/disconnect");
        var source = Workspace;
        Workspace = await CreateAsync("/v1/workspaces", $$"""{"displayName":"Test","capacityId":"{{Capacity}}"}""");
        await ConnectAsync("");
        await InitializeAsync();
        await AssertUpdateFailsAsync("MissingDependency");
        Assert.Empty((await GetAsync(Items)).GetProperty("value").EnumerateArray());

        // Both can go together.
        await SendAsync(HttpStatusCode.OK, "POST", Commits, Files("""{"path":"R.Report","deleted":true}"""));
        await CommitAsync(Notebook("N.Notebook", "N", LogicalA, "1"));
        Workspace = source;
        await ConnectAsync("");
        await InitializeAsync("PreferRemote");
        await UpdateAsync(Allow);
        Assert.Equal(["Notebook N"], (await DefinitionsAsync()).Keys);
    }

    private async Task CommitAllAsync(string? comment = null) =>
        await SendAsync(HttpStatusCode.OK, "POST", $"{Git}/commitToGit", new JsonObject
        {
            ["mode"] = "All",
            ["workspaceHead"] = (await GetAsync($"{Git}/status")).GetProperty("workspaceHead").GetString(),
            ["comment"] = comment,
        }.ToJsonString());

    private async Task UpdateAsync(string? more = null) =>
        await SendAsync(HttpStatusCode.OK, "POST", $"{Git}/updateFromGit", await UpdateBodyAsync(more));

    private async Task AssertUpdateFailsAsync(string code, string? more = null) =>
        await AssertErrorAsync(HttpStatusCode.BadRequest, code, "POST", $"{Git}/updateFromGit", await UpdateBodyAsync(more));

    private async Task<string> UpdateBodyAsync(string? more)
    {
        var status = await GetAsync($"{Git}/status");
        return $$"""{"workspaceHead":{{status.GetProperty("workspaceHead").GetRawText()}},"remoteCommitHash":{{status.GetProperty("remoteCommitHash").GetRawText()}}{{(more is null ? "" : $",{more}")}}}""";
    }

    private async Task<SortedDictionary<string, string>> FilesAsync() => new(
        (await GetAsync($"/_textile/git/files?{Query}")).GetProperty("files").EnumerateArray()
            .ToDictionary(file => file.GetProperty("path").GetString()!, file => file.GetProperty("content").GetString()!), StringComparer.Ordinal);

    /// <summary>All items but SQL endpoints, with the text of their parts.</summary>
    private async Task<SortedDictionary<string, (string Id, SortedDictionary<string, string> Parts)>> DefinitionsAsync()
    {
        var found = new SortedDictionary<string, (string, SortedDictionary<string, string>)>(StringComparer.Ordinal);
        foreach (var item in (await GetAsync(Items)).GetProperty("value").EnumerateArray())
        {
            var type = item.GetProperty("type").GetString()!;
            if (type != "SQLEndpoint")
            {
                var id = item.GetProperty("id").GetString()!;
                var parts = (await SendAsync(HttpStatusCode.OK, "POST", $"{Items}/{id}/getDefinition")).GetProperty("definition").GetProperty("parts");
                found[$"{type} {item.GetProperty("displayName").GetString()}"] = (id, new SortedDictionary<string, string>(parts.EnumerateArray().ToDictionary(
                    part => part.GetProperty("path").GetString()!, part => System.Text.Encoding.UTF8.GetString(part.GetProperty("payload").GetBytesFromBase64())), StringComparer.Ordinal));
            }
        }

        return found;
    }
}
