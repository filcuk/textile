using System.Text.Json;
using System.Text.RegularExpressions;
using Textile.Core;

namespace Textile.Fabric;

public sealed record DefinitionPartBody(string? Path, string? Payload, string? PayloadType);

public sealed record DefinitionBody(string? Format, IReadOnlyList<DefinitionPartBody>? Parts);

public sealed record PlatformMetadata(string? DisplayName, string? Description, string? LogicalId);

/// <param name="Definition">Decoded parts, without <c>.platform</c>.</param>
/// <param name="Platform">Contents of the <c>.platform</c> part, if one was sent.</param>
/// <param name="SemanticModelId">The model a report is bound to.</param>
/// <param name="Roles">The roles of a semantic model.</param>
public sealed record CheckedDefinition(
    Definition Definition, PlatformMetadata? Platform, string? SemanticModelId, IReadOnlyList<Role> Roles);

/// <summary>Structural checks per item kind. Contents are otherwise stored as sent.</summary>
public static partial class DefinitionRules
{
    public const string PlatformPath = ".platform";
    public const string PayloadType = "InlineBase64";
    private const long MaxTotalBytes = 128L * 1024 * 1024;

    private static readonly string[] JsonExtensions =
        [".json", ".pbir", ".pbism", ".bim", ".ipynb", ".platform", ".schedules"];

    public static CheckedDefinition Check(Kind kind, DefinitionBody body) => Check(kind, Decode(body.Parts), NormalizeFormat(body.Format));

    /// <param name="requested">The format that the caller named, if any.</param>
    public static CheckedDefinition Check(Kind kind, List<DefinitionPart> parts, string? requested = null)
    {
        foreach (var part in parts.Where(part => IsJson(part.Path)))
        {
            ParseJson(part.Path, part.Content).Dispose();
        }

        var platform = parts.Find(part => part.Path == PlatformPath);
        if (platform is not null)
        {
            parts.Remove(platform);
        }

        if (parts.Count == 0)
        {
            throw Corrupted("the definition has no content parts");
        }

        foreach (var part in kind.RequiredParts)
        {
            Require(parts, part);
        }

        var format = kind.ItemType switch
        {
            "Notebook" => NotebookFormat(parts),
            Lakehouses.ItemType => LakehouseFormat(parts),
            "SemanticModel" => ExclusiveFormat(parts, "TMDL", "TMSL", "model.bim"),
            "Report" => ExclusiveFormat(parts, "PBIR", "PBIR-Legacy", "report.json"),
            _ => null,
        };
        if (requested is not null && kind.Formats.Count > 0
            && !string.Equals(ResolveFormat(kind, requested), format, StringComparison.Ordinal))
        {
            throw Corrupted($"the parts are in {format} format, not '{requested}'");
        }

        return new CheckedDefinition(
            new Definition(format ?? requested, parts),
            platform is null ? null : ReadPlatform(platform, kind),
            kind.ItemType == "Report" ? ReadSemanticModelId(Require(parts, "definition.pbir")) : null,
            kind.ItemType == "SemanticModel" ? ModelRoles.Read(parts) : []);
    }

    /// <summary>Checks a requested format name and returns its canonical spelling, or null if none was given.</summary>
    public static string? ResolveFormat(Kind kind, string? requested)
    {
        requested = NormalizeFormat(requested);
        if (requested is null)
        {
            return null;
        }

        if (kind.Formats.Count == 0)
        {
            throw ApiException.NotEmulated($"definition formats for {kind.ItemType}");
        }

        // Semantic model formats are documented as case-sensitive.
        var comparison = kind.ItemType == "SemanticModel" ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return kind.Formats.FirstOrDefault(format => format.Equals(requested, comparison))
            ?? throw ApiException.BadRequest(
                "InvalidParameter", $"'{requested}' is not a {kind.ItemType} format. Use {string.Join(" or ", kind.Formats)}.");
    }

    public static DefinitionPart BuildPlatform(Item item)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true, NewLine = "\n" }))
        {
            json.WriteStartObject();
            json.WriteString("$schema", "https://developer.microsoft.com/json-schemas/fabric/gitIntegration/platformProperties/2.0.0/schema.json");
            json.WriteStartObject("metadata");
            json.WriteString("type", item.Type);
            json.WriteString("displayName", item.DisplayName);
            if (item.Description.Length > 0)
            {
                json.WriteString("description", item.Description);
            }

            json.WriteEndObject();
            json.WriteStartObject("config");
            json.WriteString("version", "2.0");
            json.WriteString("logicalId", item.LogicalId ?? Guid.Empty.ToString());
            json.WriteEndObject();
            json.WriteEndObject();
        }

        return new DefinitionPart(PlatformPath, buffer.ToArray());
    }

    // The documentation's own Environment example sends the string "null".
    private static string? NormalizeFormat(string? format) =>
        string.IsNullOrWhiteSpace(format) || format == "null" ? null : format;

    private static List<DefinitionPart> Decode(IReadOnlyList<DefinitionPartBody>? bodies)
    {
        var parts = new List<DefinitionPart>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var body in bodies ?? [])
        {
            // The documentation shows some paths with backslashes.
            var path = body?.Path?.Replace('\\', '/') ?? "";
            if (path.Split('/').Any(segment => segment.Trim() is "" or "." or ".."))
            {
                throw Corrupted($"'{body?.Path}' is not a valid part path");
            }

            if (!seen.Add(path))
            {
                throw Corrupted($"part '{path}' appears more than once");
            }

            if (body!.PayloadType != PayloadType)
            {
                throw Corrupted($"part '{path}' must use payloadType {PayloadType}");
            }

            byte[] content;
            try
            {
                content = Convert.FromBase64String(body.Payload ?? throw Corrupted($"part '{path}' has no payload"));
            }
            catch (FormatException)
            {
                throw Corrupted($"the payload of part '{path}' is not valid Base64");
            }

            total += content.Length;
            if (total > MaxTotalBytes)
            {
                throw Corrupted("the definition exceeds 128 MB");
            }

            parts.Add(new DefinitionPart(path, content));
        }

        return parts;
    }

    private static DefinitionPart Require(List<DefinitionPart> parts, string path) =>
        parts.Find(part => part.Path == path) ?? throw Corrupted($"required part '{path}' is missing");

    private static string LakehouseFormat(List<DefinitionPart> parts)
    {
        using var metadata = ParseJson(Lakehouses.MetadataPath, Require(parts, Lakehouses.MetadataPath).Content);
        return metadata.RootElement.ValueKind == JsonValueKind.Object
            && Property(metadata.RootElement, "defaultSchema").ValueKind is JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.String
            ? Lakehouses.Format
            : throw Corrupted($"{Lakehouses.MetadataPath} must be an object, and defaultSchema a text");
    }

    private static string NotebookFormat(List<DefinitionPart> parts)
    {
        var notebooks = parts.Count(NotebookFormats.IsIpynb);
        var sources = parts.Count(NotebookFormats.IsSource);
        return (notebooks, sources) switch
        {
            (1, 0) => NotebookFormats.Ipynb,
            (0, 1) => NotebookFormats.Source,
            _ => throw Corrupted("a notebook needs exactly one .ipynb or notebook-content part"),
        };
    }

    private static string ExclusiveFormat(List<DefinitionPart> parts, string folderFormat, string fileFormat, string file)
    {
        var hasFile = parts.Exists(part => part.Path == file);
        var hasFolder = parts.Exists(part => part.Path.StartsWith("definition/", StringComparison.Ordinal));
        return (hasFolder, hasFile) switch
        {
            (true, false) => folderFormat,
            (false, true) => fileFormat,
            _ => throw Corrupted($"provide either a definition/ folder ({folderFormat}) or {file} ({fileFormat})"),
        };
    }

    private static PlatformMetadata ReadPlatform(DefinitionPart part, Kind kind)
    {
        using var document = ParseJson(part.Path, part.Content);
        var metadata = Property(document.RootElement, "metadata");
        if (Text(metadata, "type") is { } type && !type.Equals(kind.ItemType, StringComparison.OrdinalIgnoreCase))
        {
            throw Corrupted($"'.platform' describes a {type}, not a {kind.ItemType}");
        }

        var logicalId = Text(Property(document.RootElement, "config"), "logicalId");
        return new PlatformMetadata(
            Text(metadata, "displayName"),
            Text(metadata, "description"),
            Guid.TryParse(logicalId, out var id) && id != Guid.Empty ? id.ToString() : null);
    }

    private static string ReadSemanticModelId(DefinitionPart part) => FindSemanticModelId(part)
        ?? throw Corrupted("'definition.pbir' must reference a semantic model ID through byConnection");

    /// <summary>The ID of the model that a report is connected to, or null if it names none.</summary>
    public static string? FindSemanticModelId(DefinitionPart part)
    {
        using var document = ParseJson(part.Path, part.Content);
        var connection = Property(Property(document.RootElement, "datasetReference"), "byConnection");
        var match = SemanticModelIdPattern().Match(Text(connection, "connectionString") ?? "");
        var candidate = match.Success ? match.Groups[1].Value : Text(connection, "pbiModelDatabaseName");
        return Guid.TryParse(candidate, out var id)
            ? id.ToString()
            : null;
    }

    public static bool IsJson(string path) =>
        JsonExtensions.Any(extension => path.EndsWith(extension, StringComparison.OrdinalIgnoreCase));

    public static JsonDocument ParseJson(string path, byte[] content)
    {
        var memory = content.AsMemory();
        if (memory.Span.StartsWith("\uFEFF"u8))
        {
            memory = memory[3..];
        }

        try
        {
            return JsonDocument.Parse(memory);
        }
        catch (JsonException)
        {
            throw Corrupted($"part '{path}' is not valid JSON");
        }
    }

    public static JsonElement Property(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var value) ? value : default;

    public static string? Text(JsonElement parent, string name) =>
        Property(parent, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    public static ApiException Corrupted(string reason) =>
        ApiException.BadRequest("CorruptedPayload", $"The provided payload is corrupted: {reason}.");

    [GeneratedRegex(@"semanticmodelid\s*=\s*([0-9a-f-]{36})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SemanticModelIdPattern();
}
