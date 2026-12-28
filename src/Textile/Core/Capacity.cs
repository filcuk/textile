namespace Textile.Core;

public sealed record Capacity(string Id, string DisplayName, string Sku, string Region, string State)
{
    public const string Active = "Active";
    public const string Inactive = "Inactive";

    /// <summary>Always exists, so that workspaces can have a capacity without any preparation.</summary>
    public static Capacity Default { get; } =
        new("c0000000-0000-4000-8000-000000000001", "textile", "F64", "West Europe", Active);
}

/// <summary>A user, group or application with a role in a workspace.</summary>
/// <param name="Name">Known only for textile's own user, because there is no directory to look others up in.</param>
public sealed record WorkspaceRole(
    string PrincipalId, string PrincipalType, string Role, string? Name = null, string? UserName = null, string? GroupType = null)
{
    public const string Admin = "Admin";

    /// <summary>The user that textile takes every caller for. It is the same one as in tokens of the CLI.</summary>
    public static WorkspaceRole Caller { get; } =
        new(FakeToken.DefaultUser.ToString(), "User", Admin, "textile developer", FakeToken.UserName);
}
