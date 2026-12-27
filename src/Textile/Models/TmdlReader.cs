using System.Globalization;
using System.Text;
using Textile.Core;

namespace Textile.Models;

/// <summary>Reads a model from its TMDL files.</summary>
public static class TmdlReader
{
    private const string Fence = "```";
    private const string DescriptionSign = "///";

    public static (ModelNode Database, ModelNode Model) Read(IEnumerable<DefinitionPart> parts)
    {
        var state = new State();
        foreach (var part in parts.OrderBy(part => part.Path, StringComparer.OrdinalIgnoreCase))
        {
            new Document(part, state).Read();
        }

        foreach (var (keyword, names) in state.Order)
        {
            var sorted = state.Model.All(keyword)
                .OrderBy(child => names.FindIndex(name => Same(name, child.Name)) is >= 0 and var index ? index : int.MaxValue).ToArray();
            state.Model.Children.RemoveAll(child => child.Type.Keyword == keyword);
            state.Model.Children.AddRange(sorted);
        }

        return (state.Database, state.Model);
    }

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private sealed class State
    {
        public ModelNode Database { get; } = new(ModelTypes.Database);

        public ModelNode Model { get; } = new(ModelTypes.Model) { Name = "Model" };

        /// <summary>The order given by <c>ref</c> lines, by keyword.</summary>
        public Dictionary<string, List<string>> Order { get; } = [];
    }

    /// <summary>One file. Every nested object is indented deeper than its parent.</summary>
    private sealed class Document(DefinitionPart part, State state)
    {
        private readonly string[] _lines =
            Encoding.UTF8.GetString(part.Content).TrimStart('\uFEFF').ReplaceLineEndings("\n").Split('\n');

        private int _next;

        // The start of the current entry, for error messages.
        private int _line;

        public void Read()
        {
            var open = new Stack<(int Indent, ModelNode Node)>();
            List<string>? description = null;
            while (_next < _lines.Length)
            {
                var line = _lines[_line = _next];
                var text = line.Trim();
                if (text.Length == 0 && description is null)
                {
                    _next++;
                    continue;
                }

                if (text.StartsWith(DescriptionSign, StringComparison.Ordinal))
                {
                    // Only the space after the sign is not part of the text.
                    var content = line.TrimStart()[DescriptionSign.Length..];
                    (description ??= []).Add(content.StartsWith(' ') ? content[1..] : content);
                    _next++;
                    continue;
                }

                if (text.Length == 0)
                {
                    throw Fail("a description must stand directly before an object");
                }

                var indent = Indent(line);
                while (open.Count > 0 && open.Peek().Indent >= indent)
                {
                    open.Pop();
                }

                if (open.Count == 0 && indent > 0)
                {
                    throw Fail("unexpected indentation");
                }

                var node = ReadLine(open.Count > 0 ? open.Peek().Node : null, text, indent);
                if (description is not null)
                {
                    if (node is null || node.Type.Compact || node.Description is not null)
                    {
                        throw Fail("a description must stand before an object that has none yet");
                    }

                    node.Description = string.Join('\n', description);
                    description = null;
                }

                if (node is not null)
                {
                    open.Push((indent, node));
                }
            }

            if (description is not null)
            {
                throw Fail("a description must stand before an object");
            }
        }

        /// <summary>Reads a property into its parent, or an object, which is returned.</summary>
        private ModelNode? ReadLine(ModelNode? parent, string text, int indent)
        {
            var length = text.TakeWhile(char.IsLetterOrDigit).Count();
            var keyword = text[..length];
            var rest = text[length..].TrimStart();
            if (Same(keyword, "ref") && parent is null)
            {
                return ReadReference(rest);
            }

            if (parent is null)
            {
                foreach (var root in new[] { state.Database, state.Model })
                {
                    if (Same(root.Type.Keyword, keyword))
                    {
                        root.Name = rest.Length > 0 ? ReadName(ref rest) : root.Name;
                        ExpectEnd(rest);
                        _next++;
                        return root;
                    }
                }
            }

            var owner = parent ?? state.Model;
            if (parent is not null
                && owner.Type.Properties.FirstOrDefault(property => Same(property.Name, keyword)) is { } property)
            {
                ReadProperty(owner, property, rest, indent);
                return null;
            }

            return owner.Type.Children.FirstOrDefault(child => ModelNode.IsKeyword(child.Type, keyword)) is { } child
                ? ReadObject(owner, child, rest, indent)
                : throw Fail($"textile does not know '{keyword}' here");
        }

        private ModelNode? ReadReference(string text)
        {
            var length = text.TakeWhile(char.IsLetterOrDigit).Count();
            var type = ModelTypes.Model.Children.FirstOrDefault(child => ModelNode.IsKeyword(child.Type, text[..length]))
                ?? throw Fail("this reference is not known");
            var rest = text[length..].TrimStart();
            if (!state.Order.TryGetValue(type.Type.Keyword, out var names))
            {
                state.Order[type.Type.Keyword] = names = [];
            }

            names.Add(ReadName(ref rest));
            ExpectEnd(rest);
            _next++;
            return null;
        }

        private ModelNode ReadObject(ModelNode owner, ModelChild child, string rest, int indent)
        {
            var name = child.Type.NameKey is null ? null : ReadName(ref rest);

            // Objects may be spread over several places.
            var node = child.Many && name is null
                ? null
                : owner.All(child.Type.Keyword).FirstOrDefault(other => Same(other.Name, name));
            if (node is null)
            {
                node = new ModelNode(child.Type) { Name = name };
                owner.Children.Add(node);
            }

            if (rest.Length == 0)
            {
                _next++;
                return node;
            }

            if (rest[0] != '=' || child.Type.Main is not { } main)
            {
                throw Fail($"unexpected text after the name of a {child.Type.Keyword}");
            }

            var value = ReadExpression(rest, indent);
            if (value.Length > 0 && !node.Values.TryAdd(main.Name, main.Kind == ValueKind.Word ? Word(value) : value))
            {
                throw Fail($"{main.Name} is given twice");
            }

            return node;
        }

        private void ReadProperty(ModelNode owner, ModelProperty property, string rest, int indent)
        {
            if (property.Kind is ValueKind.Reference or ValueKind.References)
            {
                rest = AfterColon(rest);
                var path = new List<string>();
                do
                {
                    path.Add(ReadName(ref rest, path: true));
                }
                while (rest.StartsWith('.') && (rest = rest[1..]).Length > 0);

                ExpectEnd(rest);
                if (!owner.References.TryGetValue(property.Name, out var paths))
                {
                    owner.References[property.Name] = paths = [];
                }

                if (paths.Count > 0 && property.Kind == ValueKind.Reference)
                {
                    throw Fail($"{property.Name} is given twice");
                }

                paths.Add([.. path]);
                _next++;
                return;
            }

            string value;
            if (property.Kind is ValueKind.Expression or ValueKind.Json
                || (property.Kind == ValueKind.LongText && rest.StartsWith('=')))
            {
                value = rest.StartsWith('=') ? ReadExpression(rest, indent) : throw Fail($"{property.Name} needs an equals sign");
            }
            else
            {
                value = rest.Length == 0 && property.Kind == ValueKind.Flag ? "true" : AfterColon(rest);
                value = property.Kind switch
                {
                    ValueKind.Text or ValueKind.LongText => Unquote(value),
                    ValueKind.Flag => value.ToLowerInvariant() is "true" or "false"
                        ? value.ToLowerInvariant()
                        : throw Fail($"{property.Name} must be true or false"),
                    ValueKind.Word => Word(value),
                    ValueKind.Number => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _)
                        ? value
                        : throw Fail($"{property.Name} must be a number"),
                    _ => value,
                };
                _next++;
            }

            // The service sets these. Microsoft's library reads them and leaves them out.
            if (owner.Type == ModelTypes.Database && property.Name is "compatibilityMode" or "language")
            {
                return;
            }

            if (!owner.Values.TryAdd(property.Name, value))
            {
                throw Fail($"{property.Name} is given twice");
            }
        }

        /// <summary>Reads what follows an equals sign, on the same line or indented below it.</summary>
        private string ReadExpression(string rest, int indent)
        {
            var text = rest[1..].Trim();
            _next++;
            if (text == Fence)
            {
                return ReadFenced();
            }

            if (text.Length > 0)
            {
                return text;
            }

            var first = _next;
            while (first < _lines.Length && string.IsNullOrWhiteSpace(_lines[first]))
            {
                first++;
            }

            var depth = first < _lines.Length ? Indent(_lines[first]) : 0;
            if (depth <= indent)
            {
                return "";
            }

            var lines = new List<string>();
            while (_next < _lines.Length && (string.IsNullOrWhiteSpace(_lines[_next]) || Indent(_lines[_next]) >= depth))
            {
                var line = _lines[_next++].TrimEnd();
                lines.Add(line.Length > depth ? line[depth..] : "");
            }

            while (lines[^1].Length == 0)
            {
                lines.RemoveAt(lines.Count - 1);
            }

            return string.Join('\n', lines);
        }

        private string ReadFenced()
        {
            var end = Array.FindIndex(_lines, _next, line => line.Trim() == Fence);
            if (end < 0)
            {
                throw Fail($"the closing {Fence} is missing");
            }

            var depth = Indent(_lines[end]);
            var lines = _lines[_next..end].Select(line => line[Math.Min(depth, Indent(line))..]);
            _next = end + 1;
            return string.Join('\n', lines);
        }

        /// <summary>Takes a name from the start of the text, which keeps the rest.</summary>
        private string ReadName(ref string rest, bool path = false)
        {
            string name;
            if (rest.StartsWith('\''))
            {
                var end = 1;
                while (end < rest.Length && (rest[end] != '\'' || (end + 1 < rest.Length && rest[end + 1] == '\'')))
                {
                    end += rest[end] == '\'' ? 2 : 1;
                }

                if (end >= rest.Length)
                {
                    throw Fail("a name has no closing quote");
                }

                name = rest[1..end].Replace("''", "'", StringComparison.Ordinal);
                rest = rest[(end + 1)..].TrimStart();
            }
            else
            {
                var end = rest.IndexOf(path ? '.' : '=', StringComparison.Ordinal);
                name = (end < 0 ? rest : rest[..end]).Trim();
                rest = end < 0 ? "" : rest[end..];
            }

            return name.Length > 0 ? name : throw Fail("a name is missing");
        }

        private string AfterColon(string rest) =>
            rest.StartsWith(':') ? rest[1..].Trim() : throw Fail("a colon is missing");

        private void ExpectEnd(string rest)
        {
            if (rest.Length > 0)
            {
                throw Fail("unexpected text at the end of the line");
            }
        }

        private string Unquote(string value)
        {
            if (value.Length == 0 || value[0] != '"' || value[^1] != '"')
            {
                return value;
            }

            var text = value.Length > 1 ? value[1..^1].Replace("\"\"", "", StringComparison.Ordinal) : value;
            return text.Contains('"', StringComparison.Ordinal)
                ? throw Fail("quotes inside a quoted value must be doubled")
                : value[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal);
        }

        private string Word(string value) => value.All(letter => char.IsLetterOrDigit(letter) || letter == '_')
            ? value
            : throw Fail($"'{value}' is not a valid value");

        private static int Indent(string line) => line.Length - line.TrimStart().Length;

        private ModelFormatException Fail(string reason) =>
            new($"{part.Path}, line {Math.Min(_line, _lines.Length - 1) + 1}: {reason}");
    }
}
