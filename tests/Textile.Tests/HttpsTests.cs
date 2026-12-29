using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Logging;
using Textile.Core;
using Xunit;

namespace Textile.Tests;

/// <summary>Uses real connections, with certificates made for each test.</summary>
public sealed class HttpsTests : IDisposable
{
    private const string Password = "secret";

    private static readonly PbeParameters Encryption = new(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 1000);

    private readonly string _folder = Directory.CreateTempSubdirectory("textile-https-").FullName;

    [Theory]
    [InlineData("one PEM file")]
    [InlineData("two PEM files")]
    [InlineData("encrypted PEM")]
    [InlineData("PFX")]
    [InlineData("PFX with password")]
    [InlineData("EC key")]
    public async Task Certificate_files_work(string form)
    {
        using var made = Create(elliptic: form == "EC key");
        var pem = made.ExportCertificatePem() + "\n";
        var (path, key, password) = form switch
        {
            "two PEM files" => (Save("cert.pem", pem), Save("key.pem", KeyPem(made)), null),
            "encrypted PEM" => (Save("cert.pem", pem + made.GetRSAPrivateKey()!.ExportEncryptedPkcs8PrivateKeyPem(Password, Encryption)), null, Password),
            "PFX" => (Save("cert.pfx", made.Export(X509ContentType.Pfx)), null, null),
            "PFX with password" => (Save("cert.pfx", made.Export(X509ContentType.Pfx, Password)), null, Password),
            _ => (Save("cert.pem", pem + KeyPem(made)), (string?)null, (string?)null),
        };

        await using var app = TextileApp.Create(new TextileOptions(), builder =>
        {
            builder.Logging.ClearProviders();
            builder.ListenHttps(IPAddress.Loopback, 0, Https.Load(path, key, password));
        });
        await app.StartAsync(TestContext.Current.CancellationToken);
        var url = Assert.Single(app.Urls);
        Assert.StartsWith("https://127.0.0.1:", url);

        using var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, sent, _, _) => sent!.Thumbprint == made.Thumbprint,
        };
        using var client = new HttpClient(handler) { BaseAddress = new Uri(url) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "fake");
        using var content = new StringContent("""{"displayName":"W"}""", Encoding.UTF8, "application/json");
        using var created = await client.PostAsync("/v1/workspaces", content, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        // Links must keep the client on HTTPS.
        Assert.StartsWith($"{url}/v1/workspaces/", created.Headers.Location!.ToString());
        var list = await client.GetFromJsonAsync<JsonElement>("/v1/workspaces", TestContext.Current.CancellationToken);
        Assert.Equal(1, list.GetProperty("value").GetArrayLength());
    }

    [Fact]
    public void Intermediate_certificates_are_sent_too()
    {
        using var server = Create();
        using var other = Create();
        var path = Save("chain.pem", $"{server.ExportCertificatePem()}\n{other.ExportCertificatePem()}\n{KeyPem(server)}");
        var loaded = Https.Load(path, null, null);
        Assert.Equal(server.Thumbprint, loaded.Certificate.Thumbprint);
        Assert.Equal(other.Thumbprint, Assert.Single(loaded.Chain).Thumbprint);

        var pfx = Save("chain.pfx", new X509Certificate2Collection { X509CertificateLoader.LoadCertificate(other.RawData), server }.Export(X509ContentType.Pfx)!);
        loaded = Https.Load(pfx, null, null);
        Assert.Equal(server.Thumbprint, loaded.Certificate.Thumbprint);
        Assert.Equal(other.Thumbprint, Assert.Single(loaded.Chain).Thumbprint);
    }

    [Fact]
    public void Unusable_files_are_explained()
    {
        using var made = Create();
        using var other = Create();
        var pem = Save("cert.pem", made.ExportCertificatePem());
        var pfx = Save("cert.pfx", made.Export(X509ContentType.Pfx, Password));
        var encrypted = Save("encrypted.pem", made.GetRSAPrivateKey()!.ExportEncryptedPkcs8PrivateKeyPem(Password, Encryption));
        foreach (var (path, key, password) in new[]
        {
            (pem, null, null), (pem, Save("other.pem", KeyPem(other)), null), (pem, encrypted, "wrong"), (pem, encrypted, null),
            (pfx, null, "wrong"), (pfx, null, null), (pfx, pem, Password), (Save("text.pem", "text"), null, (string?)null),
        })
        {
            var error = Assert.Throws<InvalidDataException>(() => Https.Load(path, key, password));
            Assert.Contains(path, error.Message);
        }

        Assert.Throws<FileNotFoundException>(() => Https.Load(Path.Combine(_folder, "missing.pem"), null, null));
    }

    [Fact]
    public async Task Certificates_for_other_purposes_are_refused()
    {
        using var made = Create(purpose: "1.3.6.1.5.5.7.3.2");
        var loaded = Https.Load(Save("client.pem", made.ExportCertificatePem() + "\n" + KeyPem(made)), null, null);
        await using var app = TextileApp.Create(new TextileOptions(), builder =>
        {
            builder.Logging.ClearProviders();
            builder.ListenHttps(IPAddress.Loopback, 0, loaded);
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => app.StartAsync(TestContext.Current.CancellationToken));
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    internal static X509Certificate2 Create(bool elliptic = false, string purpose = "1.3.6.1.5.5.7.3.1")
    {
        var subject = $"CN=localhost, O={Guid.NewGuid():N}";
        using var rsa = RSA.Create(2048);
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = elliptic
            ? new CertificateRequest(subject, ec, HashAlgorithmName.SHA256)
            : new CertificateRequest(subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(purpose)], critical: false));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    internal static string KeyPem(X509Certificate2 certificate) =>
        ((AsymmetricAlgorithm?)certificate.GetRSAPrivateKey() ?? certificate.GetECDsaPrivateKey())!.ExportPkcs8PrivateKeyPem();

    private string Save(string name, string text) => Save(name, Encoding.ASCII.GetBytes(text));

    private string Save(string name, byte[] content)
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllBytes(path, content);
        return path;
    }
}
