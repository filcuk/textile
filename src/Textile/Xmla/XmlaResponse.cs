using System.Xml;

namespace Textile.Xmla;

/// <summary>Columns and rows of one answer. Clients read the types from the schema sent with them.</summary>
public sealed record Rowset(string? Name, IReadOnlyList<(string Name, string Type)> Columns, IReadOnlyList<string[]> Rows);

/// <summary>Writes the SOAP envelopes that Microsoft's client library accepts.</summary>
public static class XmlaResponse
{
    public const string Analysis = "urn:schemas-microsoft-com:xml-analysis";
    private const string Soap = "http://schemas.xmlsoap.org/soap/envelope/";
    private const string RowsetSpace = "urn:schemas-microsoft-com:xml-analysis:rowset";
    private const string Schema = "http://www.w3.org/2001/XMLSchema";
    private const string Sql = "urn:schemas-microsoft-com:xml-sql";
    private const string Results = "http://schemas.microsoft.com/analysisservices/2003/xmla-multipleresults";

    /// <summary>Answers an empty command, which clients send to open and close a session.</summary>
    public static IResult Session(string id) => Envelope(
        writer => Answer(writer, "ExecuteResponse", () => writer.WriteElementString("root", $"{Analysis}:empty", "")),
        writer =>
        {
            writer.WriteStartElement("Header", Soap);
            writer.WriteStartElement("Session", Analysis);
            writer.WriteAttributeString("SessionId", id);
            writer.WriteEndElement();
            writer.WriteEndElement();
        });

    public static IResult Discover(Rowset rowset) => Envelope(
        writer => Answer(writer, "DiscoverResponse", () => Write(writer, rowset)));

    /// <summary>Answers a discover whose only cell is an XML document.</summary>
    public static IResult Discover(string column, Action<XmlWriter> writeCell) => Envelope(
        writer => Answer(writer, "DiscoverResponse", () => Write(writer, null, [(column, "string")], () =>
        {
            writer.WriteStartElement("row", RowsetSpace);
            writer.WriteStartElement(column, RowsetSpace);
            writeCell(writer);
            writer.WriteEndElement();
            writer.WriteEndElement();
        })));

    /// <summary>Answers a batch with one rowset per request, in the same order.</summary>
    public static IResult Batch(IEnumerable<Rowset> rowsets) => Envelope(
        writer => Answer(writer, "ExecuteResponse", () =>
        {
            writer.WriteStartElement("results", Results);
            foreach (var rowset in rowsets)
            {
                Write(writer, rowset);
            }

            writer.WriteEndElement();
        }));

    public static IResult Fault(string message) => Envelope(writer =>
    {
        writer.WriteStartElement("Fault", Soap);
        writer.WriteElementString("faultcode", "", "XMLAnalysisError");
        writer.WriteElementString("faultstring", "", message);
        writer.WriteEndElement();
    });

    private static void Answer(XmlWriter writer, string name, Action writeResult)
    {
        writer.WriteStartElement(name, Analysis);
        writer.WriteStartElement("return", Analysis);
        writeResult();
        writer.WriteEndElement();
        writer.WriteEndElement();
    }

    private static void Write(XmlWriter writer, Rowset rowset) => Write(writer, rowset.Name, rowset.Columns, () =>
    {
        foreach (var row in rowset.Rows)
        {
            writer.WriteStartElement("row", RowsetSpace);
            foreach (var (column, value) in rowset.Columns.Zip(row))
            {
                writer.WriteElementString(column.Name, RowsetSpace, value);
            }

            writer.WriteEndElement();
        }
    });

    private static void Write(
        XmlWriter writer, string? name, IReadOnlyList<(string Name, string Type)> columns, Action writeRows)
    {
        writer.WriteStartElement("root", RowsetSpace);
        if (name is not null)
        {
            writer.WriteAttributeString("name", name);
        }

        writer.WriteAttributeString("xmlns", "xsd", null, Schema);
        writer.WriteAttributeString("xmlns", "sql", null, Sql);
        writer.WriteStartElement("schema", Schema);
        writer.WriteAttributeString("targetNamespace", RowsetSpace);
        writer.WriteAttributeString("elementFormDefault", "qualified");

        writer.WriteStartElement("element", Schema);
        writer.WriteAttributeString("name", "root");
        writer.WriteStartElement("complexType", Schema);
        writer.WriteStartElement("sequence", Schema);
        writer.WriteStartElement("element", Schema);
        writer.WriteAttributeString("name", "row");
        writer.WriteAttributeString("type", "row");
        writer.WriteAttributeString("minOccurs", "0");
        writer.WriteAttributeString("maxOccurs", "unbounded");
        writer.WriteEndElement();
        writer.WriteEndElement();
        writer.WriteEndElement();
        writer.WriteEndElement();

        writer.WriteStartElement("complexType", Schema);
        writer.WriteAttributeString("name", "row");
        writer.WriteStartElement("sequence", Schema);
        foreach (var (column, type) in columns)
        {
            writer.WriteStartElement("element", Schema);
            writer.WriteAttributeString("field", Sql, column);
            writer.WriteAttributeString("name", column);
            writer.WriteAttributeString("type", $"xsd:{type}");
            writer.WriteAttributeString("minOccurs", "0");
            writer.WriteEndElement();
        }

        writer.WriteEndElement();
        writer.WriteEndElement();
        writer.WriteEndElement();
        writeRows();
        writer.WriteEndElement();
    }

    private static IResult Envelope(Action<XmlWriter> writeBody, Action<XmlWriter>? writeHeader = null)
    {
        using var buffer = new MemoryStream();
        using (var writer = XmlWriter.Create(buffer))
        {
            writer.WriteStartElement("soap", "Envelope", Soap);
            writeHeader?.Invoke(writer);
            writer.WriteStartElement("Body", Soap);
            writeBody(writer);
            writer.WriteEndElement();
            writer.WriteEndElement();
        }

        return Microsoft.AspNetCore.Http.Results.Bytes(buffer.ToArray(), "text/xml; charset=utf-8");
    }
}
