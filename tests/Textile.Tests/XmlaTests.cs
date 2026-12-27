using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AnalysisServices.Tabular;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Textile.Tests;

/// <summary>Drives textile with Microsoft's own client library, which needs a real port.</summary>
public sealed class XmlaTests : IAsyncLifetime
{
    private const string NeedsWindows = "Microsoft's client library only supports plain HTTP on Windows.";

    // Both samples were written by that library's serializers.
    private const string ReadersTmdl =
        "/// Line one\n/// Line two\nrole Readers\n\tmodelPermission: read\n\n\ttablePermission T =\n\t\t\t[A] = \"x\"\n"
        + "\t\t\t&& TRUE()\n\n\tmember 'ann@example.com'\n\tmember 'My ''Group''' = group\n\tmember auto = auto\n\n\tannotation PBI_Id = x\n";

    private const string Tmsl = """
        {"compatibilityLevel":1567,"model":{"roles":[
          {"name":"Readers","description":["Line one","Line two"],"modelPermission":"read","members":[
            {"memberName":"ann@example.com","memberId":"abc","identityProvider":"AzureAD","memberType":"user"},
            {"memberName":"My 'Group'","identityProvider":"AzureAD","memberType":"group"},
            {"memberName":"auto","identityProvider":"AzureAD"}]},
          {"name":"It's a = role","modelPermission":"readRefresh"},{"name":"None"}]}}
        """;

    private readonly WebApplication _app = TextileApp.Create(
        new TextileOptions { Synchronous = true }, builder =>
        {
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
        });

    private HttpClient _client = null!;
    private string _workspace = "";

    public static bool IsWindows => OperatingSystem.IsWindows();

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _app.StartAsync(Cancellation);
        _client = new HttpClient { BaseAddress = new Uri(_app.Urls.Single()) };
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "anything");
        _workspace = await CreateAsync("/v1/workspaces", """{"displayName":"Dev"}""");
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
    }

    [Theory(Skip = NeedsWindows, SkipUnless = nameof(IsWindows))]
    [InlineData("TMDL")]
    [InlineData("TMSL")]
    public async Task Roles_are_read_from_the_definition(string format)
    {
        await CreateModelAsync("Other", ("definition/roles/X.tmdl", "role X\n"));
        await CreateModelAsync("Sales Model", format == "TMSL"
            ? [("model.bim", Tmsl)]
            : [
                ("definition/roles/Readers.tmdl", ReadersTmdl.Replace("\n", "\r\n", StringComparison.Ordinal)),
                ("definition/model.tmdl", "model Model\n\nref role Readers\n\nrole 'It''s a = role'\n\tmodelPermission: readRefresh\n\nrole None\n"),
            ]);

        using var server = Connect("Sales Model");
        Assert.Equal(["Other", "Sales Model"], server.Databases.Cast<Database>().Select(database => database.Name));
        var roles = server.Databases.FindByName("Sales Model").Model.Roles;
        Assert.Equal(["It's a = role:ReadRefresh", "None:None", "Readers:Read"],
            roles.Select(role => $"{role.Name}:{role.ModelPermission}").Order(StringComparer.Ordinal));
        Assert.Equal("Line one\nLine two", roles["Readers"].Description);
        Assert.Equal(["ann@example.com:User", "My 'Group':Group", "auto:Auto"], Members(roles["Readers"]));
        Assert.All(roles["Readers"].Members, member =>
            Assert.Equal("AzureAD", Assert.IsType<ExternalModelRoleMember>(member).IdentityProvider));
    }

    [Fact(Skip = NeedsWindows, SkipUnless = nameof(IsWindows))]
    public async Task Members_are_added_and_removed()
    {
        await CreateModelAsync("Sales", ("definition/roles/Readers.tmdl", "role Readers\n\tmodelPermission: read\n"));
        using (var server = Connect("Sales"))
        {
            var model = server.Databases.FindByName("Sales").Model;
            model.Roles["Readers"].Members.Add(Member("ann@example.com"));
            model.SaveChanges();
            model.Roles["Readers"].Members.Add(Member("bob@example.com"));
            model.SaveChanges();
        }

        using (var server = Connect("Sales"))
        {
            var model = server.Databases.FindByName("Sales").Model;
            var members = model.Roles["Readers"].Members;
            Assert.Equal(["ann@example.com:User", "bob@example.com:User"], Members(model.Roles["Readers"]));
            members.Remove(members.Single(member => member.MemberName == "ann@example.com"));
            model.SaveChanges();
        }

        Assert.Equal(["bob@example.com:User"], ReadMembers("Sales", "Readers"));
    }

    [Fact(Skip = NeedsWindows, SkipUnless = nameof(IsWindows))]
    public async Task Redeploying_keeps_members_of_roles_that_remain()
    {
        var model = await CreateModelAsync("Sales",
            ("definition/roles/Readers.tmdl", "role Readers\n"), ("definition/roles/Old.tmdl", "role Old\n\tmember old\n"));
        using (var server = Connect("Sales"))
        {
            var tabular = server.Databases.FindByName("Sales").Model;
            tabular.Roles["Readers"].Members.Add(Member("ann@example.com"));
            tabular.SaveChanges();
        }

        var body = Payloads.Update(Payloads.Definition(null,
            ("definition.pbism", "{}"), ("definition/model.tmdl", "model Model\n\nrole Readers\n\tmember bob\n")));
        await PostAsync(HttpStatusCode.OK, $"/v1/workspaces/{_workspace}/semanticModels/{model}/updateDefinition", body);

        using var after = Connect("Sales");
        var role = Assert.Single(after.Databases.FindByName("Sales").Model.Roles);
        Assert.Equal(["ann@example.com:User", "bob:User"], Members(role));
    }

    [Fact(Skip = NeedsWindows, SkipUnless = nameof(IsWindows))]
    public async Task Other_changes_and_queries_fail_without_effect()
    {
        await CreateModelAsync("Sales", ("definition/roles/Readers.tmdl", "role Readers\n"));
        using var server = Connect("Sales");
        var model = server.Databases.FindByName("Sales").Model;
        model.Roles["Readers"].Members.Add(Member("ann@example.com"));
        model.Roles.Add(new ModelRole { Name = "New" });
        var error = Assert.ThrowsAny<Exception>(() => model.SaveChanges());
        Assert.Contains("textile does not emulate", error.Message, StringComparison.Ordinal);
        Assert.Empty(ReadMembers("Sales", "Readers"));

        Assert.Contains("textile does not emulate", Execute(server, "EVALUATE {1}"), StringComparison.Ordinal);
    }

    [Fact(Skip = NeedsWindows, SkipUnless = nameof(IsWindows))]
    public async Task Adding_a_member_twice_is_refused()
    {
        await CreateModelAsync("Sales", ("definition/roles/Readers.tmdl", "role Readers\n"));
        using var first = Connect("Sales");
        using var second = Connect("Sales");
        var models = new[] { first, second }.Select(server => server.Databases.FindByName("Sales").Model).ToArray();
        foreach (var model in models)
        {
            model.Roles["Readers"].Members.Add(Member("ann@example.com"));
        }

        models[0].SaveChanges();
        var error = Assert.ThrowsAny<Exception>(() => models[1].SaveChanges());
        Assert.Contains("already a member", error.Message, StringComparison.Ordinal);
    }

    [Fact(Skip = NeedsWindows, SkipUnless = nameof(IsWindows))]
    public async Task Unknown_workspaces_and_models_are_reported()
    {
        using var server = Connect("Missing");
        Assert.Null(server.Databases.FindByName("Missing"));

        using var unknown = new Server();
        var error = Assert.ThrowsAny<Exception>(() =>
            unknown.Connect($"Data Source={_client.BaseAddress}xmla/{Guid.NewGuid()};Initial Catalog=Sales"));
        Assert.Contains("was not found", error.ToString(), StringComparison.Ordinal);

        using var response = await _client.PostAsync($"/xmla/{_workspace}", new StringContent("not xml"), Cancellation);
        Assert.Contains("not valid XML", await response.Content.ReadAsStringAsync(Cancellation), StringComparison.Ordinal);
    }

    [Theory(Skip = NeedsWindows, SkipUnless = nameof(IsWindows))]
    [InlineData("Sales (EU)")]
    [InlineData("R&D")]
    [InlineData("v1.0")]
    public async Task Names_the_client_refuses_are_explained_and_do_not_block_others(string name)
    {
        await CreateModelAsync(name, ("definition/model.tmdl", "model Model\n"));
        await CreateModelAsync("Sales", ("definition/roles/Readers.tmdl", "role Readers\n\tmember ann\n"));
        Assert.Equal(["ann:User"], ReadMembers("Sales", "Readers"));
        var error = Assert.ThrowsAny<Exception>(() => Connect(name).Dispose());
        Assert.Contains("over plain HTTP", error.ToString(), StringComparison.Ordinal);
    }

    [Fact(Skip = NeedsWindows, SkipUnless = nameof(IsWindows))]
    public async Task Failed_outcome_refuses_one_change_with_its_message()
    {
        await CreateModelAsync("Sales", ("definition/roles/Readers.tmdl", "role Readers\n"));
        await AddFaultAsync("""{"path":"/xmla/*","outcome":"Failed","errorCode":"Broken","message":"It broke"}""");
        Assert.Empty(ReadMembers("Sales", "Readers"));
        var error = Assert.ThrowsAny<Exception>(() => AddMember("Sales"));
        Assert.Contains("It broke", error.Message, StringComparison.Ordinal);
        Assert.Empty(ReadMembers("Sales", "Readers"));
        AddMember("Sales");
        Assert.Equal(["ann@example.com:User"], ReadMembers("Sales", "Readers"));
    }

    [Theory(Skip = NeedsWindows, SkipUnless = nameof(IsWindows))]
    [InlineData("\"status\":429", "(429)")]
    [InlineData("\"status\":503", "(503)")]
    [InlineData("\"drop\":\"Request\"", "sending the request")]
    [InlineData("\"drop\":\"Answer\"", "sending the request")]
    public async Task Clients_report_http_errors_and_lost_connections(string effect, string reported)
    {
        await CreateModelAsync("Sales", ("definition/roles/Readers.tmdl", "role Readers\n"));
        await AddFaultAsync($$"""{"path":"/xmla/*",{{effect}},"times":100}""");
        var error = Assert.ThrowsAny<Exception>(() => Connect("Sales").Dispose());
        Assert.Contains(reported, error.InnerException?.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Request")]
    [InlineData("Answer")]
    public async Task Dropped_connections_close_without_an_answer(string drop)
    {
        await AddFaultAsync($$"""{"path":"/v1/workspaces","drop":"{{drop}}","times":100}""");
        await Assert.ThrowsAsync<HttpRequestException>(() => _client.GetAsync("/v1/workspaces", Cancellation));
    }

    [Theory]
    [InlineData("role A\n\nrole a\n")]
    [InlineData("role A\n\tmodelPermission: 2\n")]
    [InlineData("role A\n\tmember x = robot\n")]
    [InlineData("role 'A\n")]
    public async Task Broken_roles_are_refused(string tmdl)
    {
        var body = Payloads.Create("SemanticModel", "Sales", Payloads.Definition(null,
            ("definition.pbism", "{}"), ("definition/model.tmdl", tmdl)));
        var error = await PostAsync(HttpStatusCode.BadRequest, $"/v1/workspaces/{_workspace}/items", body);
        Assert.Equal("CorruptedPayload", error.GetProperty("errorCode").GetString());
    }

    private static ExternalModelRoleMember Member(string name) =>
        new() { MemberName = name, IdentityProvider = "AzureAD", MemberType = RoleMemberType.User };

    private static string[] Members(ModelRole role) =>
        [.. role.Members.Cast<ModelRoleMember>().Select(member =>
            $"{member.MemberName}:{((ExternalModelRoleMember)member).MemberType}")];

    private static string Execute(Server server, string statement)
    {
        try
        {
            return string.Concat(server.Execute(statement).Cast<Microsoft.AnalysisServices.XmlaResult>()
                .SelectMany(result => result.Messages.Cast<Microsoft.AnalysisServices.XmlaMessage>())
                .Select(message => message.Description));
        }
        catch (Exception error) when (error is not NullReferenceException)
        {
            return error.Message;
        }
    }

    private Server Connect(string model)
    {
        var server = new Server();
        server.Connect($"Data Source={_client.BaseAddress}xmla/{_workspace};Initial Catalog={model};Connect Timeout=15");
        return server;
    }

    private void AddMember(string model)
    {
        using var server = Connect(model);
        var tabular = server.Databases.FindByName(model).Model;
        tabular.Roles["Readers"].Members.Add(Member("ann@example.com"));
        tabular.SaveChanges();
    }

    private Task AddFaultAsync(string json) => PostAsync(HttpStatusCode.OK, "/_textile/faults", json);

    private string[] ReadMembers(string model, string role)
    {
        using var server = Connect(model);
        return Members(server.Databases.FindByName(model).Model.Roles[role]);
    }

    private Task<string> CreateModelAsync(string name, params (string Path, string Text)[] parts) => CreateAsync(
        $"/v1/workspaces/{_workspace}/items",
        Payloads.Create("SemanticModel", name, Payloads.Definition(null, [("definition.pbism", "{}"), .. parts])));

    private async Task<string> CreateAsync(string path, string json) =>
        (await PostAsync(HttpStatusCode.Created, path, json)).GetProperty("id").GetString()!;

    private async Task<JsonElement> PostAsync(HttpStatusCode expected, string path, string json)
    {
        using var response = await _client.PostAsync(path, new StringContent(json, Encoding.UTF8, "application/json"), Cancellation);
        var text = await response.Content.ReadAsStringAsync(Cancellation);
        Assert.True(expected == response.StatusCode, $"{path}: {response.StatusCode}: {text}");
        return text.Length == 0 ? default : JsonElement.Parse(text);
    }
}
