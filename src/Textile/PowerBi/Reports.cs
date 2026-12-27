using System.Text.Json.Serialization;
using Textile.Core;

namespace Textile.PowerBi;

public sealed record ReportResponse(
    string Id,
    string Name,
    string? DatasetId,
    string? Description,
    string ReportType,
    string? Format,
    bool IsOwnedByMe,
    string WebUrl,
    string EmbedUrl);

public sealed record ReportList(
    [property: JsonPropertyName("@odata.context")] string Context, IReadOnlyList<ReportResponse> Value);

/// <summary>Power BI and paginated reports, including those deployed through the Fabric API.</summary>
public static class Reports
{
    public const string PowerBi = "Report";
    public const string Paginated = "PaginatedReport";

    public static void MapReports(this IEndpointRouteBuilder routes)
    {
        foreach (var root in Groups.Scopes)
        {
            var list = $"{root}/reports";
            var single = $"{list}/{{reportId}}";

            routes.MapGet(list, (HttpRequest request, Store store) =>
            {
                var group = Groups.Find(store, request);
                return Results.Ok(new ReportList(
                    Groups.Context(request, "reports"),
                    [.. new[] { PowerBi, Paginated }
                        .SelectMany(type => store.ListItems(group.Id, type, 0, int.MaxValue).Rows)
                        .Select(item => Render(request, store, item))]));
            });

            routes.MapGet(single, (string reportId, HttpRequest request, Store store) =>
                Results.Ok(Render(request, store, Find(store, request, reportId))));

            routes.MapDelete(single, (string reportId, HttpRequest request, Store store) =>
            {
                var report = Find(store, request, reportId);
                store.DeleteItem(report.WorkspaceId, report.Id, report.Type);
                return Results.Ok();
            });

            routes.MapGet($"{single}/Export", (string reportId, HttpRequest request, Store store) =>
            {
                var report = Find(store, request, reportId);
                var downloadType = request.Query["downloadType"].ToString();
                var content = report.Type == Paginated
                    ? ExportRdl(store, report, downloadType)
                    : ExportPbix(store, report, downloadType);
                return Results.Bytes(content, "application/octet-stream");
            });
        }
    }

    private static Item Find(Store store, HttpRequest request, string reportId) =>
        Groups.FindItem(store, request, reportId, "Report", PowerBi, Paginated);

    // Links stay on textile, so that a fake ID never leads to the real service.
    public static string WebUrl(HttpRequest request, string groupId, string type, string id) =>
        $"{Paging.BaseUrl(request)}/groups/{groupId}/{(type == Paginated ? "rdlreports" : "reports")}/{id}";

    public static string EmbedUrl(HttpRequest request, string groupId, string type, string id) =>
        $"{Paging.BaseUrl(request)}/{(type == Paginated ? "rdlEmbed" : "reportEmbed")}?reportId={id}&groupId={groupId}";

    private static ReportResponse Render(HttpRequest request, Store store, Item report) => new(
        report.Id,
        report.DisplayName,
        report.SemanticModelId,
        report.Description.Length > 0 ? report.Description : null,
        report.Type == Paginated ? "PaginatedReport" : "PowerBIReport",
        report.Type == Paginated ? "RDL" : store.GetDefinitionFormat(report.Id) switch
        {
            "PBIR" => "PBIR",
            "PBIR-Legacy" => "PBIRLegacy",
            _ => null,
        },
        true,
        WebUrl(request, report.WorkspaceId, report.Type, report.Id),
        EmbedUrl(request, report.WorkspaceId, report.Type, report.Id));

    private static byte[] ExportRdl(Store store, Item report, string downloadType)
    {
        if (downloadType.Length > 0)
        {
            throw ApiException.BadRequest("InvalidRequest", "downloadType does not apply to paginated reports.");
        }

        return store.GetDefinition(report.Id)?.Parts[0].Content
            ?? throw ApiException.NotEmulated("exporting a paginated report that has no .rdl");
    }

    /// <summary>Returns the imported file, but only while it still matches the report and its model.</summary>
    private static byte[] ExportPbix(Store store, Item report, string downloadType)
    {
        if (downloadType is not ("" or "IncludeModel" or "LiveConnect"))
        {
            throw ApiException.BadRequest("InvalidRequest", "downloadType must be IncludeModel or LiveConnect.");
        }

        if (store.GetDefinition(report.Id) is not { Format: Pbix.Format } definition)
        {
            throw ApiException.NotEmulated("generating a .pbix for a report that was not imported from one");
        }

        var content = definition.Parts[0].Content;
        if (!Pbix.Read(content).HasModel)
        {
            return downloadType == "IncludeModel"
                ? throw ApiException.BadRequest(
                    "ExportModelNotAvailable", "The report has a live connection, so its semantic model cannot be included.")
                : content;
        }

        if (downloadType == "LiveConnect")
        {
            throw ApiException.NotEmulated("removing the semantic model from a .pbix");
        }

        return store.GetDefinition(report.SemanticModelId!) is { Format: Pbix.Format } model
            && model.Parts[0].Content.AsSpan().SequenceEqual(content)
                ? content
                : throw ApiException.NotEmulated("generating a .pbix after its semantic model was changed separately");
    }
}
