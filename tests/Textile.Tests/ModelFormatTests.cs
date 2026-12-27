using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AnalysisServices;
using Microsoft.AnalysisServices.Tabular;
using Textile.Core;
using Textile.Fabric;
using Textile.Models;
using Xunit;
using JsonSerializer = Microsoft.AnalysisServices.Tabular.JsonSerializer;
using ModelType = Textile.Models.ModelType;
using TmdlSerializer = Microsoft.AnalysisServices.Tabular.TmdlSerializer;

namespace Textile.Tests;

/// <summary>Compares conversions with Microsoft's library, which textile itself cannot ship.</summary>
public sealed class ModelFormatTests() : ApiTestBase(new TextileOptions { Synchronous = true })
{
    private const string Bim = """
        {"name":"M","compatibilityLevel":1600,"model":{"culture":"en-US","tables":[{"name":"T",
          "columns":[{"name":"A","dataType":"int64","sourceColumn":"A"}],
          "partitions":[{"name":"T","mode":"import","source":{"type":"m","expression":["let","  x = 1","in","  x"]}}]}]}}
        """;

    private static readonly JsonObject Models =
        JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Models.json")))!.AsObject();

    public static TheoryData<string> Samples => [.. Models.Select(model => model.Key)];

    [Theory]
    [MemberData(nameof(Samples))]
    public void Conversions_match_the_library(string name)
    {
        var json = Models[name]!.ToJsonString();
        var folder = Path.Combine(Path.GetTempPath(), $"textile-{Guid.NewGuid()}");
        try
        {
            TmdlSerializer.SerializeDatabaseToFolder(
                JsonSerializer.DeserializeDatabase(json, null, CompatibilityMode.PowerBI), folder);
            var expected = Directory.GetFiles(folder, "*", SearchOption.AllDirectories).ToDictionary(
                path => $"definition/{Path.GetRelativePath(folder, path).Replace('\\', '/')}",
                path => File.ReadAllText(path).ReplaceLineEndings("\n"));

            var tmdl = ModelFormats.Convert(Tmsl(json), "TMDL");
            Assert.Equal(expected.Keys.Order(StringComparer.Ordinal), tmdl.Parts.Select(part => part.Path).Order(StringComparer.Ordinal));
            Assert.All(tmdl.Parts, part => Assert.Equal(expected[part.Path], Encoding.UTF8.GetString(part.Content)));

            var tmsl = Assert.Single(ModelFormats.Convert(tmdl, "TMSL").Parts);
            var library = JsonSerializer.SerializeDatabase(TmdlSerializer.DeserializeDatabaseFromFolder(folder));
            AssertSame(JsonNode.Parse(library), JsonNode.Parse(tmsl.Content), "");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void Samples_use_every_property_and_object()
    {
        var used = new HashSet<string>();
        foreach (var (_, json) in Models)
        {
            using var document = JsonDocument.Parse(json!.ToJsonString());
            var (database, model) = TmslReader.Read(document.RootElement);
            Collect(database, "", used);
            Collect(model, "", used);
        }

        var known = new HashSet<string>();
        CollectKnown(ModelTypes.Database, "", known);
        CollectKnown(ModelTypes.Model, "", known);

        // These can only come from TMDL.
        known.ExceptWith(["database.compatibilityMode", "database.language", "model/table/column.isDataTypeInferred"]);
        Assert.Equal([], known.Except(used).Order());
    }

    [Theory]
    [InlineData("database D\n\tcompatibilityLevel: 1600\n\tcompatibilityMode: powerBI\n", "compatibilityMode")]
    [InlineData("table T\n\tcolumn A\n\t\tisDataTypeInferred\n\n\tcolumn B = 1\n\t\tisDataTypeInferred\n\t\tdataType: string\n", null)]
    [InlineData("culture cs-CZ\n", "\"culture\"")]
    [InlineData("TABLE T\n    COLUMN A\n        DATATYPE: int64\n        IsHidden\n", null)]
    [InlineData("table T\n\tmeasure m =\n\n\t\t\t  a\n\t\t\t    b  \n\n\t\t\t  c\n\n\t\tformatString: \"a \"\"b\"\"\"\n", null)]
    [InlineData("table T\n\tmeasure m = ```\n\t\t\ta \n\t\t\t\n\t\t\t```\n\ntable T\n\tisHidden: false\n\tdataCategory: Time\n", null)]
    [InlineData("ref table a\nref table b\ntable b\ntable a\n", null)]
    public void Other_layouts_are_read_as_the_library_reads_them(string text, string? absent)
    {
        var folder = Path.Combine(Path.GetTempPath(), $"textile-{Guid.NewGuid()}");
        Directory.CreateDirectory(folder);
        try
        {
            // The library uses the newest level when there is none.
            text = text.StartsWith("database", StringComparison.Ordinal) ? text : $"{text}\ndatabase D\n\tcompatibilityLevel: 1600\n";
            File.WriteAllText(Path.Combine(folder, "a.tmdl"), text);
            var library = JsonSerializer.SerializeDatabase(TmdlSerializer.DeserializeDatabaseFromFolder(folder));
            var tmsl = Assert.Single(ModelFormats.Convert(Tmdl(text), "TMSL").Parts);
            AssertSame(JsonNode.Parse(library), JsonNode.Parse(tmsl.Content), "");
            if (absent is not null)
            {
                Assert.DoesNotContain(absent, Encoding.UTF8.GetString(tmsl.Content), StringComparison.Ordinal);
            }
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Theory]
    [InlineData("table T\n\tnews: 1\n", "definition/a.tmdl, line 2: textile does not know 'news' here")]
    [InlineData("table T\n\tisHidden: maybe\n", "line 2: isHidden must be true or false")]
    [InlineData("table T\n\tlineageTag: a\n\tlineageTag: b\n", "line 3: lineageTag is given twice")]
    [InlineData("table 'T\n", "line 1: a name has no closing quote")]
    [InlineData("table T\n\tmeasure m = ```\n\t\t\t1\n", "line 2: the closing ``` is missing")]
    [InlineData("\ttable T\n", "line 1: unexpected indentation")]
    [InlineData("/// text\n\ntable T\n", "line 2: a description must stand directly before an object")]
    [InlineData("table T\n\tlineageTag: \"a\"b\"\n", "line 2: quotes inside a quoted value must be doubled")]
    [InlineData("dataSource S\n\tmaxConnections: 5\n", "the data source 'S' is structured")]
    public void Tmdl_that_cannot_be_read_is_refused(string text, string reason) =>
        AssertRefused(Tmdl(text), "TMSL", reason);

    [Theory]
    [InlineData("""{"name":"M"}""", "model.bim has no model")]
    [InlineData("""{"model":{"news":1}}""", "textile does not know the property news of a model")]
    [InlineData("""{"model":{"tables":[{}]}}""", "a table has no name")]
    [InlineData("""{"model":{"tables":{}}}""", "tables is not a list")]
    [InlineData("""{"model":{"tables":[{"name":"T","isHidden":"x"}]}}""", "isHidden has an unexpected type")]
    [InlineData("""{"model":{"tables":[{"name":"T","lineageTag":"a\nb"}]}}""", "TMDL has no way to write lineageTag with several lines")]
    [InlineData("""{"model":{"tables":[{"name":"T\tU"}]}}""", "TMDL names cannot have tabs or line breaks")]
    public void Tmsl_that_cannot_be_converted_is_refused(string json, string reason) =>
        AssertRefused(Tmsl(json), "TMDL", reason);

    [Fact]
    public async Task Models_are_returned_in_the_requested_format()
    {
        var root = $"/v1/workspaces/{await CreateWorkspaceAsync()}";
        var model = await CreateAsync($"{root}/items", Payloads.Create("SemanticModel", "M", Payloads.Definition("TMSL",
            ("definition.pbism", """{"version":"4.0"}"""), ("model.bim", Bim), ("diagramLayout.json", "{}"))));

        var tmdl = await GetPartsAsync($"{root}/items/{model}/getDefinition", "TMDL");
        Assert.Equal(
            [".platform", "definition.pbism", "definition/database.tmdl", "definition/model.tmdl", "definition/tables/T.tmdl", "diagramLayout.json"],
            tmdl.Keys.Order(StringComparer.Ordinal));
        Assert.Contains("\n\t\t\t\tlet\n\t\t\t\t  x = 1\n", tmdl["definition/tables/T.tmdl"], StringComparison.Ordinal);

        // What was stored comes back unchanged.
        Assert.Equal(Bim, (await GetPartsAsync($"{root}/semanticModels/{model}/getDefinition?format=TMSL", "TMSL"))["model.bim"]);

        await UpdateDefinitionAsync($"{root}/items/{model}", "TMDL", tmdl);
        var tmsl = await GetPartsAsync($"{root}/semanticModels/{model}/getDefinition?format=TMSL", "TMSL");
        Assert.Equal([".platform", "definition.pbism", "diagramLayout.json", "model.bim"], tmsl.Keys.Order(StringComparer.Ordinal));
        AssertSame(JsonNode.Parse(Bim), JsonNode.Parse(tmsl["model.bim"]), "");
    }

    private async Task<Dictionary<string, string>> GetPartsAsync(string path, string format)
    {
        var definition = (await SendAsync(HttpStatusCode.OK, "POST", path)).GetProperty("definition");
        Assert.Equal(format, definition.GetProperty("format").GetString());
        return definition.GetProperty("parts").EnumerateArray().ToDictionary(
            part => part.GetProperty("path").GetString()!,
            part => Encoding.UTF8.GetString(part.GetProperty("payload").GetBytesFromBase64()));
    }

    private Task<JsonElement> UpdateDefinitionAsync(string item, string format, Dictionary<string, string> parts) =>
        SendAsync(HttpStatusCode.OK, "POST", $"{item}/updateDefinition",
            Payloads.Update(Payloads.Definition(format, [.. parts.Select(part => (part.Key, part.Value))])));

    private static Definition Tmsl(string json) => new("TMSL", [new DefinitionPart("model.bim", Encoding.UTF8.GetBytes(json))]);

    private static Definition Tmdl(string text) => new("TMDL", [new DefinitionPart("definition/a.tmdl", Encoding.UTF8.GetBytes(text))]);

    private static void AssertRefused(Definition definition, string format, string reason)
    {
        var error = Assert.Throws<ApiException>(() => ModelFormats.Convert(definition, format));
        Assert.Contains("converting this semantic model", error.Message, StringComparison.Ordinal);
        Assert.Contains(reason, error.Message, StringComparison.Ordinal);
    }

    /// <summary>Compares JSON, where text may also be a list of lines and the order of properties is free.</summary>
    private static void AssertSame(JsonNode? expected, JsonNode? actual, string path)
    {
        if (expected is JsonObject first && actual is JsonObject second)
        {
            // The library writes null for a database without a name.
            var names = first.Where(entry => entry.Value is not null).Select(entry => entry.Key);
            Assert.Equal($"{path}: {string.Join(' ', names.Order())}", $"{path}: {string.Join(' ', second.Select(entry => entry.Key).Order())}");
            foreach (var (name, value) in second)
            {
                AssertSame(first[name], value, $"{path}/{name}");
            }
        }
        else if (Text(expected) is { } text)
        {
            Assert.Equal($"{path}: {text}", $"{path}: {Text(actual)}");
        }
        else if (expected is JsonArray left && actual is JsonArray right)
        {
            Assert.Equal($"{path}: {left.Count}", $"{path}: {right.Count}");
            for (var i = 0; i < left.Count; i++)
            {
                AssertSame(left[i], right[i], $"{path}/{i}");
            }
        }
        else
        {
            Assert.Equal($"{path}: {expected?.ToJsonString()}", $"{path}: {actual?.ToJsonString()}");
        }
    }

    private static string? Text(JsonNode? node) => node switch
    {
        JsonValue value when value.GetValueKind() == JsonValueKind.String => value.GetValue<string>().ReplaceLineEndings("\n"),
        JsonArray { Count: > 0 } lines when lines.All(line => line?.GetValueKind() == JsonValueKind.String) =>
            string.Join('\n', lines.Select(line => line!.GetValue<string>())),
        _ => null,
    };

    private static void Collect(ModelNode node, string path, HashSet<string> used)
    {
        path = path.Length == 0 ? node.Type.Keyword : $"{path}/{node.Type.Keyword}";
        used.Add(path);
        used.UnionWith(node.Values.Keys.Concat(node.References.Keys).Select(name => $"{path}.{name}"));
        node.Children.ForEach(child => Collect(child, path, used));
    }

    private static void CollectKnown(ModelType type, string path, HashSet<string> known)
    {
        path = path.Length == 0 ? type.Keyword : $"{path}/{type.Keyword}";
        known.Add(path);
        known.UnionWith(type.Properties.Prepend(type.Main).OfType<ModelProperty>().Select(property => $"{path}.{property.Name}"));
        foreach (var child in type.Children)
        {
            CollectKnown(child.Type, path, known);
        }
    }
}
