using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Textile.Core;
using Xunit;

namespace Textile.Tests;

/// <summary>A pipeline with three stages: Dev, Test and Prod.</summary>
public sealed class DeploymentPipelineTests : GitTestBase
{
    private const string Pipelines = "/v1/deploymentPipelines";
    private const string Missing = "f0000000-0000-4000-8000-00000000000f";
    private const string Principal = "a0000000-0000-4000-8000-0000000000aa";
    private string _pipeline = "";
    private string[] _stages = [];

    [Fact]
    public async Task Pipelines_and_stages_can_be_managed()
    {
        await StartPipelineAsync();
        var created = await GetAsync(_pipeline);
        Assert.Equal(["Dev", "Test", "Prod"], created.GetProperty("stages").EnumerateArray().Select(stage => stage.GetProperty("displayName").GetString()!));
        Assert.Equal([0, 1, 2], created.GetProperty("stages").EnumerateArray().Select(stage => stage.GetProperty("order").GetInt32()));
        Assert.Equal([false, false, true], created.GetProperty("stages").EnumerateArray().Select(stage => stage.GetProperty("isPublic").GetBoolean()));
        Assert.Equal(["P"], Names(await GetAsync(Pipelines)));
        Assert.Equal(["Dev", "Test", "Prod"], Names(await GetAsync($"{_pipeline}/stages")));

        var renamed = await SendAsync(HttpStatusCode.OK, "PATCH", _pipeline, """{"displayName":"Q"}""");
        Assert.Equal("Q", renamed.GetProperty("displayName").GetString());
        Assert.Equal("About", renamed.GetProperty("description").GetString());
        var stage = await SendAsync(HttpStatusCode.OK, "PATCH", Stage(0), """{"displayName":"First","isPublic":true}""");
        Assert.Equal(stage.GetRawText(), (await GetAsync(Stage(0))).GetRawText());
        Assert.True(stage.GetProperty("isPublic").GetBoolean());

        await SendAsync(HttpStatusCode.OK, "DELETE", _pipeline);
        await AssertErrorAsync(HttpStatusCode.NotFound, "DeploymentPipelineNotFound", "GET", _pipeline);
        await AssertErrorAsync(HttpStatusCode.NotFound, "DeploymentPipelineNotFound", "GET", $"{_pipeline}/stages");
    }

    [Theory]
    [InlineData("""{"stages":[{"displayName":"A"},{"displayName":"B"}]}""")]
    [InlineData("""{"displayName":"P"}""")]
    [InlineData("""{"displayName":"P","stages":[{"displayName":"A"}]}""")]
    [InlineData("""{"displayName":"P","stages":[{"displayName":"A"},{}]}""")]
    [InlineData("""{"displayName":"P","stages":[{"displayName":"A"},null]}""")]
    public async Task Invalid_pipelines_are_refused(string body)
    {
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidRequest", "POST", Pipelines, body);
        Assert.Empty(Names(await GetAsync(Pipelines)));
    }

    [Fact]
    public async Task Pipelines_have_admins()
    {
        await StartPipelineAsync();
        var roles = $"{_pipeline}/roleAssignments";
        var me = (await GetAsync(roles)).GetProperty("value")[0].GetProperty("id").GetString();
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidRequest", "DELETE", $"{roles}/{me}");
        var body = $$$"""{"principal":{"id":"{{{Principal}}}","type":"Group"},"role":"Admin"}""";
        Assert.Equal("Admin", (await SendAsync(HttpStatusCode.OK, "POST", roles, body)).GetProperty("role").GetString());
        await AssertErrorAsync(HttpStatusCode.Conflict, "PrincipalAlreadyHasRole", "POST", roles, body);
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidRequest", "POST", roles, body.Replace("Admin", "Viewer", StringComparison.Ordinal));
        await AssertErrorAsync(HttpStatusCode.NotFound, "RoleAssignmentNotFound", "DELETE", $"{roles}/{Missing}");
        await SendAsync(HttpStatusCode.OK, "DELETE", $"{roles}/{me}");
        Assert.Equal("Group", Assert.Single((await GetAsync(roles)).GetProperty("value").EnumerateArray()).GetProperty("principal").GetProperty("type").GetString());
    }

    [Fact]
    public async Task Workspaces_can_be_assigned_once()
    {
        await StartPipelineAsync();
        await AssignAsync(0, Workspace);
        Assert.Equal("Dev", (await GetAsync(Stage(0))).GetProperty("workspaceName").GetString());
        var other = await AddWorkspaceAsync("Other");
        await AssertErrorAsync(HttpStatusCode.BadRequest, "StageAlreadyAssigned", "POST", $"{Stage(0)}/assignWorkspace", AssignBody(other));
        await AssertErrorAsync(HttpStatusCode.BadRequest, "WorkspaceAlreadyAssigned", "POST", $"{Stage(1)}/assignWorkspace", AssignBody(Workspace));
        await AssertErrorAsync(HttpStatusCode.NotFound, "WorkspaceNotFound", "POST", $"{Stage(1)}/assignWorkspace", AssignBody(Missing));
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidRequest", "POST", $"{Stage(1)}/assignWorkspace", "{}");
        await AssertErrorAsync(
            HttpStatusCode.BadRequest, "WorkspaceHasNoCapacityAssigned", "POST", $"{Stage(1)}/assignWorkspace", AssignBody(await CreateWorkspaceAsync("Free")));
        await AssertErrorAsync(HttpStatusCode.BadRequest, "WorkspaceNotAssigned", "GET", $"{Stage(1)}/items");
        await AssertErrorAsync(HttpStatusCode.BadRequest, "WorkspaceNotAssigned", "POST", $"{Stage(1)}/unassignWorkspace");
        await AssertErrorAsync(HttpStatusCode.NotFound, "DeploymentPipelineStageNotFound", "GET", $"{_pipeline}/stages/{Missing}");

        await AssertErrorAsync(HttpStatusCode.BadRequest, "WorkspaceAssignedToDeploymentPipeline", "DELETE", $"/v1/workspaces/{Workspace}");
        await SendAsync(HttpStatusCode.BadRequest, "DELETE", $"/v1.0/myorg/groups/{Workspace}");
        await SendAsync(HttpStatusCode.OK, "POST", $"{Stage(0)}/unassignWorkspace");
        await SendAsync(HttpStatusCode.OK, "DELETE", $"/v1/workspaces/{Workspace}");
        await AssignAsync(0, other);
        await SendAsync(HttpStatusCode.OK, "DELETE", _pipeline);
        await SendAsync(HttpStatusCode.OK, "DELETE", $"/v1/workspaces/{other}");
    }

    [Fact]
    public async Task Everything_can_be_deployed_through_all_stages()
    {
        // From Git, as the first stage usually is.
        await StartAsync();
        await CommitAsync([
            .. Notebook("Jobs/Load.Notebook", "Load", LogicalA, "1"),
            ("Sales.SemanticModel/.platform", Payloads.Platform("SemanticModel", "Sales", null, LogicalB)),
            ("Sales.SemanticModel/definition.pbism", "{}"),
            ("Sales.SemanticModel/definition/model.tmdl", "model Model"),
            ("R.Report/.platform", Payloads.Platform("Report", "R", "Shown daily", "c0000000-0000-4000-8000-00000000000c")),
            ("R.Report/definition.pbir", """{"version":"4.0","datasetReference":{"byPath":{"path":"../Sales.SemanticModel"}}}"""),
            ("R.Report/definition/report.json", "{}"),
        ]);
        await InitializeAsync();
        await UpdateAsync();
        await CreateAsync(Items, """{"displayName":"L","type":"Lakehouse"}""");
        foreach (var type in new[] { "DataPipeline", "Dataflow", "Environment", "OrgApp", "UserDataFunction", "VariableLibrary" })
        {
            await CreateAsync(Items, $$"""{"displayName":"{{type}}","type":"{{type}}"}""");
        }

        await StartPipelineAsync(workspace: false);
        await AssignAsync(0, Workspace);
        var first = await DeployAsync(0, 1, "\"createdWorkspaceDetails\":{\"name\":\"Test\"},\"note\":\"Go\"");
        Assert.Equal("Succeeded", first.GetProperty("status").GetString());
        Assert.Equal("Go", first.GetProperty("note").GetProperty("content").GetString());
        Assert.Equal((10, 0, 0), Differences(first));
        Assert.Equal(["DatasetDeployment", "ReportDeployment"], Steps(first).TakeLast(2).Select(step => step.GetProperty("description").GetString()));
        await DeployAsync(1, 2, "\"createdWorkspaceDetails\":{\"name\":\"Prod\"}");

        // A change in the repository reaches the last stage.
        await CommitAsync(("Jobs/Load.Notebook/notebook-content.py", "2"));
        await UpdateAsync(""" "options":{"allowOverrideItems":true} """);
        Assert.Equal((0, 1, 9), Differences(await DeployAsync(0, 1)));
        var last = await DeployAsync(1, 2);
        Assert.Equal((0, 1, 9), Differences(last));
        var step = Assert.Single(Steps(last), step => step.GetProperty("preDeploymentDiffState").GetString() == "Different").GetProperty("sourceAndTarget");
        Assert.Equal("Load", step.GetProperty("targetItemDisplayName").GetString());

        var source = await DefinitionsAsync();
        var folder = await FolderOfAsync("Load");
        Workspace = await WorkspaceOfAsync(2);
        var target = await DefinitionsAsync();
        Assert.Equal(source.Keys, target.Keys);
        Assert.All(source, item => Assert.NotEqual(item.Value.Id, target[item.Key].Id));
        Assert.All(source.Where(item => item.Key != "Report R"), item => Assert.Equal(WithoutPlatform(item.Value.Parts), WithoutPlatform(target[item.Key].Parts)));
        Assert.Contains(target["SemanticModel Sales"].Id, target["Report R"].Parts["definition.pbir"], StringComparison.Ordinal);
        Assert.Contains("Shown daily", target["Report R"].Parts[".platform"], StringComparison.Ordinal);
        Assert.Equal("Jobs", folder);
        Assert.Equal("Jobs", await FolderOfAsync("Load"));
        Assert.Equal("Prod", (await GetAsync(Stage(2))).GetProperty("workspaceName").GetString());
        Assert.Equal(target["SemanticModel Sales"].Id, (await GetAsync($"/v1.0/myorg/groups/{Workspace}/reports")).GetProperty("value")[0].GetProperty("datasetId").GetString());

        var history = (await GetAsync($"{_pipeline}/operations")).GetProperty("value").EnumerateArray().ToList();
        Assert.Equal(4, history.Count);
        Assert.False(history[0].TryGetProperty("executionPlan", out _));
        Assert.Equal(first.GetRawText(), (await GetAsync($"{_pipeline}/operations/{first.GetProperty("id").GetString()}")).GetRawText());
    }

    [Fact]
    public async Task Selected_items_can_be_deployed()
    {
        await StartPipelineAsync();
        var a = await NotebookAsync("A", "1");
        await NotebookAsync("B", "1");
        await AssignAsync(0, Workspace);
        var test = await AddWorkspaceAsync("Test");
        await AssignAsync(1, test);
        await DeployAsync(0, 1, Selected((a, "Notebook"), (a, "Notebook")));
        var copy = Assert.Single((await GetAsync($"{Stage(1)}/items")).GetProperty("value").EnumerateArray());
        Assert.Equal("A", copy.GetProperty("itemDisplayName").GetString());
        Assert.Equal(a, copy.GetProperty("sourceItemId").GetString());
        Assert.True(copy.TryGetProperty("lastDeploymentTime", out _));
        var source = (await GetAsync($"{Stage(0)}/items")).GetProperty("value").EnumerateArray().ToList();
        Assert.Equal(copy.GetProperty("itemId").GetString(), source[0].GetProperty("targetItemId").GetString());
        Assert.False(source[1].TryGetProperty("targetItemId", out _));

        await AssertDeployFailsAsync(HttpStatusCode.NotFound, "ItemNotFound", 0, 1, Selected((Missing, "Notebook")));
        await AssertDeployFailsAsync(HttpStatusCode.NotFound, "ItemNotFound", 0, 1, Selected((a, "Report")));
        await AssertDeployFailsAsync(HttpStatusCode.BadRequest, "InvalidRequest", 0, 1, "\"items\":[{}]");
    }

    [Fact]
    public async Task Paired_items_follow_names_folders_and_descriptions()
    {
        await StartPipelineAsync();
        var a = await NotebookAsync("A", "1");
        var b = await NotebookAsync("B", "2");
        await AssignAsync(0, Workspace);
        await DeployAsync(0, 1, "\"createdWorkspaceDetails\":{\"name\":\"Test\"}");
        var test = await WorkspaceOfAsync(1);
        var before = await IdsAsync(test);
        await SendAsync(HttpStatusCode.OK, "PATCH", $"{Items}/{a}", """{"displayName":"C"}""");
        await SendAsync(HttpStatusCode.OK, "PATCH", $"{Items}/{b}", """{"displayName":"A","description":"Second"}""");
        await SendAsync(HttpStatusCode.OK, "PATCH", $"{Items}/{a}", """{"displayName":"B"}""");
        var folder = await CreateAsync($"/v1/workspaces/{Workspace}/folders", """{"displayName":"Old"}""");
        await SendAsync(HttpStatusCode.OK, "POST", $"{Items}/{b}/move", $$"""{"targetFolderId":"{{folder}}"}""");
        Assert.Equal((0, 2, 0), Differences(await DeployAsync(0, 1)));
        var after = await IdsAsync(test);
        Assert.Equal((before["A"], before["B"]), (after["B"], after["A"]));
        Assert.Equal("Second", (await GetAsync($"/v1/workspaces/{test}/items/{after["A"]}")).GetProperty("description").GetString());
        Workspace = test;
        Assert.Equal("Old", await FolderOfAsync("A"));
        Assert.Equal((0, 0, 2), Differences(await DeployAsync(0, 1)));

        // Without its counterpart, an item is new again.
        await SendAsync(HttpStatusCode.OK, "DELETE", $"{Items}/{after["A"]}");
        Assert.Equal((1, 0, 1), Differences(await DeployAsync(0, 1)));
    }

    [Fact]
    public async Task Assigning_a_workspace_pairs_items_of_the_same_name()
    {
        await StartPipelineAsync();
        await NotebookAsync("A", "1");
        await AssignAsync(0, Workspace);
        var dev = Workspace;
        Workspace = await AddWorkspaceAsync("Test");
        var a = await NotebookAsync("a", "2");
        await AssignAsync(1, Workspace);
        Assert.Equal((0, 1, 0), Differences(await DeployAsync(0, 1)));
        Assert.Equal(a, (await IdsAsync(Workspace))["A"]);

        // Items added later are not paired, and their names are taken.
        await NotebookAsync("B", "1");
        Workspace = dev;
        await NotebookAsync("B", "1");
        await AssertDeployFailsAsync(HttpStatusCode.Conflict, "ItemDisplayNameAlreadyInUse", 0, 1);
        await SendAsync(HttpStatusCode.OK, "POST", $"{Stage(0)}/unassignWorkspace");
        await AssignAsync(0, dev);
        Assert.Equal((0, 0, 2), Differences(await DeployAsync(0, 1)));
    }

    [Fact]
    public async Task Reports_need_their_model_in_the_target_stage()
    {
        await StartPipelineAsync();
        var model = await CreateAsync(Items, Payloads.Create("SemanticModel", "M", Payloads.Definition(null, Payloads.Parts("SemanticModel"))));
        var report = await CreateAsync(Items, Payloads.Create("Report", "R", Payloads.Definition(null, Payloads.Parts("Report", model))));
        await AssignAsync(0, Workspace);
        await AssignAsync(1, await AddWorkspaceAsync("Test"));
        await AssertDeployFailsAsync(HttpStatusCode.BadRequest, "MissingDependency", 0, 1, Selected((report, "Report")));
        Assert.Empty((await GetAsync($"{Stage(1)}/items")).GetProperty("value").EnumerateArray());
        await DeployAsync(0, 1, Selected((model, "SemanticModel")));
        await DeployAsync(0, 1, Selected((report, "Report")));
        var ids = await IdsAsync(await WorkspaceOfAsync(1));
        Assert.Equal(ids["M"], await ModelOfAsync(1));
        Assert.Equal((0, 0, 2), Differences(await DeployAsync(0, 1)));
    }

    [Theory]
    [InlineData(3, 0, true)]
    [InlineData(3, 1, false)]
    [InlineData(2, 0, false)]
    public async Task Reports_can_use_a_model_of_another_pipeline(int stageCount, int modelStage, bool follows)
    {
        // A pipeline of its own for the model.
        await StartPipelineAsync(stageCount: stageCount);
        var model = await CreateAsync(Items, Payloads.Create("SemanticModel", "M", Payloads.Definition(null, Payloads.Parts("SemanticModel"))));
        await AssignAsync(modelStage, Workspace);
        var (models, modelStages) = (_pipeline, _stages);

        await StartPipelineAsync(workspace: false);
        Workspace = await AddWorkspaceAsync("Reports");
        await CreateAsync(Items, Payloads.Create("Report", "R", Payloads.Definition(null, Payloads.Parts("Report", model))));
        await AssignAsync(0, Workspace);
        const string Target = "\"createdWorkspaceDetails\":{\"name\":\"Reports test\"}";
        if (!follows)
        {
            await DeployAsync(0, 1, Target);
            Assert.Equal(model, await ModelOfAsync(1));
            return;
        }

        await AssertDeployFailsAsync(HttpStatusCode.BadRequest, "MissingDependency", 0, 1, Target);
        var (reports, reportStages) = (_pipeline, _stages);
        (_pipeline, _stages) = (models, modelStages);
        await DeployAsync(0, 1, "\"createdWorkspaceDetails\":{\"name\":\"Models test\"}");
        var copy = (await IdsAsync(await WorkspaceOfAsync(1)))["M"];
        (_pipeline, _stages) = (reports, reportStages);
        await DeployAsync(0, 1, Target);
        Assert.Equal(copy, await ModelOfAsync(1));
    }

    [Fact]
    public async Task Members_of_model_roles_stay_in_their_stage()
    {
        await StartPipelineAsync();
        const string Role = "role Readers\n\tmodelPermission: read\n\n\tmember 'ann@example.com'\n";
        var model = await CreateAsync(Items, Payloads.Create("SemanticModel", "M", Payloads.Definition(
            null, [.. Payloads.Parts("SemanticModel"), ("definition/roles/Readers.tmdl", Role)])));
        await AssignAsync(0, Workspace);
        await DeployAsync(0, 1, "\"createdWorkspaceDetails\":{\"name\":\"Test\"}");
        var store = Services.GetRequiredService<Store>();
        var copy = (await IdsAsync(await WorkspaceOfAsync(1)))["M"];
        Assert.Single(store.ListRoleMembers(model));
        Assert.Equal("Readers", Assert.Single(store.ListRoles(copy)).Name);
        Assert.Empty(store.ListRoleMembers(copy));
    }

    [Fact]
    public async Task Previous_stages_only_receive_everything_while_empty()
    {
        await StartPipelineAsync();
        var a = await NotebookAsync("A", "1");
        await AssignAsync(1, Workspace);
        await AssertDeployFailsAsync(HttpStatusCode.BadRequest, "InvalidRequest", 1, 0, $"{Selected((a, "Notebook"))},\"createdWorkspaceDetails\":{{\"name\":\"First\"}}");
        await DeployAsync(1, 0, "\"createdWorkspaceDetails\":{\"name\":\"First\"}");
        var copy = Assert.Single((await GetAsync($"{Stage(0)}/items")).GetProperty("value").EnumerateArray());
        Assert.Equal(a, copy.GetProperty("targetItemId").GetString());
        await AssertDeployFailsAsync(HttpStatusCode.BadRequest, "InvalidRequest", 1, 0);
        Assert.Equal((0, 0, 1), Differences(await DeployAsync(0, 1)));
    }

    [Fact]
    public async Task A_new_workspace_between_two_stages_is_connected_to_both()
    {
        await StartPipelineAsync();
        await NotebookAsync("A", "1");
        await AssignAsync(0, Workspace);
        Workspace = await AddWorkspaceAsync("Prod");
        var last = await NotebookAsync("A", "0");
        await AssignAsync(2, Workspace);
        await DeployAsync(0, 1, "\"createdWorkspaceDetails\":{\"name\":\"Test\"}");
        await DeployAsync(1, 2);
        Assert.Equal(last, (await IdsAsync(Workspace))["A"]);
    }

    [Fact]
    public async Task Invalid_deployments_change_nothing()
    {
        await StartPipelineAsync();
        await AssertDeployFailsAsync(HttpStatusCode.BadRequest, "WorkspaceNotAssigned", 0, 1);
        await AssignAsync(0, Workspace);
        await AssertDeployFailsAsync(HttpStatusCode.BadRequest, "InvalidRequest", 0, 1, "\"createdWorkspaceDetails\":{\"name\":\"Test\"}");
        await NotebookAsync("A", "1");
        await AssertDeployFailsAsync(HttpStatusCode.BadRequest, "InvalidRequest", 0, 1);
        await AssertDeployFailsAsync(HttpStatusCode.BadRequest, "InvalidRequest", 0, 2, "\"createdWorkspaceDetails\":{\"name\":\"Test\"}");
        await AssertDeployFailsAsync(HttpStatusCode.BadRequest, "InvalidRequest", 0, 0);
        await AssertDeployFailsAsync(HttpStatusCode.Conflict, "WorkspaceNameAlreadyExists", 0, 1, "\"createdWorkspaceDetails\":{\"name\":\"Dev\"}");
        await AssertDeployFailsAsync(HttpStatusCode.NotFound, "CapacityNotFound", 0, 1, $"\"createdWorkspaceDetails\":{{\"name\":\"Test\",\"capacityId\":\"{Missing}\"}}");
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidRequest", "POST", $"{_pipeline}/deploy", "{}");
        await AssertErrorAsync(HttpStatusCode.NotFound, "DeploymentPipelineStageNotFound", "POST", $"{_pipeline}/deploy",
            $$"""{"sourceStageId":"{{_stages[0]}}","targetStageId":"{{Missing}}"}""");
        await AssertDeployFailsAsync(HttpStatusCode.NotImplemented, "TextileNotEmulated", 0, 1, "\"options\":{\"deploymentPlan\":{}}");
        await AssertDeployFailsAsync(HttpStatusCode.NotImplemented, "TextileNotEmulated", 0, 1, "\"options\":{\"itemOptionsBySourceItemId\":[]}");
        await AssertErrorAsync(HttpStatusCode.NotFound, "DeploymentPipelineOperationNotFound", "GET", $"{_pipeline}/operations/{Missing}");
        Assert.Empty((await GetAsync($"{_pipeline}/operations")).GetProperty("value").EnumerateArray());
        Assert.Equal(["Dev"], Names(await GetAsync("/v1/workspaces")));
    }

    [Fact]
    public async Task Other_regions_must_be_allowed()
    {
        await SendAsync(HttpStatusCode.OK, "POST", "/_textile/seed", $$"""
            {"capacities":[{"id":"{{Missing}}","displayName":"Far","region":"East US"}],
             "workspaces":[{"displayName":"Seeded","capacityId":"{{Capacity}}","items":[{"type":"Warehouse","displayName":"W"},{"type":"Datamart","displayName":"D"},{"type":"Notebook","displayName":"N"}]}]}
            """);
        await StartPipelineAsync();
        await NotebookAsync("A", "1");
        await AssignAsync(0, Workspace);
        var target = $"\"createdWorkspaceDetails\":{{\"name\":\"Test\",\"capacityId\":\"{Missing}\"}}";
        await AssertDeployFailsAsync(HttpStatusCode.BadRequest, "CrossRegionDeploymentNotAllowed", 0, 1, target);
        await DeployAsync(0, 1, target + ",\"options\":{\"allowCrossRegionDeployment\":true}");

        // Types that Fabric can deploy but textile cannot are listed, and never left out silently.
        await SendAsync(HttpStatusCode.OK, "POST", $"{Stage(0)}/unassignWorkspace");
        var seeded = (await GetAsync("/v1/workspaces")).GetProperty("value").EnumerateArray().First(entry => entry.GetProperty("displayName").GetString() == "Seeded");
        await AssignAsync(0, seeded.GetProperty("id").GetString()!);
        Assert.Equal(3, (await GetAsync($"{Stage(0)}/items")).GetProperty("value").GetArrayLength());
        await AssertDeployFailsAsync(HttpStatusCode.NotImplemented, "TextileNotEmulated", 0, 1, "\"options\":{\"allowCrossRegionDeployment\":true}");
    }

    private static (int New, int Different, int Same) Differences(JsonElement deployment)
    {
        var counts = deployment.GetProperty("preDeploymentDiffInformation");
        return (counts.GetProperty("newItemsCount").GetInt32(), counts.GetProperty("differentItemsCount").GetInt32(), counts.GetProperty("noDifferenceItemsCount").GetInt32());
    }

    private static IEnumerable<JsonElement> Steps(JsonElement deployment) => deployment.GetProperty("executionPlan").GetProperty("steps").EnumerateArray();

    private static IEnumerable<KeyValuePair<string, string>> WithoutPlatform(SortedDictionary<string, string> parts) => parts.Where(part => part.Key != ".platform");

    private static string AssignBody(string workspace) => $$"""{"workspaceId":"{{workspace}}"}""";

    private static string Selected(params (string Id, string Type)[] items) => "\"items\":" + new JsonArray(
        [.. items.Select(item => new JsonObject { ["sourceItemId"] = item.Id, ["itemType"] = item.Type })]).ToJsonString();

    private string Stage(int index) => $"{_pipeline}/stages/{_stages[index]}";

    private async Task StartPipelineAsync(bool workspace = true, int stageCount = 3)
    {
        if (workspace)
        {
            Workspace = await AddWorkspaceAsync("Dev");
        }

        var stages = string.Join(',', new[] { "Dev", "Test", "Prod" }.Take(stageCount).Select(
            name => $$"""{"displayName":"{{name}}","isPublic":{{(name == "Prod" ? "true" : "false")}}}"""));
        var created = await SendAsync(HttpStatusCode.Created, "POST", Pipelines, $$"""{"displayName":"P","description":"About","stages":[{{stages}}]}""");
        _pipeline = $"{Pipelines}/{created.GetProperty("id").GetString()}";
        _stages = [.. created.GetProperty("stages").EnumerateArray().Select(stage => stage.GetProperty("id").GetString()!)];
    }

    private Task<string> AddWorkspaceAsync(string name) => CreateAsync("/v1/workspaces", $$"""{"displayName":"{{name}}","capacityId":"{{Capacity}}"}""");

    private Task AssignAsync(int stage, string workspace) => SendAsync(HttpStatusCode.OK, "POST", $"{Stage(stage)}/assignWorkspace", AssignBody(workspace));

    private string DeployBody(int from, int to, string? more) =>
        $$"""{"sourceStageId":"{{_stages[from]}}","targetStageId":"{{_stages[to]}}"{{(more is null ? "" : $",{more}")}}}""";

    private Task<JsonElement> DeployAsync(int from, int to, string? more = null) =>
        SendAsync(HttpStatusCode.OK, "POST", $"{_pipeline}/deploy", DeployBody(from, to, more));

    private Task AssertDeployFailsAsync(HttpStatusCode status, string code, int from, int to, string? more = null) =>
        AssertErrorAsync(status, code, "POST", $"{_pipeline}/deploy", DeployBody(from, to, more));

    private async Task<string> WorkspaceOfAsync(int stage) => (await GetAsync(Stage(stage))).GetProperty("workspaceId").GetString()!;

    private async Task<Dictionary<string, string>> IdsAsync(string workspace) =>
        (await GetAsync($"/v1/workspaces/{workspace}/items")).GetProperty("value").EnumerateArray()
            .ToDictionary(item => item.GetProperty("displayName").GetString()!, item => item.GetProperty("id").GetString()!);

    private async Task<string?> ModelOfAsync(int stage) =>
        (await GetAsync($"/v1.0/myorg/groups/{await WorkspaceOfAsync(stage)}/reports")).GetProperty("value")[0].GetProperty("datasetId").GetString();

    private async Task<string?> FolderOfAsync(string item)
    {
        var folder = (await GetAsync(Items)).GetProperty("value").EnumerateArray()
            .First(entry => entry.GetProperty("displayName").GetString() == item).GetProperty("folderId").GetString();
        return (await GetAsync($"/v1/workspaces/{Workspace}/folders/{folder}")).GetProperty("displayName").GetString();
    }
}

/// <summary>Deployments as long-running operations.</summary>
public sealed class DeploymentOperationTests() : ApiTestBase(new TextileOptions { OperationDuration = TimeSpan.FromSeconds(30) })
{
    private const string Pipelines = "/v1/deploymentPipelines";

    [Fact]
    public async Task Deployments_run_as_operations()
    {
        var (pipeline, stage, body) = await StartAsync();
        using var response = await DeployAsync(pipeline, body);
        var deployment = $"{pipeline}/operations/{response.Headers.GetValues("deployment-id").Single()}";
        var running = await GetAsync(deployment);
        Assert.Equal("Running", running.GetProperty("status").GetString());
        Assert.False(running.TryGetProperty("executionEndTime", out _));
        await AssertErrorAsync(HttpStatusCode.Conflict, "DeploymentInProgress", "POST", $"{pipeline}/deploy", body);
        await AssertErrorAsync(HttpStatusCode.Conflict, "DeploymentInProgress", "DELETE", pipeline);
        await AssertErrorAsync(HttpStatusCode.Conflict, "DeploymentInProgress", "POST", $"{stage}/unassignWorkspace");

        await SendAsync(HttpStatusCode.OK, "POST", "/_textile/clock/advance", """{"seconds":31}""");
        var operation = response.Headers.Location!.PathAndQuery;
        Assert.Equal("Succeeded", (await GetAsync(operation)).GetProperty("status").GetString());
        Assert.Equal((await GetAsync(deployment)).GetRawText(), (await GetAsync($"{operation}/result")).GetRawText());
        await SendAsync(HttpStatusCode.OK, "DELETE", pipeline);
    }

    [Fact]
    public async Task A_failed_deployment_stays_in_the_history()
    {
        var (pipeline, _, body) = await StartAsync();
        await SendAsync(HttpStatusCode.OK, "POST", "/_textile/faults", """{"path":"/v1/**/deploy","outcome":"Failed","errorCode":"Oops","message":"No"}""");
        using var response = await DeployAsync(pipeline, body);
        await SendAsync(HttpStatusCode.OK, "POST", "/_textile/clock/advance", """{"seconds":31}""");
        var deployment = await GetAsync($"{pipeline}/operations/{response.Headers.GetValues("deployment-id").Single()}");
        Assert.Equal("Failed", deployment.GetProperty("status").GetString());
        var steps = deployment.GetProperty("executionPlan").GetProperty("steps");
        Assert.Equal(["Failed", "NotStarted"], steps.EnumerateArray().Select(step => step.GetProperty("status").GetString()));
        Assert.Equal("Oops", steps[0].GetProperty("error").GetProperty("errorCode").GetString());
        Assert.Equal(["Dev"], Names(await GetAsync("/v1/workspaces")));
        using var again = await DeployAsync(pipeline, body);
        Assert.Equal(["Dev", "Test"], Names(await GetAsync("/v1/workspaces")));
    }

    private async Task<(string Pipeline, string Stage, string Body)> StartAsync()
    {
        var workspace = await CreateAsync("/v1/workspaces", """{"displayName":"Dev","capacityId":"c0000000-0000-4000-8000-000000000001"}""");
        await CreateAsync($"/v1/workspaces/{workspace}/items", """{"displayName":"A","type":"Notebook"}""");
        await CreateAsync($"/v1/workspaces/{workspace}/items", """{"displayName":"B","type":"Notebook"}""");
        var created = await SendAsync(HttpStatusCode.Created, "POST", Pipelines, """{"displayName":"P","stages":[{"displayName":"Dev"},{"displayName":"Test"}]}""");
        var pipeline = $"{Pipelines}/{created.GetProperty("id").GetString()}";
        var stages = created.GetProperty("stages").EnumerateArray().Select(stage => stage.GetProperty("id").GetString()!).ToList();
        await SendAsync(HttpStatusCode.OK, "POST", $"{pipeline}/stages/{stages[0]}/assignWorkspace", $$"""{"workspaceId":"{{workspace}}"}""");
        return (pipeline, $"{pipeline}/stages/{stages[0]}",
            $$$"""{"sourceStageId":"{{{stages[0]}}}","targetStageId":"{{{stages[1]}}}","createdWorkspaceDetails":{"name":"Test"}}""");
    }

    private async Task<HttpResponseMessage> DeployAsync(string pipeline, string body)
    {
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        var response = await Client.PostAsync(new Uri($"{pipeline}/deploy", UriKind.Relative), content, Cancellation);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        return response;
    }
}
