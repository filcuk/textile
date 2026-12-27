using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using Textile.Control;
using Textile.Core;

namespace Textile.Xmla;

/// <summary>
/// XMLA over plain HTTP, limited to reading semantic model roles and changing their members.
/// Each workspace has its own URL, because clients do not name the workspace otherwise.
/// </summary>
public static class XmlaEndpoint
{
    private const string Engine = "http://schemas.microsoft.com/analysisservices/2003/engine";
    private const string Engine200 = "http://schemas.microsoft.com/analysisservices/2010/engine/200";
    private const string IdentityProvider = "AzureAD";
    private const string CompatibilityLevel = "1567";
    private const string RefusedInNames = ".,;'`:/\\*|?\"&%$!+=()[]{}<>";
    private const string FixedTime = "2020-01-01T00:00:00";

    // Object IDs must be unique within a model, so each kind gets its own last digit.
    private const long ModelId = 1;
    private const long IdStep = 10;
    private const long RoleDigit = 2;
    private const long MemberDigit = 3;

    public static void MapXmla(this IEndpointRouteBuilder routes) =>
        routes.MapPost("/xmla/{workspaceId}", async (
            string workspaceId, HttpRequest request, Store store, Faults faults, ILogger<Store> logger) =>
        {
            try
            {
                return Answer(
                    store, RequestReader.ParseId(workspaceId, "workspaceId"), await ReadAsync(request),
                    () => faults.TakeOutcome(request.HttpContext));
            }
            catch (ApiException error)
            {
                if (error.Code == ApiErrors.NotEmulatedCode)
                {
                    logger.LogWarning("Not emulated over XMLA: {Message}", error.Message);
                }

                RequestLog.NoteError(request.HttpContext, error.Code);
                return XmlaResponse.Fault(error.Message);
            }
        });

    private static async Task<XElement> ReadAsync(HttpRequest request)
    {
        try
        {
            using var reader = XmlReader.Create(request.Body, new XmlReaderSettings { Async = true });
            var document = await XDocument.LoadAsync(reader, LoadOptions.None, request.HttpContext.RequestAborted);
            return document.Root?.Elements().FirstOrDefault(element => element.Name.LocalName == "Body")?.Elements().FirstOrDefault()
                ?? throw ApiException.BadRequest("InvalidRequest", "The request has no SOAP body.");
        }
        catch (XmlException error)
        {
            throw ApiException.BadRequest("InvalidRequest", $"The request is not valid XML: {error.Message}");
        }
    }

    private static IResult Answer(Store store, string workspaceId, XElement request, Func<FaultOutcome?> takeOutcome)
    {
        store.GetWorkspace(workspaceId);
        if (request.Name.LocalName == "Discover")
        {
            return Discover(store, workspaceId, request);
        }

        var command = Child(request, "Command")?.Elements().FirstOrDefault();
        return (request.Name.LocalName, command?.Name.LocalName) switch
        {
            ("Execute", "Statement") when string.IsNullOrWhiteSpace(command!.Value) =>
                XmlaResponse.Session(Guid.NewGuid().ToString()),
            ("Execute", "Statement") => throw ApiException.NotEmulated("XMLA statements such as queries and TMSL scripts"),
            ("Execute", "Batch") when command!.Elements().All(entry => entry.Name.LocalName == "Discover") =>
                XmlaResponse.Batch([.. command.Elements().Select(entry =>
                    Describe(store, FindModel(store, workspaceId, entry, request), RequestType(entry)))]),
            ("Execute", "Batch") => Save(store, workspaceId, command!, request, takeOutcome),
            _ => throw ApiException.NotEmulated($"the XMLA command {command?.Name.LocalName ?? "without an element, such as a raw query"}"),
        };
    }

    private static IResult Discover(Store store, string workspaceId, XElement request)
    {
        switch (RequestType(request))
        {
            case "DISCOVER_PROPERTIES":
                return XmlaResponse.Discover(new Rowset(null, [("PropertyName", "string"), ("Value", "string")], []));

            case "DISCOVER_XML_METADATA" when Restriction(request, "DatabaseID") is not null:
                var model = FindModel(store, workspaceId, request, request);
                return XmlaResponse.Discover("METADATA", writer => WriteDatabase(writer, model, detailed: true));

            case "DISCOVER_XML_METADATA":
                var models = ListModels(store, workspaceId, Catalog(request));
                return XmlaResponse.Discover("METADATA", writer =>
                {
                    writer.WriteStartElement("Server", Engine);
                    writer.WriteElementString("Name", Engine, "textile");
                    writer.WriteElementString("ID", Engine, "textile");
                    writer.WriteStartElement("Databases", Engine);
                    foreach (var item in models)
                    {
                        WriteDatabase(writer, item, detailed: false);
                    }

                    writer.WriteEndElement();
                    writer.WriteEndElement();
                });

            case var type:
                throw ApiException.NotEmulated($"the XMLA discover request {type}");
        }
    }

    /// <summary>
    /// Lists the models of a workspace. Microsoft's client refuses the whole list if one name has a
    /// character it does not allow over plain HTTP, so such models are left out, or explained when
    /// the connection asks for one.
    /// </summary>
    private static Item[] ListModels(Store store, string workspaceId, string? catalog)
    {
        if (catalog?.AsSpan().ContainsAny(RefusedInNames) == true
            && store.FindItem(workspaceId, "SemanticModel", catalog) is not null)
        {
            throw ApiException.NotEmulated(
                $"XMLA for '{catalog}': over plain HTTP, Microsoft's client library refuses model names with any of {RefusedInNames}");
        }

        return [.. store.ListItems(workspaceId, "SemanticModel", 0, int.MaxValue - 1).Rows
            .Where(model => !model.DisplayName.AsSpan().ContainsAny(RefusedInNames))];
    }

    private static void WriteDatabase(XmlWriter writer, Item model, bool detailed)
    {
        writer.WriteStartElement("Database", Engine);
        writer.WriteElementString("Name", Engine, model.DisplayName);
        writer.WriteElementString("ID", Engine, model.Id);
        if (detailed)
        {
            // In the list of models, this would make clients think the model is already loaded.
            writer.WriteElementString("CompatibilityLevel", Engine200, CompatibilityLevel);
        }

        writer.WriteElementString("LastUpdate", Engine, FixedTime);
        writer.WriteEndElement();
    }

    /// <summary>
    /// Answers one request of the batch that loads a whole model. Clients need an answer to every
    /// request, so objects textile does not show, such as tables, are reported as empty.
    /// </summary>
    private static Rowset Describe(Store store, Item model, string type) => type switch
    {
        "TMSCHEMA_MODEL" => new Rowset("Model",
            [
                ("ID", "unsignedLong"), ("Name", "string"), ("Description", "string"), ("StorageLocation", "string"),
                ("DefaultMode", "int"), ("DefaultDataView", "int"), ("Culture", "string"), ("Collation", "string"),
                ("ModifiedTime", "dateTime"), ("StructureModifiedTime", "dateTime"), ("Version", "long"),
            ],
            [
                [
                    Text(ModelId), "Model", "textile shows only the roles of this model over XMLA.", "", "0", "0", "en-US", "",
                    FixedTime, FixedTime, "1",
                ],
            ]),
        "TMSCHEMA_ROLES" => new Rowset("Role",
            [
                ("ID", "unsignedLong"), ("ModelID", "unsignedLong"), ("Name", "string"), ("Description", "string"),
                ("ModelPermission", "int"), ("ModifiedTime", "dateTime"), ("Version", "long"),
            ],
            [.. store.ListRoles(model.Id).Select(role => new[]
            {
                Text((role.Id * IdStep) + RoleDigit), Text(ModelId), role.Name, role.Description,
                Text((long)role.Permission), FixedTime, "1",
            })]),
        "TMSCHEMA_ROLE_MEMBERSHIPS" => new Rowset("RoleMembership",
            [
                ("ID", "unsignedLong"), ("RoleID", "unsignedLong"), ("MemberName", "string"), ("MemberID", "string"),
                ("IdentityProvider", "string"), ("MemberType", "int"), ("ModifiedTime", "dateTime"), ("Version", "long"),
            ],
            [.. store.ListRoleMembers(model.Id).Select(entry => new[]
            {
                Text((entry.Id * IdStep) + MemberDigit), Text((entry.RoleId * IdStep) + RoleDigit), entry.Member.Name,
                entry.Member.MemberId ?? "", IdentityProvider, Text((long)entry.Member.Type), FixedTime, "1",
            })]),
        _ when type.StartsWith("TMSCHEMA_", StringComparison.Ordinal) =>
            new Rowset(type, [("ID", "unsignedLong"), ("Name", "string"), ("Version", "long")], []),
        _ => throw ApiException.NotEmulated($"the XMLA discover request {type}"),
    };

    /// <summary>Applies a whole batch of changes, or none of it.</summary>
    private static IResult Save(
        Store store, string workspaceId, XElement batch, XElement request, Func<FaultOutcome?> takeOutcome)
    {
        var results = new List<Rowset>();
        store.InTransaction(() =>
        {
            foreach (var command in batch.Elements().Where(entry => entry.Name.LocalName != "SequencePoint"))
            {
                var model = FindModel(store, workspaceId, command, request);
                foreach (var set in command.Elements().Where(entry => entry.Name.LocalName is not ("DatabaseID" or "DatabaseName")))
                {
                    var change = $"{command.Name.LocalName} {set.Name.LocalName}";
                    foreach (var row in set.Elements().Where(entry => entry.Name.LocalName == "row"))
                    {
                        Apply(store, model, change, row);
                    }

                    results.Add(new Rowset(null, [("ID", "unsignedLong")], []));
                }
            }

            // Asked for last, so that a fault is not lost on changes that are refused anyway.
            if (results.Count > 0 && takeOutcome()?.Failure is { } failure)
            {
                throw ApiException.BadRequest(failure.Code, failure.Message);
            }
        });
        return results.Count > 0
            ? XmlaResponse.Batch(results)
            : throw ApiException.NotEmulated("this XMLA batch");
    }

    private static void Apply(Store store, Item model, string change, XElement row)
    {
        switch (change)
        {
            case "Create RoleMemberships":
                var name = Child(row, "MemberName")?.Value;
                if (string.IsNullOrWhiteSpace(name))
                {
                    throw ApiException.BadRequest("InvalidRequest", "A role member needs a name.");
                }

                if (Child(row, "IdentityProvider")?.Value != IdentityProvider)
                {
                    throw ApiException.BadRequest("InvalidRequest", $"Role members need the identity provider {IdentityProvider}.");
                }

                var type = Child(row, "MemberType") is { } sent ? (MemberType)ParseNumber(sent) : MemberType.Auto;
                if (!Enum.IsDefined(type))
                {
                    throw ApiException.BadRequest("InvalidRequest", $"{(int)type} is not a role member type.");
                }

                store.AddRoleMember(
                    model.Id, ReadId(row, "RoleID", RoleDigit), new RoleMember(name, Child(row, "MemberID")?.Value, type));
                break;

            case "Delete RoleMemberships":
                store.DeleteRoleMember(model.Id, ReadId(row, "ID", MemberDigit));
                break;

            default:
                throw ApiException.NotEmulated($"the XMLA change '{change}'; only role members can be changed");
        }
    }

    private static long ReadId(XElement row, string name, long digit)
    {
        var id = Child(row, name) is { } element ? ParseNumber(element) : 0;
        return id % IdStep == digit
            ? id / IdStep
            : throw ApiException.BadRequest("InvalidRequest", $"{name} {id} is not known.");
    }

    private static long ParseNumber(XElement element) =>
        long.TryParse(element.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number
            : throw ApiException.BadRequest("InvalidRequest", $"{element.Name.LocalName} must be a number.");

    /// <summary>Finds the model by the command's own ID or name, or else by the connection's catalog.</summary>
    private static Item FindModel(Store store, string workspaceId, XElement command, XElement request)
    {
        if ((Restriction(command, "DatabaseID") ?? Child(command, "DatabaseID")?.Value) is { } id)
        {
            return store.GetItem(workspaceId, RequestReader.ParseId(id, "DatabaseID"), "SemanticModel");
        }

        var name = Restriction(command, "DatabaseName") ?? Child(command, "DatabaseName")?.Value
            ?? Catalog(request);
        return store.FindItem(workspaceId, "SemanticModel", name ?? "")
            ?? throw ApiException.NotFound("ItemNotFound", $"Semantic model '{name}' was not found in this workspace.");
    }

    private static string? Catalog(XElement request) =>
        Child(Child(Child(request, "Properties"), "PropertyList"), "Catalog")?.Value;

    private static string? Restriction(XElement request, string name) =>
        Child(Child(Child(request, "Restrictions"), "RestrictionList"), name)?.Value;

    private static string RequestType(XElement discover) => Child(discover, "RequestType")?.Value ?? "";

    private static XElement? Child(XElement? parent, string name) =>
        parent?.Elements().FirstOrDefault(element => element.Name.LocalName == name);

    private static string Text(long number) => number.ToString(CultureInfo.InvariantCulture);
}
