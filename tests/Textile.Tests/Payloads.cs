using System.Text;
using System.Text.Json.Nodes;

namespace Textile.Tests;

/// <summary>Minimal valid definitions for every kind.</summary>
internal static class Payloads
{
    public const string Notebook = """{"nbformat":4,"cells":[]}""";

    public static (string Path, string Text)[] Parts(string type, string? modelId = null) => type switch
    {
        "DataPipeline" => [("pipeline-content.json", """{"properties":{}}""")],
        "Dataflow" => [("queryMetadata.json", "{}"), ("mashup.pq", "section Section1;")],
        "Environment" => [("Setting/Sparkcompute.yml", "runtime_version: 1.3")],
        "Lakehouse" => [("lakehouse.metadata.json", "{}")],
        "Notebook" => [("notebook-content.py", "# Fabric notebook source")],
        "OrgApp" => [("definition.json", """{"elements":[]}""")],
        "Report" => [("definition.pbir", Pbir(modelId!)), ("definition/report.json", "{}")],
        "SemanticModel" => [("definition.pbism", "{}"), ("definition/model.tmdl", "model Model")],
        "UserDataFunction" => [("definition.json", "{}"), ("function_app.py", ""), ("resources/functions.json", "{}")],
        "VariableLibrary" => [("variables.json", "{}"), ("settings.json", "{}")],
        _ => throw new ArgumentOutOfRangeException(nameof(type)),
    };

    public static string Pbir(string modelId) =>
        $$$$"""{"version":"4.0","datasetReference":{"byConnection":{"connectionString":"semanticmodelid={{{{modelId}}}}"}}}""";

    public static string Platform(string type, string name, string? description = null, string? logicalId = null) =>
        new JsonObject
        {
            ["metadata"] = new JsonObject { ["type"] = type, ["displayName"] = name, ["description"] = description },
            ["config"] = new JsonObject { ["version"] = "2.0", ["logicalId"] = logicalId },
        }.ToJsonString();

    public static JsonObject Definition(string? format, params (string Path, string Text)[] parts) => new()
    {
        ["format"] = format,
        ["parts"] = new JsonArray([.. parts.Select(part => new JsonObject
        {
            ["path"] = part.Path,
            ["payload"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(part.Text)),
            ["payloadType"] = "InlineBase64",
        })]),
    };

    public static string Create(string type, string name, JsonObject definition) =>
        new JsonObject { ["displayName"] = name, ["type"] = type, ["definition"] = definition }.ToJsonString();

    public static string Update(JsonObject definition) => new JsonObject { ["definition"] = definition }.ToJsonString();
}
