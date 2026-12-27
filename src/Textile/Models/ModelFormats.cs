using System.Data.Common;
using Textile.Core;
using Textile.Fabric;

namespace Textile.Models;

/// <summary>Converts semantic models between TMDL and TMSL.</summary>
public static class ModelFormats
{
    public const string Tmdl = "TMDL";
    public const string Tmsl = "TMSL";
    private const string TmslPath = "model.bim";
    private const string Hidden = "********";
    private static readonly string[] Secrets = ["password", "pwd"];

    /// <summary>Converts the model itself and keeps all other parts.</summary>
    public static Definition Convert(Definition definition, string format)
    {
        try
        {
            var model = definition.Parts.Where(IsModel).ToArray();
            return new Definition(format, [.. definition.Parts.Except(model), .. format == Tmdl ? ToTmdl(model[0]) : ToTmsl(model)]);
        }
        catch (ModelFormatException error)
        {
            throw error.ToApiException();
        }
    }

    private static bool IsModel(DefinitionPart part) => part.Path == TmslPath
        || (part.Path.StartsWith("definition/", StringComparison.Ordinal)
            && part.Path.EndsWith(".tmdl", StringComparison.OrdinalIgnoreCase));

    private static IReadOnlyList<DefinitionPart> ToTmdl(DefinitionPart part)
    {
        using var document = DefinitionRules.ParseJson(part.Path, part.Content);
        var (database, model) = TmslReader.Read(document.RootElement);
        CheckDataSources(model);
        return TmdlWriter.Write(database, model);
    }

    private static IReadOnlyList<DefinitionPart> ToTmsl(DefinitionPart[] parts)
    {
        var (database, model) = TmdlReader.Read(parts);
        CheckDataSources(model);
        return [TmslWriter.Write(database, model)];
    }

    /// <summary>Hides passwords, as Microsoft's library does.</summary>
    private static void CheckDataSources(ModelNode model)
    {
        foreach (var source in model.All("dataSource"))
        {
            if (source.Values.GetValueOrDefault("type") != "provider")
            {
                throw new ModelFormatException($"the data source '{source.Name}' is structured, which textile does not support");
            }

            if (source.Values.ContainsKey("password"))
            {
                source.Values["password"] = Hidden;
            }

            if (source.Values.TryGetValue("connectionString", out var connection))
            {
                source.Values["connectionString"] = HidePassword(connection);
            }
        }
    }

    private static string HidePassword(string connection)
    {
        try
        {
            var values = new DbConnectionStringBuilder { ConnectionString = connection };
            var secrets = Secrets.Where(name => values.TryGetValue(name, out var value) && value is string { Length: > 0 }).ToArray();
            foreach (var name in secrets)
            {
                values[name] = Hidden;
            }

            return secrets.Length > 0 ? values.ConnectionString : connection;
        }
        catch (ArgumentException)
        {
            // It may hold a password in a place that nobody can tell.
            return Hidden;
        }
    }
}
