using System.Buffers.Text;
using System.Text.Json;

namespace Textile.Core;

/// <summary>Creates unsigned tokens for clients that read claims. Real services reject them.</summary>
public static class FakeToken
{
    public static readonly Guid DefaultTenant = new("00000000-0000-4000-8000-0000000000aa");
    public static readonly Guid DefaultUser = new("00000000-0000-4000-8000-0000000000bb");

    public const string UserName = "developer@textile.invalid";

    public static string Create(Guid tenant, Guid user, DateTimeOffset now)
    {
        var header = Encode(json =>
        {
            json.WriteString("alg", "none");
            json.WriteString("typ", "JWT");
        });
        var payload = Encode(json =>
        {
            json.WriteString("aud", "https://api.fabric.microsoft.com");
            json.WriteString("iss", "textile");
            json.WriteNumber("iat", now.ToUnixTimeSeconds());
            json.WriteNumber("exp", now.AddYears(1).ToUnixTimeSeconds());
            json.WriteString("tid", tenant);
            json.WriteString("oid", user);
            json.WriteString("upn", UserName);
        });
        return $"{header}.{payload}.";
    }

    private static string Encode(Action<Utf8JsonWriter> write)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            write(json);
            json.WriteEndObject();
        }

        return Base64Url.EncodeToString(buffer.ToArray());
    }
}
