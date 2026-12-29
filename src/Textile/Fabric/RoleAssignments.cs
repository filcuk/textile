using System.Text.Json;
using Textile.Core;

namespace Textile.Fabric;

public sealed record UserDetails(string UserPrincipalName);

public sealed record GroupDetails(string? GroupType);

public sealed record AssignedPrincipal(
    string Id, string Type, string? DisplayName, UserDetails? UserDetails, GroupDetails? GroupDetails);

public sealed record RoleAssignmentResponse(string Id, AssignedPrincipal Principal, string Role)
{
    // Microsoft's examples use the ID of the principal for the assignment too.
    public static RoleAssignmentResponse From(WorkspaceRole role) => new(
        role.PrincipalId,
        new AssignedPrincipal(
            role.PrincipalId, role.PrincipalType, role.Name,
            role.UserName is null ? null : new UserDetails(role.UserName),
            role.GroupType is null ? null : new GroupDetails(role.GroupType)),
        role.Role);
}

public sealed record RoleAssignmentList(
    IReadOnlyList<RoleAssignmentResponse> Value, string? ContinuationToken, string? ContinuationUri);

public sealed record PrincipalRequest(
    string? Id, string? Type, GroupDetails? GroupDetails, JsonElement? ServicePrincipalProfileDetails);

/// <summary>Body for adding an assignment, and for changing its role.</summary>
public sealed record RoleAssignmentRequest(PrincipalRequest? Principal, string? Role);

/// <summary>Who has which role in a workspace. Roles are kept, but no call is refused because of them.</summary>
public static class RoleAssignments
{
    private const int MaxAssignments = 1000;
    private static readonly string[] Roles = [WorkspaceRole.Admin, "Member", "Contributor", "Viewer"];
    private static readonly string[] PrincipalTypes = ["User", "ServicePrincipal", "Group", "ServicePrincipalProfile", "EntireTenant"];
    private static readonly string[] GroupTypes = ["Unknown", "SecurityGroup", "DistributionList"];

    public static void MapRoleAssignments(this IEndpointRouteBuilder routes)
    {
        const string List = "/v1/workspaces/{workspaceId}/roleAssignments";
        const string Single = $"{List}/{{workspaceRoleAssignmentId}}";

        routes.MapGet(List, (string workspaceId, HttpRequest request, Store store, TextileOptions options) =>
        {
            var page = store.ListWorkspaceRoles(
                RequestReader.ParseId(workspaceId, "workspaceId"), Paging.ReadPosition(request), options.PageSize);
            var token = Paging.Token(page.Next);
            return Results.Ok(new RoleAssignmentList(
                [.. page.Rows.Select(RoleAssignmentResponse.From)], token, Paging.Uri(request, token)));
        });

        routes.MapPost(List, async (string workspaceId, HttpRequest request, Store store) =>
        {
            var id = RequestReader.ParseId(workspaceId, "workspaceId");
            var role = Read(await request.ReadBodyAsync(TextileJsonContext.Default.RoleAssignmentRequest), Roles);
            store.InTransaction(() =>
            {
                if (store.ListWorkspaceRoles(id, 0, MaxAssignments).Rows.Count == MaxAssignments)
                {
                    throw ApiException.BadRequest("InvalidRequest", $"A workspace can have at most {MaxAssignments} role assignments.");
                }

                store.AddWorkspaceRole(id, role);
            });
            return Results.Created(
                $"{Paging.BaseUrl(request)}/v1/workspaces/{id}/roleAssignments/{role.PrincipalId}", RoleAssignmentResponse.From(role));
        });

        routes.MapGet(Single, (string workspaceId, string workspaceRoleAssignmentId, Store store) =>
            Results.Ok(RoleAssignmentResponse.From(Find(store, workspaceId, workspaceRoleAssignmentId))));

        routes.MapPatch(Single, async (string workspaceId, string workspaceRoleAssignmentId, HttpRequest request, Store store) =>
        {
            var body = await request.ReadBodyAsync(TextileJsonContext.Default.RoleAssignmentRequest);
            var name = Match(body.Role, Roles, "role");
            WorkspaceRole? updated = null;
            store.InTransaction(() =>
            {
                var current = Find(store, workspaceId, workspaceRoleAssignmentId);
                updated = current with { Role = name };
                if (updated != current)
                {
                    RefuseLastAdmin(store, workspaceId, current);
                    store.UpdateWorkspaceRole(RequestReader.ParseId(workspaceId, "workspaceId"), updated);
                }
            });
            return Results.Ok(RoleAssignmentResponse.From(updated!));
        });

        routes.MapDelete(Single, (string workspaceId, string workspaceRoleAssignmentId, Store store) =>
        {
            store.InTransaction(() =>
            {
                var current = Find(store, workspaceId, workspaceRoleAssignmentId);
                RefuseLastAdmin(store, workspaceId, current);
                store.DeleteWorkspaceRole(RequestReader.ParseId(workspaceId, "workspaceId"), current.PrincipalId);
            });
            return Results.Ok();
        });
    }

    /// <summary>Reads a comma-separated list of roles, or null if there is none.</summary>
    public static IReadOnlyList<string>? ReadFilter(string filter) => filter.Length == 0
        ? null
        : [.. filter.Split(',', StringSplitOptions.TrimEntries).Select(role =>
            Find(role, Roles) ?? throw ApiException.BadRequest("InvalidParameter", "Invalid workspace role."))];

    /// <summary>Reads who gets a role in a deployment pipeline, where Admin is the only one.</summary>
    public static WorkspaceRole ReadPipelineRole(RoleAssignmentRequest body) => Read(body, [WorkspaceRole.Admin]);

    private static WorkspaceRole Read(RoleAssignmentRequest body, string[] roles)
    {
        if (string.IsNullOrEmpty(body.Principal?.Id))
        {
            throw ApiException.BadRequest("InvalidRequest", "principal.id is required.");
        }

        if (body.Principal.ServicePrincipalProfileDetails is not null)
        {
            throw ApiException.NotEmulated("servicePrincipalProfileDetails");
        }

        var id = RequestReader.ParseId(body.Principal.Id, "principal.id");
        var type = Match(body.Principal.Type, PrincipalTypes, "principal.type");
        var role = Match(body.Role, roles, "role");
        if (id == WorkspaceRole.Caller.PrincipalId && type == WorkspaceRole.Caller.PrincipalType)
        {
            return WorkspaceRole.Caller with { Role = role };
        }

        var groupType = type == "Group" && body.Principal.GroupDetails?.GroupType is { } text
            ? Match(text, GroupTypes, "principal.groupDetails.groupType")
            : null;
        return new WorkspaceRole(id, type, role, GroupType: groupType);
    }

    private static WorkspaceRole Find(Store store, string workspaceId, string assignmentId) => store.GetWorkspaceRole(
        RequestReader.ParseId(workspaceId, "workspaceId"), RequestReader.ParseId(assignmentId, "workspaceRoleAssignmentId"));

    private static void RefuseLastAdmin(Store store, string workspaceId, WorkspaceRole current)
    {
        var all = store.ListWorkspaceRoles(RequestReader.ParseId(workspaceId, "workspaceId"), 0, MaxAssignments).Rows;
        if (current.Role == WorkspaceRole.Admin && all.Count(role => role.Role == WorkspaceRole.Admin) == 1)
        {
            throw ApiException.BadRequest("InvalidRequest", "The role assignment of the last admin cannot be changed or deleted.");
        }
    }

    private static string? Find(string? value, string[] allowed) =>
        allowed.FirstOrDefault(entry => entry.Equals(value, StringComparison.OrdinalIgnoreCase));

    private static string Match(string? value, string[] allowed, string name) => Find(value, allowed)
        ?? throw ApiException.BadRequest("InvalidRequest", $"{name} must be one of {string.Join(", ", allowed)}.");
}
