using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Textile.Models;

/// <summary>Reads a model from TMSL, the JSON of <c>model.bim</c>.</summary>
public static class TmslReader
{
    // What the service works out by itself. Microsoft's library leaves these out of TMDL too.
    private static readonly HashSet<string> Ignored =
    [
        "modifiedTime", "structureModifiedTime", "refreshedTime", "state", "errorMessage", "attributeHierarchy", "stringIndex",
        "fullTextIndex", "createdTimestamp", "lastUpdate", "lastSchemaUpdate", "lastProcessed",
    ];

    private static readonly JsonWriterOptions Indented = new()
    {
        Indented = true,
        NewLine = "\n",
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static (ModelNode Database, ModelNode Model) Read(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("model", out var modelJson))
        {
            throw new ModelFormatException("model.bim has no model");
        }

        var database = ReadObject(ModelTypes.Database, root, "model");
        var model = ReadObject(ModelTypes.Model, modelJson);
        model.Name ??= "Model";
        return (database, model);
    }

    private static ModelNode ReadObject(ModelType type, JsonElement json, params ReadOnlySpan<string> skipped)
    {
        if (json.ValueKind != JsonValueKind.Object)
        {
            throw new ModelFormatException($"a {type.Keyword} is not a JSON object");
        }

        var node = new ModelNode(type);
        foreach (var entry in json.EnumerateObject())
        {
            if (!Ignored.Contains(entry.Name) && !skipped.Contains(entry.Name) && entry.Value.ValueKind != JsonValueKind.Null
                && !ReadSpecial(node, json, entry))
            {
                ReadEntry(node, entry);
            }
        }

        if (type.NameKey is not null && node.Name is null && type != ModelTypes.Database && type != ModelTypes.Model)
        {
            throw new ModelFormatException($"a {type.Keyword} has no name");
        }

        Finish(node, json);

        // The same order as in TMDL, whichever order the JSON has.
        var order = type.Children.Select(child => child.Type).ToList();
        var sorted = node.Children.OrderBy(child => order.IndexOf(child.Type)).ToArray();
        node.Children.Clear();
        node.Children.AddRange(sorted);
        return node;
    }

    private static void ReadEntry(ModelNode node, JsonProperty entry)
    {
        var type = node.Type;
        if (entry.Name == type.NameKey)
        {
            node.Name = Text(entry);
        }
        else if (entry.Name == "description")
        {
            node.Description = Text(entry);
        }
        else if (type.Properties.Prepend(type.Main).FirstOrDefault(property => property?.Json == entry.Name) is { } property)
        {
            ReadValue(node, property, entry);
        }
        else if (type.Children.FirstOrDefault(child => child.Json == entry.Name) is { } child)
        {
            if (child.Many && entry.Value.ValueKind != JsonValueKind.Array)
            {
                throw new ModelFormatException($"{entry.Name} is not a list");
            }

            node.Children.AddRange(child.Many
                ? entry.Value.EnumerateArray().Select(item => ReadObject(child.Type, item))
                : [ReadObject(child.Type, entry.Value)]);
        }
        else
        {
            throw new ModelFormatException($"textile does not know the property {entry.Name} of a {type.Keyword}");
        }
    }

    private static void ReadValue(ModelNode node, ModelProperty property, JsonProperty entry)
    {
        switch (property.Kind)
        {
            case ValueKind.Reference:
                node.References[property.Name] = [Path(entry.Value)];
                break;

            case ValueKind.References when entry.Value.ValueKind == JsonValueKind.Array:
                node.References[property.Name] = [.. entry.Value.EnumerateArray().Select(Path)];
                break;

            case ValueKind.Flag when entry.Value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                node.Values[property.Name] = entry.Value.GetBoolean() ? "true" : "false";
                break;

            case ValueKind.Number when entry.Value.ValueKind == JsonValueKind.Number:
                node.Values[property.Name] = entry.Value.GetRawText();
                break;

            case ValueKind.Json when entry.Value.ValueKind == JsonValueKind.Object:
                node.Values[property.Name] = Format(entry.Value);
                break;

            case ValueKind.Date:
                // TMDL has dates only.
                var date = Text(entry).TrimEnd('Z');
                node.Values[property.Name] = date.EndsWith("T00:00:00", StringComparison.Ordinal)
                    ? date[..^9]
                    : throw new ModelFormatException($"{entry.Name} is not a date at midnight");
                break;

            case ValueKind.Text or ValueKind.LongText or ValueKind.Word or ValueKind.Expression:
                node.Values[property.Name] = Text(entry);
                break;

            default:
                throw new ModelFormatException($"{entry.Name} has an unexpected type");
        }
    }

    /// <summary>Handles what TMSL and TMDL arrange differently. Returns false for everything else.</summary>
    private static bool ReadSpecial(ModelNode node, JsonElement json, JsonProperty entry)
    {
        switch (node.Type.Keyword, entry.Name)
        {
            case ("column", "type"):
                // The other types follow from the expression, or from the table.
                if (entry.Value.ValueEquals("calculated")
                    && (!json.TryGetProperty("expression", out var expression) || expression.ValueKind == JsonValueKind.Null
                        || (expression.ValueKind == JsonValueKind.String && expression.ValueEquals(""))))
                {
                    node.Values["type"] = "calculated";
                }

                return true;

            case ("column", "dataType"):
                return Is(json, "isDataTypeInferred", JsonValueKind.True)
                    || entry.Value.ValueEquals("automatic") || entry.Value.ValueEquals("unknown");

            // TMDL shows this by leaving out the data type.
            case ("column", "isDataTypeInferred"):
                return true;

            case ("column", "columnOriginTable" or "columnOriginColumn"):
                AddEndpoint(node, "columnOrigin", json, "columnOriginTable", "columnOriginColumn");
                return true;

            case ("relationship", "fromTable" or "fromColumn"):
                AddEndpoint(node, "fromColumn", json, "fromTable", "fromColumn");
                return true;

            case ("relationship", "toTable" or "toColumn"):
                AddEndpoint(node, "toColumn", json, "toTable", "toColumn");
                return true;

            // There is only one kind of each. Measures get their type from the expression, and the
            // order of levels and calculation items follows from their position.
            case ("relationship", "type") when entry.Value.ValueEquals("singleColumn"):
            case ("expression", "kind") when entry.Value.ValueEquals("m"):
            case ("measure", "dataType"):
            case ("level" or "calculationItem", "ordinal") when entry.Value.ValueKind == JsonValueKind.Number:
            case ("extendedProperty", "type"):
                return true;

            // The library drops the ID, because it differs between tenants.
            case ("member", "memberId"):
                return true;

            case ("extendedProperty", "value") when entry.Value.ValueKind == JsonValueKind.Object:
                node.Values["value"] = Format(entry.Value);
                return true;

            case ("extendedProperty", "value"):
                node.Values["value"] = Text(entry);
                if (TryParseObject(node.Values["value"]) is { } document)
                {
                    document.Dispose();
                    node.Values["type"] = "string";
                }

                return true;

            case ("linguisticMetadata", "content") when entry.Value.ValueKind == JsonValueKind.Object:
                node.Values["content"] = Format(entry.Value);
                return true;

            case ("partition", "source"):
                var type = entry.Value.ValueKind == JsonValueKind.Object && entry.Value.TryGetProperty("type", out var name)
                    ? name.GetString()!
                    : throw new ModelFormatException("a partition source has no type");
                if (type != "none")
                {
                    node.Values["type"] = type;
                }

                var source = ReadObject(node.Type.Children[0].Type, entry.Value, "type");
                if (source.Values.Count + source.References.Count > 0)
                {
                    node.Children.Add(source);
                }

                return true;

            default:
                return false;
        }
    }

    private static void Finish(ModelNode node, JsonElement json)
    {
        switch (node.Type.Keyword)
        {
            case "member" when !json.TryGetProperty("identityProvider", out _):
                node.Values["memberType"] = "activeDirectory";
                break;

            case "member":
                node.Values.TryAdd("memberType", "auto");
                break;

            case "refreshPolicy":
                node.Values.TryAdd("policyType", "basic");
                break;

            case "dataSource":
                node.Values.TryAdd("type", "provider");
                break;

            case "hierarchy":
                SortByOrdinal(node, json, "level", "levels");
                break;

            case "calculationGroup":
                SortByOrdinal(node, json, "calculationItem", "calculationItems");
                break;

            case "table":
                node.Children.RemoveAll(child => IsRowNumber(json, child) || IsDefaultPartition(child));
                break;

            default:
                break;
        }
    }

    private static void SortByOrdinal(ModelNode node, JsonElement json, string keyword, string list)
    {
        if (!json.TryGetProperty(list, out var items))
        {
            return;
        }

        var ordinals = items.EnumerateArray()
            .Select(item => item.TryGetProperty("ordinal", out var ordinal) ? ordinal.GetInt32() : int.MaxValue);
        var sorted = node.All(keyword).Zip(ordinals).OrderBy(pair => pair.Second).Select(pair => pair.First).ToArray();
        node.Children.RemoveAll(child => child.Type.Keyword == keyword);
        node.Children.AddRange(sorted);
    }

    /// <summary>Every table has a hidden row number column, which older files list.</summary>
    private static bool IsRowNumber(JsonElement table, ModelNode child) => child.Type.Keyword == "column"
        && table.GetProperty("columns").EnumerateArray().Any(column =>
            column.TryGetProperty("type", out var type) && type.ValueEquals("rowNumber")
            && column.GetProperty("name").ValueEquals(child.Name));

    /// <summary>Tables with a calculation group have this partition unless the file says otherwise.</summary>
    private static bool IsDefaultPartition(ModelNode node) => node is
    {
        Type.Keyword: "partition", Name: "Partition", Description: null, Children.Count: 0, References.Count: 0, Values.Count: 2
    } && node.Values["type"] == "calculationGroup" && node.Values.GetValueOrDefault("mode") == "import";

    private static void AddEndpoint(ModelNode node, string property, JsonElement json, string table, string column)
    {
        if (!json.TryGetProperty(table, out var tableName) || !json.TryGetProperty(column, out var columnName))
        {
            throw new ModelFormatException($"{property} needs {table} and {column}");
        }

        node.References[property] = [[.. Path(tableName), .. Path(columnName)]];
    }

    /// <summary>Reads a name, or an object such as <c>{"table":"T","column":"C"}</c> as a path.</summary>
    private static string[] Path(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => [value.GetString()!],
        JsonValueKind.Object when value.EnumerateObject().All(part => part.Value.ValueKind == JsonValueKind.String) =>
        [
            .. value.EnumerateObject().OrderBy(part => part.Name == "table" ? 0 : 1).Select(part => part.Value.GetString()!),
        ],
        _ => throw new ModelFormatException("a reference is neither a name nor a set of names"),
    };

    /// <summary>Reads text, which TMSL may store as a list of lines.</summary>
    private static string Text(JsonProperty entry) => entry.Value.ValueKind switch
    {
        JsonValueKind.String => entry.Value.GetString()!.ReplaceLineEndings("\n"),
        JsonValueKind.Array when entry.Value.EnumerateArray().All(line => line.ValueKind == JsonValueKind.String) =>
            string.Join('\n', entry.Value.EnumerateArray().Select(line => line.GetString())).ReplaceLineEndings("\n"),
        _ => throw new ModelFormatException($"{entry.Name} is not text"),
    };

    private static bool Is(JsonElement json, string name, JsonValueKind kind) =>
        json.TryGetProperty(name, out var value) && value.ValueKind == kind;

    /// <summary>Parses text that is a JSON object, or returns null.</summary>
    public static JsonDocument? TryParseObject(string text)
    {
        if (!text.TrimStart().StartsWith('{'))
        {
            return null;
        }

        try
        {
            return JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Format(JsonElement value)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, Indented))
        {
            value.WriteTo(writer);
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }
}
