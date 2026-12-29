using System.Globalization;
using Textile.Core;

namespace Textile.Fabric;

public sealed record TableResponse(string Type, string Name, string Location, string Format);

public sealed record TableList(IReadOnlyList<TableResponse> Data, string? ContinuationToken, string? ContinuationUri);

/// <summary>Finds the Delta tables of a lakehouse among its files.</summary>
public static class LakehouseTables
{
    private const int MaxPageSize = 100;

    public static void MapLakehouseTables(this IEndpointRouteBuilder routes) => routes.MapGet(
        "/v1/workspaces/{workspaceId}/lakehouses/{itemId}/tables",
        (string workspaceId, string itemId, HttpRequest request, Store store, TextileOptions options) =>
        {
            var item = store.GetItem(
                RequestReader.ParseId(workspaceId, "workspaceId"), RequestReader.ParseId(itemId, "itemId"), Lakehouses.ItemType);
            if (Lakehouses.DefaultSchema(store.GetDefinition(item.Id)) is not null)
            {
                throw ApiException.BadRequest(
                    "UnsupportedOperationForSchemasEnabledLakehouse", "The operation is not supported for Lakehouse with schemas enabled.");
            }

            var page = store.ListTables(item.Id, Paging.ReadPosition(request), ReadLimit(request) ?? Math.Min(options.PageSize, MaxPageSize));
            var token = Paging.Token(page.Next);
            return Results.Ok(new TableList([.. page.Rows.Select(folder => Describe(item, folder))], token, Paging.Uri(request, token)));
        });

    // Spark does not run here, so the address must not lead to the real OneLake either.
    private static TableResponse Describe(Item item, StoredFile folder) => new(
        "Managed", folder.Path["Tables/".Length..], $"abfss://{item.WorkspaceId}@onelake.dfs.textile.invalid/{item.Id}/{folder.Path}", "delta");

    private static int? ReadLimit(HttpRequest request)
    {
        var text = request.Query["maxResults"].ToString();
        return text.Length == 0
            ? null
            : int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var limit) && limit is >= 1 and <= MaxPageSize
                ? limit
                : throw ApiException.BadRequest("InvalidParameter", $"maxResults must be between 1 and {MaxPageSize}.");
    }
}
