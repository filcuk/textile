using System.Text.Json;
using System.Text.Json.Serialization;

namespace Textile.Core;

public sealed record HealthResponse(string Status, string Version);

/// <summary>Source-generated JSON metadata; every serialized type must be listed for AOT.</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(ApiError))]
[JsonSerializable(typeof(HealthResponse))]
public sealed partial class TextileJsonContext : JsonSerializerContext;
