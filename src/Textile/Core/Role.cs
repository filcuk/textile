namespace Textile.Core;

// The numeric values are the ones Microsoft's client library exchanges over XMLA.
public enum ModelPermission
{
    None = 1,
    Read = 2,
    ReadRefresh = 3,
    Refresh = 4,
    Administrator = 5,
}

public enum MemberType
{
    Auto = 1,
    User = 2,
    Group = 3,
}

public sealed record RoleMember(string Name, string? MemberId, MemberType Type);

/// <summary>A semantic model role as written in a definition.</summary>
public sealed record Role(string Name, string Description, ModelPermission Permission, IReadOnlyList<RoleMember> Members);

public sealed record StoredRole(long Id, string Name, string Description, ModelPermission Permission);

public sealed record StoredRoleMember(long Id, long RoleId, RoleMember Member);
