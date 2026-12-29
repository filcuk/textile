using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Azure;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Storage.Files.DataLake;
using Azure.Storage.Files.DataLake.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Textile.Control;
using Textile.Core;
using Xunit;

namespace Textile.Tests;

/// <summary>Uses OneLake through Microsoft's client library, which insists on HTTPS.</summary>
public sealed class DataLakeTests : IAsyncLifetime
{
    private readonly X509Certificate2 _certificate = HttpsTests.Create();
    private readonly SocketsHttpHandler _handler;
    private WebApplication _app = null!;
    private DataLakeServiceClient _service = null!;
    private DataLakeFileSystemClient _workspace = null!;

    public DataLakeTests() => _handler = new SocketsHttpHandler
    {
        SslOptions = { RemoteCertificateValidationCallback = (_, sent, _, _) => sent!.GetCertHashString() == _certificate.Thumbprint },
    };

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _app = TextileApp.Create(new TextileOptions(), builder =>
        {
            builder.Logging.ClearProviders();
            builder.ListenHttps(IPAddress.Loopback, 0, new ServerCertificate(
                X509CertificateLoader.LoadPkcs12(_certificate.Export(X509ContentType.Pkcs12), null), []));
        });
        var store = _app.Services.GetRequiredService<Store>();
        Seeder.Apply(store, System.Text.Json.JsonSerializer.Deserialize(
            """{"workspaces":[{"displayName":"My team","items":[{"type":"Lakehouse","displayName":"Lake"}]}]}""", TextileJsonContext.Default.SeedDocument)!);
        await _app.StartAsync(Cancellation);
        var options = new DataLakeClientOptions { Transport = new HttpClientTransport(_handler) };
        options.Retry.MaxRetries = 0;
        _service = new DataLakeServiceClient(new Uri($"{_app.Urls.Single()}/onelake"), new FakeCredential(), options);
        _workspace = _service.GetFileSystemClient("My team");
    }

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        _handler.Dispose();
        _certificate.Dispose();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    [InlineData(5_000_000)]
    public async Task Files_survive_a_round_trip(int size)
    {
        var content = RandomNumberGenerator.GetBytes(size);
        var file = _workspace.GetFileClient("Lake.Lakehouse/Files/raw data/ü 1%.bin");
        using var stream = new MemoryStream(content);
        await file.UploadAsync(stream, new DataLakeFileUploadOptions
        {
            HttpHeaders = new PathHttpHeaders { ContentType = "application/x-test" },
            Metadata = new Dictionary<string, string> { ["origin"] = "test" },
            TransferOptions = new Azure.Storage.StorageTransferOptions { InitialTransferSize = 1_000_000, MaximumTransferSize = 1_000_000, MaximumConcurrency = 4 },
        }, Cancellation);

        PathProperties properties = await file.GetPropertiesAsync(cancellationToken: Cancellation);
        Assert.Equal((size, false, "application/x-test", "test"),
            (properties.ContentLength, properties.IsDirectory, properties.ContentType, properties.Metadata["origin"]));

        using var target = new MemoryStream();
        await file.ReadToAsync(target, new DataLakeFileReadToOptions
        {
            TransferOptions = new Azure.Storage.StorageTransferOptions { InitialTransferSize = 1_500_000, MaximumTransferSize = 700_000 },
        }, Cancellation);
        Assert.Equal(content, target.ToArray());

        DataLakeFileReadResult whole = await file.ReadContentAsync(Cancellation);
        Assert.Equal(content, whole.Content.ToArray());
    }

    [Fact]
    public async Task Folders_are_listed_renamed_and_deleted()
    {
        var folder = _workspace.GetDirectoryClient("Lake.Lakehouse/Files/a");
        Assert.True(await _workspace.ExistsAsync(Cancellation));
        Assert.False(await folder.ExistsAsync(Cancellation));
        await folder.CreateIfNotExistsAsync(cancellationToken: Cancellation);
        await folder.CreateIfNotExistsAsync(cancellationToken: Cancellation);
        PathProperties properties = await folder.GetPropertiesAsync(cancellationToken: Cancellation);
        Assert.True(properties.IsDirectory);

        await folder.GetFileClient("b/1.txt").UploadAsync(BinaryData.FromString("one").ToStream(), overwrite: false, Cancellation);
        await folder.GetFileClient("2.txt").UploadAsync(BinaryData.FromString("two!").ToStream(), overwrite: false, Cancellation);
        Assert.Equal(["2.txt:4", "b/", "b/1.txt:3"], await ListAsync(folder, recursive: true));
        Assert.Equal(["2.txt:4", "b/"], await ListAsync(folder, recursive: false));

        DataLakeDirectoryClient renamed = await folder.RenameAsync("Lake.Lakehouse/Files/c", cancellationToken: Cancellation);
        Assert.Equal(["2.txt:4", "b/", "b/1.txt:3"], await ListAsync(renamed, recursive: true));
        Assert.False(await folder.ExistsAsync(Cancellation));

        var refused = await Assert.ThrowsAsync<RequestFailedException>(() => renamed.DeleteAsync(recursive: false, cancellationToken: Cancellation));
        Assert.Equal((409, "DirectoryNotEmpty"), (refused.Status, refused.ErrorCode));
        await renamed.DeleteAsync(recursive: true, cancellationToken: Cancellation);
        Assert.False(await renamed.ExistsAsync(Cancellation));
    }

    [Fact]
    public async Task Etags_guard_against_other_changes()
    {
        var file = _workspace.GetFileClient("Lake.Lakehouse/Files/x.txt");
        PathInfo first = await file.UploadAsync(BinaryData.FromString("one").ToStream(), overwrite: false, Cancellation);
        var taken = await Assert.ThrowsAsync<RequestFailedException>(() => file.UploadAsync(BinaryData.FromString("two").ToStream(), overwrite: false, Cancellation));
        Assert.Equal((409, "PathAlreadyExists"), (taken.Status, taken.ErrorCode));

        await file.UploadAsync(BinaryData.FromString("two").ToStream(), overwrite: true, Cancellation);
        var changed = await Assert.ThrowsAsync<RequestFailedException>(() => file.DeleteAsync(
            new DataLakeRequestConditions { IfMatch = first.ETag }, Cancellation));
        Assert.Equal((412, "ConditionNotMet"), (changed.Status, changed.ErrorCode));
    }

    [Fact]
    public async Task Errors_reach_the_caller()
    {
        var missing = await Assert.ThrowsAsync<RequestFailedException>(() => _workspace.GetFileClient("Lake.Lakehouse/Files/no.txt").ReadContentAsync(Cancellation));
        Assert.Equal((404, "BlobNotFound"), (missing.Status, missing.ErrorCode));
        missing = await Assert.ThrowsAsync<RequestFailedException>(() => _workspace.GetDirectoryClient("Lake.Lakehouse/Files").DeleteAsync(cancellationToken: Cancellation));
        Assert.Equal((400, "OperationNotAllowedOnThePath"), (missing.Status, missing.ErrorCode));
        missing = await Assert.ThrowsAsync<RequestFailedException>(() => _workspace.GetFileClient("No.Lakehouse/Files/no.txt").GetPropertiesAsync(cancellationToken: Cancellation));
        Assert.Equal((404, "ArtifactNotFound"), (missing.Status, missing.ErrorCode));
    }

    private static async Task<List<string>> ListAsync(DataLakeDirectoryClient folder, bool recursive)
    {
        var found = new List<string>();
        await foreach (var path in folder.GetPathsAsync(new DataLakeGetPathsOptions { Recursive = recursive }, Cancellation))
        {
            Assert.Equal("$superuser", path.Owner);
            Assert.NotNull(path.CreatedOn);
            var name = path.Name[(folder.Path.Length + 1)..];
            found.Add(path.IsDirectory == true ? $"{name}/" : $"{name}:{path.ContentLength}");
        }

        return found;
    }

    private sealed class FakeCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new("fake", DateTimeOffset.UtcNow.AddHours(1));

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new(GetToken(requestContext, cancellationToken));
    }
}
