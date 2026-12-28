using Textile.Core;

namespace Textile.Fabric;

public sealed record CreateWorkspaceRequest(string? DisplayName, string? Description, string? CapacityId, string? DomainId);

/// <summary>PATCH body shared by workspaces and items.</summary>
public sealed record UpdateRequest(string? DisplayName, string? Description);

public sealed record WorkspaceResponse(
    string Id, string DisplayName, string Description, string Type, string? CapacityId, string? CapacityRegion,
    string? CapacityAssignmentProgress)
{
    /// <param name="workspace">The workspace.</param>
    /// <param name="capacity">Its capacity, for the call that returns details.</param>
    public static WorkspaceResponse From(Workspace workspace, Capacity? capacity = null) => new(
        workspace.Id, workspace.DisplayName, workspace.Description, workspace.Type, workspace.CapacityId,
        capacity?.Region, capacity is null ? null : "Completed");
}

public sealed record WorkspaceList(IReadOnlyList<WorkspaceResponse> Value, string? ContinuationToken, string? ContinuationUri);

public static class Workspaces
{
    private const int MaxDescription = 4000;

    public static void MapWorkspaces(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/v1/workspaces", (HttpRequest request, Store store, TextileOptions options) =>
        {
            request.RefuseQuery("preferWorkspaceSpecificEndpoints");
            var after = Paging.ReadPosition(request);
            var page = store.ListWorkspaces(after, options.PageSize, RoleAssignments.ReadFilter(request.Query["roles"].ToString()));
            var token = Paging.Token(page.Next);
            return Results.Ok(new WorkspaceList(
                [.. page.Rows.Select(row => WorkspaceResponse.From(row))], token, Paging.Uri(request, token)));
        });

        routes.MapPost("/v1/workspaces", async (HttpRequest request, Store store) =>
        {
            var body = await request.ReadBodyAsync(TextileJsonContext.Default.CreateWorkspaceRequest);
            if (!string.IsNullOrEmpty(body.DomainId))
            {
                throw ApiException.NotFound("DomainNotFound", "The provided domain was not found.");
            }

            var workspace = Build(null, body.DisplayName, body.Description, "Workspace", body.CapacityId);
            store.InTransaction(() =>
            {
                if (workspace.CapacityId is not null)
                {
                    Capacities.RequireActive(store, workspace.CapacityId);
                }

                store.AddWorkspace(workspace);
            });
            return Results.Created(
                $"{Paging.BaseUrl(request)}/v1/workspaces/{workspace.Id}", WorkspaceResponse.From(workspace));
        });

        routes.MapGet("/v1/workspaces/{workspaceId}", (string workspaceId, HttpRequest request, Store store) =>
        {
            request.RefuseQuery("preferWorkspaceSpecificEndpoints");
            var workspace = store.GetWorkspace(RequestReader.ParseId(workspaceId, "workspaceId"));
            return Results.Ok(WorkspaceResponse.From(
                workspace, workspace.CapacityId is null ? null : store.GetCapacity(workspace.CapacityId)));
        });

        routes.MapPatch("/v1/workspaces/{workspaceId}", async (string workspaceId, HttpRequest request, Store store) =>
        {
            var id = RequestReader.ParseId(workspaceId, "workspaceId");
            var body = await request.ReadBodyAsync(TextileJsonContext.Default.UpdateRequest);
            ValidateUpdate(body, MaxDescription);
            RefuseReservedName(body.DisplayName);
            return Results.Ok(WorkspaceResponse.From(store.UpdateWorkspace(id, body.DisplayName, body.Description)));
        });

        routes.MapDelete("/v1/workspaces/{workspaceId}", (string workspaceId, Store store) =>
        {
            store.DeleteWorkspace(RequestReader.ParseId(workspaceId, "workspaceId"));
            return Results.Ok();
        });
    }

    /// <summary>Validates and builds a workspace, for the API and for seeding.</summary>
    public static Workspace Build(string? id, string? name, string? description, string type, string? capacityId)
    {
        RefuseReservedName(name);
        RequestReader.CheckLength(description, MaxDescription, "description");
        return new Workspace(
            RequestReader.ParseOptionalId(id, "id") ?? Guid.NewGuid().ToString(),
            RequestReader.RequireName(name),
            description ?? "",
            type,
            RequestReader.ParseOptionalId(capacityId, "capacityId"));
    }

    public static void ValidateUpdate(UpdateRequest body, int maxDescription)
    {
        if (body.DisplayName is null && body.Description is null)
        {
            throw ApiException.BadRequest("InvalidRequest", "Provide displayName, description or both.");
        }

        if (body.DisplayName is not null)
        {
            RequestReader.RequireName(body.DisplayName);
        }

        RequestReader.CheckLength(body.Description, maxDescription, "description");
    }

    private static void RefuseReservedName(string? name)
    {
        if (string.Equals(name?.Trim(), "Admin monitoring", StringComparison.OrdinalIgnoreCase))
        {
            throw ApiException.BadRequest("InvalidRequest", "'Admin monitoring' is a reserved workspace name.");
        }
    }
}
