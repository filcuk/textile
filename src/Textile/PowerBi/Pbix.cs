using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using Textile.Core;
using Textile.Fabric;

namespace Textile.PowerBi;

/// <param name="HasModel">Whether the file contains its own data model ("thick").</param>
/// <param name="SemanticModelId">The model a file without one ("thin") connects to.</param>
public sealed record PbixInfo(bool HasModel, string? SemanticModelId);

/// <summary>Tells thick from thin <c>.pbix</c> files. Their contents are otherwise opaque.</summary>
public static partial class Pbix
{
    /// <summary>Definition format of items that came from a <c>.pbix</c>.</summary>
    public const string Format = "PBIX";

    /// <summary>Definition format of items that came from an <c>.xlsx</c>.</summary>
    public const string WorkbookFormat = "XLSX";

    private const int MaxConnectionsBytes = 1024 * 1024;

    public static PbixInfo Read(byte[] content)
    {
        try
        {
            using var archive = new ZipArchive(new MemoryStream(content, writable: false), ZipArchiveMode.Read);
            if (archive.GetEntry("DataModel") is not null)
            {
                return new PbixInfo(true, null);
            }

            if (archive.GetEntry("Connections") is not { Length: <= MaxConnectionsBytes } entry)
            {
                throw Corrupted("it has neither a data model nor a live connection");
            }

            var json = new byte[entry.Length];
            using (var stream = entry.Open())
            {
                stream.ReadExactly(json);
            }

            using var document = DefinitionRules.ParseJson("Connections", json);
            return new PbixInfo(false, FindModelId(document.RootElement)
                ?? throw Corrupted("its live connection does not name a semantic model ID"));
        }
        catch (Exception error) when (error is InvalidDataException or EndOfStreamException)
        {
            throw Corrupted("it is not a valid archive");
        }
    }

    /// <summary>Checks that a file is an Excel workbook.</summary>
    public static void CheckWorkbook(byte[] content)
    {
        try
        {
            using var archive = new ZipArchive(new MemoryStream(content, writable: false), ZipArchiveMode.Read);
            if (archive.GetEntry("xl/workbook.xml") is not null)
            {
                return;
            }
        }
        catch (InvalidDataException)
        {
        }

        throw ApiException.BadRequest("RequestedFileIsEncryptedOrCorrupted", "The .xlsx file is not a valid workbook.");
    }

    private static string? FindModelId(JsonElement root)
    {
        if (DefinitionRules.Property(root, "Connections") is not { ValueKind: JsonValueKind.Array } connections)
        {
            return null;
        }

        foreach (var connection in connections.EnumerateArray())
        {
            var catalog = CatalogPattern().Match(DefinitionRules.Text(connection, "ConnectionString") ?? "");
            if (Guid.TryParse(DefinitionRules.Text(connection, "PbiModelDatabaseName"), out var id)
                || Guid.TryParse(catalog.Groups[1].Value, out id))
            {
                return id.ToString();
            }
        }

        return null;
    }

    private static ApiException Corrupted(string reason) =>
        ApiException.BadRequest("RequestedFileIsEncryptedOrCorrupted", $"The .pbix file cannot be imported: {reason}.");

    [GeneratedRegex(@"(?:initial catalog|semanticmodelid)\s*=\s*""?([0-9a-f-]{36})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CatalogPattern();
}
