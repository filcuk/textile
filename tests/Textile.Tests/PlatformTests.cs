using System.Net;
using System.Text;
using System.Text.Json;
using Textile.Core;
using Xunit;

namespace Textile.Tests;

public sealed class PlatformTests : ApiTestBase
{
    [Fact]
    public async Task Health_needs_no_token()
    {
        Client.DefaultRequestHeaders.Authorization = null;
        var body = await GetAsync("/_textile/health");

        Assert.Equal("ok", body.GetProperty("status").GetString());
        Assert.Equal(TextileApp.Version, body.GetProperty("version").GetString());
    }

    [Theory]
    [InlineData("GET", "/v1/not-a-route")]
    [InlineData("GET", "/v1/file.with.extension")]
    [InlineData("PUT", "/v1/workspaces")]
    [InlineData("DELETE", "/_textile/health")]
    public async Task Unknown_routes_return_a_distinct_fabric_error(string method, string path)
    {
        var body = await SendAsync(HttpStatusCode.NotImplemented, method, path);

        Assert.Equal("TextileNotEmulated", body.GetProperty("errorCode").GetString());
        Assert.Contains($"{method} {path}", body.GetProperty("message").GetString());
        Assert.True(Guid.TryParse(body.GetProperty("requestId").GetString(), out _));
    }

    [Fact]
    public async Task Power_bi_errors_use_the_power_bi_shape()
    {
        var body = await SendAsync(HttpStatusCode.NotImplemented, "POST", "/v1.0/myorg/not-a-route");
        Assert.Equal("TextileNotEmulated", body.GetProperty("error").GetProperty("code").GetString());

        Client.DefaultRequestHeaders.Authorization = null;
        body = await SendAsync(HttpStatusCode.Unauthorized, "GET", "/v1.0/myorg/groups");
        Assert.Equal("Unauthorized", body.GetProperty("error").GetProperty("code").GetString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Bearer")]
    [InlineData("Bearer  ")]
    [InlineData("Basic abc")]
    public async Task Missing_or_empty_tokens_are_refused(string? header)
    {
        Client.DefaultRequestHeaders.Authorization = null;
        if (header is not null)
        {
            Client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", header);
        }

        await AssertErrorAsync(HttpStatusCode.Unauthorized, "Unauthorized", "GET", "/v1/workspaces");
    }

    [Fact]
    public async Task Clock_advances_and_reset_restores_it()
    {
        var before = await ReadClockAsync();
        await SendAsync(HttpStatusCode.OK, "POST", "/_textile/clock/advance", """{"seconds":3600}""");
        Assert.InRange(await ReadClockAsync() - before, TimeSpan.FromSeconds(3600), TimeSpan.FromSeconds(3660));

        await SendAsync(HttpStatusCode.NoContent, "POST", "/_textile/reset");
        Assert.InRange(await ReadClockAsync() - before, TimeSpan.Zero, TimeSpan.FromSeconds(60));
    }

    [Theory]
    [InlineData("""{"seconds":-1}""")]
    [InlineData("""{"seconds":1e300}""")]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("not json")]
    public Task Clock_refuses_bad_input(string json) =>
        AssertErrorAsync(HttpStatusCode.BadRequest, "InvalidRequest", "POST", "/_textile/clock/advance", json);

    [Fact]
    public void Fake_token_carries_readable_claims()
    {
        var parts = FakeToken.Create(FakeToken.DefaultTenant, FakeToken.DefaultUser, DateTimeOffset.UtcNow).Split('.');
        var claims = JsonElement.Parse(Encoding.UTF8.GetString(System.Buffers.Text.Base64Url.DecodeFromChars(parts[1])));

        Assert.Equal(3, parts.Length);
        Assert.Equal(FakeToken.DefaultTenant, claims.GetProperty("tid").GetGuid());
        Assert.Equal(FakeToken.DefaultUser, claims.GetProperty("oid").GetGuid());
    }

    private async Task<DateTimeOffset> ReadClockAsync() =>
        (await GetAsync("/_textile/clock")).GetProperty("utcNow").GetDateTimeOffset();
}
