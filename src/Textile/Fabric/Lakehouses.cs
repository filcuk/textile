using System.Text.Json;
using System.Text.RegularExpressions;
using Textile.Core;
using Textile.OneLake;

namespace Textile.Fabric;

public sealed record SqlEndpointProperties(string Id, string ConnectionString, string ProvisioningStatus);

public sealed record LakehouseProperties(
    string OneLakeTablesPath, string OneLakeFilesPath, SqlEndpointProperties? SqlEndpointProperties, string? DefaultSchema);

/// <summary>What only lakehouses have. The rest is the same as for other items.</summary>
public static partial class Lakehouses
{
    public const string ItemType = "Lakehouse";
    public const string EndpointType = "SQLEndpoint";
    public const string Format = "LakehouseDefinitionV1";
    public const string MetadataPath = "lakehouse.metadata.json";

    public static LakehouseProperties GetProperties(HttpRequest request, Store store, Item item)
    {
        var root = $"{Paging.BaseUrl(request)}{OneLakeApi.Root}/{item.WorkspaceId}/{item.Id}";
        var endpoint = store.ListChildren(item.Id).FirstOrDefault(child => child.Type == EndpointType);
        return new LakehouseProperties(
            $"{root}/Tables",
            $"{root}/Files",
            // The name can never lead to a real server.
            endpoint is null ? null : new SqlEndpointProperties(endpoint.Id, $"{endpoint.Id}.textile.invalid", "Success"),
            DefaultSchema(store.GetDefinition(item.Id)));
    }

    /// <summary>The default schema of a lakehouse with schemas, or null if it has none.</summary>
    public static string? DefaultSchema(Definition? definition)
    {
        if (definition?.Parts.FirstOrDefault(part => part.Path == MetadataPath) is not { } part)
        {
            return null;
        }

        using var metadata = DefinitionRules.ParseJson(part.Path, part.Content);
        return DefinitionRules.Text(metadata.RootElement, "defaultSchema") is { Length: > 0 } schema ? schema : null;
    }

    /// <summary>Refuses a new definition that would give a lakehouse schemas, or take them away.</summary>
    public static void CheckSchemas(Item item, Definition? current, Definition definition)
    {
        if (item.Type == ItemType && (DefaultSchema(current) is null) != (DefaultSchema(definition) is null))
        {
            throw ApiException.BadRequest("InvalidRequest", "Schemas of a lakehouse can only be enabled when it is created.");
        }
    }

    public static void CheckName(string type, string? name)
    {
        if (type == ItemType && name is not null && !NamePattern().IsMatch(name))
        {
            throw ApiException.BadRequest(
                "InvalidRequest", "The name of a lakehouse must start with a letter, contain only letters, digits and underscores, and have at most 123 characters.");
        }
    }

    /// <summary>Reads the payload that asks for a lakehouse with schemas.</summary>
    public static CheckedDefinition? ReadCreationPayload(JsonElement? payload, DefinitionBody? definition)
    {
        if (payload is not { ValueKind: not JsonValueKind.Null } given)
        {
            return null;
        }

        if (definition is not null)
        {
            throw ApiException.BadRequest("InvalidRequest", "Use either creationPayload or definition, not both.");
        }

        return DefinitionRules.Property(given, "enableSchemas").ValueKind == JsonValueKind.True
            ? new CheckedDefinition(DefaultDefinitions.Lakehouse("dbo"), null, null, [])
            : throw ApiException.BadRequest("InvalidRequest", "creationPayload.enableSchemas must be true.");
    }

    /// <summary>Checks the data of a table maintenance job.</summary>
    public static void CheckMaintenance(JsonElement data)
    {
        if (DefinitionRules.Text(data, "tableName") is not { Length: <= 256 } table || !WordPattern().IsMatch(table))
        {
            throw Invalid("executionData.tableName must consist of at most 256 letters, digits and underscores");
        }

        if (Given(data, "schemaName") && (DefinitionRules.Text(data, "schemaName") is not { Length: <= 128 } schema || !WordPattern().IsMatch(schema)))
        {
            throw Invalid("executionData.schemaName must consist of at most 128 letters, digits and underscores");
        }

        foreach (var name in new[] { "optimizeSettings", "vacuumSettings" })
        {
            if (Given(data, name) && DefinitionRules.Property(data, name).ValueKind != JsonValueKind.Object)
            {
                throw Invalid($"executionData.{name} must be an object");
            }
        }

        var vacuum = DefinitionRules.Property(data, "vacuumSettings");
        if (Given(vacuum, "retentionPeriod")
            && !(DefinitionRules.Text(vacuum, "retentionPeriod") is { } period && PeriodPattern().IsMatch(period)))
        {
            throw Invalid("executionData.vacuumSettings.retentionPeriod must look like d:hh:mm:ss");
        }
    }

    private static bool Given(JsonElement parent, string name) =>
        DefinitionRules.Property(parent, name).ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null);

    private static ApiException Invalid(string reason) => ApiException.BadRequest("InvalidRequest", $"{reason}.");

    [GeneratedRegex(@"\A[A-Za-z][A-Za-z0-9_]{0,122}\z")]
    private static partial Regex NamePattern();

    [GeneratedRegex(@"\A[A-Za-z0-9_]+\z")]
    private static partial Regex WordPattern();

    [GeneratedRegex(@"\A[0-9]+:([01]?[0-9]|2[0-3]):[0-5]?[0-9]:[0-5]?[0-9]\z")]
    private static partial Regex PeriodPattern();
}
