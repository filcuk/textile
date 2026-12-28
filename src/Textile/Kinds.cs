using System.Collections.Frozen;

namespace Textile;

/// <summary>A job an item kind can run.</summary>
/// <param name="Name">Name reported on job instances.</param>
/// <param name="Alias">Another accepted name.</param>
public sealed record JobType(string Name, string? Alias = null)
{
    /// <summary>Whether a run is skipped (<c>Deduped</c>) while another of the same type is in progress.</summary>
    public bool SkipIfRunning { get; init; }

    /// <summary>Whether a request may carry a <c>parameters</c> list.</summary>
    public bool TakesParameters { get; init; }
}

/// <summary>A Fabric item kind textile emulates through a typed URL collection.</summary>
/// <param name="ItemType">Value of the <c>type</c> property.</param>
/// <param name="Collection">URL segment under a workspace.</param>
/// <param name="RequiredParts">Definition parts that must always be present.</param>
public sealed record Kind(string ItemType, string Collection, params IReadOnlyList<string> RequiredParts)
{
    /// <summary>Whether creation without a definition is rejected.</summary>
    public bool RequiresDefinition { get; init; }

    /// <summary>Known definition formats; empty when the kind has only one.</summary>
    public IReadOnlyList<string> Formats { get; init; } = [];

    /// <summary>Format returned when none is requested; null returns whatever is stored.</summary>
    public string? DefaultFormat { get; init; }

    public IReadOnlyList<JobType> JobTypes { get; init; } = [];
}

public static class Kinds
{
    public static IReadOnlyList<Kind> All { get; } =
    [
        new("DataPipeline", "dataPipelines", "pipeline-content.json")
        {
            JobTypes = [new("Pipeline", "Execute") { TakesParameters = true }],
        },
        new("Dataflow", "dataflows", "queryMetadata.json", "mashup.pq")
        {
            JobTypes =
            [
                new("Refresh", "Execute") { SkipIfRunning = true },
                new("ApplyChanges") { SkipIfRunning = true },
                new("Publish") { SkipIfRunning = true },
            ],
        },
        new("Environment", "environments"),
        new("Lakehouse", "lakehouses", "lakehouse.metadata.json")
        {
            Formats = ["LakehouseDefinitionV1"],
            DefaultFormat = "LakehouseDefinitionV1",
            JobTypes = [new("TableMaintenance")],
        },
        new("Notebook", "notebooks")
        {
            Formats = ["ipynb", "fabricGitSource"],
            DefaultFormat = "fabricGitSource",
            JobTypes = [new("RunNotebook", "Execute") { TakesParameters = true }],
        },
        new("OrgApp", "orgApps", "definition.json"),
        new("Report", "reports", "definition.pbir")
        {
            RequiresDefinition = true,
            Formats = ["PBIR", "PBIR-Legacy"],
        },
        new("SemanticModel", "semanticModels", "definition.pbism")
        {
            RequiresDefinition = true,
            Formats = ["TMDL", "TMSL"],
            DefaultFormat = "TMDL",
        },
        new("UserDataFunction", "userDataFunctions", "definition.json", "function_app.py", "resources/functions.json"),
        new("VariableLibrary", "variableLibraries", "variables.json", "settings.json"),
    ];

    /// <summary>Store-only type of Gen1 dataflows, which exist in Power BI but are not Fabric items.</summary>
    public const string Gen1Dataflow = "DataflowGen1";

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
