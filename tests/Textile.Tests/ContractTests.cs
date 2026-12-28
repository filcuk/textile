using System.Net;
using System.Text;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Sdk;

namespace Textile.Tests;

public sealed class ContractTests : ApiTestBase
{
    private const string Typed = "{typed}";
    private const string Id = "10000000-0000-4000-8000-000000000001";

    [Theory]
    [InlineData("GET", "/v1/workspaces/ID", 200, """{"id":"ID","displayName":"A","description":"","type":"Workspace"}""", null)]
    [InlineData("GET", "/v1/workspaces/ID", 200, """{"id":"ID","description":"","type":"Workspace"}""", "displayName is required")]
    [InlineData("GET", "/v1/workspaces/ID", 200, """{"id":"x","displayName":"A","description":"","type":"Workspace"}""", "not a valid uuid")]
    [InlineData("GET", "/v1/workspaces/ID", 200, """{"id":"ID","displayName":"A","description":"","type":"Other"}""", "unknown value")]
    [InlineData("GET", "/v1/workspaces/ID", 200, """{"id":"ID","displayName":"A","description":"","type":"Workspace","x":1}""", "not in the specification")]
    [InlineData("GET", "/v1/workspaces/ID", 204, "", "no such status")]
    [InlineData("GET", "/v1/workspaces/ID", 404, """{"message":"Gone"}""", "errorCode is required")]
    [InlineData("GET", "/v1/workspaces/ID/items", 200, """{"value":{}}""", "should be of type array")]
    [InlineData("POST", "/v1/workspaces/ID/items/ID/getDefinition", 202, "", "header Location is missing")]
    [InlineData("GET", "/v1.0/myorg/groups/ID/reports", 200, """{"value":[{"name":"A"}]}""", "value[0].id is required")]
    [InlineData("DELETE", "/v1.0/myorg/groups/ID/reports/ID", 200, "{}", "no body")]
    public void Checker_finds_violations(string method, string path, int status, string body, string? problem)
    {
        using var response = new HttpResponseMessage((HttpStatusCode)status);
        void Check() => Contract.Check(
            method, path.Replace("ID", Id, StringComparison.Ordinal), response,
            Encoding.UTF8.GetBytes(body.Replace("ID", Id, StringComparison.Ordinal)));

        if (problem is null)
        {
            Check();
        }
        else
        {
            Assert.Contains(problem, Assert.ThrowsAny<XunitException>(Check).Message);
        }
    }

    [Fact]
    public void Coverage_table_matches_the_server()
    {
        var actual = Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Select(endpoint => (Path: endpoint.RoutePattern.RawText!, endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods))
            .Where(route => route.Path.StartsWith("/v1", StringComparison.Ordinal) || route.Path.StartsWith("/xmla", StringComparison.Ordinal)
                || route.Path.StartsWith("/onelake", StringComparison.Ordinal))
            .Select(route => $"{route.HttpMethods!.Single()} {route.Path}: {(Described(route.HttpMethods!.Single(), route.Path) ? "Yes" : "No")}");
        var documented = File.ReadLines(Path.Combine(AppContext.BaseDirectory, "COVERAGE.md"))
            .Where(line => line.StartsWith("| ", StringComparison.Ordinal) && line.Contains("| `/", StringComparison.Ordinal))
            .Select(line => line.Split('|', StringSplitOptions.TrimEntries))
            .SelectMany(cells => Expand(cells[2].Trim('`')).Select(path => $"{cells[1]} {path}: {cells[3]}"));

        Assert.Equal(actual.Order(StringComparer.Ordinal), documented.Order(StringComparer.Ordinal));
    }

    private static IEnumerable<string> Expand(string path) => path.Contains(Typed, StringComparison.Ordinal)
        ? Kinds.All.Select(kind => path.Replace(Typed, kind.Collection, StringComparison.Ordinal))
        : [path];

    private static bool Described(string method, string path) => Contract.Describes(method, string.Join('/',
        path.Split('/').Select(segment => segment.StartsWith('{') ? Id : segment)));
}
