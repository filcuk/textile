using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Textile.Tests;

public sealed class PowerBiTests() : ApiTestBase(new TextileOptions
{
    JobDuration = TimeSpan.FromMinutes(10),
    OperationDuration = TimeSpan.FromMinutes(1),
    PageSize = 1,
    Synchronous = true,
})
{
    private const string Rdl = """<Report xmlns="http://schemas.microsoft.com/sqlserver/reporting/2016/01/reportdefinition" />""";
    private const string Capacity = "c0000000-0000-4000-8000-000000000001";

    [Fact]
    public async Task Group_shows_the_workspace_and_its_capacity()
    {
        var plain = await GetAsync(Group(await CreateWorkspaceAsync()));
        Assert.Equal("Dev", plain.GetProperty("name").GetString());
        Assert.False(plain.GetProperty("isOnDedicatedCapacity").GetBoolean());
        Assert.False(plain.TryGetProperty("defaultDatasetStorageFormat", out _));

        var premium = await GetAsync(Group(await CreateAsync(
            "/v1/workspaces", $$"""{"displayName":"P","capacityId":"{{Capacity}}"}""")));
        Assert.True(premium.GetProperty("isOnDedicatedCapacity").GetBoolean());
        Assert.Equal(Capacity, premium.GetProperty("capacityId").GetString());
        await FailAsync(HttpStatusCode.NotFound, "PowerBIEntityNotFound", "GET", Group(Guid.NewGuid().ToString()));
    }

    [Fact]
    public async Task Reports_deployed_through_fabric_are_listed_with_their_model()
    {
        var workspace = await CreateWorkspaceAsync();
        var model = await CreateItemAsync(workspace, "SemanticModel", "Model");
        var first = await CreateItemAsync(workspace, "Report", "One", model);
        await CreateItemAsync(workspace, "Report", "Two", model);
        await UploadAsync(workspace, "Three.rdl", Encoding.UTF8.GetBytes(Rdl), "Abort");

        var list = await GetAsync($"{Group(workspace)}/reports");
        Assert.EndsWith("$metadata#reports", list.GetProperty("@odata.context").GetString());
        var rows = list.GetProperty("value").EnumerateArray().ToArray();
        Assert.Equal(["One", "Two", "Three"], rows.Select(row => row.GetProperty("name").GetString()));
        Assert.Equal(model, rows[0].GetProperty("datasetId").GetString());
        Assert.Equal("PBIR", rows[0].GetProperty("format").GetString());
        Assert.Equal("PaginatedReport", rows[2].GetProperty("reportType").GetString());
        Assert.False(rows[2].TryGetProperty("datasetId", out _));

        await FailAsync(HttpStatusCode.NotImplemented, "TextileNotEmulated", "GET", $"{Group(workspace)}/reports/{first}/Export");
        await SendAsync(HttpStatusCode.OK, "DELETE", $"{Group(workspace)}/reports/{first}");
        await FailAsync(HttpStatusCode.NotFound, "PowerBIEntityNotFound", "GET", $"{Group(workspace)}/reports/{first}");
        await FailAsync(HttpStatusCode.NotFound, "PowerBIEntityNotFound", "GET", $"{Group(workspace)}/reports/{model}");

        await SendAsync(HttpStatusCode.OK, "DELETE", $"/v1/workspaces/{workspace}/items/{model}");
        Assert.Equal(["Three"], await ListAsync(workspace, "reports"));
    }

    [Fact]
    public async Task My_workspace_is_not_a_group()
    {
        var seed = await SendAsync(HttpStatusCode.OK, "POST", "/_textile/seed", """
            {"workspaces":[
              {"displayName":"My workspace","type":"Personal","items":[{"type":"Report","displayName":"Mine"}]},
              {"displayName":"Shared","items":[{"type":"Report","displayName":"Ours"}]}]}
            """);
        var group = Group(seed.GetProperty("workspaces")[0].GetProperty("id").GetString()!);
        var mine = seed.GetProperty("items")[0].GetProperty("id").GetString();
        var ours = seed.GetProperty("items")[1].GetProperty("id").GetString();

        await FailAsync(HttpStatusCode.Forbidden, "GroupNotAccessible", "GET", group);
        await FailAsync(HttpStatusCode.Forbidden, "GroupNotAccessible", "GET", $"{group}/reports/{mine}");
        Assert.Equal("Mine", (await GetAsync($"/v1.0/myorg/reports/{mine}")).GetProperty("name").GetString());
        await FailAsync(HttpStatusCode.NotFound, "PowerBIEntityNotFound", "GET", $"/v1.0/myorg/reports/{ours}");
    }

    [Fact]
    public async Task Import_publishes_for_a_while_and_then_names_what_it_created()
    {
        var workspace = await CreateWorkspaceAsync();
        var id = await UploadAsync(workspace, "Sales.pbix", Pbix("DataModel"), "Abort");
        var path = $"{Group(workspace)}/imports/{id}";
        var running = await GetAsync(path);
        Assert.Equal("Publishing", running.GetProperty("importState").GetString());
        Assert.Equal(0, running.GetProperty("reports").GetArrayLength());

        await AdvanceAsync(60);
        var done = await GetAsync(path);
        Assert.Equal("Succeeded", done.GetProperty("importState").GetString());
        Assert.Equal("Sales", done.GetProperty("reports")[0].GetProperty("name").GetString());
        var report = await GetAsync($"{Group(workspace)}/reports/{done.GetProperty("reports")[0].GetProperty("id").GetString()}");
        Assert.Equal(done.GetProperty("datasets")[0].GetProperty("id").GetString(), report.GetProperty("datasetId").GetString());
        await FailAsync(HttpStatusCode.NotFound, "PowerBIEntityNotFound", "GET", $"{Group(await CreateWorkspaceAsync("Other"))}/imports/{id}");
    }

    [Fact]
    public async Task Paginated_report_keeps_its_id_and_name_when_overwritten()
    {
        var workspace = await CreateWorkspaceAsync();
        var reports = $"{Group(workspace)}/reports";
        await RefuseUploadAsync(HttpStatusCode.Conflict, "DuplicatePackageNotFoundError", workspace, "Invoice.rdl", Rdl, "Overwrite");
        await UploadAsync(workspace, "Invoice.rdl", Encoding.UTF8.GetBytes(Rdl), "Abort");
        await RefuseUploadAsync(HttpStatusCode.Conflict, "DuplicatePackageFoundError", workspace, "invoice.RDL", Rdl, "Abort");
        var before = (await GetAsync(reports)).GetProperty("value")[0];

        var changed = Encoding.UTF8.GetBytes($"\uFEFF{Rdl}\r\n");
        await UploadAsync(workspace, "Invoice.rdl", changed, "Overwrite");
        var after = (await GetAsync(reports)).GetProperty("value")[0];
        Assert.Equal(before.ToString(), after.ToString());
        var export = $"{reports}/{after.GetProperty("id").GetString()}/Export";
        Assert.Equal(changed, await Client.GetByteArrayAsync(export, Cancellation));
        await FailAsync(HttpStatusCode.BadRequest, "InvalidRequest", "GET", $"{export}?downloadType=LiveConnect");
    }

    [Fact]
    public async Task Thick_pbix_is_exported_only_while_it_matches_its_model()
    {
        var workspace = await CreateWorkspaceAsync();
        var first = Pbix("DataModel", "one");
        await UploadAsync(workspace, "Sales.pbix", first, "CreateOrOverwrite");
        var report = (await GetAsync($"{Group(workspace)}/reports")).GetProperty("value")[0];
        var single = $"{Group(workspace)}/reports/{report.GetProperty("id").GetString()}";
        Assert.Equal(first, await Client.GetByteArrayAsync($"{single}/Export?downloadType=IncludeModel", Cancellation));
        await FailAsync(HttpStatusCode.NotImplemented, "TextileNotEmulated", "GET", $"{single}/Export?downloadType=LiveConnect");

        var second = Pbix("DataModel", "two");
        await UploadAsync(workspace, "Sales.pbix", second, "Overwrite");
        Assert.Equal(second, await Client.GetByteArrayAsync($"{single}/Export", Cancellation));

        await UploadAsync(workspace, "Sales.pbix", first, "CreateOrOverwrite", "&skipReport=true");
        await FailAsync(HttpStatusCode.NotImplemented, "TextileNotEmulated", "GET", $"{single}/Export");
        Assert.Equal(report.ToString(), (await GetAsync(single)).ToString());

        var items = $"/v1/workspaces/{workspace}/items";
        await AssertErrorAsync(HttpStatusCode.NotImplemented, "TextileNotEmulated", "POST",
            $"{items}/{report.GetProperty("id").GetString()}/getDefinition");
        await AssertErrorAsync(HttpStatusCode.NotImplemented, "TextileNotEmulated", "POST",
            $"{items}/{report.GetProperty("datasetId").GetString()}/getDefinition");
        await RefuseUploadAsync(HttpStatusCode.NotImplemented, "TextileNotEmulated", workspace, "Sales.pbix", first, "Ignore");
    }

    [Theory]
    [InlineData("""{"Connections":[{"PbiModelDatabaseName":"ID"}]}""")]
    [InlineData("""{"Connections":[{"ConnectionString":"Data Source=pbiazure://api.powerbi.com;Initial Catalog=ID;"}]}""")]
    public async Task Thin_pbix_connects_to_an_existing_model(string connections)
    {
        var workspace = await CreateWorkspaceAsync();
        var model = await CreateItemAsync(workspace, "SemanticModel", "Model");
        var file = Pbix("Connections", connections.Replace("ID", model, StringComparison.Ordinal));
        await UploadAsync(workspace, "Thin", file, "Abort");

        var report = (await GetAsync($"{Group(workspace)}/reports")).GetProperty("value")[0];
        Assert.Equal(model, report.GetProperty("datasetId").GetString());
        var export = $"{Group(workspace)}/reports/{report.GetProperty("id").GetString()}/Export";
        Assert.Equal(file, await Client.GetByteArrayAsync($"{export}?downloadType=LiveConnect", Cancellation));
        await FailAsync(HttpStatusCode.BadRequest, "ExportModelNotAvailable", "GET", $"{export}?downloadType=IncludeModel");

        await RefuseUploadAsync(HttpStatusCode.NotFound, "SemanticModelNotFound", workspace, "Lost.pbix",
            Pbix("Connections", connections.Replace("ID", Guid.NewGuid().ToString(), StringComparison.Ordinal)), "Abort");
        await RefuseUploadAsync(HttpStatusCode.NotImplemented, "TextileNotEmulated", workspace, "Thin.pbix",
            Pbix("DataModel"), "CreateOrOverwrite");
        Assert.Equal(["Thin"], await ListAsync(workspace, "reports"));
    }

    [Fact]
    public async Task Gen1_dataflows_stay_out_of_the_fabric_api()
    {
        var workspace = await CreateWorkspaceAsync();
        const string Model = """{"name":"Orders","description":"Daily","entities":[]}""";
        await UploadAsync(workspace, "model.json", Encoding.UTF8.GetBytes(Model), "Abort");
        await RefuseUploadAsync(HttpStatusCode.Conflict, "DuplicatePackageFoundError", workspace, "model.json", Model, "Abort");
        await UploadAsync(workspace, "model.json", Encoding.UTF8.GetBytes(Model), "GenerateUniqueName");

        var dataflows = $"{Group(workspace)}/dataflows";
        var rows = (await GetAsync(dataflows)).GetProperty("value").EnumerateArray().ToArray();
        Assert.Equal(["Orders", "Orders (1)"], rows.Select(row => row.GetProperty("name").GetString()));
        Assert.Equal("Daily", rows[0].GetProperty("description").GetString());
        var id = rows[0].GetProperty("objectId").GetString();
        Assert.Equal(Model, (await GetAsync($"{dataflows}/{id}")).ToString());
        Assert.Equal("Orders (1)", (await GetAsync($"{dataflows}/{rows[1].GetProperty("objectId").GetString()}")).GetProperty("name").GetString());

        var items = $"/v1/workspaces/{workspace}/items";
        Assert.Empty(Names(await GetAsync(items)));
        await AssertErrorAsync(HttpStatusCode.NotFound, "ItemNotFound", "GET", $"{items}/{id}");
        await AssertErrorAsync(HttpStatusCode.NotFound, "ItemNotFound", "DELETE", $"{items}/{id}");

        await SendAsync(HttpStatusCode.OK, "DELETE", $"{dataflows}/{id}");
        Assert.Equal(["Orders (1)"], await ListAsync(workspace, "dataflows"));
    }

    [Theory]
    [InlineData("a.rdl", "<Report", "Abort", "CorruptedPayload")]
    [InlineData("a.rdl", "<Other />", "Abort", "CorruptedPayload")]
    [InlineData("a.rdl", "<!DOCTYPE x []><Report />", "Abort", "CorruptedPayload")]
    [InlineData("a.rdl", Rdl, "", "InvalidRequest")]
    [InlineData("a.rdl", Rdl, "Abort&skipReport=true", "InvalidRequest")]
    [InlineData("model.json", "{}", "Abort", "CorruptedPayload")]
    [InlineData("model.json", """{"name":"A","entities":{}}""", "Abort", "CorruptedPayload")]
    [InlineData("model.json", """{"name":"A"}""", "Overwrite", "InvalidRequest")]
    [InlineData("a.pbix", "not a zip", "Abort", "RequestedFileIsEncryptedOrCorrupted")]
    [InlineData("a.pbix", "", "Sometimes", "InvalidRequest")]
    [InlineData("a.pbix", "", "GenerateUniqueName", "InvalidRequest")]
    [InlineData("a.pbix", "", "Abort&skipReport=false", "InvalidRequest")]
    [InlineData("", "", "Abort", "InvalidRequest")]
    public async Task Invalid_uploads_are_refused(string name, string content, string conflict, string code)
    {
        var workspace = await CreateWorkspaceAsync();
        await RefuseUploadAsync(HttpStatusCode.BadRequest, code, workspace, name, content, conflict);
        Assert.Empty(await ListAsync(workspace, "reports"));
    }

    [Fact]
    public async Task Broken_pbix_archives_and_other_import_forms_are_refused()
    {
        var workspace = await CreateWorkspaceAsync();
        const string Code = "RequestedFileIsEncryptedOrCorrupted";
        await RefuseUploadAsync(HttpStatusCode.BadRequest, Code, workspace, "a.pbix", Pbix("Version"), "Abort");
        await RefuseUploadAsync(HttpStatusCode.BadRequest, Code, workspace, "a.pbix", Pbix("Connections", "{}"), "Abort");
        await RefuseUploadAsync(HttpStatusCode.BadRequest, Code, workspace, "a.xlsx", "x", "Abort");
        await RefuseUploadAsync(HttpStatusCode.BadRequest, Code, workspace, "a.xlsx", Pbix("DataModel"), "Abort");
        await FailAsync(HttpStatusCode.NotImplemented, "TextileNotEmulated", "POST",
            $"{Group(workspace)}/imports?datasetDisplayName=a.pbix", """{"fileUrl":"https://example.com"}""");
    }

    [Fact]
    public async Task Refresh_runs_on_the_clock_and_cannot_overlap()
    {
        var workspace = await CreateWorkspaceAsync();
        var model = await CreateItemAsync(workspace, "SemanticModel", "Model");
        var path = $"{Group(workspace)}/datasets/{model}/refreshes";
        var first = await RefreshAsync(path);
        var running = (await GetAsync(path)).GetProperty("value")[0];
        Assert.Equal(first, running.GetProperty("requestId").GetString());
        Assert.Equal("Unknown", running.GetProperty("status").GetString());
        Assert.False(running.TryGetProperty("endTime", out _));
        await FailAsync(HttpStatusCode.BadRequest, "InvalidRequest", "POST", path, """{"notifyOption":"NoNotification"}""");

        await AdvanceAsync(600);
        var second = await RefreshAsync(path);
        var rows = (await GetAsync(path)).GetProperty("value");
        Assert.Equal([second, first], rows.EnumerateArray().Select(row => row.GetProperty("requestId").GetString()));
        Assert.Equal("Completed", rows[1].GetProperty("status").GetString());
        Assert.EndsWith("Z", rows[1].GetProperty("endTime").GetString());
        Assert.Equal(1, (await GetAsync($"{path}?$top=1")).GetProperty("value").GetArrayLength());

        await FailAsync(HttpStatusCode.BadRequest, "InvalidRequest", "GET", $"{path}?$top=0");
        await FailAsync(HttpStatusCode.BadRequest, "InvalidRequest", "POST", path, """{"notifyOption":"Shout"}""");
        await FailAsync(HttpStatusCode.NotImplemented, "TextileNotEmulated", "POST", path, """{"tables":[]}""");
        await AssertErrorAsync(HttpStatusCode.NotImplemented, "TextileNotEmulated", "GET",
            $"/v1/workspaces/{workspace}/items/{model}/jobs/instances");
    }

    [Fact]
    public async Task Groups_can_be_managed_and_filtered()
    {
        const string Groups = "/v1.0/myorg/groups";
        await SendAsync(HttpStatusCode.OK, "POST", "/_textile/seed",
            $$"""{"workspaces":[{"displayName":"My workspace","type":"Personal"},{"displayName":"Sales Prod","capacityId":"{{Capacity}}"}]}""");
        var created = await SendAsync(HttpStatusCode.OK, "POST", $"{Groups}?workspaceV2=true", """{"name":"Bob's Sales"}""");
        var id = created.GetProperty("id").GetString()!;
        Assert.Equal("Bob's Sales", (await GetAsync($"/v1/workspaces/{id}")).GetProperty("displayName").GetString());

        foreach (var (query, expected) in new[]
        {
            ("", "Sales Prod,Bob's Sales"),
            ("$top=1", "Sales Prod"),
            ("$skip=1&$top=5", "Bob's Sales"),
            ("$filter=name eq 'Bob''s Sales'", "Bob's Sales"),
            ("$filter=contains(name,'sales') and isOnDedicatedCapacity eq true", "Sales Prod"),
            ("$filter=startswith(name, 'Bob')", "Bob's Sales"),
            ($"$filter=id eq '{id}'", "Bob's Sales"),
            ("$filter=name eq 'My workspace'", ""),
        })
        {
            var rows = (await GetAsync($"{Groups}?{query}")).GetProperty("value").EnumerateArray();
            Assert.Equal(expected, string.Join(',', rows.Select(row => row.GetProperty("name").GetString())));
        }

        await FailAsync(HttpStatusCode.NotImplemented, "TextileNotEmulated", "GET", $"{Groups}?$filter=name eq 'a' or name eq 'b'");
        await FailAsync(HttpStatusCode.NotImplemented, "TextileNotEmulated", "GET", $"{Groups}?$orderby=name");
        await FailAsync(HttpStatusCode.BadRequest, "InvalidRequest", "GET", $"{Groups}?$top=x");
        await FailAsync(HttpStatusCode.BadRequest, "InvalidRequest", "POST", Groups, "{}");
        await FailAsync(HttpStatusCode.BadRequest, "InvalidRequest", "PATCH", $"{Groups}/{id}", """{"description":"x"}""");
        await FailAsync(HttpStatusCode.BadRequest, "InvalidRequest", "PATCH", $"{Groups}/{id}", """{"defaultDatasetStorageFormat":"Small"}""");
        await SendAsync(HttpStatusCode.OK, "PATCH", $"{Groups}/{id}", """{"name":"Renamed"}""");
        Assert.Equal("Renamed", (await GetAsync($"{Groups}/{id}")).GetProperty("name").GetString());
        await SendAsync(HttpStatusCode.OK, "DELETE", $"{Groups}/{id}");
        await FailAsync(HttpStatusCode.NotFound, "PowerBIEntityNotFound", "GET", $"{Groups}/{id}");
    }

    [Fact]
    public async Task Datasets_are_the_models_of_the_workspace()
    {
        var workspace = await CreateWorkspaceAsync();
        var model = await CreateItemAsync(workspace, "SemanticModel", "Model");
        var report = await CreateItemAsync(workspace, "Report", "Bound", model);
        Assert.Equal(["Model"], await ListAsync(workspace, "datasets"));
        var dataset = await GetAsync($"{Group(workspace)}/datasets/{model}");
        Assert.True(dataset.GetProperty("isRefreshable").GetBoolean());
        Assert.False(dataset.GetProperty("isEffectiveIdentityRolesRequired").GetBoolean());

        await FailAsync(HttpStatusCode.NotFound, "PowerBIEntityNotFound", "GET", $"{Group(workspace)}/datasets/{report}");
        await FailAsync(HttpStatusCode.NotFound, "PowerBIEntityNotFound", "GET", $"/v1.0/myorg/datasets/{model}");
        await SendAsync(HttpStatusCode.OK, "DELETE", $"{Group(workspace)}/datasets/{model}");
        Assert.Empty(await ListAsync(workspace, "datasets"));
        Assert.Empty(await ListAsync(workspace, "reports"));
    }

    [Fact]
    public async Task My_workspace_has_its_own_addresses()
    {
        const string Mine = "/v1.0/myorg";
        Assert.Equal(0, (await GetAsync($"{Mine}/reports")).GetProperty("value").GetArrayLength());
        var file = Pbix("DataModel");
        var (status, import) = await PostToAsync(Mine, "Own.pbix", file, "Abort");
        Assert.Equal(HttpStatusCode.Accepted, status);
        await AdvanceAsync(60);
        Assert.Equal("Succeeded",
            (await GetAsync($"{Mine}/imports/{import.GetProperty("id").GetString()}")).GetProperty("importState").GetString());
        Assert.Equal(1, (await GetAsync($"{Mine}/imports")).GetProperty("value").GetArrayLength());

        var list = await GetAsync($"{Mine}/reports");
        Assert.EndsWith("/v1.0/myorg/$metadata#reports", list.GetProperty("@odata.context").GetString());
        var report = list.GetProperty("value")[0].GetProperty("id").GetString();
        var model = (await GetAsync($"{Mine}/datasets")).GetProperty("value")[0].GetProperty("id").GetString();
        Assert.Equal(file, await Client.GetByteArrayAsync($"{Mine}/reports/{report}/Export", Cancellation));
        var refresh = await RefreshAsync($"{Mine}/datasets/{model}/refreshes");
        Assert.Equal(refresh, (await GetAsync($"{Mine}/datasets/{model}/refreshes")).GetProperty("value")[0].GetProperty("requestId").GetString());

        await SendAsync(HttpStatusCode.OK, "DELETE", $"{Mine}/reports/{report}");
        await SendAsync(HttpStatusCode.OK, "DELETE", $"{Mine}/datasets/{model}");
        Assert.Equal(["My workspace"], Names(await GetAsync("/v1/workspaces")));
        var (refused, _) = await PostToAsync(Mine, "model.json", Encoding.UTF8.GetBytes("""{"name":"A"}"""), "Abort");
        Assert.Equal(HttpStatusCode.BadRequest, refused);
    }

    [Fact]
    public async Task Workbooks_create_a_model_and_a_report()
    {
        var workspace = await CreateWorkspaceAsync();
        await UploadAsync(workspace, "Budget.xlsx", Pbix("xl/workbook.xml"), "Abort");
        await RefuseUploadAsync(HttpStatusCode.Conflict, "DuplicatePackageFoundError", workspace, "Budget.xlsx", Pbix("xl/workbook.xml"), "Abort");
        await RefuseUploadAsync(HttpStatusCode.BadRequest, "InvalidRequest", workspace, "Budget.xlsx", Pbix("xl/workbook.xml"), "Overwrite&skipReport=true");
        Assert.Equal(["Budget"], await ListAsync(workspace, "datasets"));
        var report = (await GetAsync($"{Group(workspace)}/reports")).GetProperty("value")[0];
        Assert.Equal("Budget", report.GetProperty("name").GetString());
        await FailAsync(HttpStatusCode.NotImplemented, "TextileNotEmulated", "GET",
            $"{Group(workspace)}/reports/{report.GetProperty("id").GetString()}/Export");
        await AssertErrorAsync(HttpStatusCode.NotImplemented, "TextileNotEmulated", "POST",
            $"/v1/workspaces/{workspace}/items/{report.GetProperty("datasetId").GetString()}/getDefinition");
    }

    [Fact]
    public async Task Enhanced_refresh_reports_details_and_can_be_cancelled()
    {
        var workspace = await CreateAsync("/v1/workspaces", $$"""{"displayName":"P","capacityId":"{{Capacity}}"}""");
        var path = $"{Group(workspace)}/datasets/{await CreateItemAsync(workspace, "SemanticModel", "Model")}/refreshes";
        var first = await RefreshAsync(path, """{"type":"full","commitMode":"transactional","retryCount":2,"timeout":"02:00:00","objects":[{"table":"Dim","partition":"P1"},{"table":"Fact"}]}""");
        var running = await SendAsync(HttpStatusCode.Accepted, "GET", $"{path}/{first}");
        Assert.Equal("Unknown", running.GetProperty("status").GetString());
        Assert.Equal("InProgress", running.GetProperty("extendedStatus").GetString());
        Assert.Equal("Full", running.GetProperty("type").GetString());
        Assert.Equal("P1", running.GetProperty("objects")[0].GetProperty("partition").GetString());

        await SendAsync(HttpStatusCode.OK, "DELETE", $"{path}/{first}");
        Assert.Equal("Cancelled", (await GetAsync($"{path}/{first}")).GetProperty("extendedStatus").GetString());
        await FailAsync(HttpStatusCode.BadRequest, "InvalidRequest", "DELETE", $"{path}/{first}");
        var row = (await GetAsync(path)).GetProperty("value")[0];
        Assert.Equal("Cancelled", row.GetProperty("status").GetString());
        Assert.Equal("ViaEnhancedApi", row.GetProperty("refreshType").GetString());

        await SendAsync(HttpStatusCode.OK, "POST", "/_textile/faults",
            """{"path":"/v1.0/**","outcome":"Failed","errorCode":"Broken","message":"It broke"}""");
        var second = await RefreshAsync(path, """{"retryCount":2}""");
        await AdvanceAsync(600);
        var failed = await GetAsync($"{path}/{second}");
        Assert.Equal("Failed", failed.GetProperty("status").GetString());
        Assert.Equal(3, failed.GetProperty("numberOfAttempts").GetInt32());
        Assert.Equal("It broke", failed.GetProperty("messages")[0].GetProperty("message").GetString());

        var standard = await RefreshAsync(path, "{}");
        await FailAsync(HttpStatusCode.BadRequest, "InvalidRequest", "DELETE", $"{path}/{standard}");
        Assert.Equal("ViaApi", (await SendAsync(HttpStatusCode.Accepted, "GET", $"{path}/{standard}")).GetProperty("initiatedBy").GetString());
        await FailAsync(HttpStatusCode.NotFound, "PowerBIEntityNotFound", "GET", $"{path}/{Guid.NewGuid()}");
    }

    [Theory]
    [InlineData("""{"type":"Full","notifyOption":"NoNotification"}""")]
    [InlineData("""{"type":"Add"}""")]
    [InlineData("""{"commitMode":"PartialBatch"}""")]
    [InlineData("""{"maxParallelism":0}""")]
    [InlineData("""{"timeout":"24:00:00"}""")]
    [InlineData("""{"objects":[{"partition":"P"}]}""")]
    [InlineData("""{"effectiveDate":"soon"}""")]
    public async Task Invalid_enhanced_refreshes_are_refused(string body)
    {
        var premium = await CreateAsync("/v1/workspaces", $$"""{"displayName":"P","capacityId":"{{Capacity}}"}""");
        await FailAsync(HttpStatusCode.BadRequest, "InvalidRequest", "POST",
            $"{Group(premium)}/datasets/{await CreateItemAsync(premium, "SemanticModel", "Model")}/refreshes", body);
        var shared = await CreateWorkspaceAsync();
        await FailAsync(HttpStatusCode.BadRequest, "InvalidRequest", "POST",
            $"{Group(shared)}/datasets/{await CreateItemAsync(shared, "SemanticModel", "Model")}/refreshes", """{"type":"Full"}""");
    }

    private static string Group(string workspace) => $"/v1.0/myorg/groups/{workspace}";

    private static byte[] Pbix(string entry, string text = "")
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create))
        {
            using var stream = archive.CreateEntry(entry).Open();
            stream.Write(Encoding.UTF8.GetBytes(text));
        }

        return buffer.ToArray();
    }

    private Task<string> CreateItemAsync(string workspace, string type, string name, string? model = null) =>
        CreateAsync($"/v1/workspaces/{workspace}/items",
            Payloads.Create(type, name, Payloads.Definition(null, Payloads.Parts(type, model))));

    private async Task<string?[]> ListAsync(string workspace, string collection) =>
        [.. (await GetAsync($"{Group(workspace)}/{collection}")).GetProperty("value").EnumerateArray()
            .Select(row => row.GetProperty("name").GetString())];

    private async Task<string> UploadAsync(string workspace, string name, byte[] content, string conflict, string query = "")
    {
        var (status, body) = await PostFileAsync(workspace, name, content, conflict + query);
        Assert.True(status == HttpStatusCode.Accepted, body.ToString());
        return body.GetProperty("id").GetString()!;
    }

    private Task RefuseUploadAsync(
        HttpStatusCode expected, string code, string workspace, string name, string content, string conflict) =>
        RefuseUploadAsync(expected, code, workspace, name, Encoding.UTF8.GetBytes(content), conflict);

    private async Task RefuseUploadAsync(
        HttpStatusCode expected, string code, string workspace, string name, byte[] content, string conflict)
    {
        var (status, body) = await PostFileAsync(workspace, name, content, conflict);
        Assert.True(status == expected, body.ToString());
        Assert.Equal(code, body.GetProperty("error").GetProperty("code").GetString());
    }

    private Task<(HttpStatusCode Status, JsonElement Body)> PostFileAsync(
        string workspace, string name, byte[] content, string conflict) => PostToAsync(Group(workspace), name, content, conflict);

    private async Task<(HttpStatusCode Status, JsonElement Body)> PostToAsync(
        string root, string name, byte[] content, string conflict)
    {
        using var file = new ByteArrayContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var form = new MultipartFormDataContent { { file, "file", name.Length > 0 ? name : "file" } };
        using var response = await Client.PostAsync(
            $"{root}/imports?datasetDisplayName={name}&nameConflict={conflict}", form, Cancellation);
        return (response.StatusCode, JsonElement.Parse(await response.Content.ReadAsStringAsync(Cancellation)));
    }

    private async Task<string> RefreshAsync(string path, string json = """{"notifyOption":"NoNotification"}""")
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await Client.PostAsync(path, content, Cancellation);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var id = response.Headers.GetValues("x-ms-request-id").Single();
        Assert.EndsWith($"{path}/{id}", response.Headers.Location!.ToString());
        return id;
    }

    private async Task FailAsync(HttpStatusCode status, string code, string method, string path, string? json = null)
    {
        var body = await SendAsync(status, method, path, json);
        Assert.Equal(code, body.GetProperty("error").GetProperty("code").GetString());
    }

    private Task AdvanceAsync(int seconds) =>
        SendAsync(HttpStatusCode.OK, "POST", "/_textile/clock/advance", $$"""{"seconds":{{seconds}}}""");
}
