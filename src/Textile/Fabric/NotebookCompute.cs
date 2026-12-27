using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Textile.Core;

namespace Textile.Fabric;

/// <summary>Works out which engine a notebook runs on.</summary>
public static partial class NotebookCompute
{
    public const string Spark = "Spark";
    public const string Jupyter = "Jupyter";
    public const string DataWarehouse = "DataWarehouse";

    /// <summary>Returns the engine, or null if the notebook does not name a known kernel.</summary>
    public static string? Read(Definition? definition)
    {
        // Without a definition, the default notebook uses Spark.
        return definition is null
            ? Spark
            : Kernel(definition) switch
            {
                "synapse_pyspark" => Spark,
                "jupyter" => Jupyter,
                "sqldatawarehouse" => DataWarehouse,
                _ => null,
            };
    }

    private static string? Kernel(Definition definition)
    {
        if (definition.Format != "ipynb")
        {
            return definition.Parts.Select(part => KernelPattern().Match(Encoding.UTF8.GetString(part.Content)))
                .FirstOrDefault(match => match.Success)?.Groups[1].Value;
        }

        var notebook = definition.Parts.First(part => part.Path.EndsWith(".ipynb", StringComparison.OrdinalIgnoreCase));
        using var document = DefinitionRules.ParseJson(notebook.Path, notebook.Content);
        var metadata = DefinitionRules.Property(document.RootElement, "metadata");
        return DefinitionRules.Text(DefinitionRules.Property(metadata, "kernel_info"), "name")
            ?? DefinitionRules.Text(DefinitionRules.Property(metadata, "kernelspec"), "name");
    }

    // Each metadata line starts with a comment sign, which depends on the language.
    [GeneratedRegex("""META\s+"kernel_info":\s*\{\s*\S+\s*META\s+"name":\s*"([^"]+)""", RegexOptions.CultureInvariant)]
    private static partial Regex KernelPattern();
}
