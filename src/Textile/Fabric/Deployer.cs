using Textile.Core;
using Textile.PowerBi;

namespace Textile.Fabric;

/// <summary>Copies items between the workspaces of two stages. Each call takes effect completely or not at all.</summary>
public static class Deployer
{
    private const int MaxItems = 300;
    private const string Model = "SemanticModel";
    private const string Report = "Report";

    /// <summary>Types that Fabric cannot deploy, and ignores.</summary>
    private static readonly string[] NeverDeployed =
    [
        "AzureDatabricksStorage", "CustomStreamConnector", "DigitalTwinBuilderFlow", "ManagedIdentity", "MirroredCatalog",
        "MirroredOneLake", "MirroredWarehouse", "OrgAppAudience", "Playbook", "PostgreSQLDatabase", Lakehouses.EndpointType, "Share",
        "ShareSubscription", "WarehouseSnapshot",
    ];

    /// <summary>One item to deploy, and what it will replace.</summary>
    private sealed record Entry(Item Source, string Folder, Definition Definition, Item? Target, string Difference);

    /// <summary>Checks what can be told from the request alone.</summary>
    public static void Check(DeployRequest body)
    {
        const string Action = "deploying";
        Items.RefuseField(body.Options?.DeploymentPlan, "deploymentPlan", Action);
        Items.RefuseField(body.Options?.ItemOptionsBySourceItemId, "itemOptionsBySourceItemId", Action);
        if (string.IsNullOrEmpty(body.SourceStageId) || string.IsNullOrEmpty(body.TargetStageId))
        {
            throw DeploymentPipelines.Invalid("sourceStageId and targetStageId are required.");
        }

        if (body.Items?.Any(item => string.IsNullOrEmpty(item?.SourceItemId) || string.IsNullOrEmpty(item.ItemType)) == true)
        {
            throw DeploymentPipelines.Invalid("Every entry in items needs a sourceItemId and an itemType.");
        }
    }

    /// <summary>The items of a workspace that deployment pipelines know about.</summary>
    public static List<Item> ListItems(Store store, string workspaceId) =>
        [.. store.ListItems(workspaceId, null, 0, int.MaxValue - 1).Rows.Where(item => !NeverDeployed.Contains(item.Type))];

    public static string RequireWorkspace(DeploymentStage stage) => stage.WorkspaceId
        ?? throw ApiException.BadRequest("WorkspaceNotAssigned", $"No workspace is assigned to the stage '{stage.DisplayName}'.");

    /// <summary>Assigns a workspace, and connects its items with those of the stages beside it.</summary>
    public static void Assign(Store store, DeploymentStage stage, string workspaceId)
    {
        var workspace = store.GetWorkspace(workspaceId);
        if (stage.WorkspaceId is not null)
        {
            throw ApiException.BadRequest("StageAlreadyAssigned", $"The stage '{stage.DisplayName}' already has a workspace. Unassign it first.");
        }

        if (store.FindStage(workspaceId) is not null)
        {
            throw ApiException.BadRequest("WorkspaceAlreadyAssigned", "The workspace is already assigned to a stage of a deployment pipeline.");
        }

        if (workspace.Type != "Workspace")
        {
            throw ApiException.BadRequest("WorkspaceNotSupported", "The specified workspace type doesn't support deployment pipelines.");
        }

        RequireCapacity(store, workspace);
        store.AssignStage(stage, workspaceId);
        PairByName(store, stage with { WorkspaceId = workspaceId });
    }

    /// <summary>Deploys all items of a stage, or the ones that the request names.</summary>
    public static IReadOnlyList<DeploymentStep> Deploy(
        Store store, DeploymentStage source, DeploymentStage target, DeployRequest body, DateTimeOffset now)
    {
        if (Math.Abs(source.Order - target.Order) != 1)
        {
            throw DeploymentPipelines.Invalid("Items can only be deployed to an adjacent stage.");
        }

        var from = store.GetWorkspace(RequireWorkspace(source));
        var capacity = RequireCapacity(store, from);
        var forward = target.Order > source.Order;
        if (!forward && body.Items is { Count: > 0 })
        {
            throw DeploymentPipelines.Invalid("Only all items together can be deployed to a previous stage.");
        }

        if (!forward && target.WorkspaceId is not null && ListItems(store, target.WorkspaceId).Count > 0)
        {
            throw DeploymentPipelines.Invalid("Items can only be deployed to a previous stage while that is empty.");
        }

        var items = Select(store, from.Id, body.Items);
        var to = target.WorkspaceId is null ? CreateWorkspace(store, target, body.CreatedWorkspaceDetails, capacity) : store.GetWorkspace(target.WorkspaceId);
        var targetCapacity = RequireCapacity(store, to);
        if (capacity.Region != targetCapacity.Region && body.Options?.AllowCrossRegionDeployment != true)
        {
            throw ApiException.BadRequest(
                "CrossRegionDeploymentNotAllowed",
                $"The capacities are in the regions {capacity.Region} and {targetCapacity.Region}. Allow it with options.allowCrossRegionDeployment.");
        }

        var entries = Compare(store, source, items, to.Id, forward);
        Apply(store, source, entries, to.Id, forward, now);
        if (target.WorkspaceId is null)
        {
            PairByName(store, target with { WorkspaceId = to.Id });
        }

        return [.. entries.Select(entry => new DeploymentStep(
            entry.Source.Id, entry.Source.DisplayName, entry.Target?.Id, entry.Target?.DisplayName, entry.Source.Type, entry.Difference))];
    }

    private static List<Item> Select(Store store, string workspaceId, IReadOnlyList<ItemToDeploy?>? wanted)
    {
        var all = ListItems(store, workspaceId);
        var items = wanted is not { Count: > 0 }
            ? all
            : wanted.Select(entry =>
            {
                var id = RequestReader.ParseId(entry!.SourceItemId!, "sourceItemId");
                return all.Find(item => item.Id == id && item.Type.Equals(entry.ItemType, StringComparison.OrdinalIgnoreCase))
                    ?? throw ApiException.NotFound("ItemNotFound", $"The {entry.ItemType} {id} was not found in the source stage.");
            }).DistinctBy(item => item.Id).ToList();
        if (items.Count is 0 or > MaxItems)
        {
            throw DeploymentPipelines.Invalid(items.Count == 0
                ? "The source stage has no items to deploy."
                : $"At most {MaxItems} items can be deployed at once, not {items.Count}.");
        }

        // Reports need the new ID of their model.
        return [.. items.OrderBy(item => item.Type == Report ? 2 : item.Type == Model ? 1 : 0)];
    }

    private static Workspace CreateWorkspace(Store store, DeploymentStage stage, NewWorkspaceDetails? details, Capacity capacity)
    {
        if (details is null)
        {
            throw DeploymentPipelines.Invalid($"The stage '{stage.DisplayName}' has no workspace, so createdWorkspaceDetails is required.");
        }

        var workspace = Workspaces.Build(
            null, details.Name, null, "Workspace", string.IsNullOrEmpty(details.CapacityId) ? capacity.Id : details.CapacityId);
        Capacities.RequireActive(store, workspace.CapacityId!);
        store.AddWorkspace(workspace);
        store.AssignStage(stage, workspace.Id);
        return workspace;
    }

    private static Capacity RequireCapacity(Store store, Workspace workspace) => workspace.CapacityId is null
        ? throw ApiException.BadRequest("WorkspaceHasNoCapacityAssigned", $"The workspace '{workspace.DisplayName}' has no capacity assigned.")
        : Capacities.RequireActive(store, workspace.CapacityId);

    /// <summary>Connects items of the same type and name that have no counterpart yet.</summary>
    private static void PairByName(Store store, DeploymentStage stage)
    {
        var items = ListItems(store, stage.WorkspaceId!);
        foreach (var other in store.ListStages(stage.PipelineId).Where(other => Math.Abs(other.Order - stage.Order) == 1 && other.WorkspaceId is not null))
        {
            var next = other.Order > stage.Order;
            var candidates = ListItems(store, other.WorkspaceId!).Where(item => store.FindPairedItem(item.Id, !next) is null)
                .ToDictionary(item => (item.Type, item.DisplayName.ToUpperInvariant()));
            foreach (var item in items.Where(item => store.FindPairedItem(item.Id, next) is null))
            {
                if (candidates.TryGetValue((item.Type, item.DisplayName.ToUpperInvariant()), out var match))
                {
                    AddPair(store, item.Id, match.Id, next);
                }
            }
        }
    }

    private static void AddPair(Store store, string itemId, string otherId, bool otherIsNext) =>
        store.AddItemPair(otherIsNext ? itemId : otherId, otherIsNext ? otherId : itemId);

    /// <summary>Finds what each item replaces, before anything changes.</summary>
    private static List<Entry> Compare(Store store, DeploymentStage source, IReadOnlyList<Item> items, string targetWorkspaceId, bool forward)
    {
        var folders = Folders.ListPaths(store, source.WorkspaceId!);
        var targetFolders = Folders.ListPaths(store, targetWorkspaceId);
        return [.. items.Select(item =>
        {
            var definition = Read(store, item);
            var folder = item.FolderId is null ? "" : folders[item.FolderId];
            var target = store.FindPairedItem(item.Id, forward) is { } id ? store.GetItem(targetWorkspaceId, id) : null;

            // Null if the model will only be created by this deployment.
            var modelId = item.SemanticModelId is null ? null
                : items.Any(other => other.Id == item.SemanticModelId) ? store.FindPairedItem(item.SemanticModelId, forward)
                : FindCounterpart(store, source, item, forward);
            if (target is null)
            {
                return new Entry(item, folder, definition, null, DeploymentStep.New);
            }

            var isSame = item.DisplayName == target.DisplayName
                && item.Description == target.Description
                && folder == (target.FolderId is null ? "" : targetFolders[target.FolderId])
                && modelId == target.SemanticModelId
                && HaveSameContent(store, item, definition, target);
            return new Entry(item, folder, definition, target, isSame ? DeploymentStep.NoDifference : DeploymentStep.Different);
        })];
    }

    private static void Apply(
        Store store, DeploymentStage source, IReadOnlyList<Entry> entries, string workspaceId, bool forward, DateTimeOffset now)
    {
        // Names can move from one item to another, so all old ones are given up first.
        foreach (var target in entries.Where(entry => entry.Target is not null && entry.Target.DisplayName != entry.Source.DisplayName).Select(entry => entry.Target!))
        {
            store.UpdateItem(workspaceId, target.Id, null, $"textile_{Guid.NewGuid():N}", null);
        }

        foreach (var entry in entries)
        {
            var item = entry.Source;
            var id = entry.Target?.Id ?? Guid.NewGuid().ToString();
            if (entry.Difference != DeploymentStep.NoDifference)
            {
                var definition = Prepare(store, source, entry, forward);
                var folder = Folders.Ensure(store, workspaceId, entry.Folder);
                if (entry.Target is null)
                {
                    Definitions.AddItem(
                        store, Items.Build(workspaceId, id, item.Type, item.DisplayName, item.Description, null, folder), definition);
                    AddPair(store, item.Id, id, forward);
                }
                else
                {
                    Lakehouses.CheckSchemas(entry.Target, store.GetDefinition(id), definition.Definition);
                    store.SetDefinition(id, definition.Definition, definition.SemanticModelId, definition.Roles);
                    store.UpdateItem(workspaceId, id, null, item.DisplayName, item.Description);
                    store.MoveItem(workspaceId, id, folder);
                }
            }

            store.SetDeploymentTime(id, now);
        }
    }

    /// <summary>
    /// The definition as the target gets it: a report uses the model of its own stage, and a model brings its
    /// roles, but not their members.
    /// </summary>
    private static CheckedDefinition Prepare(Store store, DeploymentStage source, Entry entry, bool forward)
    {
        var parts = entry.Definition.Parts.ToList();
        if (entry.Source.SemanticModelId is { } old && FindCounterpart(store, source, entry.Source, forward) is var modelId && modelId != old)
        {
            parts = [.. parts.Select(part => part.Path == GitItems.ReportConnection ? part with { Content = Connect(part.Content, modelId) } : part)];
        }

        var definition = DefinitionRules.Check(Kinds.Find(entry.Source.Type)!, parts, entry.Definition.Format);
        return definition with { Platform = null, Roles = [.. definition.Roles.Select(role => role with { Members = [] })] };
    }

    /// <summary>
    /// The model that a report uses after it is deployed. It changes if the model is in the same stage, which can
    /// be the one of another pipeline with as many stages.
    /// </summary>
    private static string FindCounterpart(Store store, DeploymentStage source, Item report, bool forward)
    {
        var modelId = report.SemanticModelId!;
        var stage = store.FindStage(store.FindItem(modelId)!.WorkspaceId);
        return stage is null || stage.Order != source.Order
            || (stage.PipelineId != source.PipelineId && store.ListStages(stage.PipelineId).Count != store.ListStages(source.PipelineId).Count)
            ? modelId
            : store.FindPairedItem(modelId, forward) ?? throw ApiException.BadRequest(
                "MissingDependency",
                $"The semantic model {modelId}, which the report '{report.DisplayName}' uses, is not in the target stage. Deploy it too.");
    }

    private static Definition Read(Store store, Item item)
    {
        var kind = Kinds.Find(item.Type) ?? throw ApiException.NotEmulated($"deploying items of type {item.Type}, such as '{item.DisplayName}'");
        var definition = store.GetDefinition(item.Id) ?? DefaultDefinitions.For(item, kind.DefaultFormat)
            ?? throw ApiException.NotEmulated($"deploying the {item.Type} '{item.DisplayName}', which was seeded without a definition");
        return definition.Format is Pbix.Format or Pbix.WorkbookFormat
            ? throw ApiException.NotEmulated($"deploying the {item.Type} '{item.DisplayName}', which was imported from a file")
            : definition;
    }

    /// <summary>Compares contents. Which model a report uses is compared elsewhere.</summary>
    private static bool HaveSameContent(Store store, Item source, Definition definition, Item target)
    {
        var other = store.GetDefinition(target.Id) ?? DefaultDefinitions.For(target, Kinds.Find(target.Type)!.DefaultFormat);
        if (other?.Format != definition.Format)
        {
            try
            {
                definition = Definitions.Read(store, source, null);
                other = Definitions.Read(store, target, null);
            }
            catch (ApiException)
            {
                // One of them cannot be converted, so they are not known to be the same.
                return false;
            }
        }

        var files = ToFiles(definition);
        var otherFiles = ToFiles(other!);
        return files.Count == otherFiles.Count
            && files.All(file => GitItems.AreEquivalent(file.Key, file.Value, otherFiles.GetValueOrDefault(file.Key)));
    }

    private static Dictionary<string, GitFile> ToFiles(Definition definition) => definition.Parts.ToDictionary(
        part => part.Path,
        part => GitFile.Of(part.Path == GitItems.ReportConnection ? Connect(part.Content, Guid.Empty.ToString()) : part.Content));

    private static byte[] Connect(byte[] content, string modelId) =>
        GitItems.Connect(content, "byConnection", "connectionString", $"semanticmodelid={modelId}");
}
