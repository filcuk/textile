using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Textile.Core;

/// <summary>A certificate for HTTPS, and the ones between it and its authority.</summary>
public sealed record ServerCertificate(X509Certificate2 Certificate, X509Certificate2Collection Chain);

/// <summary>Serves the same API over HTTPS, for clients that refuse to send tokens over plain HTTP.</summary>
public static class Https
{
    /// <summary>Adds an address. Without a certificate, the development certificate of .NET is used.</summary>
    public static void ListenHttps(this WebApplicationBuilder builder, IPAddress address, int port, ServerCertificate? certificate)
    {
        builder.WebHost.UseKestrelHttpsConfiguration();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(address, port, listen =>
        {
            if (certificate is not null)
            {
                listen.UseHttps(https =>
                {
                    https.ServerCertificate = certificate.Certificate;
                    https.ServerCertificateChain = certificate.Chain;
                });
                return;
            }

            try
            {
                listen.UseHttps();
            }
            catch (InvalidOperationException error)
            {
                throw new InvalidDataException(
                    "There is no valid .NET development certificate. Run 'dotnet dev-certs https --trust', or use --certificate.", error);
            }
        }));
    }

    /// <summary>Reads a PEM or PFX file. The key of a PEM certificate may be in a file of its own.</summary>
    public static ServerCertificate Load(string path, string? keyPath, string? password)
    {
        try
        {
            return File.ReadAllText(path).Contains("-----BEGIN ", StringComparison.Ordinal)
                ? LoadPem(path, keyPath ?? path, password)
                : LoadPfx(path, keyPath, password);
        }
        catch (Exception error) when (error is CryptographicException or ArgumentException)
        {
            throw new InvalidDataException($"The certificate '{path}' cannot be used: {error.Message}", error);
        }
    }

    private static ServerCertificate LoadPem(string path, string keyPath, string? password)
    {
        var encrypted = File.ReadAllText(keyPath).Contains("-----BEGIN ENCRYPTED PRIVATE KEY-----", StringComparison.Ordinal);
        using var certificate = encrypted
            ? X509Certificate2.CreateFromEncryptedPemFile(path, password, keyPath)
            : X509Certificate2.CreateFromPemFile(path, keyPath);

        var chain = new X509Certificate2Collection();
        chain.ImportFromPemFile(path);
        chain.RemoveAt(0);

        // Windows cannot serve HTTPS with a key that only exists in memory.
        return new ServerCertificate(
            X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pkcs12), null), chain);
    }

    private static ServerCertificate LoadPfx(string path, string? keyPath, string? password)
    {
        if (keyPath is not null)
        {
            throw new ArgumentException("only a PEM certificate can have its key in another file.");
        }

        var chain = X509CertificateLoader.LoadPkcs12CollectionFromFile(path, password);
        var certificate = chain.FirstOrDefault(entry => entry.HasPrivateKey)
            ?? throw new ArgumentException("the file has no private key.");
        chain.Remove(certificate);
        return new ServerCertificate(certificate, chain);
    }
}
