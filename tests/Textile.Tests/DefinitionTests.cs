using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace Textile.Tests;

/// <summary>Runs synchronously; <see cref="OperationTests"/> covers the 202 form.</summary>
public sealed class DefinitionTests() : ApiTestBase(new TextileOptions { Synchronous = true })
{
    public static TheoryData<string, string> AllKinds => [.. Kinds.All.Select(kind => (kind.ItemType, kind.Collection))];

    [Theory]
    [MemberData(nameof(AllKinds))]
    public async Task Every_kind_round_trips_and_updates(string type, string collection)
    {
        var root = $"/v1/workspaces/{await CreateWorkspaceAsync()}";
        var model = type == "Report" ? await CreateItemAsync(root, "SemanticModel", "Model") : null;
        var parts = Payloads.Parts(type, model);
        var id = await CreateAsync($"{root}/items", Payloads.Create(type, "One", Payloads.Definition(null, parts)));

        var stored = Read(await SendAsync(HttpStatusCode.OK, "POST", $"{root}/{collection}/{id}/getDefinition"));
        Assert.Equal([.. parts.Select(part => part.Path), ".platform"], stored.Keys);
        Assert.All(parts, part => Assert.Equal(part.Text, stored[part.Path]));

        // An update replaces every part, so an extra file disappears again.
        await UpdateAsync($"{root}/{collection}/{id}", [.. parts, ("extra/file.txt", "x")]);
        Assert.Contains("extra/file.txt", (await ReadAsync(root, id)).Keys);
        await UpdateAsync($"{root}/items/{id}", parts);
        Assert.DoesNotContain("extra/file.txt", (await ReadAsync(root, id)).Keys);
    }

    [Fact]
    public async Task Platform_part_is_generated_from_the_current_item()
    {
        var root = $"/v1/workspaces/{await CreateWorkspaceAsync()}";
        var logicalId = Guid.NewGuid().ToString();
        var id = await CreateItemAsync(root, "OrgApp", "Request name",
            (".platform", Payloads.Platform("OrgApp", "Platform name", "From platform", logicalId)));

        var item = await GetAsync($"{root}/items/{id}");
        Assert.Equal("Request name", item.GetProperty("displayName").GetString());
        Assert.Equal("From platform", item.GetProperty("description").GetString());
        Assert.Equal(logicalId, item.GetProperty("logicalId").GetString());

        await SendAsync(HttpStatusCode.OK, "PATCH", $"{root}/items/{id}", """{"displayName":"Renamed"}""");
        var platform = JsonElement.Parse((await ReadAsync(root, id))[".platform"]);
        Assert.Equal("Renamed", platform.GetProperty("metadata").GetProperty("displayName").GetString());
        Assert.Equal("OrgApp", platform.GetProperty("metadata").GetProperty("type").GetString());
        Assert.Equal(logicalId, platform.GetProperty("config").GetProperty("logicalId").GetString());
    }

    [Fact]
    public async Task Update_applies_platform_metadata_only_when_asked()
    {
        var root = $"/v1/workspaces/{await CreateWorkspaceAsync()}";
        var id = await CreateItemAsync(root, "OrgApp", "Old");
        var parts = Payloads.Parts("OrgApp").Append((".platform", Payloads.Platform("OrgApp", "New", "Text"))).ToArray();

        await UpdateAsync($"{root}/items/{id}", parts);
        Assert.Equal("Old", (await GetAsync($"{root}/items/{id}")).GetProperty("displayName").GetString());

        await UpdateAsync($"{root}/items/{id}", parts, "?updateMetadata=True");
        var item = await GetAsync($"{root}/items/{id}");
        Assert.Equal("New", item.GetProperty("displayName").GetString());
        Assert.Equal("Text", item.GetProperty("description").GetString());
    }

    [Fact]
    public async Task A_failed_metadata_update_leaves_the_definition_alone()
    {
        var root = $"/v1/workspaces/{await CreateWorkspaceAsync()}";
        await CreateItemAsync(root, "OrgApp", "Taken");
        var id = await CreateItemAsync(root, "OrgApp", "Mine");

        await AssertErrorAsync(HttpStatusCode.Conflict, "ItemDisplayNameAlreadyInUse", "POST",
            $"{root}/items/{id}/updateDefinition?updateMetadata=true",
            Payloads.Update(Payloads.Definition(null,
                ("definition.json", """{"changed":true}"""), (".platform", Payloads.Platform("OrgApp", "taken")))));
        Assert.Equal(Payloads.Parts("OrgApp")[0].Text, (await ReadAsync(root, id))["definition.json"]);
    }

    [Fact]
    public async Task Formats_are_reported_and_unknown_ones_refused()
    {
        var root = $"/v1/workspaces/{await CreateWorkspaceAsync()}";
        var notebook = await CreateAsync($"{root}/items", Payloads.Create("Notebook", "N",
            Payloads.Definition("ipynb", ("artifact.content.ipynb", Payloads.Notebook))));
        var body = await SendAsync(HttpStatusCode.OK, "POST", $"{root}/notebooks/{notebook}/getDefinition?format=ipynb");
        Assert.Equal("ipynb", body.GetProperty("definition").GetProperty("format").GetString());

        body = await SendAsync(HttpStatusCode.OK, "POST", $"{root}/notebooks/{notebook}/getDefinition");
        Assert.Equal("fabricGitSource", body.GetProperty("definition").GetProperty("format").GetString());
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidParameter", "POST", $"{root}/notebooks/{notebook}/getDefinition?format=x");

        var model = await CreateItemAsync(root, "SemanticModel", "M");
        await SendAsync(HttpStatusCode.OK, "POST", $"{root}/items/{model}/getDefinition?format=TMDL");
        body = await SendAsync(HttpStatusCode.OK, "POST", $"{root}/items/{model}/getDefinition?format=TMSL");
        Assert.Equal("TMSL", body.GetProperty("definition").GetProperty("format").GetString());
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidParameter", "POST", $"{root}/items/{model}/getDefinition?format=tmdl");
    }

    [Fact]
    public async Task Deleting_a_model_deletes_its_reports_only()
    {
        var root = $"/v1/workspaces/{await CreateWorkspaceAsync()}";
        var first = await CreateItemAsync(root, "SemanticModel", "First");
        var second = await CreateItemAsync(root, "SemanticModel", "Second");
        await CreateReportAsync(root, "Bound", first);
        await CreateReportAsync(root, "Other", second);
        var moved = await CreateReportAsync(root, "Moved", first);
        await UpdateAsync($"{root}/items/{moved}", Payloads.Parts("Report", second));

        await SendAsync(HttpStatusCode.OK, "DELETE", $"{root}/semanticModels/{first}");
        Assert.Equal(["Other", "Moved"], Names(await GetAsync($"{root}/reports")));
    }

    [Fact]
    public async Task Reports_must_bind_to_a_known_model()
    {
        var root = $"/v1/workspaces/{await CreateWorkspaceAsync()}";
        await AssertErrorAsync(HttpStatusCode.NotFound, "SemanticModelNotFound", "POST", $"{root}/items",
            Payloads.Create("Report", "R", Payloads.Definition(null, Payloads.Parts("Report", Guid.NewGuid().ToString()))));
        await AssertErrorAsync(HttpStatusCode.BadRequest, "CorruptedPayload", "POST", $"{root}/items",
            Payloads.Create("Report", "R", Payloads.Definition(null,
                ("definition.pbir", """{"datasetReference":{"byPath":{"path":"../M.SemanticModel"}}}"""), ("report.json", "{}"))));
        Assert.Empty(Names(await GetAsync($"{root}/items")));
    }

    [Theory]
    [InlineData("DataPipeline")]
    [InlineData("Dataflow")]
    [InlineData("Environment")]
    [InlineData("Notebook", "fabricGitSource")]
    [InlineData("Notebook", "ipynb")]
    [InlineData("OrgApp")]
    [InlineData("UserDataFunction")]
    [InlineData("VariableLibrary")]
    public async Task Items_created_without_a_definition_have_a_valid_default(string type, string? format = null)
    {
        var root = $"/v1/workspaces/{await CreateWorkspaceAsync()}";
        var created = await SendAsync(HttpStatusCode.Created, "POST", $"{root}/items",
            new JsonObject { ["displayName"] = "A \"quoted\" name", ["type"] = type }.ToJsonString());
        var item = $"{root}/items/{created.GetProperty("id").GetString()}";

        var definition = (await SendAsync(HttpStatusCode.OK, "POST", $"{item}/getDefinition?format={format}")).GetProperty("definition");
        Assert.Equal(format, definition.TryGetProperty("format", out var actual) ? actual.GetString() : null);
        await SendAsync(HttpStatusCode.OK, "POST", $"{item}/updateDefinition",
            Payloads.Update(JsonNode.Parse(definition.GetRawText())!.AsObject()));
        var stored = await SendAsync(HttpStatusCode.OK, "POST", $"{item}/getDefinition?format={format}");
        Assert.Equal(definition.GetRawText(), stored.GetProperty("definition").GetRawText());
    }

    [Fact]
    public async Task Unsupported_definitions_are_explicit()
    {
        var seeded = await SendAsync(HttpStatusCode.OK, "POST", "/_textile/seed",
            """{"workspaces":[{"displayName":"W","items":[{"type":"Warehouse","displayName":"L"},{"type":"SemanticModel","displayName":"M"}]}]}""");
        var root = $"/v1/workspaces/{seeded.GetProperty("workspaces")[0].GetProperty("id").GetString()}";
        var warehouse = seeded.GetProperty("items")[0].GetProperty("id").GetString();
        var empty = seeded.GetProperty("items")[1].GetProperty("id").GetString();

        await AssertErrorAsync(HttpStatusCode.BadRequest, "OperationNotSupportedForItem", "POST", $"{root}/items/{warehouse}/getDefinition");
        await AssertErrorAsync(HttpStatusCode.NotImplemented, "TextileNotEmulated", "POST", $"{root}/items/{empty}/getDefinition");
        await AssertErrorAsync(HttpStatusCode.NotFound, "ItemNotFound", "POST", $"{root}/dataflows/{empty}/getDefinition");
        await AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidRequest", "POST", $"{root}/items/{empty}/updateDefinition", "{}");
    }

    public static TheoryData<string, string> CorruptDefinitions => new()
    {
        { "Dataflow", Definition(("mashup.pq", "x")) },
        { "OrgApp", Definition(("definition.json", "not json")) },
        { "OrgApp", Definition(("definition.json", "{}"), ("DEFINITION.json", "{}")) },
        { "OrgApp", Definition(("definition.json", "{}"), ("../escape.txt", "x")) },
        { "OrgApp", Definition(("definition.json", "{}"), ("/rooted.txt", "x")) },
        { "OrgApp", Definition((".platform", Payloads.Platform("OrgApp", "X"))) },
        { "OrgApp", Definition(("definition.json", "{}"), (".platform", Payloads.Platform("Notebook", "X"))) },
        { "OrgApp", """{"parts":[{"path":"definition.json","payload":"***","payloadType":"InlineBase64"}]}""" },
        { "OrgApp", """{"parts":[{"path":"definition.json","payload":"e30=","payloadType":"Other"}]}""" },
        { "OrgApp", """{"parts":[{"path":"definition.json","payloadType":"InlineBase64"}]}""" },
        { "OrgApp", """{"parts":[null]}""" },
        { "Notebook", Definition(("notebook-content.py", ""), ("artifact.content.ipynb", "{}")) },
        { "Notebook", Payloads.Definition("ipynb", ("notebook-content.py", "")).ToJsonString() },
        { "SemanticModel", Definition(("definition.pbism", "{}")) },
        { "SemanticModel", Definition(("definition.pbism", "{}"), ("model.bim", "{}"), ("definition/model.tmdl", "")) },
    };

    [Theory]
    [MemberData(nameof(CorruptDefinitions))]
    public async Task Corrupt_definitions_are_refused(string type, string definition)
    {
        var root = $"/v1/workspaces/{await CreateWorkspaceAsync()}";
        await AssertErrorAsync(HttpStatusCode.BadRequest, "CorruptedPayload", "POST", $"{root}/items",
            Payloads.Create(type, "X", JsonNode.Parse(definition)!.AsObject()));
        Assert.Empty(Names(await GetAsync($"{root}/items")));
    }

    [Fact]
    public async Task Binary_and_large_parts_survive()
    {
        var root = $"/v1/workspaces/{await CreateWorkspaceAsync()}";
        var bytes = new byte[40 * 1024 * 1024];
        new Random(1).NextBytes(bytes);
        var definition = Payloads.Definition(null, Payloads.Parts("Environment"));
        definition["parts"]!.AsArray().Add((JsonNode)new JsonObject
        {
            ["path"] = "Libraries/CustomLibraries/big.whl",
            ["payload"] = Convert.ToBase64String(bytes),
            ["payloadType"] = "InlineBase64",
        });
        var id = await CreateAsync($"{root}/items", Payloads.Create("Environment", "E", definition));
        var body = await SendAsync(HttpStatusCode.OK, "POST", $"{root}/environments/{id}/getDefinition");
        Assert.True(bytes.AsSpan().SequenceEqual(body.GetProperty("definition").GetProperty("parts")[1].GetProperty("payload").GetBytesFromBase64()));
    }

    private static string Definition(params (string, string)[] parts) => Payloads.Definition(null, parts).ToJsonString();

    private Task<string> CreateItemAsync(string root, string type, string name, params (string, string)[] extra) =>
        CreateAsync($"{root}/items", Payloads.Create(type, name, Payloads.Definition(null, [.. Payloads.Parts(type), .. extra])));

    private Task<string> CreateReportAsync(string root, string name, string model) =>
        CreateAsync($"{root}/items", Payloads.Create("Report", name, Payloads.Definition(null, Payloads.Parts("Report", model))));

    private Task UpdateAsync(string item, (string, string)[] parts, string query = "") => SendAsync(
        HttpStatusCode.OK, "POST", $"{item}/updateDefinition{query}", Payloads.Update(Payloads.Definition(null, parts)));

    private async Task<Dictionary<string, string>> ReadAsync(string root, string id) =>
        Read(await SendAsync(HttpStatusCode.OK, "POST", $"{root}/items/{id}/getDefinition"));

    private static Dictionary<string, string> Read(JsonElement body) => body.GetProperty("definition").GetProperty("parts")
        .EnumerateArray().ToDictionary(
            part => part.GetProperty("path").GetString()!,
            part => Encoding.UTF8.GetString(part.GetProperty("payload").GetBytesFromBase64()));
}
