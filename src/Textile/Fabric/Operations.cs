using System.Text.Json.Serialization;
using Textile.Control;
using Textile.Core;

namespace Textile.Fabric;

/// <summary>Poll response. The nullable fields are sent as null, never omitted.</summary>
public sealed record OperationResponse(
    string Status,
    string CreatedTimeUtc,
    string LastUpdatedTimeUtc,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] int? PercentComplete,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] ApiError? Error);

public sealed record EmptyResponse;

/// <summary>Starts and reports long-running operations.</summary>
public sealed class Operations(Store store, TextileClock clock, TextileOptions options, Faults faults)
{
    private static readonly OperationKind[] HasNoResult =
        [OperationKind.UpdateDefinition, OperationKind.CommitToGit, OperationKind.UpdateFromGit];

    /// <summary>Whether definition calls answer 202. Both forms are documented as valid.</summary>
    public bool RespondsLater => !options.Synchronous;

    /// <summary>
    /// Applies the effect of an operation, records the operation and answers 202. The effect is
    /// undone when a fault makes the operation fail or get stuck.
    /// </summary>
    public IResult Run(
        HttpContext context, OperationKind kind, Item item, Action? effect = null, string? format = null) =>
        Run(context, kind, item.WorkspaceId, effect, format, item.Id);

    /// <summary>The same for an operation on a whole workspace.</summary>
    /// <param name="record">Stores more about the operation, also when it has no effect.</param>
    public IResult Run(
        HttpContext context, OperationKind kind, string workspaceId, Action? effect = null, string? format = null, string itemId = "",
        Action<Operation>? record = null)
    {
        FaultOutcome? outcome = null;
        store.InTransactionIf(() =>
        {
            effect?.Invoke();
            outcome = faults.TakeOutcome(context);
            return outcome is null;
        });

        var now = clock.GetUtcNow();
        var operation = new Operation(
            Guid.NewGuid().ToString(), kind, workspaceId, itemId, format, now,
            FaultOutcome.EndsAt(now, options.OperationDuration, outcome), outcome?.Failure);
        store.InTransaction(() =>
        {
            store.AddOperation(operation);
            record?.Invoke(operation);
        });

        var headers = context.Response.Headers;
        headers.Location = Url(context.Request, operation);
        headers["x-ms-operation-id"] = operation.Id;
        headers.RetryAfter = "1";
        return Results.StatusCode(StatusCodes.Status202Accepted);
    }

    public IResult GetState(HttpContext context, string id)
    {
        var operation = store.GetOperation(id);
        var now = clock.GetUtcNow();
        var done = IsDone(operation);

        var headers = context.Response.Headers;
        headers["x-ms-operation-id"] = operation.Id;
        if (!done)
        {
            headers.Location = Url(context.Request, operation);
            headers.RetryAfter = "1";
        }
        else if (operation.Failure is null && !HasNoResult.Contains(operation.Kind))
        {
            headers.Location = $"{Url(context.Request, operation)}/result";
        }

        return Results.Ok(new OperationResponse(
            !done ? "Running" : operation.Failure is null ? "Succeeded" : "Failed",
            TextileClock.Format(operation.CreatedAt),
            TextileClock.Format(done ? operation.CompletesAt : now),
            done && operation.Failure is null ? 100 : null,
            done && operation.Failure is { } failure ? new ApiError(operation.Id, failure.Code, failure.Message) : null));
    }

    public IResult GetResult(HttpRequest request, string id)
    {
        var operation = store.GetOperation(id);
        if (!IsDone(operation) || operation.Failure is not null)
        {
            throw ApiException.BadRequest("OperationNotComplete", "The operation has not succeeded.");
        }

        // Results are read now rather than kept as a copy, so they reflect later changes.
        return operation.Kind switch
        {
            OperationKind.CreateItem =>
                Results.Ok(ItemResponse.From(store.GetItem(operation.WorkspaceId, operation.ItemId))),
            OperationKind.GetDefinition =>
                Results.Ok(Definitions.Render(store, operation.WorkspaceId, operation.ItemId, operation.Format)),
            OperationKind.InitializeGitConnection => Results.Ok(Git.GetRequiredAction(store, operation.WorkspaceId)),
            OperationKind.GetGitStatus => Results.Ok(Git.GetStatus(store, operation.WorkspaceId, operation.Format)),
            OperationKind.Deploy => Results.Ok(DeploymentPipelines.Describe(store, operation.WorkspaceId, operation.ItemId, clock.GetUtcNow())),
            _ => Results.Ok(new EmptyResponse()),
        };
    }

    private bool IsDone(Operation operation) => clock.GetUtcNow() >= operation.CompletesAt;

    private static string Url(HttpRequest request, Operation operation) =>
        $"{Paging.BaseUrl(request)}/v1/operations/{operation.Id}";
}

public static class OperationRoutes
{
    public static void MapOperations(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/v1/operations/{operationId}", (string operationId, HttpContext context, Operations operations) =>
            operations.GetState(context, RequestReader.ParseId(operationId, "operationId")));
        routes.MapGet("/v1/operations/{operationId}/result", (string operationId, HttpRequest request, Operations operations) =>
            operations.GetResult(request, RequestReader.ParseId(operationId, "operationId")));
    }
}
