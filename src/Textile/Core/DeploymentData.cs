namespace Textile.Core;

public sealed record DeploymentPipeline(string Id, string DisplayName, string Description);

/// <summary>A stage of a deployment pipeline.</summary>
/// <param name="Order">The position in the pipeline, from 0.</param>
/// <param name="WorkspaceId">Null while no workspace is assigned.</param>
public sealed record DeploymentStage(
    string Id, string PipelineId, int Order, string DisplayName, string Description, bool IsPublic, string? WorkspaceId = null);

/// <summary>What a deployment does with one item.</summary>
/// <param name="TargetId">The item that is overwritten; null if a new one is created.</param>
/// <param name="Difference">How the two items differed before.</param>
public sealed record DeploymentStep(
    string SourceId, string SourceName, string? TargetId, string? TargetName, string ItemType, string Difference)
{
    public const string New = "New";
    public const string Different = "Different";
    public const string NoDifference = "NoDifference";
}

/// <summary>An entry in the history of a pipeline. Its status follows from the clock.</summary>
public sealed record Deployment(
    string Id, string PipelineId, string SourceStageId, string TargetStageId, string? Note, DateTimeOffset CreatedAt,
    DateTimeOffset CompletesAt, Failure? Failure, IReadOnlyList<DeploymentStep> Steps);
