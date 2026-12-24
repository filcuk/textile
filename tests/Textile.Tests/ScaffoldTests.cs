using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Xunit;

namespace Textile.Tests;

public sealed class ScaffoldTests : IAsyncLifetime
{
    private readonly WebApplication _app = TextileApp.Create(builder => builder.WebHost.UseTestServer());

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _app.StartAsync(Cancellation);

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    [Fact]
    public async Task Health_reports_ok_and_version()
    {
        using var client = _app.GetTestClient();
        using var body = JsonDocument.Parse(await client.GetStringAsync("/_textile/health", Cancellation));

        Assert.Equal("ok", body.RootElement.GetProperty("status").GetString());
        Assert.Equal(TextileApp.Version, body.RootElement.GetProperty("version").GetString());
    }

    [Theory]
    [InlineData("GET", "/v1/not-a-route")]
    [InlineData("POST", "/v1.0/myorg/not-a-route")]
    [InlineData("GET", "/v1/file.with.extension")]
    [InlineData("DELETE", "/_textile/health")]
    public async Task Unknown_routes_return_a_distinct_fabric_shaped_error(string method, string path)
    {
        using var client = _app.GetTestClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        using var response = await client.SendAsync(request, Cancellation);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Cancellation));

        Assert.Equal(HttpStatusCode.NotImplemented, response.StatusCode);
        Assert.Equal("TextileNotEmulated", body.RootElement.GetProperty("errorCode").GetString());
        Assert.Contains($"{method} {path}", body.RootElement.GetProperty("message").GetString());
        Assert.True(Guid.TryParse(body.RootElement.GetProperty("requestId").GetString(), out _));
    }
}
