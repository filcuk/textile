using System.Text.Json;
using Textile.Core;

namespace Textile.Fabric;

public sealed record RunJobRequest(JsonElement? ExecutionData, JsonElement? Parameters);

/// <summary>Checks what is passed to a job. Nothing runs, so the values have no effect.</summary>
public static class JobRequests
{
    private const int MaxNameLength = 256;

    public static void Check(Item item, JobType type, RunJobRequest? body)
    {
        CheckData(item, type, body?.ExecutionData);
        if (body?.Parameters is not { ValueKind: not JsonValueKind.Null } parameters)
        {
            return;
        }

        if (!type.TakesParameters)
        {
            throw ApiException.BadRequest(
                "FeatureNotAvailable", "Parameter is not allowed for this item type or this item job type");
        }

        CheckParameters(parameters, "name", "parameters", IsValid);
    }

    /// <summary>Checks the data for a job, or for all jobs of a schedule.</summary>
    public static void CheckData(Item item, JobType type, JsonElement? executionData)
    {
        if (executionData is not { ValueKind: not JsonValueKind.Null } data)
        {
            if (item.Type == Lakehouses.ItemType)
            {
                throw Invalid("executionData is required");
            }

            return;
        }

        if (data.ValueKind != JsonValueKind.Object)
        {
            throw Invalid("executionData must be an object");
        }

        if (item.Type == Lakehouses.ItemType)
        {
            Lakehouses.CheckMaintenance(data);
        }

        if (item.Type != "Dataflow" || type.Name != "Refresh")
        {
            return;
        }

        if (data.TryGetProperty("executeOption", out var option)
            && !(option.ValueKind == JsonValueKind.String
                && option.GetString() is "SkipApplyChanges" or "ApplyChangesIfNeeded"))
        {
            throw Invalid("executeOption must be SkipApplyChanges or ApplyChangesIfNeeded");
        }

        if (data.TryGetProperty("parameters", out var parameters) && parameters.ValueKind != JsonValueKind.Null)
        {
            CheckParameters(parameters, "parameterName", "executionData.parameters", (kind, _) => kind == "Automatic");
        }
    }

    /// <summary>Checks the data for the notebook-specific address, and returns the engine it asks for.</summary>
    public static string? ReadCompute(JsonElement? executionData, Definition? definition)
    {
        if (executionData is not { ValueKind: not JsonValueKind.Null } data)
        {
            return null;
        }

        var compute = DefinitionRules.Text(data, "compute");
        if (compute is not (NotebookCompute.Spark or NotebookCompute.Jupyter or NotebookCompute.DataWarehouse))
        {
            throw Invalid("executionData.compute must be Spark, Jupyter or DataWarehouse");
        }

        if (compute == NotebookCompute.DataWarehouse
            && DefinitionRules.Property(data, "computeConfiguration").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
        {
            throw Invalid("DataWarehouse does not support computeConfiguration");
        }

        return NotebookCompute.Read(definition) is { } actual && actual != compute
            ? throw ApiException.BadRequest(
                "ComputeTypeMismatch", $"The notebook is configured for {actual}, but the request asks for {compute}.")
            : compute;
    }

    private static void CheckParameters(JsonElement parameters, string nameField, string field, Func<string, JsonElement, bool> isValid)
    {
        if (parameters.ValueKind != JsonValueKind.Array)
        {
            throw Invalid($"{field} must be a list");
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var parameter in parameters.EnumerateArray())
        {
            var name = DefinitionRules.Text(parameter, nameField);
            if (string.IsNullOrEmpty(name) || name.Length > MaxNameLength)
            {
                throw Invalid($"each entry of {field} needs a {nameField} of at most {MaxNameLength} characters");
            }

            if (!names.Add(name))
            {
                throw Invalid($"parameter '{name}' appears more than once");
            }

            if (DefinitionRules.Text(parameter, "type") is not { } type
                || !parameter.TryGetProperty("value", out var value) || !isValid(type, value))
            {
                throw Invalid($"parameter '{name}' needs a known type and a value that matches it");
            }
        }
    }

    private static bool IsValid(string type, JsonElement value) => type switch
    {
        "Automatic" => true,
        "Boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        "Integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
        "Number" => value.ValueKind == JsonValueKind.Number,
        "Text" or "VariableReference" => value.ValueKind == JsonValueKind.String,
        "Guid" => value.ValueKind == JsonValueKind.String && Guid.TryParse(value.GetString(), out _),
        "DateTime" => value.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(value.GetString(), System.Globalization.CultureInfo.InvariantCulture, out _),
        _ => false,
    };

    private static ApiException Invalid(string reason) => ApiException.BadRequest("InvalidRequest", $"{reason}.");
}
