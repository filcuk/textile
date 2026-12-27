using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Textile.Core;

namespace Textile.Fabric;

/// <summary>
/// Converts notebooks between <c>ipynb</c> and <c>fabricGitSource</c>. The source format has no
/// place for outputs, execution counts and most cell metadata, so those are lost, as in Fabric.
/// </summary>
public static partial class NotebookFormats
{
    public const string Ipynb = "ipynb";
    public const string Source = "fabricGitSource";

    private const string Header = "Fabric notebook source";
    private const string Stars = " ********************";
    private const string Metadata = "METADATA";
    private const string Markdown = "MARKDOWN";
    private const string Attachments = "ATTACHMENTS";
    private const string Code = "CELL";
    private const string Parameters = "PARAMETERS CELL";
    private const string ParametersTag = "parameters";
    private const string Magic = "%%";
    private const string Spark = "synapse_pyspark";

    private static readonly JsonWriterOptions Indented = new()
    {
        Indented = true,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static bool IsIpynb(DefinitionPart part) =>
        !part.Path.Contains('/') && part.Path.EndsWith(".ipynb", StringComparison.OrdinalIgnoreCase);

    public static bool IsSource(DefinitionPart part) => part.Path
        is "notebook-content.py" or "notebook-content.sql" or "notebook-content.scala" or "notebook-content.r";

    /// <summary>Converts the notebook itself and keeps all other parts.</summary>
    public static Definition Convert(Definition definition, string format) => new(format, [.. definition.Parts.Select(part =>
        format == Source && IsIpynb(part) ? ToSource(part)
        : format == Ipynb && IsSource(part) ? ToIpynb(part)
        : part)]);

    private static DefinitionPart ToSource(DefinitionPart part)
    {
        using var document = DefinitionRules.ParseJson(part.Path, part.Content);
        var notebook = document.RootElement;
        var cells = DefinitionRules.Property(notebook, "cells");
        if (cells.ValueKind != JsonValueKind.Array)
        {
            throw Refuse("without a list of cells");
        }

        var metadata = DefinitionRules.Property(notebook, "metadata");
        var microsoft = DefinitionRules.Property(metadata, "microsoft");
        var kernelInfo = DefinitionRules.Property(metadata, "kernel_info");
        var kernel = DefinitionRules.Text(kernelInfo, "name")
            ?? DefinitionRules.Text(DefinitionRules.Property(metadata, "kernelspec"), "name")
            ?? Spark;
        var language = DefinitionRules.Text(microsoft, "language")
            ?? DefinitionRules.Text(DefinitionRules.Property(metadata, "language_info"), "name")
            ?? "python";
        var group = DefinitionRules.Text(microsoft, "language_group") ?? Group(kernel);
        var (extension, comment) = language.ToLowerInvariant() switch
        {
            "sql" or "sparksql" or "tsql" => ("sql", "--"),
            "scala" => ("scala", "//"),
            "r" => ("r", "#"),
            _ => ("py", "#"),
        };

        var text = new StringBuilder($"{comment} {Header}\n");
        AddSection(text, comment, Metadata, Prefix($"{comment} META ", WriteJson(json =>
        {
            json.WriteStartObject();
            json.WritePropertyName("kernel_info");
            if (DefinitionRules.Text(kernelInfo, "name") is null)
            {
                json.WriteStartObject();
                json.WriteString("name", kernel);
                json.WriteEndObject();
            }
            else
            {
                kernelInfo.WriteTo(json);
            }

            json.WritePropertyName("dependencies");
            CopyObject(json, DefinitionRules.Property(metadata, "dependencies"));
            json.WriteEndObject();
        })));
        foreach (var cell in cells.EnumerateArray())
        {
            AddCell(text, comment, cell, language, group);
        }

        return new DefinitionPart($"notebook-content.{extension}", Encoding.UTF8.GetBytes(text.ToString()));
    }

    private static void AddCell(StringBuilder text, string comment, JsonElement cell, string language, string group)
    {
        var source = ReadText(DefinitionRules.Property(cell, "source"));
        switch (DefinitionRules.Text(cell, "cell_type"))
        {
            case "markdown":
                AddSection(text, comment, Markdown, Prefix($"{comment} ", source));
                if (DefinitionRules.Property(cell, "attachments") is { ValueKind: JsonValueKind.Object } attachments
                    && attachments.EnumerateObject().Any())
                {
                    AddSection(text, comment, Attachments, Prefix($"{comment} ATTA ", WriteJson(attachments.WriteTo)));
                }

                break;

            case "code":
                var metadata = DefinitionRules.Property(cell, "metadata");
                var microsoft = DefinitionRules.Property(metadata, "microsoft");
                var tags = DefinitionRules.Property(metadata, "tags");
                var hasParameters = tags.ValueKind == JsonValueKind.Array && tags.EnumerateArray().Any(tag =>
                    tag.ValueKind == JsonValueKind.String && tag.GetString() == ParametersTag);
                AddSection(text, comment, hasParameters ? Parameters : Code,
                    source.StartsWith(Magic, StringComparison.Ordinal) ? Prefix($"{comment} MAGIC ", source) : source);
                AddSection(text, comment, Metadata, Prefix($"{comment} META ", WriteJson(json =>
                {
                    json.WriteStartObject();
                    json.WriteString("language", DefinitionRules.Text(microsoft, "language") ?? CellLanguage(source, language));
                    json.WriteString("language_group", DefinitionRules.Text(microsoft, "language_group") ?? group);
                    CopyFlag(json, "frozen", DefinitionRules.Property(DefinitionRules.Property(metadata, "run_control"), "frozen"));
                    CopyFlag(json, "editable", DefinitionRules.Property(metadata, "editable"));
                    json.WriteEndObject();
                })));
                break;

            case var type:
                throw Refuse($"with a cell of type '{type}'");
        }
    }

    private static DefinitionPart ToIpynb(DefinitionPart part)
    {
        var text = Encoding.UTF8.GetString(part.Content).TrimStart('\uFEFF').ReplaceLineEndings("\n");
        var (comment, plainLanguage) = part.Path.Split('.')[^1] switch
        {
            "sql" => ("--", "sparksql"),
            "scala" => ("//", "scala"),
            "r" => ("#", "r"),
            _ => ("#", "python"),
        };
        var sections = Split(text, comment);

        JsonDocument? settings = null;
        try
        {
            if (sections.Count > 0 && sections[0].Name == Metadata)
            {
                settings = ReadJson(sections[0].Text, $"{comment} META");
                sections.RemoveAt(0);
            }

            var kernelInfo = DefinitionRules.Property(settings?.RootElement ?? default, "kernel_info");
            var kernel = DefinitionRules.Text(kernelInfo, "name") ?? Spark;
            var language = plainLanguage == "sparksql" && kernel != Spark ? "sql" : plainLanguage;
            var content = WriteJson(json =>
            {
                json.WriteStartObject();
                json.WriteNumber("nbformat", 4);
                json.WriteNumber("nbformat_minor", 5);
                json.WriteStartArray("cells");
                WriteCells(json, sections, comment, language, Group(kernel));
                json.WriteEndArray();

                json.WriteStartObject("metadata");
                json.WriteStartObject("language_info");
                json.WriteString("name", language);
                json.WriteEndObject();
                json.WriteStartObject("kernelspec");
                json.WriteString("name", kernel);
                json.WriteString("display_name", kernel);
                json.WriteEndObject();
                json.WritePropertyName("kernel_info");
                if (kernelInfo.ValueKind == JsonValueKind.Object)
                {
                    kernelInfo.WriteTo(json);
                }
                else
                {
                    json.WriteStartObject();
                    json.WriteString("name", kernel);
                    json.WriteEndObject();
                }

                WriteLanguage(json, language, Group(kernel));
                json.WritePropertyName("dependencies");
                CopyObject(json, DefinitionRules.Property(settings?.RootElement ?? default, "dependencies"));
                json.WriteEndObject();
                json.WriteEndObject();
            });
            return new DefinitionPart("artifact.content.ipynb", Encoding.UTF8.GetBytes(content));
        }
        finally
        {
            settings?.Dispose();
        }
    }

    private static void WriteCells(
        Utf8JsonWriter json, List<Section> sections, string comment, string language, string group)
    {
        var count = 0;
        for (var i = 0; i < sections.Count; i++)
        {
            var section = sections[i];
            var next = i + 1 < sections.Count ? sections[i + 1] : null;
            json.WriteStartObject();
            switch (section.Name)
            {
                case Markdown:
                    json.WriteString("cell_type", "markdown");
                    json.WriteString("id", $"cell-{++count}");
                    WriteLines(json, Strip(section.Text, comment));
                    json.WriteStartObject("metadata");
                    json.WriteEndObject();
                    if (next?.Name == Attachments)
                    {
                        using var attachments = ReadJson(next.Text, $"{comment} ATTA");
                        json.WritePropertyName("attachments");
                        attachments.RootElement.WriteTo(json);
                        i++;
                    }

                    break;

                case Code or Parameters:
                    var source = section.Text.StartsWith($"{comment} MAGIC {Magic}", StringComparison.Ordinal)
                        ? Strip(section.Text, $"{comment} MAGIC")
                        : section.Text;
                    using (var settings = next?.Name == Metadata ? ReadJson(next.Text, $"{comment} META") : null)
                    {
                        i += settings is null ? 0 : 1;
                        var root = settings?.RootElement ?? default;
                        json.WriteString("cell_type", "code");
                        json.WriteString("id", $"cell-{++count}");
                        WriteLines(json, source);
                        json.WriteNull("execution_count");
                        json.WriteStartArray("outputs");
                        json.WriteEndArray();
                        json.WriteStartObject("metadata");
                        WriteLanguage(json,
                            DefinitionRules.Text(root, "language") ?? CellLanguage(source, language),
                            DefinitionRules.Text(root, "language_group") ?? group);
                        if (DefinitionRules.Property(root, "frozen") is { ValueKind: JsonValueKind.True or JsonValueKind.False } frozen)
                        {
                            json.WriteStartObject("run_control");
                            CopyFlag(json, "frozen", frozen);
                            json.WriteEndObject();
                        }

                        CopyFlag(json, "editable", DefinitionRules.Property(root, "editable"));
                        if (section.Name == Parameters)
                        {
                            json.WriteStartArray("tags");
                            json.WriteStringValue(ParametersTag);
                            json.WriteEndArray();
                        }

                        json.WriteEndObject();
                    }

                    break;

                default:
                    throw Refuse($"with a {section.Name} section in this place");
            }

            json.WriteEndObject();
        }
    }

    /// <summary>Splits a source file at its marker lines and removes the blank lines around each section.</summary>
    private static List<Section> Split(string text, string comment)
    {
        var markers = MarkerPattern().Matches(text).Where(match => match.Groups[1].Value == comment).ToArray();
        var intro = (markers.Length > 0 ? text[..markers[0].Index] : text).Trim();
        if (intro != $"{comment} {Header}")
        {
            throw Refuse($"whose source does not start with '{comment} {Header}' and a section");
        }

        return [.. markers.Select((marker, i) =>
        {
            var last = i + 1 == markers.Length;
            var body = text[(marker.Index + marker.Length)..(last ? text.Length : markers[i + 1].Index)];

            // One blank line follows the marker. One line break ends the text, and one more blank
            // line separates it from the next section. Any others belong to the cell.
            body = body.StartsWith("\n\n", StringComparison.Ordinal) ? body[2..] : body.TrimStart('\n');
            for (var breaks = last ? 1 : 2; breaks > 0 && body.EndsWith('\n'); breaks--)
            {
                body = body[..^1];
            }

            return new Section(marker.Groups[2].Value, body);
        })];
    }

    private static void AddSection(StringBuilder text, string comment, string name, string body) =>
        text.Append('\n').Append(comment).Append(' ').Append(name).Append(Stars).Append("\n\n").Append(body).Append('\n');

    /// <summary>Puts a prefix before every line, except for an empty last one.</summary>
    private static string Prefix(string prefix, string text) =>
        string.Concat(Lines(text).Select(line => prefix + line));

    /// <summary>Removes a prefix and the space after it. Editors may have removed that space from empty lines.</summary>
    private static string Strip(string text, string prefix) => string.Concat(Lines(text).Select(line =>
        line.StartsWith(prefix + " ", StringComparison.Ordinal) ? line[(prefix.Length + 1)..]
        : line.StartsWith(prefix, StringComparison.Ordinal) ? line[prefix.Length..]
        : line));

    /// <summary>Splits text into lines that keep their line breaks.</summary>
    private static IEnumerable<string> Lines(string text)
    {
        for (var start = 0; start < text.Length;)
        {
            var end = text.IndexOf('\n', start);
            end = end < 0 ? text.Length : end + 1;
            yield return text[start..end];
            start = end;
        }
    }

    /// <summary>Reads cell text, which is either a string or a list of lines.</summary>
    private static string ReadText(JsonElement source) => (source.ValueKind switch
    {
        JsonValueKind.String => source.GetString()!,
        JsonValueKind.Array when source.EnumerateArray().All(line => line.ValueKind == JsonValueKind.String) =>
            string.Concat(source.EnumerateArray().Select(line => line.GetString())),
        JsonValueKind.Undefined => "",
        _ => throw Refuse("with a cell whose source is not text"),
    }).ReplaceLineEndings("\n");

    private static JsonDocument ReadJson(string text, string prefix)
    {
        try
        {
            var document = JsonDocument.Parse(Strip(text, prefix));
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                return document;
            }

            document.Dispose();
        }
        catch (JsonException)
        {
        }

        throw Refuse($"with invalid JSON after '{prefix}'");
    }

    private static string WriteJson(Action<Utf8JsonWriter> write)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer, Indented))
        {
            write(json);
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static void WriteLines(Utf8JsonWriter json, string text)
    {
        json.WriteStartArray("source");
        foreach (var line in Lines(text))
        {
            json.WriteStringValue(line);
        }

        json.WriteEndArray();
    }

    private static void WriteLanguage(Utf8JsonWriter json, string language, string group)
    {
        json.WriteStartObject("microsoft");
        json.WriteString("language", language);
        json.WriteString("language_group", group);
        json.WriteEndObject();
    }

    private static void CopyObject(Utf8JsonWriter json, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            value.WriteTo(json);
            return;
        }

        json.WriteStartObject();
        json.WriteEndObject();
    }

    private static void CopyFlag(Utf8JsonWriter json, string name, JsonElement value)
    {
        if (value.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            json.WriteBoolean(name, value.GetBoolean());
        }
    }

    private static string CellLanguage(string source, string language) => MagicPattern().Match(source).Value switch
    {
        "%%sql" => "sparksql",
        "%%pyspark" => "python",
        "%%spark" => "scala",
        "%%sparkr" => "r",
        _ => language,
    };

    private static string Group(string kernel) => kernel == "jupyter" ? "jupyter_python" : kernel;

    private static ApiException Refuse(string what) => ApiException.NotEmulated($"converting a notebook {what}");

    [GeneratedRegex(@"^(#|--|//) ([A-Z][A-Z ]*) \*{20}[ \t]*$", RegexOptions.Multiline | RegexOptions.CultureInvariant)]
    private static partial Regex MarkerPattern();

    [GeneratedRegex(@"\A%%\w+", RegexOptions.CultureInvariant)]
    private static partial Regex MagicPattern();

    private sealed record Section(string Name, string Text);
}
