using System.Text;
using System.Text.Json;
using Textile.Core;

namespace Textile.Fabric;

/// <summary>Reads the roles of a semantic model from its TMSL or TMDL definition.</summary>
public static class ModelRoles
{
    public static IReadOnlyList<Role> Read(IReadOnlyList<DefinitionPart> parts)
    {
        var bim = parts.FirstOrDefault(part => part.Path == "model.bim");
        List<Role> roles = bim is not null
            ? ReadTmsl(bim)
            : [.. parts.Where(part => part.Path.EndsWith(".tmdl", StringComparison.OrdinalIgnoreCase)).SelectMany(ReadTmdl)];
        var duplicate = roles.GroupBy(role => role.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault(group => group.Count() > 1);
        return duplicate is null
            ? roles
            : throw DefinitionRules.Corrupted($"role '{duplicate.Key}' is defined more than once");
    }

    private static List<Role> ReadTmsl(DefinitionPart part)
    {
        using var document = DefinitionRules.ParseJson(part.Path, part.Content);
        var roles = new List<Role>();
        foreach (var role in Entries(DefinitionRules.Property(document.RootElement, "model"), "roles"))
        {
            var name = DefinitionRules.Text(role, "name") ?? throw DefinitionRules.Corrupted("a role has no name");
            roles.Add(new Role(
                name,
                Lines(DefinitionRules.Property(role, "description")),
                ParsePermission(DefinitionRules.Text(role, "modelPermission")),
                [.. Entries(role, "members").Select(member => new RoleMember(
                    DefinitionRules.Text(member, "memberName")
                        ?? throw DefinitionRules.Corrupted($"a member of role '{name}' has no memberName"),
                    DefinitionRules.Text(member, "memberId"),
                    ParseMemberType(DefinitionRules.Text(member, "memberType") ?? "auto")))]));
        }

        return roles;
    }

    /// <summary>
    /// Reads only role headers, <c>modelPermission</c> and <c>member</c> lines. Anything indented
    /// deeper than those, such as filter expressions, is skipped.
    /// </summary>
    private static List<Role> ReadTmdl(DefinitionPart part)
    {
        var roles = new List<Role>();
        var description = new List<string>();
        string? indent = null;
        var inRole = false;
        foreach (var raw in Encoding.UTF8.GetString(part.Content).TrimStart('\uFEFF').Split('\n'))
        {
            var line = raw.TrimEnd();
            var text = line.TrimStart();
            if (text.Length == 0)
            {
                continue;
            }

            if (text.Length == line.Length)
            {
                if (text.StartsWith("///", StringComparison.Ordinal))
                {
                    description.Add(text[3..].Trim());
                    inRole = false;
                    continue;
                }

                inRole = After(text, "role") is not null;
                if (After(text, "role") is { } header)
                {
                    roles.Add(new Role(SplitName(header).Name, string.Join('\n', description), ModelPermission.None, []));
                    indent = null;
                }

                description.Clear();
                continue;
            }

            if (!inRole)
            {
                continue;
            }

            indent ??= line[..^text.Length];
            if (line[..^text.Length] != indent)
            {
                continue;
            }

            var role = roles[^1];
            if (text.StartsWith("modelPermission:", StringComparison.OrdinalIgnoreCase))
            {
                roles[^1] = role with { Permission = ParsePermission(text[(text.IndexOf(':') + 1)..].Trim()) };
            }
            else if (After(text, "member") is { } member)
            {
                var (name, type) = SplitName(member);
                roles[^1] = role with
                {
                    Members = [.. role.Members, new RoleMember(name, null, ParseMemberType(type ?? "user"))],
                };
            }
        }

        return roles;
    }

    private static string? After(string text, string keyword) =>
        text.Length > keyword.Length && char.IsWhiteSpace(text[keyword.Length])
        && text.StartsWith(keyword, StringComparison.OrdinalIgnoreCase)
            ? text[keyword.Length..].Trim()
            : null;

    /// <summary>Splits <c>'a ''quoted'' name' = value</c> into its unquoted name and optional value.</summary>
    private static (string Name, string? Value) SplitName(string text)
    {
        string name;
        string rest;
        if (text.StartsWith('\''))
        {
            var end = 1;
            while (end < text.Length && (text[end] != '\'' || (end + 1 < text.Length && text[end + 1] == '\'')))
            {
                end += text[end] == '\'' ? 2 : 1;
            }

            if (end >= text.Length)
            {
                throw DefinitionRules.Corrupted($"the name in \"{text}\" has no closing quote");
            }

            name = text[1..end].Replace("''", "'", StringComparison.Ordinal);
            rest = text[(end + 1)..].Trim();
        }
        else
        {
            var equals = text.IndexOf('=');
            name = (equals < 0 ? text : text[..equals]).Trim();
            rest = equals < 0 ? "" : text[equals..];
        }

        return (name, rest.StartsWith('=') ? rest[1..].Trim() : null);
    }

    private static ModelPermission ParsePermission(string? text) => text is null
        ? ModelPermission.None
        : ParseName<ModelPermission>(text) ?? throw DefinitionRules.Corrupted($"'{text}' is not a model permission");

    private static MemberType ParseMemberType(string text) =>
        ParseName<MemberType>(text) ?? throw DefinitionRules.Corrupted($"'{text}' is not a role member type");

    // Enum.TryParse alone would also accept numbers.
    private static T? ParseName<T>(string text)
        where T : struct, Enum =>
        text.All(char.IsLetter) && Enum.TryParse<T>(text, ignoreCase: true, out var value) ? value : null;

    // TMSL may store long text as an array of lines.
    private static string Lines(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString()!,
        JsonValueKind.Array => string.Join('\n', value.EnumerateArray()
            .Select(line => line.ValueKind == JsonValueKind.String ? line.GetString() : "")),
        _ => "",
    };

    private static IEnumerable<JsonElement> Entries(JsonElement parent, string name) =>
        DefinitionRules.Property(parent, name) is { ValueKind: JsonValueKind.Array } list ? list.EnumerateArray() : [];
}
