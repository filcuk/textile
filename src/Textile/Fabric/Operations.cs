using System.Globalization;
using System.Text.Json.Serialization;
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
public sealed class Operations(Store store, TextileClock clock, TextileOptions options)
{
    /// <summary>Whether definition calls answer 202. Both forms are documented as valid.</summary>
    public bool RespondsLater => !options.Synchronous;

    /// <summary>Records an operation whose effect has already been applied, and answers 202.</summary>
    public IResult Accept(HttpContext context, OperationKind kind, Item item, string? format = null)
    {
        var now = clock.GetUtcNow();
        var operation = new Operation(
            Guid.NewGuid().ToString(), kind, item.WorkspaceId, item.Id, format, now, now + options.OperationDuration);
        store.AddOperation(operation);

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
        else if (operation.Kind != OperationKind.UpdateDefinition)
        {
            headers.Location = $"{Url(context.Request, operation)}/result";
        }

        return Results.Ok(new OperationResponse(
            done ? "Succeeded" : "Running",
            Format(operation.CreatedAt),
            Format(done ? operation.CompletesAt : now),
            done ? 100 : null,
            null));
    }

    public IResult GetResult(HttpRequest request, string id)
    {
        var operation = store.GetOperation(id);
        if (!IsDone(operation))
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
            _ => Results.Ok(new EmptyResponse()),
        };
    }

    private bool IsDone(Operation operation) => clock.GetUtcNow() >= operation.CompletesAt;

    private static string Url(HttpRequest request, Operation operation) =>
        $"{Paging.BaseUrl(request)}/v1/operations/{operation.Id}";

    private static string Format(DateTimeOffset time) =>
        time.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture);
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
