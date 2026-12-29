using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Textile.Tests;

/// <summary>A workspace on a capacity, and a repository to connect it to.</summary>
public abstract class GitTestBase() : ApiTestBase(new TextileOptions { Synchronous = true })
{
    protected const string Capacity = "c0000000-0000-4000-8000-000000000001";
    protected const string Repository = """
        "gitProviderType":"AzureDevOps","organizationName":"Org","projectName":"Project","repositoryName":"Repo","branchName":"main"
        """;

    protected const string Query = "gitProviderType=AzureDevOps&organizationName=org&projectName=project&repositoryName=repo&branchName=main";
    protected const string Branches = "/_textile/git/branches";
    protected const string Commits = "/_textile/git/commits";
    protected const string LogicalA = "a0000000-0000-4000-8000-00000000000a";
    protected const string LogicalB = "b0000000-0000-4000-8000-00000000000b";
    protected string Workspace { get; set; } = "";

    protected string Git => $"/v1/workspaces/{Workspace}/git";

    protected string Items => $"/v1/workspaces/{Workspace}/items";

    protected static string Sides(JsonElement change)
    {
        string Side(string name) => change.TryGetProperty(name, out var value) ? value.GetString()! : "-";
        return $"{Side("workspaceChange")}/{Side("remoteChange")}/{change.GetProperty("conflictType").GetString()}";
    }

    protected static string Details() => $$$"""{"gitProviderDetails":{{{{Repository}}}}}""";

    protected static string Connection(string directory = "") =>
        $$$"""{"gitProviderDetails":{{{{Repository}}},"directoryName":"{{{directory}}}"}}""";

    protected static string Files(string files) => $$$"""{"gitProviderDetails":{{{{Repository}}}},"message":"m","files":[{{{files}}}]}""";

    protected static (string, string)[] Notebook(string directory, string name, string logicalId, string source) =>
        [($"{directory}/.platform", Payloads.Platform("Notebook", name, null, logicalId)), ($"{directory}/notebook-content.py", source)];

    protected async Task StartAsync(bool connect = true)
    {
        Workspace = await CreateAsync("/v1/workspaces", $$"""{"displayName":"Dev","capacityId":"{{Capacity}}"}""");
        await SendAsync(HttpStatusCode.OK, "POST", Branches, Details());
        if (connect)
        {
            await ConnectAsync("");
        }
    }

    /// <summary>Two notebooks that are the same on both sides.</summary>
    protected async Task<(string A, string B)> SyncedAsync()
    {
        await StartAsync();
        var a = await NotebookAsync("A", "1");
        var b = await NotebookAsync("B", "1");
        await CommitAsync([.. Notebook("A.Notebook", "A", LogicalA, "1"), .. Notebook("B.Notebook", "B", LogicalB, "1")]);
        Assert.Equal("None", (await InitializeAsync("PreferWorkspace")).GetProperty("requiredAction").GetString());
        return (a, b);
    }

    protected Task ConnectAsync(string directory) => SendAsync(HttpStatusCode.OK, "POST", $"{Git}/connect", Connection(directory));

    protected Task<JsonElement> InitializeAsync(string? strategy = null) => SendAsync(
        HttpStatusCode.OK, "POST", $"{Git}/initializeConnection", strategy is null ? null : $$"""{"initializationStrategy":"{{strategy}}"}""");

    protected Task<string> NotebookAsync(string name, string source, string? logicalId = null) => CreateAsync(Items, Payloads.Create(
        "Notebook", name, Payloads.Definition(null, ("notebook-content.py", source), (".platform", Payloads.Platform("Notebook", name, null, logicalId)))));

    protected Task WriteAsync(string notebook, string source) => SendAsync(
        HttpStatusCode.OK, "POST", $"{Items}/{notebook}/updateDefinition", Payloads.Update(Payloads.Definition(null, ("notebook-content.py", source))));

    protected async Task<string> CommitAsync(params (string Path, string Content)[] files) => (await SendAsync(HttpStatusCode.OK, "POST", Commits, Files(
        string.Join(',', files.Select(file => new JsonObject { ["path"] = file.Path, ["content"] = file.Content }.ToJsonString())))))
        .GetProperty("id").GetString()!;

    protected async Task<string[]> ChangesAsync() =>
    [
        .. (await GetAsync($"{Git}/status")).GetProperty("changes").EnumerateArray().Select(change =>
        {
            var item = change.GetProperty("itemMetadata");
            return $"{item.GetProperty("itemType").GetString()} {item.GetProperty("displayName").GetString()}: {Sides(change)}";
        }).Order(StringComparer.Ordinal),
    ];

    protected async Task CommitAllAsync(string? comment = null) =>
        await SendAsync(HttpStatusCode.OK, "POST", $"{Git}/commitToGit", new JsonObject
        {
            ["mode"] = "All",
            ["workspaceHead"] = (await GetAsync($"{Git}/status")).GetProperty("workspaceHead").GetString(),
            ["comment"] = comment,
        }.ToJsonString());

    protected async Task UpdateAsync(string? more = null) =>
        await SendAsync(HttpStatusCode.OK, "POST", $"{Git}/updateFromGit", await UpdateBodyAsync(more));

    protected async Task<string> UpdateBodyAsync(string? more)
    {
        var status = await GetAsync($"{Git}/status");
        return $$"""{"workspaceHead":{{status.GetProperty("workspaceHead").GetRawText()}},"remoteCommitHash":{{status.GetProperty("remoteCommitHash").GetRawText()}}{{(more is null ? "" : $",{more}")}}}""";
    }

    /// <summary>All items but SQL endpoints, with the text of their parts.</summary>
    protected async Task<SortedDictionary<string, (string Id, SortedDictionary<string, string> Parts)>> DefinitionsAsync()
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
