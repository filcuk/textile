using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Xml;
using Textile.Control;
using Textile.Core;
using Textile.Fabric;

namespace Textile.PowerBi;

public sealed record ImportedReport(string Id, string Name, string WebUrl, string EmbedUrl);

public sealed record ImportedDataset(string Id, string Name, string WebUrl);

public sealed record ImportError(string Code, IReadOnlyList<ImportErrorDetail> Details);

public sealed record ImportErrorDetail(string Code, string Message);

public sealed record ImportResponse(
    string Id,
    string? Name = null,
    string? ImportState = null,
    string? CreatedDateTime = null,
    string? UpdatedDateTime = null,
    IReadOnlyList<ImportedReport>? Reports = null,
    IReadOnlyList<ImportedDataset>? Datasets = null,
    ImportError? Error = null);

public sealed record ImportList(
    [property: JsonPropertyName("@odata.context")] string Context, IReadOnlyList<ImportResponse> Value);

/// <summary>Uploads of <c>.pbix</c>, <c>.xlsx</c>, <c>.rdl</c> and Gen1 dataflow <c>model.json</c> files.</summary>
public static class Imports
{
    private const string Abort = "Abort";
    private const string Overwrite = "Overwrite";
    private const string CreateOrOverwrite = "CreateOrOverwrite";
    private const string GenerateUniqueName = "GenerateUniqueName";
    private const string Ignore = "Ignore";
    private static readonly string[] NameConflicts = [Ignore, Abort, Overwrite, CreateOrOverwrite, GenerateUniqueName];

    public static void MapImports(this IEndpointRouteBuilder routes)
    {
        foreach (var root in Groups.Scopes)
        {
            var list = $"{root}/imports";

            routes.MapPost(list, async (
                HttpRequest request, Store store, TextileClock clock, TextileOptions options, Faults faults) =>
            {
                var group = Groups.Find(store, request);
                var folderId = RequestReader.ParseOptionalId(request.Query["subfolderObjectId"], "subfolderObjectId");
                var fileName = request.Query["datasetDisplayName"].ToString().Trim();
                var conflict = ReadNameConflict(request);
                var skipReport = ReadSkipReport(request);
                var content = await ReadFileAsync(request);
                var now = clock.GetUtcNow();
                var import = new Import(
                    Guid.NewGuid().ToString(), group.Id, "", null, null, null, now, now + options.OperationDuration)
                {
                    FolderId = folderId,
                };

                FaultOutcome? fault = null;
                store.InTransactionIf(() =>
                {
                    if (folderId is not null)
                    {
                        store.GetFolder(group.Id, folderId);
                    }

                    import = fileName.ToUpperInvariant() switch
                    {
                        "" => throw Invalid("datasetDisplayName is required."),
                        "MODEL.JSON" when group.Type == "Personal" => throw Invalid("My workspace cannot contain dataflows."),
                        "MODEL.JSON" when folderId is not null => throw Invalid("Dataflows cannot be imported into folders."),
                        "MODEL.JSON" => ImportDataflow(store, import, content, Allow(conflict, Abort, GenerateUniqueName), skipReport),
                        var name when name.EndsWith(".RDL", StringComparison.Ordinal) =>
                            ImportRdl(store, import with { Name = fileName[..^4] }, content, Allow(conflict, Abort, Overwrite), skipReport),
                        var name when name.EndsWith(".XLSX", StringComparison.Ordinal) =>
                            ImportXlsx(store, import with { Name = fileName[..^5] }, content, AllowModel(conflict), skipReport),
                        var name => ImportPbix(
                            store,
                            import with { Name = name.EndsWith(".PBIX", StringComparison.Ordinal) ? fileName[..^5] : fileName },
                            content,
                            AllowModel(conflict),
                            skipReport),
                    };
                    fault = faults.TakeOutcome(request.HttpContext);
                    return fault is null;
                });
                store.AddImport(fault is null ? import : import with
                {
                    ReportId = null,
                    SemanticModelId = null,
                    CompletesAt = FaultOutcome.EndsAt(now, options.OperationDuration, fault),
                    Failure = fault.Failure,
                });
                return Results.Json(
                    new ImportResponse(import.Id), TextileJsonContext.Default.ImportResponse, statusCode: 202);
            });

            routes.MapGet($"{list}/{{importId}}", (
                string importId, HttpRequest request, Store store, TextileClock clock) =>
            {
                var group = Groups.Find(store, request);
                var id = RequestReader.ParseId(importId, "importId");
                return Results.Ok(Render(
                    request, store.FindImport(group.Id, id) ?? throw Groups.NotFound("Import", id), clock.GetUtcNow()));
            });

            routes.MapGet(list, (HttpRequest request, Store store, TextileClock clock) =>
            {
                var group = Groups.Find(store, request);
                var now = clock.GetUtcNow();
                return Results.Ok(new ImportList(
                    Groups.Context(request, "imports"),
                    [.. store.ListImports(group.Id).Select(import => Render(request, import, now))]));
            });
        }
    }

    private static ImportResponse Render(HttpRequest request, Import import, DateTimeOffset now)
    {
        var done = now >= import.CompletesAt;
        return new ImportResponse(
            import.Id,
            import.Name,
            !done ? "Publishing" : import.Failure is null ? "Succeeded" : "Failed",
            Groups.FormatTime(import.CreatedAt),
            Groups.FormatTime(done ? import.CompletesAt : import.CreatedAt),
            done && import.ReportId is { } report
                ? [new ImportedReport(
                    report,
                    import.Name,
                    Reports.WebUrl(request, import.WorkspaceId, import.ReportType!, report),
                    Reports.EmbedUrl(request, import.WorkspaceId, import.ReportType!, report))]
                : [],
            done && import.SemanticModelId is { } model
                ? [new ImportedDataset(model, import.Name, Datasets.WebUrl(request, import.WorkspaceId, model))]
                : [],
            done && import.Failure is { } failure
                ? new ImportError(failure.Code, [new ImportErrorDetail(failure.Code, failure.Message)])
                : null);
    }

    private static string ReadNameConflict(HttpRequest request)
    {
        var value = request.Query["nameConflict"].ToString();
        return value.Length == 0
            ? Ignore
            : NameConflicts.FirstOrDefault(known => known.Equals(value, StringComparison.OrdinalIgnoreCase))
                ?? throw Invalid($"nameConflict must be one of {string.Join(", ", NameConflicts)}.");
    }

    private static string Allow(string conflict, params ReadOnlySpan<string> allowed) => allowed.Contains(conflict)
        ? conflict
        : throw Invalid($"nameConflict for this file type must be one of {string.Join(", ", allowed)}.");

    private static string AllowModel(string conflict) => Allow(conflict, Ignore, Abort, Overwrite, CreateOrOverwrite);

    private static bool ReadSkipReport(HttpRequest request)
    {
        var value = request.Query["skipReport"].ToString();
        return value.Length > 0
            && (value.Equals("true", StringComparison.OrdinalIgnoreCase)
                ? true
                : throw Invalid("skipReport must be true when it is given."));
    }

    private static async Task<byte[]> ReadFileAsync(HttpRequest request)
    {
        if (!request.HasFormContentType)
        {
            throw ApiException.NotEmulated("imports other than multipart file uploads");
        }

        try
        {
            var form = await request.ReadFormAsync(request.HttpContext.RequestAborted);
            if (form.Files.Count != 1)
            {
                throw Invalid("Send exactly one file.");
            }

            using var buffer = new MemoryStream();
            await form.Files[0].CopyToAsync(buffer, request.HttpContext.RequestAborted);
            return buffer.ToArray();
        }
        catch (InvalidDataException error)
        {
            throw Invalid($"The upload is not valid: {error.Message}");
        }
    }

    private static Import ImportRdl(Store store, Import import, byte[] content, string conflict, bool skipReport)
    {
        RefuseSkipReport(skipReport);
        CheckRdl(content);
        var existing = store.FindItem(import.WorkspaceId, Reports.Paginated, import.Name);
        CheckConflict(conflict, existing, import.Name);
        return import with
        {
            ReportId = Save(store, import, Reports.Paginated, existing, new Definition(null, [new("report.rdl", content)])),
            ReportType = Reports.Paginated,
        };
    }

    private static Import ImportPbix(Store store, Import import, byte[] content, string conflict, bool skipReport)
    {
        var file = Pbix.Read(content);
        return skipReport && !file.HasModel
            ? throw Invalid("skipReport needs a .pbix that contains a semantic model.")
            : ImportModelAndReport(store, import, file, new Definition(Pbix.Format, [new("report.pbix", content)]), conflict, skipReport);
    }

    private static Import ImportXlsx(Store store, Import import, byte[] content, string conflict, bool skipReport)
    {
        RefuseSkipReport(skipReport);
        Pbix.CheckWorkbook(content);
        return ImportModelAndReport(
            store, import, new PbixInfo(true, null), new Definition(Pbix.WorkbookFormat, [new("workbook.xlsx", content)]), conflict, false);
    }

    private static Import ImportModelAndReport(
        Store store, Import import, PbixInfo file, Definition definition, string conflict, bool skipReport)
    {
        var report = skipReport ? null : store.FindItem(import.WorkspaceId, Reports.PowerBi, import.Name);
        var modelId = file.SemanticModelId;
        if (file.HasModel)
        {
            var model = store.FindItem(import.WorkspaceId, "SemanticModel", import.Name);
            CheckConflict(conflict, conflict == Abort ? model ?? report : model, import.Name);
            if (report is not null && report.SemanticModelId != model?.Id)
            {
                // Real workspaces allow equal names, so Power BI would add a second report here.
                throw ApiException.NotEmulated("two reports with the same name in one workspace");
            }

            modelId = Save(store, import, "SemanticModel", model, definition);
            import = import with { SemanticModelId = modelId };
        }
        else
        {
            CheckConflict(conflict, report, import.Name);
        }

        return skipReport
            ? import
            : import with
            {
                ReportId = Save(store, import, Reports.PowerBi, report, definition, modelId),
                ReportType = Reports.PowerBi,
            };
    }

    private static Import ImportDataflow(Store store, Import import, byte[] content, string conflict, bool skipReport)
    {
        RefuseSkipReport(skipReport);
        using var document = DefinitionRules.ParseJson("model.json", content);
        var model = document.RootElement;
        if (model.ValueKind != JsonValueKind.Object || string.IsNullOrWhiteSpace(DefinitionRules.Text(model, "name")))
        {
            throw DefinitionRules.Corrupted("'model.json' must be an object with a name");
        }

        if (DefinitionRules.Property(model, "entities").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Array))
        {
            throw DefinitionRules.Corrupted("'entities' in 'model.json' must be a list");
        }

        var wanted = DefinitionRules.Text(model, "name")!;
        var name = wanted;
        for (var number = 1; store.FindItem(import.WorkspaceId, Kinds.Gen1Dataflow, name) is { } existing; number++)
        {
            CheckConflict(conflict, existing, name);
            name = $"{wanted} ({number})";
        }

        if (name != wanted)
        {
            var renamed = JsonObject.Create(model)!;
            renamed["name"] = name;
            content = System.Text.Encoding.UTF8.GetBytes(renamed.ToJsonString());
        }

        import = import with { Name = name };
        Save(store, import, Kinds.Gen1Dataflow, null, new Definition(null, [new("model.json", content)]),
            description: DefinitionRules.Text(model, "description"));
        return import;
    }

    /// <summary>Creates an item, or replaces the contents of an existing one, and returns its ID.</summary>
    private static string Save(
        Store store, Import import, string type, Item? existing, Definition definition, string? modelId = null, string? description = null)
    {
        var id = existing?.Id ?? Guid.NewGuid().ToString();
        if (existing is null)
        {
            store.AddItem(new Item(
                id, import.WorkspaceId, type, RequestReader.RequireName(import.Name), description ?? "", null,
                FolderId: import.FolderId));
        }

        // Roles inside a .pbix data model cannot be read, so the model has none.
        store.SetDefinition(id, definition, modelId, []);
        return id;
    }

    private static void CheckConflict(string conflict, Item? existing, string name)
    {
        switch (conflict)
        {
            case Abort when existing is not null:
                throw ApiException.Conflict("DuplicatePackageFoundError", $"'{name}' already exists in the workspace.");
            case Overwrite when existing is null:
                throw ApiException.Conflict("DuplicatePackageNotFoundError", $"There is no '{name}' in the workspace to overwrite.");
            case Ignore when existing is not null:
                throw ApiException.NotEmulated("two items with the same type and name in one workspace");
        }
    }

    private static void CheckRdl(byte[] content)
    {
        try
        {
            using var reader = XmlReader.Create(new MemoryStream(content, writable: false), new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
            });
            reader.MoveToContent();
            if (reader.LocalName != "Report")
            {
                throw DefinitionRules.Corrupted("the root element of an .rdl must be 'Report'");
            }

            while (reader.Read())
            {
            }
        }
        catch (XmlException)
        {
            throw DefinitionRules.Corrupted("the .rdl is not valid XML");
        }
    }

    private static void RefuseSkipReport(bool skipReport)
    {
        if (skipReport)
        {
            throw Invalid("skipReport is only supported for .pbix files.");
        }
    }

    private static ApiException Invalid(string message) => ApiException.BadRequest("InvalidRequest", message);
}
