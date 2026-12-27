using System.Text.Encodings.Web;
using System.Text.Json;
using Textile.Core;

namespace Textile.Models;

/// <summary>Writes a model as TMSL, the JSON of <c>model.bim</c>.</summary>
public static class TmslWriter
{
    private static readonly JsonWriterOptions Indented = new()
    {
        Indented = true,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static DefinitionPart Write(ModelNode database, ModelNode model)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer, Indented))
        {
            json.WriteStartObject();
            WriteContent(json, database, null);
            json.WriteStartObject("model");
            WriteContent(json, model, database);
            json.WriteEndObject();
            json.WriteEndObject();
        }

        return new DefinitionPart("model.bim", buffer.ToArray());
    }

    private static void WriteContent(Utf8JsonWriter json, ModelNode node, ModelNode? parent, int position = 0)
    {
        var type = node.Type;
        WriteType(json, node, parent);
        if (type.NameKey is { } key && node.Name is not null && (type != ModelTypes.Model || node.Name != "Model"))
        {
            json.WriteString(key, node.Name);
        }

        if (node.Description is not null)
        {
            WriteText(json, "description", node.Description);
        }

        if (type.Keyword is "level" or "calculationItem" && !type.Compact)
        {
            json.WriteNumber("ordinal", position);
        }

        foreach (var property in type.Main is null ? type.Properties : [.. type.Properties, type.Main])
        {
            WriteReferences(json, node, property);
            if (node.Values.TryGetValue(property.Name, out var value) && value != property.Default)
            {
                WriteValue(json, node, property, value);
            }
        }

        foreach (var child in type.Children)
        {
            var nodes = node.All(child.Type.Keyword).ToArray();
            if (child.Many && nodes.Length > 0)
            {
                json.WriteStartArray(child.Json);
                for (var i = 0; i < nodes.Length; i++)
                {
                    json.WriteStartObject();
                    WriteContent(json, nodes[i], node, i);
                    json.WriteEndObject();
                }

                json.WriteEndArray();
            }
            else if (nodes.Length > 0 || (type.Keyword == "partition" && child.Json == "source" && node.Values.ContainsKey("type")))
            {
                json.WriteStartObject(child.Json);
                WriteContent(json, nodes.Length > 0 ? nodes[0] : new ModelNode(child.Type), node);
                json.WriteEndObject();
            }
        }

        if (type.Keyword == "table" && node.Find("calculationGroup") is not null && node.Find("partition") is null)
        {
            json.WriteStartArray("partitions");
            json.WriteStartObject();
            json.WriteString("name", "Partition");
            json.WriteString("mode", "import");
            json.WriteStartObject("source");
            json.WriteString("type", "calculationGroup");
            json.WriteEndObject();
            json.WriteEndObject();
            json.WriteEndArray();
        }
    }

    /// <summary>Writes the types that TMDL leaves out or puts elsewhere.</summary>
    private static void WriteType(Utf8JsonWriter json, ModelNode node, ModelNode? parent)
    {
        switch (node.Type.Keyword)
        {
            case "column" when node.Values.ContainsKey("expression") || node.Values.GetValueOrDefault("type") == "calculated":
                json.WriteString("type", "calculated");
                break;

            case "column" when parent!.All("partition").Any(partition => partition.Values.GetValueOrDefault("type") == "calculated"):
                json.WriteString("type", "calculatedTableColumn");
                if (!node.Values.ContainsKey("isNameInferred"))
                {
                    json.WriteBoolean("isNameInferred", false);
                }

                break;

            case "source" when parent!.Values.TryGetValue("type", out var type):
                json.WriteString("type", type);
                break;

            case "expression" when !node.Type.Compact:
                json.WriteString("kind", "m");
                break;

            case "member" when node.Values.GetValueOrDefault("memberType") != "activeDirectory":
                json.WriteString("identityProvider", node.Values.GetValueOrDefault("identityProvider", "AzureAD"));
                if (node.Values.GetValueOrDefault("memberType", "user") is var member and not "auto")
                {
                    json.WriteString("memberType", member);
                }

                break;

            case "extendedProperty" when IsJson(node):
                json.WriteString("type", "json");
                break;

            default:
                break;
        }
    }

    private static void WriteValue(Utf8JsonWriter json, ModelNode node, ModelProperty property, string value)
    {
        switch (node.Type.Keyword, property.Name)
        {
            case ("column" or "partition" or "extendedProperty" or "dataSource", "type"):
            case ("member", "memberType" or "identityProvider"):
            case ("column", "isDataTypeInferred") when !node.Values.ContainsKey("dataType"):
                return;

            case ("extendedProperty", "value") when IsJson(node):
            case ("linguisticMetadata", "content") when node.Values.GetValueOrDefault("contentType") == "json":
                WriteRaw(json, property.Json, value);
                return;

            default:
                break;
        }

        switch (property.Kind)
        {
            case ValueKind.Flag:
                json.WriteBoolean(property.Json, value == "true");
                break;

            case ValueKind.Number or ValueKind.Json:
                WriteRaw(json, property.Json, value);
                break;

            case ValueKind.Date:
                json.WriteString(property.Json, $"{value}T00:00:00");
                break;

            case ValueKind.Expression:
                WriteText(json, property.Json, value);
                break;

            default:
                json.WriteString(property.Json, value);
                break;
        }
    }

    private static void WriteReferences(Utf8JsonWriter json, ModelNode node, ModelProperty property)
    {
        if (!node.References.TryGetValue(property.Name, out var paths))
        {
            return;
        }

        if (property.Kind == ValueKind.References)
        {
            json.WriteStartArray(property.Json);
            foreach (var path in paths)
            {
                if (node.Type.Keyword == "relatedColumnDetails")
                {
                    json.WriteStartObject();
                    json.WriteString("groupingColumn", path[^1]);
                    json.WriteEndObject();
                }
                else
                {
                    json.WriteStringValue(path[^1]);
                }
            }

            json.WriteEndArray();
            return;
        }

        var target = paths[0];
        var (first, second, nested) = (node.Type.Keyword, property.Name) switch
        {
            ("relationship", "fromColumn") => ("fromTable", "fromColumn", false),
            ("relationship", "toColumn") => ("toTable", "toColumn", false),
            ("column", "columnOrigin") => ("columnOriginTable", "columnOriginColumn", false),
            (_, "defaultMeasure") => ("table", "measure", true),
            (_, "defaultHierarchy") => ("table", "hierarchy", true),
            (_, "defaultColumn" or "baseColumn" or "parameterValuesColumn") => ("table", "column", true),
            _ => (null, property.Json, false),
        };
        if (first is null)
        {
            json.WriteString(second, target[^1]);
            return;
        }

        if (target.Length != 2)
        {
            throw new ModelFormatException($"{property.Name} must name a table and an object in it");
        }

        if (nested)
        {
            json.WriteStartObject(property.Json);
        }

        json.WriteString(first, target[0]);
        json.WriteString(second, target[1]);
        if (nested)
        {
            json.WriteEndObject();
        }
    }

    /// <summary>Writes several lines as a list, as Power BI Desktop does.</summary>
    private static void WriteText(Utf8JsonWriter json, string name, string text)
    {
        if (!text.Contains('\n'))
        {
            json.WriteString(name, text);
            return;
        }

        json.WriteStartArray(name);
        foreach (var line in text.Split('\n'))
        {
            json.WriteStringValue(line);
        }

        json.WriteEndArray();
    }

    private static void WriteRaw(Utf8JsonWriter json, string name, string value)
    {
        try
        {
            using var document = JsonDocument.Parse(value);
            json.WritePropertyName(name);
            document.RootElement.WriteTo(json);
        }
        catch (JsonException)
        {
            throw new ModelFormatException($"the value of {name} is not valid JSON or not a number");
        }
    }

    private static bool IsJson(ModelNode node)
    {
        if (node.Values.GetValueOrDefault("type") == "string")
        {
            return false;
        }

        using var document = TmslReader.TryParseObject(node.Values.GetValueOrDefault("value", ""));
        return document is not null;
    }
}
