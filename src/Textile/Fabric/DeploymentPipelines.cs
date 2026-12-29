using System.Globalization;
using System.Text.Json;
using Textile.Core;

namespace Textile.Fabric;

public sealed record DeploymentStageRequest(string? DisplayName, string? Description, bool? IsPublic);

public sealed record CreateDeploymentPipelineRequest(
    string? DisplayName, string? Description, IReadOnlyList<DeploymentStageRequest?>? Stages);

public sealed record AssignWorkspaceRequest(string? WorkspaceId);

public sealed record NewWorkspaceDetails(string? Name, string? CapacityId);

public sealed record ItemToDeploy(string? SourceItemId, string? ItemType);

public sealed record DeploymentOptions(
    bool? AllowCrossRegionDeployment, JsonElement? ItemOptionsBySourceItemId, JsonElement? DeploymentPlan);

public sealed record DeployRequest(
    string? SourceStageId, string? TargetStageId, NewWorkspaceDetails? CreatedWorkspaceDetails, string? Note,
    IReadOnlyList<ItemToDeploy?>? Items, DeploymentOptions? Options);

public sealed record DeploymentStageResponse(
    string Id, int Order, string DisplayName, string Description, string? WorkspaceId, string? WorkspaceName, bool IsPublic)
{
    public static DeploymentStageResponse From(Store store, DeploymentStage stage) => new(
        stage.Id, stage.Order, stage.DisplayName, stage.Description, stage.WorkspaceId,
        stage.WorkspaceId is null ? null : store.GetWorkspace(stage.WorkspaceId).DisplayName, stage.IsPublic);
}

public sealed record DeploymentStageList(
    IReadOnlyList<DeploymentStageResponse> Value, string? ContinuationToken, string? ContinuationUri);

/// <param name="Stages">Missing in lists.</param>
public sealed record DeploymentPipelineResponse(
    string Id, string DisplayName, string Description, IReadOnlyList<DeploymentStageResponse>? Stages)
{
    public static DeploymentPipelineResponse From(DeploymentPipeline pipeline) =>
        new(pipeline.Id, pipeline.DisplayName, pipeline.Description, null);

    public static DeploymentPipelineResponse WithStages(Store store, string id) => From(store.GetPipeline(id)) with
    {
        Stages = [.. store.ListStages(id).Select(stage => DeploymentStageResponse.From(store, stage))],
    };
}

public sealed record DeploymentPipelineList(
    IReadOnlyList<DeploymentPipelineResponse> Value, string? ContinuationToken, string? ContinuationUri);

public sealed record DeploymentStageItem(
    string ItemId, string ItemDisplayName, string ItemType, string? SourceItemId, string? TargetItemId, string? LastDeploymentTime);

public sealed record DeploymentStageItemList(
    IReadOnlyList<DeploymentStageItem> Value, string? ContinuationToken, string? ContinuationUri);

public sealed record DeploymentPrincipal(string Id, string Type);

public sealed record DeploymentRoleAssignment(string Id, DeploymentPrincipal Principal, string Role)
{
    // As for workspaces, Microsoft's examples use the ID of the principal for the assignment too.
    public static DeploymentRoleAssignment From(WorkspaceRole role) =>
        new(role.PrincipalId, new DeploymentPrincipal(role.PrincipalId, role.PrincipalType), role.Role);
}

public sealed record DeploymentRoleAssignmentList(
    IReadOnlyList<DeploymentRoleAssignment> Value, string? ContinuationToken, string? ContinuationUri);

public sealed record DeploymentNote(string Content);

public sealed record DeploymentDifferences(int NewItemsCount, int DifferentItemsCount, int NoDifferenceItemsCount);

public sealed record DeployedItem(
    string SourceItemId, string SourceItemDisplayName, string? TargetItemId, string? TargetItemDisplayName, string ItemType);

public sealed record DeploymentStepResponse(
    int Index, string Description, string Status, string PreDeploymentDiffState, DeployedItem SourceAndTarget, ApiError? Error);

public sealed record DeploymentExecutionPlan(IReadOnlyList<DeploymentStepResponse> Steps);

/// <param name="ExecutionPlan">Missing in lists.</param>
public sealed record DeploymentResponse(
    string Id, string Type, string Status, string LastUpdatedTime, string ExecutionStartTime, string? ExecutionEndTime,
    string SourceStageId, string TargetStageId, DeploymentExecutionPlan? ExecutionPlan, DeploymentNote? Note,
    DeploymentDifferences PreDeploymentDiffInformation, DeploymentPrincipal PerformedBy);

public sealed record DeploymentList(IReadOnlyList<DeploymentResponse> Value, string? ContinuationToken, string? ContinuationUri);

/// <summary>Deployment pipelines: their stages, roles and history. <see cref="Deployer"/> moves the items.</summary>
public static class DeploymentPipelines
{
    private const int MinStages = 2;
    private const int MaxStages = 10;
    private const int MaxText = 1024;
    private const string NotStarted = "NotStarted";
    private const string Running = "Running";
    private const string Succeeded = "Succeeded";
    private const string Failed = "Failed";

    public static void MapDeploymentPipelines(this IEndpointRouteBuilder routes)
    {
        const string List = "/v1/deploymentPipelines";
        const string Single = $"{List}/{{deploymentPipelineId}}";

        routes.MapGet(List, (HttpRequest request, Store store, TextileOptions options) =>
        {
            var page = store.ListPipelines(Paging.ReadPosition(request), options.PageSize);
            var token = Paging.Token(page.Next);
            return Results.Ok(new DeploymentPipelineList(
                [.. page.Rows.Select(DeploymentPipelineResponse.From)], token, Paging.Uri(request, token)));
        });

        routes.MapPost(List, async (HttpRequest request, Store store) =>
        {
            var body = await request.ReadBodyAsync(TextileJsonContext.Default.CreateDeploymentPipelineRequest);
            var pipeline = new DeploymentPipeline(
                Guid.NewGuid().ToString(), RequestReader.RequireName(body.DisplayName), ReadDescription(body.Description));
            if (body.Stages is not { Count: >= MinStages and <= MaxStages })
            {
                throw Invalid($"A deployment pipeline must have {MinStages} to {MaxStages} stages.");
            }

            store.AddPipeline(pipeline, [.. body.Stages.Select((stage, order) => new DeploymentStage(
                Guid.NewGuid().ToString(), pipeline.Id, order, RequestReader.RequireName(stage?.DisplayName),
                ReadDescription(stage?.Description), stage?.IsPublic ?? false))]);
            return Results.Json(
                DeploymentPipelineResponse.WithStages(store, pipeline.Id), TextileJsonContext.Default.DeploymentPipelineResponse,
                statusCode: 201);
        });

        routes.MapGet(Single, (string deploymentPipelineId, Store store) =>
            Results.Ok(DeploymentPipelineResponse.WithStages(store, ParsePipeline(deploymentPipelineId))));

        routes.MapPatch(Single, async (string deploymentPipelineId, HttpRequest request, Store store) =>
        {
            var body = await request.ReadBodyAsync(TextileJsonContext.Default.UpdateRequest);
            Workspaces.ValidateUpdate(body, MaxText);
            var id = ParsePipeline(deploymentPipelineId);
            store.InTransaction(() =>
            {
                var current = store.GetPipeline(id);
                store.UpdatePipeline(current with
                {
                    DisplayName = body.DisplayName ?? current.DisplayName,
                    Description = body.Description ?? current.Description,
                });
            });
            return Results.Ok(DeploymentPipelineResponse.WithStages(store, id));
        });

        routes.MapDelete(Single, (string deploymentPipelineId, Store store, TextileClock clock) =>
        {
            var id = ParsePipeline(deploymentPipelineId);
            store.InTransaction(() =>
            {
                store.GetPipeline(id);
                RefuseWhileDeploying(store, id, clock.GetUtcNow());
                store.DeletePipeline(id);
            });
            return Results.Ok();
        });

        MapRoles(routes, $"{Single}/roleAssignments");
        MapStages(routes, $"{Single}/stages");
        MapDeployments(routes, Single);
    }

    /// <summary>A deployment with all its steps.</summary>
    public static DeploymentResponse Describe(Store store, string pipelineId, string id, DateTimeOffset now)
    {
        var deployment = store.GetDeployment(pipelineId, id);
        return Render(deployment, now) with
        {
            ExecutionPlan = new DeploymentExecutionPlan([.. deployment.Steps.Select((step, index) => new DeploymentStepResponse(
                index, DescribeStep(step.ItemType), StepStatus(deployment, index, now), step.Difference,
                new DeployedItem(step.SourceId, step.SourceName, step.TargetId, step.TargetName, step.ItemType),
                StepStatus(deployment, index, now) == Failed
                    ? new ApiError(deployment.Id, deployment.Failure!.Code, deployment.Failure.Message)
                    : null))]),
        };
    }

    public static ApiException Invalid(string message) => ApiException.BadRequest("InvalidRequest", message);

    private static void MapRoles(IEndpointRouteBuilder routes, string list)
    {
        routes.MapGet(list, (string deploymentPipelineId, HttpRequest request, Store store, TextileOptions options) =>
        {
            var page = store.ListPipelineRoles(ParsePipeline(deploymentPipelineId), Paging.ReadPosition(request), options.PageSize);
            var token = Paging.Token(page.Next);
            return Results.Ok(new DeploymentRoleAssignmentList(
                [.. page.Rows.Select(DeploymentRoleAssignment.From)], token, Paging.Uri(request, token)));
        });

        routes.MapPost(list, async (string deploymentPipelineId, HttpRequest request, Store store) =>
        {
            var id = ParsePipeline(deploymentPipelineId);
            var role = RoleAssignments.ReadPipelineRole(await request.ReadBodyAsync(TextileJsonContext.Default.RoleAssignmentRequest));
            store.InTransaction(() =>
            {
                store.GetPipeline(id);
                if (!store.AddPipelineRole(id, role))
                {
                    throw ApiException.Conflict(
                        "PrincipalAlreadyHasRole", $"Principal {role.PrincipalId} already has a role in the deployment pipeline.");
                }
            });
            return Results.Ok(DeploymentRoleAssignment.From(role));
        });

        routes.MapDelete($"{list}/{{principalId}}", (string deploymentPipelineId, string principalId, Store store) =>
        {
            var id = ParsePipeline(deploymentPipelineId);
            var principal = RequestReader.ParseId(principalId, "principalId");
            store.InTransaction(() =>
            {
                var roles = store.ListPipelineRoles(id, 0, int.MaxValue - 1).Rows;
                if (!roles.Any(role => role.PrincipalId == principal))
                {
                    throw ApiException.NotFound("RoleAssignmentNotFound", $"Role assignment {principal} was not found.");
                }

                if (roles.Count == 1)
                {
                    throw Invalid("The role assignment of the last admin cannot be deleted.");
                }

                store.DeletePipelineRole(id, principal);
            });
            return Results.Ok();
        });
    }

    private static void MapStages(IEndpointRouteBuilder routes, string list)
    {
        var single = $"{list}/{{stageId}}";

        routes.MapGet(list, (string deploymentPipelineId, HttpRequest request, Store store, TextileOptions options) =>
        {
            var page = store.ListStages(ParsePipeline(deploymentPipelineId), Paging.ReadPosition(request), options.PageSize);
            var token = Paging.Token(page.Next);
            return Results.Ok(new DeploymentStageList(
                [.. page.Rows.Select(stage => DeploymentStageResponse.From(store, stage))], token, Paging.Uri(request, token)));
        });

        routes.MapGet(single, (string deploymentPipelineId, string stageId, Store store) =>
            Results.Ok(DeploymentStageResponse.From(store, FindStage(store, deploymentPipelineId, stageId))));

        routes.MapPatch(single, async (string deploymentPipelineId, string stageId, HttpRequest request, Store store) =>
        {
            var body = await request.ReadBodyAsync(TextileJsonContext.Default.DeploymentStageRequest);
            var name = RequestReader.RequireName(body.DisplayName);
            var description = body.Description is null ? null : ReadDescription(body.Description);
            DeploymentStage? updated = null;
            store.InTransaction(() =>
            {
                var current = FindStage(store, deploymentPipelineId, stageId);
                updated = current with
                {
                    DisplayName = name,
                    Description = description ?? current.Description,
                    IsPublic = body.IsPublic ?? current.IsPublic,
                };
                store.UpdateStage(updated);
            });
            return Results.Ok(DeploymentStageResponse.From(store, updated!));
        });

        routes.MapGet($"{single}/items", (
            string deploymentPipelineId, string stageId, HttpRequest request, Store store, TextileOptions options) =>
        {
            var stage = FindStage(store, deploymentPipelineId, stageId);
            var workspaceId = Deployer.RequireWorkspace(stage);
            var after = Paging.ReadPosition(request);
            var items = Deployer.ListItems(store, workspaceId);
            var rows = items.Skip((int)Math.Min(after, items.Count)).Take(options.PageSize).ToList();
            var token = Paging.Token(after + rows.Count < items.Count ? after + rows.Count : null);
            return Results.Ok(new DeploymentStageItemList(
                [.. rows.Select(item => new DeploymentStageItem(
                    item.Id, item.DisplayName, item.Type, store.FindPairedItem(item.Id, next: false), store.FindPairedItem(item.Id, next: true),
                    store.FindDeploymentTime(item.Id) is { } time ? FormatTime(time) : null))],
                token, Paging.Uri(request, token)));
        });

        routes.MapPost($"{single}/assignWorkspace", async (
            string deploymentPipelineId, string stageId, HttpRequest request, Store store, TextileClock clock) =>
        {
            var body = await request.ReadBodyAsync(TextileJsonContext.Default.AssignWorkspaceRequest);
            if (string.IsNullOrEmpty(body.WorkspaceId))
            {
                throw Invalid("workspaceId is required.");
            }

            var workspaceId = RequestReader.ParseId(body.WorkspaceId, "workspaceId");
            store.InTransaction(() =>
            {
                var stage = FindStage(store, deploymentPipelineId, stageId);
                RefuseWhileDeploying(store, stage.PipelineId, clock.GetUtcNow());
                Deployer.Assign(store, stage, workspaceId);
            });
            return Results.Ok();
        });

        routes.MapPost($"{single}/unassignWorkspace", (string deploymentPipelineId, string stageId, Store store, TextileClock clock) =>
        {
            store.InTransaction(() =>
            {
                var stage = FindStage(store, deploymentPipelineId, stageId);
                RefuseWhileDeploying(store, stage.PipelineId, clock.GetUtcNow());
                Deployer.RequireWorkspace(stage);
                store.AssignStage(stage, null);
            });
            return Results.Ok();
        });
    }

    private static void MapDeployments(IEndpointRouteBuilder routes, string pipeline)
    {
        routes.MapGet($"{pipeline}/operations", (
            string deploymentPipelineId, HttpRequest request, Store store, TextileOptions options, TextileClock clock) =>
        {
            var page = store.ListDeployments(ParsePipeline(deploymentPipelineId), Paging.ReadPosition(request), options.PageSize);
            var token = Paging.Token(page.Next);
            var now = clock.GetUtcNow();
            return Results.Ok(new DeploymentList(
                [.. page.Rows.Select(deployment => Render(deployment, now))], token, Paging.Uri(request, token)));
        });

        routes.MapGet($"{pipeline}/operations/{{operationId}}", (
            string deploymentPipelineId, string operationId, Store store, TextileClock clock) => Results.Ok(Describe(
                store, ParsePipeline(deploymentPipelineId), RequestReader.ParseId(operationId, "operationId"), clock.GetUtcNow())));

        routes.MapPost($"{pipeline}/deploy", async (
            string deploymentPipelineId, HttpContext context, Store store, Operations operations, TextileClock clock) =>
        {
            var pipelineId = ParsePipeline(deploymentPipelineId);
            var body = await context.Request.ReadBodyAsync(TextileJsonContext.Default.DeployRequest);
            Deployer.Check(body);
            RequestReader.CheckLength(body.Note, MaxText, "note");
            var id = Guid.NewGuid().ToString();
            Deployment? deployment = null;
            void Effect()
            {
                var now = clock.GetUtcNow();
                store.GetPipeline(pipelineId);
                RefuseWhileDeploying(store, pipelineId, now);
                var source = store.GetStage(pipelineId, RequestReader.ParseId(body.SourceStageId!, "sourceStageId"));
                var target = store.GetStage(pipelineId, RequestReader.ParseId(body.TargetStageId!, "targetStageId"));
                deployment = new Deployment(
                    id, pipelineId, source.Id, target.Id, string.IsNullOrEmpty(body.Note) ? null : body.Note, now, now, null,
                    Deployer.Deploy(store, source, target, body, now));
            }

            if (operations.RespondsLater)
            {
                var result = operations.Run(
                    context, OperationKind.Deploy, pipelineId, Effect, itemId: id,
                    record: operation => store.AddDeployment(deployment! with
                    {
                        CreatedAt = operation.CreatedAt,
                        CompletesAt = operation.CompletesAt,
                        Failure = operation.Failure,
                    }));
                context.Response.Headers["deployment-id"] = id;
                return result;
            }

            store.InTransaction(() =>
            {
                Effect();
                store.AddDeployment(deployment!);
            });
            return Results.Ok(Describe(store, pipelineId, id, clock.GetUtcNow()));
        });
    }

    private static DeploymentResponse Render(Deployment deployment, DateTimeOffset now)
    {
        var done = now >= deployment.CompletesAt;
        int Count(string difference) => deployment.Steps.Count(step => step.Difference == difference);
        return new DeploymentResponse(
            deployment.Id, "Deploy", Status(deployment, now), FormatTime(done ? deployment.CompletesAt : now), FormatTime(deployment.CreatedAt),
            done ? FormatTime(deployment.CompletesAt) : null, deployment.SourceStageId, deployment.TargetStageId, null,
            deployment.Note is null ? null : new DeploymentNote(deployment.Note),
            new DeploymentDifferences(Count(DeploymentStep.New), Count(DeploymentStep.Different), Count(DeploymentStep.NoDifference)),
            new DeploymentPrincipal(WorkspaceRole.Caller.PrincipalId, WorkspaceRole.Caller.PrincipalType));
    }

    private static string Status(Deployment deployment, DateTimeOffset now) =>
        now < deployment.CompletesAt ? Running : deployment.Failure is null ? Succeeded : Failed;

    /// <summary>A simulated failure happens in the first step, so that the others never start.</summary>
    private static string StepStatus(Deployment deployment, int index, DateTimeOffset now) =>
        Status(deployment, now) is var status && status != Succeeded && index > 0 ? NotStarted : status;

    // Microsoft's examples use the old name of semantic models.
    private static string DescribeStep(string itemType) => $"{(itemType == "SemanticModel" ? "Dataset" : itemType)}Deployment";

    private static string FormatTime(DateTimeOffset time) =>
        time.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    private static string ReadDescription(string? description)
    {
        RequestReader.CheckLength(description, MaxText, "description");
        return description ?? "";
    }

    private static string ParsePipeline(string value) => RequestReader.ParseId(value, "deploymentPipelineId");

    private static DeploymentStage FindStage(Store store, string pipelineId, string stageId) =>
        store.GetStage(ParsePipeline(pipelineId), RequestReader.ParseId(stageId, "stageId"));

    private static void RefuseWhileDeploying(Store store, string pipelineId, DateTimeOffset now)
    {
        if (store.IsDeploying(pipelineId, now))
        {
            throw ApiException.Conflict("DeploymentInProgress", "A deployment of this pipeline is still in progress.");
        }
    }
}
