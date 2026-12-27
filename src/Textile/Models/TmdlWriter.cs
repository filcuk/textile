using System.Text;
using Textile.Core;

namespace Textile.Models;

/// <summary>Writes a model as the TMDL files that Microsoft's library would write.</summary>
public static class TmdlWriter
{
    private const string Fence = "```";

    // These have files of their own. The model file refers to them, which keeps their order.
    private static readonly (string Keyword, string Folder)[] Folders =
        [("table", "tables"), ("role", "roles"), ("perspective", "perspectives"), ("cultureInfo", "cultures")];

    private static readonly (string Keyword, string File)[] SharedFiles =
        [("dataSource", "dataSources"), ("relationship", "relationships"), ("expression", "expressions"), ("function", "functions")];

    public static IReadOnlyList<DefinitionPart> Write(ModelNode database, ModelNode model)
    {
        var parts = new List<DefinitionPart> { Part("database", WriteAll([database])) };

        var text = new StringBuilder();
        WriteObject(text, model, 0, withChildren: false);
        foreach (var child in model.Children.Where(child =>
            !child.Type.Compact && !Array.Exists(Folders, entry => entry.Keyword == child.Type.Keyword)
            && !Array.Exists(SharedFiles, entry => entry.Keyword == child.Type.Keyword)))
        {
            text.Append('\n');
            WriteObject(text, child, 0);
        }

        foreach (var (keyword, _) in Folders)
        {
            if (model.Find(keyword) is not null)
            {
                text.Append('\n');
                foreach (var child in model.All(keyword))
                {
                    text.Append("ref ").Append(keyword).Append(' ').Append(Quote(child.Name!)).Append('\n');
                }
            }
        }

        parts.Add(Part("model", text.Append('\n').ToString()));
        foreach (var (keyword, file) in SharedFiles)
        {
            if (model.Find(keyword) is not null)
            {
                parts.Add(Part(file, WriteAll(model.All(keyword))));
            }
        }

        foreach (var (keyword, folder) in Folders)
        {
            parts.AddRange(model.All(keyword).GroupBy(child => FileName(child.Name!), StringComparer.OrdinalIgnoreCase)
                .Select(group => Part($"{folder}/{group.Key}", WriteAll(group))));
        }

        return parts;
    }

    private static DefinitionPart Part(string name, string text) => new($"definition/{name}.tmdl", Encoding.UTF8.GetBytes(text));

    private static string WriteAll(IEnumerable<ModelNode> nodes)
    {
        var text = new StringBuilder();
        foreach (var node in nodes)
        {
            WriteObject(text, node, 0);
            if (node.Children.LastOrDefault() is not { Type.Dense: true })
            {
                text.Append('\n');
            }
        }

        return text.ToString();
    }

    private static void WriteObject(StringBuilder text, ModelNode node, int depth, bool withChildren = true)
    {
        foreach (var line in node.Description is { Length: > 0 } description ? description.Split('\n') : [])
        {
            Indent(text, depth).Append("/// ").Append(line).Append('\n');
        }

        Indent(text, depth).Append(node.Type.Keyword);
        if (node.Type.NameKey is not null && node.Name is not null)
        {
            text.Append(' ').Append(Quote(node.Name));
        }

        if (node.Type.Main is { } main && node.Values.TryGetValue(main.Name, out var value) && value != main.Default)
        {
            WriteExpression(text, value, depth + 2);
        }

        text.Append('\n');
        foreach (var property in node.Type.Properties)
        {
            WriteProperty(text, node, property, depth + 1);
        }

        ModelNode? previous = null;
        foreach (var child in node.Children.Where(child => (withChildren || child.Type.Compact) && !IsEmpty(child)))
        {
            var follows = previous is null ? node.Type.Dense : child.Type.Dense && previous.Type.Dense;
            if (!child.Type.Compact && !follows)
            {
                text.Append('\n');
            }

            WriteObject(text, child, depth + 1);
            if (child.Type.Dense && child.Children.Count > 0)
            {
                text.Append('\n');
            }

            previous = child;
        }
    }

    /// <summary>Whether a compact object has nothing to write. Other objects are always written.</summary>
    private static bool IsEmpty(ModelNode node) => node.Type.Compact && node.References.Count == 0
        && !node.Type.Properties.Prepend(node.Type.Main).Any(property => property is not null
            && node.Values.TryGetValue(property.Name, out var value) && value != property.Default)
        && node.Children.TrueForAll(IsEmpty);

    private static void WriteProperty(StringBuilder text, ModelNode node, ModelProperty property, int depth)
    {
        foreach (var path in node.References.GetValueOrDefault(property.Name, []))
        {
            Indent(text, depth).Append(property.Name).Append(": ").AppendJoin('.', path.Select(Quote)).Append('\n');
        }

        if (!node.Values.TryGetValue(property.Name, out var value) || value == property.Default)
        {
            return;
        }

        Indent(text, depth).Append(property.Name);
        if (property.Kind is ValueKind.Expression or ValueKind.Json
            || (property.Kind == ValueKind.LongText && (value.Contains('\n') || NeedsFence(value))))
        {
            WriteExpression(text, value, depth + 1);
        }
        else if (property.Kind != ValueKind.Flag || value != "true")
        {
            text.Append(": ").Append(property.Kind is ValueKind.Text or ValueKind.LongText ? Scalar(property.Name, value) : value);
        }

        text.Append('\n');
    }

    /// <summary>Writes the part after a name. Text whose outer spaces matter goes between fences.</summary>
    private static void WriteExpression(StringBuilder text, string value, int depth)
    {
        var lines = value.Split('\n');
        var fenced = NeedsFence(value);
        if (value.StartsWith(Fence, StringComparison.Ordinal) || (fenced && Array.Exists(lines, line => line.Trim() == Fence)))
        {
            throw new ModelFormatException($"TMDL has no way to write text with a line of {Fence} here");
        }

        text.Append(" =");
        if (lines.Length == 1 && !fenced)
        {
            text.Append(' ').Append(value);
            return;
        }

        text.Append(fenced ? $" {Fence}" : "");
        foreach (var line in fenced ? [.. lines, Fence] : lines)
        {
            Indent(text.Append('\n'), depth).Append(line);
        }
    }

    private static bool NeedsFence(string value) => value.EndsWith('\n')
        || char.IsWhiteSpace(value.TrimStart('\n').FirstOrDefault())
        || Array.Exists(value.Split('\n'), line => line.Length > 0 && char.IsWhiteSpace(line[^1]));

    private static string Scalar(string name, string value)
    {
        if (value.Contains('\n'))
        {
            throw new ModelFormatException($"TMDL has no way to write {name} with several lines");
        }

        return value.Length == 0 || char.IsWhiteSpace(value[0]) || char.IsWhiteSpace(value[^1]) || (value[0] == '"' && value[^1] == '"')
            ? $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\""
            : value;
    }

    private static string Quote(string name)
    {
        if (name.Any(char.IsControl))
        {
            throw new ModelFormatException("TMDL names cannot have tabs or line breaks");
        }

        return name.Length == 0 || name.Any(letter => letter is '\'' or '.' or '=' || char.IsWhiteSpace(letter))
            ? $"'{name.Replace("'", "''", StringComparison.Ordinal)}'"
            : name;
    }

    /// <summary>Escapes what Windows does not allow in file names.</summary>
    private static string FileName(string name) => string.Concat(name.Select((letter, index) =>
        "/\\:*?\"<>|".Contains(letter, StringComparison.Ordinal) || (index == 0 && letter == ' ') ? $"%{(int)letter:X2}" : $"{letter}"));

    private static StringBuilder Indent(StringBuilder text, int depth) => text.Append('\t', depth);
}
