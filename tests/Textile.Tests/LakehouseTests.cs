using System.Net;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Textile.Tests;

public sealed class LakehouseTests() : ApiTestBase(new TextileOptions { Synchronous = true })
{
    private string _root = "";

    [Fact]
    public async Task Creation_returns_no_properties_but_reading_does()
    {
        await StartAsync();
        var created = await SendAsync(HttpStatusCode.Created, "POST", $"{_root}/lakehouses", """{"displayName":"L"}""");
        Assert.False(created.TryGetProperty("properties", out _));
        var id = created.GetProperty("id").GetString()!;

        var properties = (await GetAsync($"{_root}/lakehouses/{id}")).GetProperty("properties");
        Assert.EndsWith($"/{id}/Tables", properties.GetProperty("oneLakeTablesPath").GetString());
        Assert.StartsWith("http://localhost/onelake/", properties.GetProperty("oneLakeFilesPath").GetString());
        Assert.False(properties.TryGetProperty("defaultSchema", out _));
        var endpoint = properties.GetProperty("sqlEndpointProperties");
        Assert.Equal("Success", endpoint.GetProperty("provisioningStatus").GetString());
        Assert.EndsWith(".invalid", endpoint.GetProperty("connectionString").GetString());

        var item = await GetAsync($"{_root}/items/{endpoint.GetProperty("id").GetString()}");
        Assert.Equal("SQLEndpoint", item.GetProperty("type").GetString());
        Assert.Equal("L", item.GetProperty("displayName").GetString());

        Assert.True((await GetAsync($"{_root}/lakehouses")).GetProperty("value")[0].TryGetProperty("properties", out _));
        Assert.False((await GetAsync($"{_root}/items/{id}")).TryGetProperty("properties", out _));
    }

    [Fact]
    public async Task The_sql_endpoint_follows_its_lakehouse()
    {
        await StartAsync();
        var id = await CreateAsync($"{_root}/lakehouses", """{"displayName":"L"}""");
        var endpoint = await EndpointAsync();
        var folder = await CreateAsync($"{_root}/folders", """{"displayName":"F"}""");

        await SendAsync(HttpStatusCode.OK, "PATCH", $"{_root}/lakehouses/{id}", """{"displayName":"M"}""");
        var target = $$"""{"targetFolderId":"{{folder}}"}""";
        var moved = await SendAsync(HttpStatusCode.OK, "POST", $"{_root}/items/{id}/move", target);
        Assert.Equal(2, moved.GetProperty("value").GetArrayLength());
        var item = await GetAsync($"{_root}/items/{endpoint}");
        Assert.Equal("M", item.GetProperty("displayName").GetString());
        Assert.Equal(folder, item.GetProperty("folderId").GetString());

        await AssertErrorAsync(HttpStatusCode.BadRequest, "CannotMoveChildOnly", "POST", $"{_root}/items/{endpoint}/move", "{}");
        await SendAsync(HttpStatusCode.OK, "POST", $"{_root}/items/bulkMove", $$"""{"items":["{{endpoint}}","{{id}}"]}""");
        await AssertErrorAsync(HttpStatusCode.BadRequest, "OperationNotSupportedForItem", "DELETE", $"{_root}/items/{endpoint}");
        await AssertErrorAsync(HttpStatusCode.BadRequest, "OperationNotSupportedForItem", "PATCH", $"{_root}/items/{endpoint}", """{"displayName":"X"}""");

        await SendAsync(HttpStatusCode.OK, "DELETE", $"{_root}/lakehouses/{id}");
        Assert.Empty(Names(await GetAsync($"{_root}/items")));
    }

    [Fact]
    public async Task Schemas_are_enabled_on_creation_only()
    {
        await StartAsync();
        var id = await CreateAsync($"{_root}/items", """{"displayName":"L","type":"Lakehouse","creationPayload":{"enableSchemas":true}}""");
        Assert.Equal("dbo", (await GetAsync($"{_root}/lakehouses/{id}")).GetProperty("properties").GetProperty("defaultSchema").GetString());
        var parts = await PartsAsync(id);
        Assert.Equal(["lakehouse.metadata.json", "shortcuts.metadata.json", "alm.settings.json", ".platform"], parts.Keys);
        Assert.Equal("""{"defaultSchema":"dbo"}""", parts["lakehouse.metadata.json"]);

        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidRequest", "POST", $"{_root}/lakehouses/{id}/updateDefinition", Body("{}"));
        var updated = await SendAsync(HttpStatusCode.OK, "POST", $"{_root}/lakehouses/{id}/updateDefinition", Body("""{"defaultSchema":"dbo"}"""));
        Assert.Equal(id, updated.GetProperty("id").GetString());
        Assert.Equal(["lakehouse.metadata.json", ".platform"], (await PartsAsync(id)).Keys);
    }

    [Fact]
    public async Task Definitions_can_be_given_on_creation()
    {
        await StartAsync();
        var definition = Body("""{"defaultSchema":"dbo"}""")[1..];
        var id = await CreateAsync($"{_root}/lakehouses", $$"""{"displayName":"L",{{definition}}""");
        Assert.Equal("dbo", (await GetAsync($"{_root}/lakehouses/{id}")).GetProperty("properties").GetProperty("defaultSchema").GetString());
        await AssertErrorAsync(HttpStatusCode.BadRequest, "CorruptedPayload", "POST", $"{_root}/lakehouses",
            $$"""{"displayName":"M",{{Body("""{"defaultSchema":1}""")[1..]}}""");
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidRequest", "POST", $"{_root}/lakehouses",
            $$"""{"displayName":"M","creationPayload":{"enableSchemas":true},{{definition}}""");
        Assert.Equal(["L", "L"], Names(await GetAsync($"{_root}/items")));
    }

    [Theory]
    [InlineData("my lake")]
    [InlineData("my-lake")]
    [InlineData("1lake")]
    [InlineData("_lake")]
    [InlineData("laké")]
    public async Task Names_have_only_letters_digits_and_underscores(string name)
    {
        await StartAsync();
        var id = await CreateAsync($"{_root}/lakehouses", $$"""{"displayName":"{{new string('x', 123)}}"}""");
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidRequest", "POST", $"{_root}/lakehouses", $$"""{"displayName":"{{name}}"}""");
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidRequest", "PATCH", $"{_root}/items/{id}", $$"""{"displayName":"{{name}}"}""");
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidRequest", "PATCH", $"{_root}/items/{id}", $$"""{"displayName":"{{new string('x', 124)}}"}""");
        await SendAsync(HttpStatusCode.OK, "PATCH", $"{_root}/items/{id}", """{"description":"Only this"}""");
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"enableSchemas":false}""")]
    public async Task Other_payloads_are_refused(string payload)
    {
        await StartAsync();
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidRequest", "POST", $"{_root}/lakehouses",
            $$"""{"displayName":"L","creationPayload":{{payload}}}""");
    }

    [Fact]
    public async Task Table_maintenance_is_a_job()
    {
        await StartAsync();
        var id = await CreateAsync($"{_root}/lakehouses", """{"displayName":"L"}""");
        const string Data = """{"executionData":{"tableName":"t_1","optimizeSettings":{"vOrder":true},"vacuumSettings":{"retentionPeriod":"7:01:00:00"}}}""";
        foreach (var path in new[]
        {
            $"lakehouses/{id}/jobs/TableMaintenance/instances", $"lakehouses/{id}/jobs/instances?jobType=TableMaintenance",
            $"items/{id}/jobs/TableMaintenance/instances",
        })
        {
            await SendAsync(HttpStatusCode.Accepted, "POST", $"{_root}/{path}", Data);
        }

        var jobs = (await GetAsync($"{_root}/items/{id}/jobs/instances")).GetProperty("value").EnumerateArray().ToList();
        Assert.Equal(3, jobs.Count);
        Assert.All(jobs, job => Assert.Equal("TableMaintenance", job.GetProperty("jobType").GetString()));
        Assert.All(jobs, job => Assert.Equal("Completed", job.GetProperty("status").GetString()));

        foreach (var data in new[]
        {
            """{"tableName":"a b"}""", """{"optimizeSettings":{}}""", """{"tableName":"t","schemaName":"a.b"}""",
            """{"tableName":"t","optimizeSettings":1}""", """{"tableName":"t","vacuumSettings":{"retentionPeriod":"7 days"}}""", "null",
        })
        {
            await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidRequest", "POST",
                $"{_root}/lakehouses/{id}/jobs/tableMaintenance/instances", $$"""{"executionData":{{data}}}""");
        }

        await AssertErrorAsync(HttpStatusCode.NotImplemented, "TextileNotEmulated", "GET", $"{_root}/lakehouses/{id}/livySessions");
    }

    [Fact]
    public async Task A_name_taken_by_another_sql_endpoint_changes_nothing()
    {
        var body = await SendAsync(HttpStatusCode.OK, "POST", "/_textile/seed",
            """{"workspaces":[{"displayName":"W","items":[{"type":"SQLEndpoint","displayName":"Taken"},{"type":"Lakehouse","displayName":"L"}]}]}""");
        _root = $"/v1/workspaces/{body.GetProperty("workspaces")[0].GetProperty("id").GetString()}";
        var id = body.GetProperty("items")[1].GetProperty("id").GetString();
        await AssertErrorAsync(HttpStatusCode.Conflict, "ItemDisplayNameAlreadyInUse", "PATCH", $"{_root}/items/{id}", """{"displayName":"Taken"}""");
        await AssertErrorAsync(HttpStatusCode.Conflict, "ItemDisplayNameAlreadyInUse", "POST", $"{_root}/lakehouses", """{"displayName":"Taken"}""");
        Assert.Equal(["Taken", "L", "L"], Names(await GetAsync($"{_root}/items")));
    }

    [Fact]
    public async Task Tables_are_folders_with_a_delta_log()
    {
        await StartAsync();
        var id = await CreateAsync($"{_root}/lakehouses", """{"displayName":"L"}""");
        await CreateAsync($"{_root}/lakehouses", """{"displayName":"Other"}""");
        var url = $"{_root}/lakehouses/{id}/tables";
        Assert.Empty((await GetAsync(url)).GetProperty("data").EnumerateArray());
        foreach (var path in new[]
        {
            "Tables/b/_delta_log/00000000000000000000.json", "Tables/a/_delta_log/00000000000000000000.json", "Tables/plain/x.parquet",
            "Tables/deep/er/_delta_log/0.json", "Tables/file/_delta_log", "Files/c/_delta_log/0.json", "Tables/_delta_log/0.json", "Tables/d/_delta_log/0.json",
        })
        {
            await SendAsync(HttpStatusCode.Created, "PUT", $"/onelake/{_root.Split('/')[^1]}/{id}/{path}?resource=file");
        }

        var tables = (await GetAsync(url)).GetProperty("data").EnumerateArray().ToList();
        Assert.Equal(["b", "a", "d"], tables.Select(table => table.GetProperty("name").GetString()));
        Assert.EndsWith($".invalid/{id}/Tables/b", tables[0].GetProperty("location").GetString());

        var first = await GetAsync($"{url}?maxResults=2");
        Assert.Equal(2, first.GetProperty("data").GetArrayLength());
        var next = await GetAsync(first.GetProperty("continuationUri").GetString()!);
        Assert.Equal("d", Assert.Single(next.GetProperty("data").EnumerateArray()).GetProperty("name").GetString());
        Assert.False(next.TryGetProperty("continuationToken", out _));

        foreach (var limit in new[] { "0", "101", "x" })
        {
            await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidParameter", "GET", $"{url}?maxResults={limit}");
        }

        await SendAsync(HttpStatusCode.OK, "DELETE", $"/onelake/{_root.Split('/')[^1]}/{id}/Tables/b?recursive=true");
        Assert.Equal(2, (await GetAsync(url)).GetProperty("data").GetArrayLength());
        await AssertErrorAsync(HttpStatusCode.NotImplemented, "TextileNotEmulated", "POST", $"{url}/a/load", "{}");
    }

    [Fact]
    public async Task Tables_with_schemas_cannot_be_listed()
    {
        await StartAsync();
        var id = await CreateAsync($"{_root}/lakehouses", """{"displayName":"L","creationPayload":{"enableSchemas":true}}""");
        await AssertErrorAsync(
            HttpStatusCode.BadRequest, "UnsupportedOperationForSchemasEnabledLakehouse", "GET", $"{_root}/lakehouses/{id}/tables");
        var notebook = await CreateAsync($"{_root}/notebooks", """{"displayName":"N"}""");
        await AssertErrorAsync(HttpStatusCode.NotFound, "ItemNotFound", "GET", $"{_root}/lakehouses/{notebook}/tables");
    }

    [Fact]
    public async Task Seeded_lakehouses_follow_the_same_rules()
    {
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidRequest", "POST", "/_textile/seed",
            """{"workspaces":[{"displayName":"W","items":[{"type":"Lakehouse","displayName":"my lake"}]}]}""");
    }

    [Fact]
    public async Task A_definition_can_rename_the_lakehouse()
    {
        await StartAsync();
        var id = await CreateAsync($"{_root}/lakehouses", """{"displayName":"L"}""");
        foreach (var (name, status) in new[] { ("my lake", HttpStatusCode.BadRequest), ("M", HttpStatusCode.OK) })
        {
            await SendAsync(status, "POST", $"{_root}/lakehouses/{id}/updateDefinition?updateMetadata=true",
                Payloads.Update(Payloads.Definition(null, ("lakehouse.metadata.json", "{}"), (".platform", Payloads.Platform("Lakehouse", name)))));
        }

        Assert.Equal(["M", "M"], Names(await GetAsync($"{_root}/items")));
    }

    private async Task StartAsync() => _root = $"/v1/workspaces/{await CreateWorkspaceAsync()}";

    private async Task<string> EndpointAsync() =>
        (await GetAsync($"{_root}/items?type=SQLEndpoint")).GetProperty("value")[0].GetProperty("id").GetString()!;

    private async Task<Dictionary<string, string>> PartsAsync(string id) =>
        (await SendAsync(HttpStatusCode.OK, "POST", $"{_root}/lakehouses/{id}/getDefinition")).GetProperty("definition").GetProperty("parts")
            .EnumerateArray().ToDictionary(
                part => part.GetProperty("path").GetString()!,
                part => Encoding.UTF8.GetString(part.GetProperty("payload").GetBytesFromBase64()));

    private static string Body(string metadata) => JsonSerializer.Serialize(new
    {
        definition = new
        {
            format = "LakehouseDefinitionV1",
            parts = new[]
            {
                new
                {
                    path = "lakehouse.metadata.json",
                    payload = Convert.ToBase64String(Encoding.UTF8.GetBytes(metadata)),
                    payloadType = "InlineBase64",
                },
            },
        },
    });
}
