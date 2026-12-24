using Textile.Core;

namespace Textile.Fabric;

public sealed record CreateWorkspaceRequest(string? DisplayName, string? Description, string? CapacityId, string? DomainId);

/// <summary>PATCH body shared by workspaces and items.</summary>
public sealed record UpdateRequest(string? DisplayName, string? Description);

public sealed record WorkspaceResponse(
    string Id, string DisplayName, string Description, string Type, string? CapacityId, string? CapacityAssignmentProgress)
{
    public static WorkspaceResponse From(Workspace workspace, bool detailed = false) => new(
        workspace.Id, workspace.DisplayName, workspace.Description, workspace.Type, workspace.CapacityId,
        detailed && workspace.CapacityId is not null ? "Completed" : null);
}

public sealed record WorkspaceList(IReadOnlyList<WorkspaceResponse> Value, string? ContinuationToken, string? ContinuationUri);

public static class Workspaces
{
    private const int MaxDescription = 4000;
    private static readonly string[] Roles = ["Admin", "Member", "Contributor", "Viewer"];

    public static void MapWorkspaces(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/v1/workspaces", (HttpRequest request, Store store, TextileOptions options) =>
        {
            request.RefuseQuery("preferWorkspaceSpecificEndpoints");
            var after = Paging.ReadPosition(request);
            if (!CallerMatches(request.Query["roles"].ToString()))
            {
                return Results.Ok(new WorkspaceList([], null, null));
            }

            var page = store.ListWorkspaces(after, options.PageSize);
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
            store.AddWorkspace(workspace);
            return Results.Created(
                $"{Paging.BaseUrl(request)}/v1/workspaces/{workspace.Id}", WorkspaceResponse.From(workspace));
        });

        routes.MapGet("/v1/workspaces/{workspaceId}", (string workspaceId, HttpRequest request, Store store) =>
        {
            request.RefuseQuery("preferWorkspaceSpecificEndpoints");
            return Results.Ok(WorkspaceResponse.From(
                store.GetWorkspace(RequestReader.ParseId(workspaceId, "workspaceId")), detailed: true));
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

    /// <summary>The caller is always Admin, so a role filter without Admin matches nothing.</summary>
    private static bool CallerMatches(string filter)
    {
        if (filter.Length == 0)
        {
            return true;
        }

        var roles = filter.Split(',', StringSplitOptions.TrimEntries);
        if (roles.Any(role => !Roles.Contains(role, StringComparer.OrdinalIgnoreCase)))
        {
            throw ApiException.BadRequest("InvalidParameter", "Invalid workspace role.");
        }

        return roles.Contains("Admin", StringComparer.OrdinalIgnoreCase);
    }
}
