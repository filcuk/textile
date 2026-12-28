using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Textile.Core;
using Xunit;

namespace Textile.Tests;

/// <summary>Details of the protocol that Microsoft's client library does not show; see also <see cref="DataLakeTests"/>.</summary>
public sealed class OneLakeTests() : ApiTestBase(new TextileOptions { Synchronous = true })
{
    private string _workspace = "";
    private string _lake = "";
    private string _files = "";

    [Fact]
    public async Task Names_and_ids_lead_to_the_same_files()
    {
        await StartAsync();
        await WriteAsync("Files/x.txt", "hello");
        Assert.Equal("hello", await ReadAsync($"/onelake/dev/LAKE.lakehouse/Files/x.txt"));
        var properties = (await GetAsync($"/v1/workspaces/{_workspace}/lakehouses/{_lake}")).GetProperty("properties");
        Assert.Equal("hello", await ReadAsync(new Uri(properties.GetProperty("oneLakeFilesPath").GetString()!).AbsolutePath + "/x.txt"));

        await CallAsync("HEAD", $"/onelake/Dev/{_lake}/Files", 404, "ArtifactNotFound");
        await CallAsync("HEAD", $"/onelake/{_workspace}/Lake.Lakehouse/Files", 404, "ArtifactNotFound");
        await CallAsync("HEAD", "/onelake/Dev/Lake/Files", 404, "ArtifactNotFound");
        await CallAsync("HEAD", "/onelake/Other/Lake.Lakehouse/Files", 404, "WorkspaceNotFound");
        await CallAsync("HEAD", $"/onelake/{Guid.NewGuid()}/{_lake}/Files", 404, "WorkspaceNotFound");
        await CallAsync("HEAD", $"/onelake/Dev/Lake.SQLEndpoint/Files", 501, "TextileNotEmulated");

        // Files follow a renamed lakehouse and are deleted with it.
        await SendAsync(HttpStatusCode.OK, "PATCH", $"/v1/workspaces/{_workspace}/lakehouses/{_lake}", """{"displayName":"Sea"}""");
        Assert.Equal("hello", await ReadAsync("/onelake/Dev/Sea.Lakehouse/Files/x.txt"));
        await SendAsync(HttpStatusCode.OK, "DELETE", $"/v1/workspaces/{_workspace}/lakehouses/{_lake}");
        Assert.Null(Services.GetRequiredService<Store>().FindFile(_lake, "Files/x.txt"));
    }

    [Fact]
    public async Task Listings_have_the_format_of_azure_storage()
    {
        await StartAsync();
        await WriteAsync("Files/a/1.txt", "one");
        await WriteAsync("Files/a-b.txt", "x");
        await WriteAsync("Tables/t/_delta_log/0.json", "{}");
        const string List = "/onelake/Dev?resource=filesystem";
        Assert.Equal(["Lake.Lakehouse"], await ListAsync($"{List}&recursive=false"));
        Assert.Equal(
            ["Lake.Lakehouse", "Lake.Lakehouse/Files", "Lake.Lakehouse/Files/a", "Lake.Lakehouse/Files/a/1.txt", "Lake.Lakehouse/Files/a-b.txt",
                "Lake.Lakehouse/Tables", "Lake.Lakehouse/Tables/t", "Lake.Lakehouse/Tables/t/_delta_log", "Lake.Lakehouse/Tables/t/_delta_log/0.json"],
            await ListAsync($"{List}&recursive=true"));
        Assert.Equal(["Lake.Lakehouse/Files", "Lake.Lakehouse/Tables"], await ListAsync($"{List}&recursive=false&directory=Lake.Lakehouse"));
        Assert.Equal([$"{_lake}/Files/a", $"{_lake}/Files/a-b.txt"],
            await ListAsync($"/onelake/{_workspace}?resource=filesystem&recursive=false&directory={_lake}/Files/"));

        var body = JsonElement.Parse(await (await CallAsync("GET", $"{List}&recursive=false&directory=Lake.Lakehouse/Files", 200)).Content.ReadAsStringAsync(Cancellation));
        var (folder, file) = (body.GetProperty("paths")[0], body.GetProperty("paths")[1]);
        Assert.Equal("true", folder.GetProperty("isDirectory").GetString());
        Assert.False(file.TryGetProperty("isDirectory", out _));
        Assert.Equal("1", file.GetProperty("contentLength").GetString());

        await CallAsync("GET", $"{List}&recursive=false&directory=Lake.Lakehouse/Files/none", 404, "PathNotFound");
        await CallAsync("GET", $"{List}&recursive=false&maxResults=0", 400, "OutOfRangeQueryParameterValue");
        await CallAsync("GET", List, 400, "MissingRequiredQueryParameter");
        await CallAsync("GET", "/onelake/Dev", 501, "TextileNotEmulated");
        await CallAsync("HEAD", "/onelake/Dev?resource=filesystem", 200);
    }

    [Fact]
    public async Task Pages_survive_changes()
    {
        await StartAsync();
        foreach (var name in "abcde")
        {
            await WriteAsync($"Files/{name}", "x");
        }

        var url = $"/onelake/{_workspace}?resource=filesystem&recursive=true&maxResults=2&directory={_lake}/Files";
        using var first = await CallAsync("GET", url, 200);
        await CallAsync("DELETE", $"{_files}/b", 200);
        var rest = await ListAsync($"{url}&continuation={first.Headers.GetValues("x-ms-continuation").Single()}");
        Assert.Equal([$"{_lake}/Files/c", $"{_lake}/Files/d"], rest);
    }

    [Fact]
    public async Task Content_counts_only_after_a_flush_without_gaps()
    {
        await StartAsync();
        var file = $"{_files}/x";
        await CallAsync("PUT", $"{file}?resource=file", 201);
        await CallAsync("PATCH", $"{file}?action=append&position=3", 202, body: "def");
        await CallAsync("PATCH", $"{file}?action=flush&position=6", 400, "InvalidFlushPosition");
        await CallAsync("PATCH", $"{file}?action=append&position=0", 202, body: "xxx");
        await CallAsync("PATCH", $"{file}?action=append&position=0", 202, body: "abc");
        Assert.Equal("", await ReadAsync(file));
        await CallAsync("PATCH", $"{file}?action=flush&position=5", 400, "InvalidFlushPosition");
        await CallAsync("PATCH", $"{file}?action=flush&position=3&retainUncommittedData=true", 200);
        Assert.Equal("abc", await ReadAsync(file));
        await CallAsync("PATCH", $"{file}?action=flush&position=6", 200);
        Assert.Equal("abcdef", await ReadAsync(file));
        await CallAsync("PATCH", $"{file}?action=append&position=6&flush=true", 202, body: "g");
        Assert.Equal("abcdefg", await ReadAsync(file));

        await CallAsync("PATCH", $"{file}?action=append&position=2", 400, "InvalidFlushPosition", body: "x");
        await CallAsync("PATCH", $"{file}?action=append", 400, "MissingRequiredQueryParameter", body: "x");
        await CallAsync("PATCH", $"{file}?action=append&position=7", 202);
        await CallAsync("PATCH", $"{file}?action=append&position=7", 400, "Md5Mismatch", body: "x", headers: ("Content-MD5", "AAAAAAAAAAAAAAAAAAAAAA=="));
        await CallAsync("PATCH", $"{_files}/none?action=append&position=0", 404, "PathNotFound", body: "x");
        await CallAsync("PUT", $"{file}?resource=file", 201);
        Assert.Equal("", await ReadAsync(file));
    }

    [Theory]
    [InlineData("bytes=2-4", 206, "cde", "bytes 2-4/10")]
    [InlineData("bytes=8-", 206, "ij", "bytes 8-9/10")]
    [InlineData("bytes=8-100", 206, "ij", "bytes 8-9/10")]
    [InlineData("bytes=-3", 206, "hij", "bytes 7-9/10")]
    [InlineData("bytes=-30", 206, "abcdefghij", "bytes 0-9/10")]
    [InlineData("bytes=0-1,3-4", 200, "abcdefghij", null)]
    [InlineData("lines=1-2", 200, "abcdefghij", null)]
    [InlineData("bytes=10-", 416, null, "bytes */10")]
    public async Task Ranges_cross_the_pieces_of_a_file(string range, int status, string? expected, string? contentRange)
    {
        await StartAsync();
        await WriteAsync("Files/x", "abc", "defg", "hij");
        foreach (var header in new[] { "Range", "x-ms-range" })
        {
            using var response = await CallAsync("GET", $"{_files}/x", status, status == 416 ? "InvalidRange" : null, headers: (header, range));
            Assert.Equal(contentRange, response.Content.Headers.ContentRange?.ToString());
            if (expected is not null)
            {
                Assert.Equal(expected, await response.Content.ReadAsStringAsync(Cancellation));
            }
        }
    }

    [Fact]
    public async Task Headers_and_properties_are_kept()
    {
        await StartAsync();
        var file = $"{_files}/x";
        await CallAsync("PUT", $"{file}?resource=file", 201, headers: [("x-ms-content-type", "text/csv"), ("x-ms-properties", "a=MQ==, b=w7w=")]);
        await CallAsync("PATCH", $"{file}?action=append&position=0", 202, body: "abc");
        await CallAsync("PATCH", $"{file}?action=flush&position=3", 200, headers: ("x-ms-content-md5", "kAFQmDzST7DWlj99KOF/cg=="));
        using var read = await CallAsync("GET", file, 200);
        Assert.Equal("text/csv", read.Content.Headers.ContentType!.ToString());
        Assert.Equal("kAFQmDzST7DWlj99KOF/cg==", Convert.ToBase64String(read.Content.Headers.ContentMD5!));
        Assert.Equal("a=MQ==, b=w7w=", read.Headers.GetValues("x-ms-properties").Single());
        Assert.Equal("1", read.Headers.GetValues("x-ms-meta-a").Single());
        Assert.False(read.Headers.Contains("x-ms-meta-b"));

        await CallAsync("PATCH", $"{file}?action=setProperties", 200, headers: [("x-ms-properties", "c=Mg=="), ("x-ms-cache-control", "no-store")]);
        using var head = await CallAsync("HEAD", file, 200);
        Assert.Equal(3, head.Content.Headers.ContentLength);
        Assert.Equal("text/csv", head.Content.Headers.ContentType!.ToString());
        Assert.Equal("no-store", head.Headers.CacheControl!.ToString());
        Assert.Equal("c=Mg==", head.Headers.GetValues("x-ms-properties").Single());
        Assert.Equal("---------", head.Headers.GetValues("x-ms-permissions").Single());

        using var part = await CallAsync("GET", file, 206, headers: [("Range", "bytes=0-1"), ("x-ms-range-get-content-md5", "true")]);
        Assert.Equal(System.Security.Cryptography.MD5.HashData("ab"u8), part.Content.Headers.ContentMD5);
        await CallAsync("GET", file, 400, "InvalidHeaderValue", headers: ("x-ms-range-get-content-md5", "true"));
        await CallAsync("PATCH", $"{file}?action=setProperties", 400, "InvalidPropertyName", headers: ("x-ms-properties", "=MQ=="));
        await CallAsync("PATCH", $"{file}?action=setProperties", 400, "InvalidHeaderValue", headers: ("x-ms-properties", "a=?"));
    }

    [Fact]
    public async Task Conditions_are_checked()
    {
        await StartAsync();
        await WriteAsync("Files/x", "abc");
        var file = $"{_files}/x";
        using var head = await CallAsync("HEAD", file, 200);
        var tag = head.Headers.ETag!.ToString();
        var modified = head.Content.Headers.LastModified!.Value;
        await CallAsync("GET", file, 304, headers: ("If-None-Match", tag));
        await CallAsync("HEAD", file, 304, headers: ("If-Modified-Since", modified.ToString("R")));
        await CallAsync("GET", file, 200, headers: ("If-Unmodified-Since", modified.ToString("R")));
        await CallAsync("GET", file, 412, "ConditionNotMet", headers: ("If-Match", "\"0x1\""));
        await CallAsync("DELETE", file, 412, "ConditionNotMet", headers: ("If-Unmodified-Since", modified.AddDays(-1).ToString("R")));
        await CallAsync("PUT", $"{file}?resource=file", 409, "PathAlreadyExists", headers: ("If-None-Match", "*"));
        await CallAsync("PUT", $"{_files}/y", 412, "SourceConditionNotMet", headers: [("x-ms-rename-source", $"/{_workspace}/{_lake}/Files/x"), ("x-ms-source-if-match", "\"0x1\"")]);
        await CallAsync("DELETE", file, 200, headers: ("If-Match", tag));
    }

    [Fact]
    public async Task Renaming_checks_both_places()
    {
        await StartAsync();
        await WriteAsync("Files/a/x", "x");
        await WriteAsync("Files/b/y", "y");
        await WriteAsync("Files/z", "z");
        (string, string) From(string path) => ("x-ms-rename-source", $"/Dev/Lake.Lakehouse/{path}?sig=secret");
        async Task RefuseAsync(string source, string target, int status, string code) =>
            await CallAsync("PUT", $"/onelake/{_workspace}/{_lake}/{target}", status, code, headers: From(source));

        await RefuseAsync("Files/none", "Files/n", 404, "SourcePathNotFound");
        await RefuseAsync("Files/a", "Files/a/in", 409, "InvalidRenameSourcePath");
        await RefuseAsync("Files/a", "Files/a", 409, "InvalidRenameSourcePath");
        await RefuseAsync("Files/a", "Files/b", 409, "DirectoryNotEmpty");
        await RefuseAsync("Files/a", "Files/z", 409, "InvalidSourceOrDestinationResourceType");
        await RefuseAsync("Files/a", "Files/no/a", 404, "RenameDestinationParentPathNotFound");
        await RefuseAsync("Files", "Files/new", 400, "OperationNotAllowedOnThePath");
        await RefuseAsync("Files/a", "Tables", 400, "OperationNotAllowedOnThePath");

        await CallAsync("PUT", $"{_files}/ab", 201, headers: From("Files/a"));
        Assert.Equal("x", await ReadAsync($"{_files}/ab/x"));
        await CallAsync("PUT", $"{_files}/z", 201, headers: From("Files/ab/x"));
        Assert.Equal("x", await ReadAsync($"{_files}/z"));
        Assert.Equal([$"{_lake}/Files/ab", $"{_lake}/Files/b", $"{_lake}/Files/b/y", $"{_lake}/Files/z"],
            await ListAsync($"/onelake/{_workspace}?resource=filesystem&recursive=true&directory={_lake}/Files"));

        // Another lakehouse, also in another workspace.
        var other = await CreateWorkspaceAsync("Other");
        await CreateAsync($"/v1/workspaces/{other}/lakehouses", """{"displayName":"Pond"}""");
        await CallAsync("PUT", "/onelake/Other/Pond.Lakehouse/Files/b", 201, headers: From("Files/b"));
        Assert.Equal("y", await ReadAsync("/onelake/Other/Pond.Lakehouse/Files/b/y"));
    }

    [Fact]
    public async Task Fabric_manages_the_first_level()
    {
        await StartAsync();
        foreach (var path in new[] { "", "/Files", "/Tables", "/Other", "/Other/x" })
        {
            await CallAsync("PUT", $"/onelake/{_workspace}/{_lake}{path}?resource=directory", 400, "OperationNotAllowedOnThePath");
            await CallAsync("DELETE", $"/onelake/{_workspace}/{_lake}{path}?recursive=true", 400, "OperationNotAllowedOnThePath");
        }

        await CallAsync("PUT", $"{_files}/empty?resource=file", 201, headers: ("x-ms-source-lease-id", ""));
        using var blob = await CallAsync("GET", $"{_files}/x", 404, headers: ("Accept", "application/xml"));
        Assert.Contains("<Code>BlobNotFound</Code>", await blob.Content.ReadAsStringAsync(Cancellation));
        await CallAsync("HEAD", $"/onelake/{_workspace}/{_lake}", 200);
        await CallAsync("HEAD", _files, 200);
        await CallAsync("HEAD", $"/onelake/{_workspace}/{_lake}/Other", 404, "PathNotFound");
        await CallAsync("PATCH", $"{_files}/x?action=setAccessControl", 400, "UnsupportedQueryParameter");
        await CallAsync("PATCH", $"{_files}/x?action=other", 400, "InvalidQueryParameterValue");
        await CallAsync("PUT", $"{_files}/x", 400, "MissingRequiredQueryParameter");
        await CallAsync("PUT", $"{_files}/x", 501, "TextileNotEmulated", headers: ("x-ms-blob-type", "BlockBlob"));
        await CallAsync("PUT", $"{_files}/x?resource=file", 501, "TextileNotEmulated", headers: ("x-ms-lease-id", _lake));
        await CallAsync("POST", $"{_files}/x", 501, "TextileNotEmulated");
        await CallAsync("PUT", "/onelake/Dev?resource=filesystem", 400, "OperationNotAllowedOnThePath");
        using var created = await CallAsync("PUT", $"{_files}/x?resource=file", 201, headers: [("x-ms-owner", "me"), ("x-ms-permissions", "0777")]);
        Assert.Equal("x-ms-owner,x-ms-permissions", created.Headers.GetValues("x-ms-rejected-headers").Single());
        await CallAsync("PUT", $"{_files}/x?resource=directory", 409, "PathConflict");
        await CallAsync("PUT", $"{_files}/x/y?resource=file", 409, "PathConflict");
    }

    [Fact]
    public async Task Tokens_faults_and_the_request_log_cover_onelake()
    {
        await StartAsync();
        await SendAsync(HttpStatusCode.OK, "POST", "/_textile/faults", """{"path":"/onelake/**","status":503,"errorCode":"ServerBusy"}""");
        await CallAsync("HEAD", _files, 503, "ServerBusy");
        await CallAsync("HEAD", _files, 200);
        Client.DefaultRequestHeaders.Authorization = null;
        await CallAsync("GET", $"{_files}/x", 401, "NoAuthenticationInformation");
        var log = (await GetAsync("/_textile/requests")).GetProperty("value").EnumerateArray().TakeLast(3).Select(entry => entry.GetProperty("status").GetInt32());
        Assert.Equal([503, 200, 401], log);
    }

    private async Task StartAsync()
    {
        _workspace = await CreateWorkspaceAsync();
        _lake = await CreateAsync($"/v1/workspaces/{_workspace}/lakehouses", """{"displayName":"Lake"}""");
        _files = $"/onelake/{_workspace}/{_lake}/Files";
    }

    private async Task WriteAsync(string path, params string[] pieces)
    {
        var url = $"/onelake/{_workspace}/{_lake}/{path}";
        await CallAsync("PUT", $"{url}?resource=file", 201);
        var position = 0;
        foreach (var piece in pieces)
        {
            await CallAsync("PATCH", $"{url}?action=append&position={position}", 202, body: piece);
            position += piece.Length;
        }

        await CallAsync("PATCH", $"{url}?action=flush&position={position}", 200);
    }

    private async Task<string> ReadAsync(string url)
    {
        using var response = await CallAsync("GET", url, 200);
        return await response.Content.ReadAsStringAsync(Cancellation);
    }

    private async Task<string[]> ListAsync(string url)
    {
        using var response = await CallAsync("GET", url, 200);
        var body = JsonElement.Parse(await response.Content.ReadAsStringAsync(Cancellation));
        return [.. body.GetProperty("paths").EnumerateArray().Select(entry => entry.GetProperty("name").GetString()!)];
    }

    private async Task<HttpResponseMessage> CallAsync(
        string method, string url, int status, string? code = null, string? body = null, params (string Name, string Value)[] headers)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), url);
        request.Content = body is null ? null : new ByteArrayContent(Encoding.UTF8.GetBytes(body));
        foreach (var (name, value) in headers)
        {
            if (name == "Content-MD5")
            {
                request.Content!.Headers.TryAddWithoutValidation(name, value);
            }
            else
            {
                request.Headers.TryAddWithoutValidation(name, value);
            }
        }

        var response = await Client.SendAsync(request, Cancellation);
        var text = await response.Content.ReadAsStringAsync(Cancellation);
        Assert.True(status == (int)response.StatusCode, $"{method} {url}: expected {status}, got {(int)response.StatusCode}: {text}");
        Assert.True(response.Headers.Contains("x-ms-request-id"));
        if (code is not null)
        {
            Assert.Equal(code, response.Headers.GetValues("x-ms-error-code").Single());
            if (method != "HEAD")
            {
                Assert.Equal(code, JsonElement.Parse(text).GetProperty("error").GetProperty("code").GetString());
            }
        }

        return response;
    }
}
