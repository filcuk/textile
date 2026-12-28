using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Textile.Tests;

public sealed class GitTests() : ApiTestBase(new TextileOptions { Synchronous = true })
{
    private const string Capacity = "c0000000-0000-4000-8000-000000000001";
    private const string Repository = """
        "gitProviderType":"AzureDevOps","organizationName":"Org","projectName":"Project","repositoryName":"Repo","branchName":"main"
        """;

    private const string Query = "gitProviderType=AzureDevOps&organizationName=org&projectName=project&repositoryName=repo&branchName=main";
    private const string Branches = "/_textile/git/branches";
    private const string Commits = "/_textile/git/commits";
    private const string LogicalA = "a0000000-0000-4000-8000-00000000000a";
    private const string LogicalB = "b0000000-0000-4000-8000-00000000000b";
    private string _workspace = "";

    private string Git => $"/v1/workspaces/{_workspace}/git";

    private string Items => $"/v1/workspaces/{_workspace}/items";

    [Fact]
    public async Task Repositories_can_be_filled_and_read()
    {
        var branch = await SendAsync(HttpStatusCode.OK, "POST", Branches, Details());
        Assert.Equal("Org", branch.GetProperty("gitProviderDetails").GetProperty("organizationName").GetString());
        await AssertErrorAsync(HttpStatusCode.Conflict, "BranchAlreadyExists", "POST", Branches, Details());

        var first = await CommitAsync(("a/x.txt", "one"), ("a/y.txt", "two"), ("z.txt", "three"));
        await SendAsync(HttpStatusCode.OK, "POST", Commits,
            $$$"""{"gitProviderDetails":{{{{Repository}}},"directoryName":"b"},"files":[{"path":"raw","contentBase64":"/w=="}]}""");
        await SendAsync(HttpStatusCode.OK, "POST", Commits, Files("""{"path":"a","deleted":true}"""));

        var files = (await GetAsync($"/_textile/git/files?{Query}")).GetProperty("files");
        Assert.Equal(["b/raw", "z.txt"], files.EnumerateArray().Select(file => file.GetProperty("path").GetString()));
        Assert.Equal("/w==", files[0].GetProperty("contentBase64").GetString());
        Assert.Equal("three", files[1].GetProperty("content").GetString());
        var old = await GetAsync($"/_textile/git/files?{Query}&directoryName=a&commit={first}");
        Assert.Equal(["x.txt", "y.txt"], old.GetProperty("files").EnumerateArray().Select(file => file.GetProperty("path").GetString()));

        var history = (await GetAsync($"{Commits}?{Query}")).GetProperty("value");
        Assert.Equal(4, history.GetArrayLength());
        Assert.Equal(first, history[1].GetProperty("parent").GetString());

        // A branch can start at another one or at an older commit.
        var other = Details().Replace("\"main\"", "\"dev\"", StringComparison.Ordinal);
        await SendAsync(HttpStatusCode.OK, "POST", Branches, other[..^1] + $$""","from":"{{first}}"}""");
        Assert.Equal(3, (await GetAsync($"/_textile/git/files?{Query.Replace("=main", "=dev", StringComparison.Ordinal)}")).GetProperty("files").GetArrayLength());
        await AssertErrorAsync(HttpStatusCode.NotFound, "CommitNotFound", "POST", Branches,
            Details().Replace("\"main\"", "\"x\"", StringComparison.Ordinal)[..^1] + ""","from":"nowhere"}""");
        Assert.Equal(2, (await GetAsync(Branches)).GetProperty("value").GetArrayLength());

        await SendAsync(HttpStatusCode.NoContent, "POST", "/_textile/reset");
        Assert.Equal(0, (await GetAsync(Branches)).GetProperty("value").GetArrayLength());
    }

    [Theory]
    [InlineData("""{"path":"/a","content":""}""")]
    [InlineData("""{"path":"a/../b","content":""}""")]
    [InlineData("""{"path":"a"}""")]
    [InlineData("""{"path":"a","content":"","deleted":true}""")]
    [InlineData("""{"path":"a","contentBase64":"?"}""")]
    [InlineData("""{"path":"a","deleted":true}""")]
    [InlineData("""{"path":"a","content":""},{"path":"a/b","content":""}""")]
    [InlineData("")]
    public async Task Invalid_commits_are_refused(string files)
    {
        await SendAsync(HttpStatusCode.OK, "POST", Branches, Details());
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidRequest", "POST", Commits, Files(files));
        Assert.Equal(1, (await GetAsync($"{Commits}?{Query}")).GetProperty("value").GetArrayLength());
    }

    [Fact]
    public async Task Workspaces_can_be_connected_and_disconnected()
    {
        await StartAsync(connect: false);
        Assert.Equal("NotConnected", (await GetAsync($"{Git}/connection")).GetProperty("gitConnectionState").GetString());
        foreach (var (method, call) in new[] { ("POST", "disconnect"), ("POST", "initializeConnection"), ("GET", "status"), ("GET", "myGitCredentials") })
        {
            await AssertErrorAsync(HttpStatusCode.BadRequest, "WorkspaceNotConnectedToGit", method, $"{Git}/{call}");
        }

        await ConnectAsync("/fabric/");
        await AssertErrorAsync(HttpStatusCode.Conflict, "WorkspaceAlreadyConnectedToGit", "POST", $"{Git}/connect", Connection());
        var connection = await GetAsync($"{Git}/connection");
        Assert.Equal("Connected", connection.GetProperty("gitConnectionState").GetString());
        Assert.Equal("/fabric/", connection.GetProperty("gitProviderDetails").GetProperty("directoryName").GetString());
        Assert.False(connection.TryGetProperty("gitSyncDetails", out _));
        await AssertErrorAsync(HttpStatusCode.BadRequest, "GitConnectionNotInitialized", "GET", $"{Git}/status");

        var ready = await InitializeAsync("None");
        connection = await GetAsync($"{Git}/connection");
        Assert.Equal("ConnectedAndInitialized", connection.GetProperty("gitConnectionState").GetString());
        Assert.Equal(ready.GetProperty("workspaceHead").GetString(), connection.GetProperty("gitSyncDetails").GetProperty("head").GetString());

        await SendAsync(HttpStatusCode.OK, "POST", $"{Git}/disconnect");
        Assert.Equal("NotConnected", (await GetAsync($"{Git}/connection")).GetProperty("gitConnectionState").GetString());
        await ConnectAsync("");
        await SendAsync(HttpStatusCode.OK, "DELETE", $"/v1/workspaces/{_workspace}");
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"gitProviderDetails":{"gitProviderType":"GitLab","repositoryName":"R","branchName":"main","directoryName":""}}""")]
    [InlineData("""{"gitProviderDetails":{"gitProviderType":"AzureDevOps","repositoryName":"R","branchName":"main","directoryName":""}}""")]
    [InlineData("""{"gitProviderDetails":{"gitProviderType":"GitHub","ownerName":"O","repositoryName":"R","branchName":"main","directoryName":""}}""")]
    [InlineData("""{"gitProviderDetails":{"gitProviderType":"GitHub","ownerName":"O","repositoryName":"R","branchName":"main","directoryName":""},"myGitCredentials":{"source":"Automatic"}}""")]
    [InlineData("""{"gitProviderDetails":{"gitProviderType":"GitHub","ownerName":"O","repositoryName":"R/S","branchName":"main","directoryName":""},"myGitCredentials":{"source":"ConfiguredConnection","connectionId":"a0000000-0000-4000-8000-00000000000a"}}""")]
    [InlineData("""{"gitProviderDetails":{"gitProviderType":"AzureDevOps","organizationName":"Org","projectName":"Project","repositoryName":"Repo","branchName":"main","directoryName":"a:b"}}""")]
    [InlineData("""{"gitProviderDetails":{"gitProviderType":"AzureDevOps","organizationName":"Org","projectName":"Project","repositoryName":"Repo","branchName":"main"}}""")]
    [InlineData("""{"gitProviderDetails":{"gitProviderType":"AzureDevOps","organizationName":"Org","projectName":"Project","repositoryName":"Repo","branchName":"main","directoryName":""},"myGitCredentials":{"source":"None"}}""")]
    public async Task Invalid_connections_are_refused(string body)
    {
        await StartAsync(connect: false);
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidRequest", "POST", $"{Git}/connect", body);
    }

    [Fact]
    public async Task A_connection_needs_a_capacity_and_an_existing_branch()
    {
        await StartAsync(connect: false);
        await AssertErrorAsync(HttpStatusCode.NotFound, "GitProviderResourceNotFound", "POST", $"{Git}/connect",
            Connection().Replace("\"main\"", "\"Main\"", StringComparison.Ordinal));
        await SendAsync(HttpStatusCode.NotImplemented, "POST", $"{Git}/connect", Connection()[..^1] + ""","connectionSettings":{}}""");
        await SendAsync(HttpStatusCode.NotImplemented, "GET", $"{Git}/connectionSettings");
        _workspace = await CreateWorkspaceAsync("No capacity");
        await AssertErrorAsync(HttpStatusCode.BadRequest, "WorkspaceHasNoCapacityAssigned", "POST", $"{Git}/connect", Connection());
    }

    [Fact]
    public async Task Credentials_can_be_changed()
    {
        await StartAsync();
        var path = $"{Git}/myGitCredentials";
        Assert.Equal("Automatic", (await GetAsync(path)).GetProperty("source").GetString());
        await SendAsync(HttpStatusCode.OK, "PATCH", path, $$"""{"source":"ConfiguredConnection","connectionId":"{{LogicalA}}"}""");
        Assert.Equal(LogicalA, (await GetAsync(path)).GetProperty("connectionId").GetString());
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidParameter", "PATCH", path, """{"source":"ConfiguredConnection"}""");
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidRequest", "PATCH", path, "{}");

        await SendAsync(HttpStatusCode.OK, "PATCH", path, """{"source":"None"}""");
        await AssertErrorAsync(HttpStatusCode.BadRequest, "GitCredentialsNotConfigured", "POST", $"{Git}/initializeConnection");
        await AssertErrorAsync(HttpStatusCode.BadRequest, "GitCredentialsNotConfigured", "GET", $"{Git}/status");
    }

    [Fact]
    public async Task An_empty_side_takes_over_the_other_one()
    {
        await StartAsync();
        var notebook = await NotebookAsync("N", "1");
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidRequest", "POST", $"{Git}/initializeConnection", """{"initializationStrategy":"X"}""");
        var action = await InitializeAsync();
        Assert.Equal("CommitToGit", action.GetProperty("requiredAction").GetString());
        Assert.Equal(action.GetProperty("remoteCommitHash").GetString(), action.GetProperty("workspaceHead").GetString());
        var change = Assert.Single(await ChangesAsync());
        Assert.Equal("Notebook N: Added/-/None", change);
        var identifier = (await GetAsync($"{Git}/status")).GetProperty("changes")[0].GetProperty("itemMetadata").GetProperty("itemIdentifier");
        Assert.Equal(notebook, identifier.GetProperty("objectId").GetString());
        Assert.False(identifier.TryGetProperty("logicalId", out _));

        await SendAsync(HttpStatusCode.OK, "POST", $"{Git}/disconnect");
        await SendAsync(HttpStatusCode.OK, "DELETE", $"{Items}/{notebook}");
        await CommitAsync(Notebook("M.Notebook", "M", LogicalA, "1"));
        await ConnectAsync("");
        action = await InitializeAsync();
        Assert.Equal("UpdateFromGit", action.GetProperty("requiredAction").GetString());
        Assert.False(action.TryGetProperty("workspaceHead", out _));
        Assert.Equal(["Notebook M: -/Added/None"], await ChangesAsync());
        Assert.Equal("", (await GetAsync($"{Git}/status")).GetProperty("workspaceHead").GetString());
    }

    [Fact]
    public async Task Two_filled_sides_need_a_strategy()
    {
        await StartAsync();
        await NotebookAsync("Same", "1\n");
        await NotebookAsync("Changed", "here");
        await NotebookAsync("Only here", "1");
        await CommitAsync([
            .. Notebook("Same.Notebook", "Same", LogicalA, "1\r\n"),
            .. Notebook("Changed.Notebook", "Changed", LogicalB, "there"),
            .. Notebook("Only there.Notebook", "Only there", "c0000000-0000-4000-8000-00000000000c", "1")]);
        await AssertErrorAsync(HttpStatusCode.BadRequest, "MissingInitializationPolicy", "POST", $"{Git}/initializeConnection", "{}");
        Assert.Equal("Connected", (await GetAsync($"{Git}/connection")).GetProperty("gitConnectionState").GetString());

        Assert.Equal("UpdateFromGit", (await InitializeAsync("PreferRemote")).GetProperty("requiredAction").GetString());
        Assert.Equal(
            ["Notebook Changed: -/Modified/None", "Notebook Only here: -/Deleted/None", "Notebook Only there: -/Added/None"], await ChangesAsync());

        // Nothing is synced yet, so the choice can still be changed.
        Assert.Equal("CommitToGit", (await InitializeAsync("PreferWorkspace")).GetProperty("requiredAction").GetString());
        Assert.Equal(
            ["Notebook Changed: Modified/-/None", "Notebook Only here: Added/-/None", "Notebook Only there: Deleted/-/None"], await ChangesAsync());
        Assert.Contains((await GetAsync(Items)).GetProperty("value").EnumerateArray(), item => item.GetProperty("logicalId").GetString() == LogicalA);

        // From here on, it only reports what is left to do.
        Assert.Equal("CommitToGit", (await InitializeAsync("PreferRemote")).GetProperty("requiredAction").GetString());
        await CommitAsync(("Same.Notebook/notebook-content.py", "2"));
        var action = await InitializeAsync();
        Assert.Equal("UpdateFromGit", action.GetProperty("requiredAction").GetString());
        Assert.NotEqual(action.GetProperty("remoteCommitHash").GetString(), action.GetProperty("workspaceHead").GetString());
    }

    [Fact]
    public async Task Namesakes_with_other_logical_ids_are_refused()
    {
        await StartAsync();
        await NotebookAsync("N", "1", LogicalA);
        await CommitAsync(Notebook("N.Notebook", "n", LogicalB, "1"));
        await AssertErrorAsync(HttpStatusCode.BadRequest, "ConflictingLogicalIds", "POST", $"{Git}/initializeConnection",
            """{"initializationStrategy":"PreferRemote"}""");
    }

    [Fact]
    public async Task Status_shows_the_changes_of_both_sides()
    {
        var (a, b) = await SyncedAsync();
        var head = (await GetAsync($"{Git}/status")).GetProperty("workspaceHead").GetString();
        Assert.Empty(await ChangesAsync());

        // Neither other files nor the name of a directory are changes of an item.
        await CommitAsync(("README.md", "x"), ("Folder/empty.txt", "x"));
        Assert.Empty(await ChangesAsync());
        var status = await GetAsync($"{Git}/status");
        Assert.Equal(head, status.GetProperty("workspaceHead").GetString());
        Assert.NotEqual(head, status.GetProperty("remoteCommitHash").GetString());

        await WriteAsync(a, "here");
        Assert.Equal(["Notebook A: Modified/-/None"], await ChangesAsync());
        await CommitAsync(("A.Notebook/notebook-content.py", "there"), ("A.Notebook/more.txt", "x"));
        Assert.Equal(["Notebook A: Modified/Modified/Conflict"], await ChangesAsync());
        var files = (await GetAsync($"{Git}/status?includeFilesDetails=true")).GetProperty("changes")[0].GetProperty("fileChanges");
        Assert.Equal(
            ["more.txt: -/Added/None", "notebook-content.py: Modified/Modified/Conflict"],
            files.EnumerateArray().Select(file => $"{file.GetProperty("path").GetString()}: {Sides(file)}"));
        await SendAsync(HttpStatusCode.OK, "POST", Commits, Files("""{"path":"A.Notebook/more.txt","deleted":true}"""));
        await WriteAsync(a, "there");
        Assert.Equal(["Notebook A: Modified/Modified/SameChanges"], await ChangesAsync());

        await SendAsync(HttpStatusCode.OK, "DELETE", $"{Items}/{b}");
        Assert.Contains("Notebook B: Deleted/-/None", await ChangesAsync());
        await CommitAsync(("B.Notebook/notebook-content.py", "2"));
        Assert.Contains("Notebook B: Deleted/Modified/Conflict", await ChangesAsync());
        await SendAsync(HttpStatusCode.OK, "POST", Commits, Files("""{"path":"B.Notebook","deleted":true}"""));
        Assert.Contains("Notebook B: Deleted/Deleted/SameChanges", await ChangesAsync());

        // New on both sides under the same name.
        await NotebookAsync("C", "1");
        await CommitAsync(Notebook("C.Notebook", "C", "c0000000-0000-4000-8000-00000000000c", "2"));
        Assert.Contains("Notebook C: Added/Added/Conflict", await ChangesAsync());
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidParameter", "GET", $"{Git}/status?includeFilesDetails=x");
    }

    [Fact]
    public async Task Moving_and_renaming_are_changes()
    {
        var (a, b) = await SyncedAsync();
        var folder = await CreateAsync($"/v1/workspaces/{_workspace}/folders", """{"displayName":"Sales"}""");
        Assert.Empty(await ChangesAsync());
        await SendAsync(HttpStatusCode.OK, "POST", $"{Items}/{a}/move", $$"""{"targetFolderId":"{{folder}}"}""");
        await SendAsync(HttpStatusCode.OK, "PATCH", $"{Items}/{b}", """{"displayName":"B2"}""");
        Assert.Equal(["Notebook A: Modified/-/None", "Notebook B2: Modified/-/None"], await ChangesAsync());

        // A directory with another name is still the same item, but one in another folder has moved.
        await SendAsync(HttpStatusCode.OK, "POST", $"{Items}/{a}/move");
        await SendAsync(HttpStatusCode.OK, "PATCH", $"{Items}/{b}", """{"displayName":"B"}""");
        await SendAsync(HttpStatusCode.OK, "POST", Commits, Files("""{"path":"A.Notebook","deleted":true}"""));
        await CommitAsync(Notebook("Other.Notebook", "A", LogicalA, "1"));
        Assert.Empty(await ChangesAsync());
        await SendAsync(HttpStatusCode.OK, "POST", Commits, Files("""{"path":"Other.Notebook","deleted":true}"""));
        await CommitAsync(Notebook("Sales/A.Notebook", "A", LogicalA, "1"));
        Assert.Equal(["Notebook A: -/Modified/None"], await ChangesAsync());
    }

    [Fact]
    public async Task Reports_refer_to_the_model_by_its_path()
    {
        await StartAsync();
        var folder = await CreateAsync($"/v1/workspaces/{_workspace}/folders", """{"displayName":"Reports"}""");
        var model = await CreateAsync(Items, Payloads.Create("SemanticModel", "Sales: all.", Payloads.Definition(null, Payloads.Parts("SemanticModel"))));
        var body = JsonNode.Parse(Payloads.Create("Report", "R", Payloads.Definition(null, Payloads.Parts("Report", model))))!;
        body["folderId"] = folder;
        await CreateAsync(Items, body.ToJsonString());
        const string Path = "../../Sales&#58; all&#46;.SemanticModel";
        await CommitAsync(
            ("Sales&#58; all&#46;.SemanticModel/.platform", Payloads.Platform("SemanticModel", "Sales: all.", null, LogicalA)),
            ("Sales&#58; all&#46;.SemanticModel/definition.pbism", "{}"),
            ("Sales&#58; all&#46;.SemanticModel/definition/model.tmdl", "model Model"),
            ("Reports/R.Report/.platform", Payloads.Platform("Report", "R", null, LogicalB)),
            ("Reports/R.Report/definition.pbir", $$$"""{ "version": "4.0", "datasetReference": { "byPath": { "path": "{{{Path}}}" } } }"""),
            ("Reports/R.Report/definition/report.json", "{\r\n}"));

        // The layout of JSON makes no difference.
        Assert.Equal("None", (await InitializeAsync("PreferRemote")).GetProperty("requiredAction").GetString());
        Assert.Empty(await ChangesAsync());
    }

    [Fact]
    public async Task A_lakehouse_is_one_item()
    {
        await StartAsync();
        await CreateAsync(Items, """{"displayName":"L","type":"Lakehouse"}""");
        await InitializeAsync();
        Assert.Equal(["Lakehouse L: Added/-/None"], await ChangesAsync());
    }

    [Fact]
    public async Task Unknown_items_are_ignored_and_known_limits_are_reported()
    {
        await StartAsync();
        await CommitAsync(
            ("X.Future/.platform", Payloads.Platform("Future", "X", null, LogicalA)),
            ("D.Dashboard/.platform", Payloads.Platform("Dashboard", "D", null, LogicalA)));
        Assert.Equal("None", (await InitializeAsync()).GetProperty("requiredAction").GetString());
        Assert.Empty(await ChangesAsync());

        await CommitAsync(("W.Warehouse/.platform", Payloads.Platform("Warehouse", "W", null, LogicalA)));
        await AssertErrorAsync(HttpStatusCode.NotImplemented, "TextileNotEmulated", "GET", $"{Git}/status");
        await SendAsync(HttpStatusCode.OK, "POST", Commits, Files("""{"path":"W.Warehouse","deleted":true}"""));
        await CommitAsync(("Old.Report/item.metadata.json", "{}"));
        await AssertErrorAsync(HttpStatusCode.NotImplemented, "TextileNotEmulated", "GET", $"{Git}/status");
    }

    [Theory]
    [InlineData("N.Notebook/.platform", "{")]
    [InlineData("N.Notebook/.platform", "{}")]
    [InlineData("N.Notebook/.platform", """{"metadata":{"type":"Notebook","displayName":"N"}}""")]
    [InlineData("N.Notebook/.platform", $$$"""{"metadata":{"type":"Notebook","displayName":"N"},"config":{"logicalId":"{{{LogicalA}}}"}}""")]
    [InlineData(".platform", "{}")]
    public async Task Broken_repositories_are_reported(string path, string content)
    {
        await StartAsync();
        await InitializeAsync();
        await CommitAsync([.. Notebook("First.Notebook", "First", LogicalA, "1"), (path, content)]);
        await AssertErrorAsync(HttpStatusCode.BadRequest, "CorruptedPayload", "GET", $"{Git}/status");
    }

    private static string Sides(JsonElement change)
    {
        string Side(string name) => change.TryGetProperty(name, out var value) ? value.GetString()! : "-";
        return $"{Side("workspaceChange")}/{Side("remoteChange")}/{change.GetProperty("conflictType").GetString()}";
    }

    private static string Details() => $$$"""{"gitProviderDetails":{{{{Repository}}}}}""";

    private static string Connection(string directory = "") =>
        $$$"""{"gitProviderDetails":{{{{Repository}}},"directoryName":"{{{directory}}}"}}""";

    private static string Files(string files) => $$$"""{"gitProviderDetails":{{{{Repository}}}},"message":"m","files":[{{{files}}}]}""";

    private static (string, string)[] Notebook(string directory, string name, string logicalId, string source) =>
        [($"{directory}/.platform", Payloads.Platform("Notebook", name, null, logicalId)), ($"{directory}/notebook-content.py", source)];

    private async Task StartAsync(bool connect = true)
    {
        _workspace = await CreateAsync("/v1/workspaces", $$"""{"displayName":"Dev","capacityId":"{{Capacity}}"}""");
        await SendAsync(HttpStatusCode.OK, "POST", Branches, Details());
        if (connect)
        {
            await ConnectAsync("");
        }
    }

    /// <summary>Two notebooks that are the same on both sides.</summary>
    private async Task<(string A, string B)> SyncedAsync()
    {
        await StartAsync();
        var a = await NotebookAsync("A", "1");
        var b = await NotebookAsync("B", "1");
        await CommitAsync([.. Notebook("A.Notebook", "A", LogicalA, "1"), .. Notebook("B.Notebook", "B", LogicalB, "1")]);
        Assert.Equal("None", (await InitializeAsync("PreferWorkspace")).GetProperty("requiredAction").GetString());
        return (a, b);
    }

    private Task ConnectAsync(string directory) => SendAsync(HttpStatusCode.OK, "POST", $"{Git}/connect", Connection(directory));

    private Task<JsonElement> InitializeAsync(string? strategy = null) => SendAsync(
        HttpStatusCode.OK, "POST", $"{Git}/initializeConnection", strategy is null ? null : $$"""{"initializationStrategy":"{{strategy}}"}""");

    private Task<string> NotebookAsync(string name, string source, string? logicalId = null) => CreateAsync(Items, Payloads.Create(
        "Notebook", name, Payloads.Definition(null, ("notebook-content.py", source), (".platform", Payloads.Platform("Notebook", name, null, logicalId)))));

    private Task WriteAsync(string notebook, string source) => SendAsync(
        HttpStatusCode.OK, "POST", $"{Items}/{notebook}/updateDefinition", Payloads.Update(Payloads.Definition(null, ("notebook-content.py", source))));

    private async Task<string> CommitAsync(params (string Path, string Content)[] files) => (await SendAsync(HttpStatusCode.OK, "POST", Commits, Files(
        string.Join(',', files.Select(file => new JsonObject { ["path"] = file.Path, ["content"] = file.Content }.ToJsonString())))))
        .GetProperty("id").GetString()!;

    private async Task<string[]> ChangesAsync() =>
    [
        .. (await GetAsync($"{Git}/status")).GetProperty("changes").EnumerateArray().Select(change =>
        {
            var item = change.GetProperty("itemMetadata");
            return $"{item.GetProperty("itemType").GetString()} {item.GetProperty("displayName").GetString()}: {Sides(change)}";
        }).Order(StringComparer.Ordinal),
    ];
}

public sealed class GitOperationTests : ApiTestBase
{
    private const string Details = """
        {"gitProviderDetails":{"gitProviderType":"GitHub","ownerName":"O","repositoryName":"R","branchName":"main","directoryName":""},
         "myGitCredentials":{"source":"ConfiguredConnection","connectionId":"a0000000-0000-4000-8000-00000000000a"}}
        """;

    [Fact]
    public async Task Initializing_and_status_are_long_running_operations()
    {
        var workspace = await CreateAsync("/v1/workspaces", """{"displayName":"Dev","capacityId":"c0000000-0000-4000-8000-000000000001"}""");
        var git = $"/v1/workspaces/{workspace}/git";
        await CreateAsync($"/v1/workspaces/{workspace}/items", """{"displayName":"N","type":"Notebook"}""");
        await SendAsync(HttpStatusCode.OK, "POST", "/_textile/git/branches",
            """{"gitProviderDetails":{"gitProviderType":"GitHub","ownerName":"O","repositoryName":"R","branchName":"main"}}""");
        await SendAsync(HttpStatusCode.OK, "POST", $"{git}/connect", Details);

        await SendAsync(HttpStatusCode.OK, "POST", "/_textile/faults", """{"path":"/v1/**/git/initializeConnection","outcome":"Failed"}""");
        Assert.Equal("Failed", (await GetAsync(await StartAsync("POST", $"{git}/initializeConnection"))).GetProperty("status").GetString());
        Assert.Equal("Connected", (await GetAsync($"{git}/connection")).GetProperty("gitConnectionState").GetString());

        var operation = await StartAsync("POST", $"{git}/initializeConnection");
        Assert.Equal("Succeeded", (await GetAsync(operation)).GetProperty("status").GetString());
        Assert.Equal("CommitToGit", (await GetAsync($"{operation}/result")).GetProperty("requiredAction").GetString());

        var status = await GetAsync($"{await StartAsync("GET", $"{git}/status?includeFilesDetails=true")}/result");
        Assert.Equal(2, status.GetProperty("changes")[0].GetProperty("fileChanges").GetArrayLength());
    }

    private async Task<string> StartAsync(string method, string path)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        using var response = await Client.SendAsync(request, Cancellation);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return response.Headers.Location!.AbsolutePath;
    }
}
