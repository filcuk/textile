using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Xunit;

namespace Textile.Tests;

/// <summary>Runs a fresh in-process textile for each test.</summary>
public abstract class ApiTestBase(TextileOptions? options = null) : IAsyncLifetime
{
    private readonly WebApplication _app = TextileApp.Create(options, builder => builder.WebHost.UseTestServer());

    protected HttpClient Client { get; private set; } = null!;

    protected IServiceProvider Services => _app.Services;

    protected static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _app.StartAsync(Cancellation);
        var server = _app.GetTestServer();
        Client = new HttpClient(new ContractHandler(server.CreateHandler())) { BaseAddress = server.BaseAddress };
        Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "anything");
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    protected async Task<JsonElement> SendAsync(HttpStatusCode expected, string method, string path, string? json = null)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (json is not null)
        {
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        using var response = await Client.SendAsync(request, Cancellation);
        var text = await response.Content.ReadAsStringAsync(Cancellation);
        Assert.True(expected == response.StatusCode, $"{method} {path}: expected {expected}, got {response.StatusCode}: {text}");
        return text.Length == 0 ? default : JsonElement.Parse(text);
    }

    protected Task<JsonElement> GetAsync(string path) => SendAsync(HttpStatusCode.OK, "GET", path);

    protected async Task AssertErrorAsync(HttpStatusCode status, string code, string method, string path, string? json = null)
    {
        var body = await SendAsync(status, method, path, json);
        Assert.Equal(code, body.GetProperty("errorCode").GetString());
    }

    protected async Task<string> CreateAsync(string path, string json) =>
        (await SendAsync(HttpStatusCode.Created, "POST", path, json)).GetProperty("id").GetString()!;

    protected Task<string> CreateWorkspaceAsync(string name = "Dev") =>
        CreateAsync("/v1/workspaces", $$"""{"displayName":"{{name}}"}""");

    protected static string[] Names(JsonElement list) =>
        [.. list.GetProperty("value").EnumerateArray().Select(entry => entry.GetProperty("displayName").GetString()!)];
}
