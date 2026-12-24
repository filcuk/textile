using System.Collections.Frozen;

namespace Textile;

/// <summary>A Fabric item kind textile emulates through a typed URL collection.</summary>
/// <param name="ItemType">Value of the <c>type</c> property.</param>
/// <param name="Collection">URL segment under a workspace.</param>
/// <param name="RequiresDefinition">Whether creation without a definition is rejected.</param>
public sealed record Kind(string ItemType, string Collection, bool RequiresDefinition = false);

public static class Kinds
{
    public static IReadOnlyList<Kind> All { get; } =
    [
        new("DataPipeline", "dataPipelines"),
        new("Dataflow", "dataflows"),
        new("Environment", "environments"),
        new("Notebook", "notebooks"),
        new("OrgApp", "orgApps"),
        new("Report", "reports", RequiresDefinition: true),
        new("SemanticModel", "semanticModels", RequiresDefinition: true),
        new("UserDataFunction", "userDataFunctions"),
        new("VariableLibrary", "variableLibraries"),
    ];

    private static readonly FrozenDictionary<string, Kind> ByType =
        All.ToFrozenDictionary(kind => kind.ItemType, StringComparer.OrdinalIgnoreCase);

    /// <summary>Every item type in Microsoft's published ItemType enum (spec commit 13c6764).</summary>
    private static readonly FrozenSet<string> ItemTypes = new[]
    {
        "Dashboard", "Report", "SemanticModel", "PaginatedReport", "Datamart", "Lakehouse", "Eventhouse",
        "Environment", "KQLDatabase", "KQLQueryset", "KQLDashboard", "DataPipeline", "Notebook",
        "SparkJobDefinition", "MLExperiment", "MLModel", "Warehouse", "Eventstream", "SQLEndpoint",
        "MirroredWarehouse", "MirroredDatabase", "Reflex", "GraphQLApi", "MountedDataFactory", "SQLDatabase",
        "CopyJob", "VariableLibrary", "Dataflow", "ApacheAirflowJob", "WarehouseSnapshot", "DigitalTwinBuilder",
        "DigitalTwinBuilderFlow", "MirroredAzureDatabricksCatalog", "Map", "AnomalyDetector", "UserDataFunction",
        "GraphModel", "GraphQuerySet", "SnowflakeDatabase", "OperationsAgent", "CosmosDBDatabase", "Ontology",
        "EventSchemaSet", "DataAgent", "MirroredCatalog", "PolicySet", "ManagedIdentity", "AppBackend", "OrgApp",
        "OrgAppAudience", "DataBuildToolJob", "AzureDatabricksStorage", "Plan", "Monitoring", "DeploymentPlan",
        "ShareSubscription", "Share", "Playbook", "MirroredOneLake", "PostgreSQLDatabase", "CustomStreamConnector",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static Kind? Find(string itemType) => ByType.GetValueOrDefault(itemType);

    /// <summary>Returns the canonical spelling of a known item type, or null.</summary>
    public static string? CanonicalType(string? itemType) =>
        itemType is not null && ItemTypes.TryGetValue(itemType, out var canonical) ? canonical : null;
}
