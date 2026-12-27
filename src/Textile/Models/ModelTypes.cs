namespace Textile.Models;

public enum ValueKind
{
    Text,

    /// <summary>Text that TMDL writes as an expression if it does not fit on a line.</summary>
    LongText,

    Flag,
    Number,
    Word,
    Date,

    /// <summary>A name, or a path such as <c>Table.Column</c>.</summary>
    Reference,

    /// <summary>A reference that may appear several times.</summary>
    References,

    Expression,
    Json,
}

/// <summary>A property of a model object. Other than <see cref="Json"/>, everything is named as in TMDL.</summary>
/// <param name="Default">The value that is left out when writing.</param>
public sealed record ModelProperty(string Name, ValueKind Kind, string? Default = null)
{
    /// <summary>The name in TMSL.</summary>
    public string Json { get; init; } = Name;
}

/// <summary>A place for child objects.</summary>
/// <param name="Json">The name in TMSL.</param>
public sealed record ModelChild(ModelType Type, string Json, bool Many);

/// <summary>
/// An object type that TMDL and TMSL share. Properties and children are in the order in which
/// Microsoft's library writes them to TMDL.
/// </summary>
public sealed record ModelType(string Keyword)
{
    /// <summary>Another keyword that TMDL accepts for it.</summary>
    public string? Alias { get; init; }

    /// <summary>The TMSL property with the name, or null for objects without one.</summary>
    public string? NameKey { get; init; } = "name";

    /// <summary>The property that TMDL writes after the equals sign of the first line.</summary>
    public ModelProperty? Main { get; init; }

    public IReadOnlyList<ModelProperty> Properties { get; init; } = [];

    public IReadOnlyList<ModelChild> Children { get; init; } = [];

    /// <summary>Whether it is written like a property: without a blank line before it, or a <c>///</c> description.</summary>
    public bool Compact { get; init; }

    /// <summary>Whether they follow each other without a blank line. One with children has a blank line after it instead.</summary>
    public bool Dense { get; init; }
}

/// <summary>
/// The object types of semantic models, checked against <c>Microsoft.AnalysisServices</c> by the
/// tests. Anything missing here is refused, so that a conversion never loses it unnoticed.
/// </summary>
public static class ModelTypes
{
    private static readonly ModelType Annotation = new("annotation") { Main = Text("value") };
    private static readonly ModelChild Annotations = Many(Annotation, "annotations");
    private static readonly ModelChild ExtendedProperties =
        Many(new("extendedProperty") { Main = Text("value"), Properties = [Word("type")] }, "extendedProperties");

    private static readonly ModelChild ChangedProperties =
        Many(new("changedProperty") { NameKey = null, Main = Text("property") }, "changedProperties");

    private static readonly ModelChild ExcludedArtifacts = Many(
        new("excludedArtifact") { NameKey = null, Properties = [Number("artifactType"), Json("reference")] }, "excludedArtifacts");

    private static readonly ModelType FormatStringDefinition = Expression("formatStringDefinition");
    private static readonly ModelType DetailRowsDefinition = Expression("detailRowsDefinition");

    private static readonly ModelType CalculationGroup = new("calculationGroup")
    {
        NameKey = null,
        Properties = [Number("precedence", "0")],
        Children =
        [
            One(Expression("multipleOrEmptySelectionExpression") with { Children = [One(FormatStringDefinition)] }),
            One(Expression("noSelectionExpression") with { Children = [One(FormatStringDefinition)] }),
            Many(new("calculationItem") { Main = Dax(), Children = [One(FormatStringDefinition)] }, "calculationItems"),
            Annotations,
        ],
    };

    private static readonly ModelType RefreshPolicy = new("refreshPolicy")
    {
        NameKey = null,
        Properties =
        [
            Word("policyType"), Word("mode", "import"), Word("rollingWindowGranularity"), Number("rollingWindowPeriods"),
            Word("incrementalGranularity"), Number("incrementalPeriods"), Number("incrementalPeriodsOffset", "0"),
            Dax("pollingExpression"), Dax("sourceExpression"),
        ],
        Children = [ExtendedProperties, Annotations],
    };

    private static readonly ModelType Kpi = new("kpi")
    {
        NameKey = null,
        Properties =
        [
            LongText("targetDescription", ""), Dax("targetExpression"), Text("targetFormatString"), Text("statusGraphic"),
            LongText("statusDescription", ""), Dax("statusExpression"), Text("trendGraphic"), LongText("trendDescription", ""),
            Dax("trendExpression"),
        ],
        Children = [ExtendedProperties, Annotations],
    };

    private static readonly ModelType Measure = new("measure")
    {
        Main = Dax(),
        Properties =
        [
            Text("formatString"), Flag("isHidden"), Flag("isSimpleMeasure"), Text("displayFolder"), Text("lineageTag"),
            Text("sourceLineageTag"), Text("dataCategory"),
        ],
        Children =
        [
            One(Kpi), One(DetailRowsDefinition), One(FormatStringDefinition), ExtendedProperties, ChangedProperties, Annotations,
        ],
    };

    private static readonly ModelType Variation = new("variation")
    {
        Properties =
        [
            Flag("isDefault"), Reference("relationship"), Reference("defaultHierarchy"), Reference("defaultColumn"),
        ],
        Children = [ExtendedProperties, Annotations],
    };

    private static readonly ModelType AlternateOf = new("alternateOf")
    {
        NameKey = null,
        Properties = [Word("summarization", "groupBy"), Reference("baseColumn"), Reference("baseTable")],
        Children = [Annotations],
    };

    private static readonly ModelType RelatedColumnDetails = new("relatedColumnDetails")
    {
        NameKey = null,
        Properties = [References("groupByColumn", "groupByColumns")],
    };

    private static readonly ModelType Column = new("column")
    {
        Main = Dax(),
        Properties =
        [
            Word("type"), Word("dataType"), Flag("isHidden"), Flag("isUnique"), Flag("isKey"), Flag("isNullable", "true"), Text("formatString"),
            Flag("isAvailableInMdx", "true"), Flag("keepUniqueRows"), Number("displayOrdinal", "0"), Text("sourceProviderType"),
            Text("displayFolder"), Word("encodingHint", "default"), Text("lineageTag"), Text("sourceLineageTag"),
            Text("dataCategory"), Word("alignment", "default"), Number("tableDetailPosition", "-1"), Flag("isDefaultLabel"),
            Flag("isDefaultImage"), Word("summarizeBy", "default"), Flag("isNameInferred"), Flag("isDataTypeInferred"),
            Text("sourceColumn"), Reference("sortByColumn"), Reference("columnOrigin"),
        ],
        Children =
        [
            One(RelatedColumnDetails), One(AlternateOf), Many(Variation, "variations"), ExtendedProperties, ChangedProperties, Annotations,
        ],
    };

    private static readonly ModelType Level = new("level")
    {
        Properties = [Text("lineageTag"), Text("sourceLineageTag"), Reference("column")],
        Children = [ExtendedProperties, ChangedProperties, Annotations],
    };

    private static readonly ModelType Hierarchy = new("hierarchy")
    {
        Properties =
        [
            Flag("isHidden"), Text("displayFolder"), Word("hideMembers", "default"), Text("lineageTag"), Text("sourceLineageTag"),
        ],
        Children = [Many(Level, "levels"), ExtendedProperties, ChangedProperties, ExcludedArtifacts, Annotations],
    };

    private static readonly ModelType PartitionSource = new("source")
    {
        NameKey = null,
        Main = Dax(),
        Properties =
        [
            Dax("query"), Reference("dataSource"), Flag("retainDataTillForceCalculate"), Text("attributes"), Text("entityName"), Text("schemaName"),
            Reference("expressionSource"), Date("start"), Date("end"), Word("granularity"), Text("refreshBookmark"),
        ],
        Compact = true,
    };

    private static readonly ModelType Partition = new("partition")
    {
        Main = Word("type"),
        Properties = [Word("mode", "default"), Word("dataView", "default"), Reference("queryGroup")],
        Children =
        [
            One(PartitionSource), One(Expression("dataCoverageDefinition") with { Children = [Annotations] }), ExtendedProperties, Annotations,
        ],
    };

    private static readonly ModelType CalendarColumnGroup = new("calendarColumnGroup")
    {
        NameKey = null,
        Main = Word("timeUnit"),
        Properties =
        [
            References("column", "columns"), Reference("primaryColumn"), References("associatedColumn", "associatedColumns"),
        ],
    };

    private static readonly ModelType Calendar = new("calendar")
    {
        Properties = [Text("lineageTag"), Text("sourceLineageTag")],
        Children = [Many(CalendarColumnGroup, "calendarColumnGroups")],
    };

    private static readonly ModelType Table = new("table")
    {
        Properties =
        [
            Flag("isHidden"), Flag("showAsVariationsOnly"), Flag("isPrivate"), Number("alternateSourcePrecedence", "0"),
            Flag("excludeFromModelRefresh"), Text("lineageTag"), Text("sourceLineageTag"), Flag("systemManaged"),
            Flag("excludeFromAutomaticAggregations"), Text("dataCategory"),
        ],
        Children =
        [
            One(Expression("defaultDetailRowsDefinition")), One(RefreshPolicy), One(CalculationGroup), Many(Measure, "measures"),
            Many(Column, "columns"), Many(Hierarchy, "hierarchies"), Many(Partition, "partitions"), ExtendedProperties,
            ChangedProperties, ExcludedArtifacts, Many(Calendar, "calendars"), Annotations,
        ],
    };

    private static readonly ModelType Relationship = new("relationship")
    {
        Properties =
        [
            Flag("isActive", "true"), Word("crossFilteringBehavior", "oneDirection"), Word("joinOnDateBehavior", "dateAndTime"),
            Flag("relyOnReferentialIntegrity"), Word("securityFilteringBehavior", "oneDirection"), Word("fromCardinality", "many"),
            Word("toCardinality", "one"), Reference("fromColumn"), Reference("toColumn"),
        ],
        Children = [ExtendedProperties, ChangedProperties, Annotations],
    };

    private static readonly ModelType NamedExpression = new("expression")
    {
        Main = Dax(),
        Properties =
        [
            Text("mAttributes"), Text("lineageTag"), Text("sourceLineageTag"), Text("remoteParameterName"), Reference("queryGroup"),
            Reference("parameterValuesColumn"), Reference("expressionSource"),
        ],
        Children = [ExtendedProperties, ExcludedArtifacts, Annotations],
    };

    private static readonly ModelType Function = new("function")
    {
        Main = Dax(),
        Properties = [Flag("isHidden"), Text("lineageTag"), Text("sourceLineageTag")],
        Children = [ExtendedProperties, ChangedProperties, Annotations],
    };

    private static readonly ModelType ColumnPermission = new("columnPermission")
    {
        Main = Word("metadataPermission", "default"),
        Children = [ExtendedProperties, Annotations],
    };

    private static readonly ModelType TablePermission = new("tablePermission")
    {
        Main = Dax("filterExpression"),
        Properties = [Word("metadataPermission", "default")],
        Children = [ExtendedProperties, Many(ColumnPermission, "columnPermissions"), Annotations],
    };

    private static readonly ModelType Role = new("role")
    {
        Properties = [Word("modelPermission", "none")],
        Children =
        [
            Many(TablePermission, "tablePermissions"),
            Many(
                new("member")
                {
                    NameKey = "memberName",
                    Dense = true,
                    Main = Word("memberType", "user"),
                    Properties = [Text("identityProvider", "AzureAD")],
                    Children = [ExtendedProperties, Annotations],
                },
                "members"),
            ExtendedProperties, Annotations,
        ],
    };

    private static readonly ModelType Perspective = new("perspective")
    {
        Children =
        [
            Many(
                new("perspectiveTable")
                {
                    Properties = [Flag("includeAll")],
                    Children =
                    [
                        PerspectivePart("perspectiveMeasure", "measures"), PerspectivePart("perspectiveColumn", "columns"),
                        PerspectivePart("perspectiveHierarchy", "hierarchies"), ExtendedProperties, Annotations,
                    ],
                },
                "tables"),
            ExtendedProperties, Annotations,
        ],
    };

    private static readonly ModelType Translations = new("translations")
    {
        NameKey = null,
        Compact = true,
        Children =
        [
            One(Translated("model", caption: true, folder: false,
                Many(Translated("table", caption: true, folder: false,
                    Many(Translated("column", caption: true, folder: true,
                        Many(Translated("variation", caption: true, folder: false), "variations")), "columns"),
                    Many(Translated("measure", caption: true, folder: true,
                        One(Translated("kpi", caption: false, folder: false) with { NameKey = null })), "measures"),
                    Many(Translated("hierarchy", caption: true, folder: true,
                        Many(Translated("level", caption: true, folder: false), "levels")), "hierarchies"),
                    Many(Translated("calendar", caption: true, folder: false), "calendars")), "tables"),
                Many(Translated("perspective", caption: true, folder: false), "perspectives"),
                Many(Translated("role", caption: false, folder: false), "roles"),
                Many(Translated("expression", caption: true, folder: false), "expressions"),
                Many(Translated("queryGroup", caption: false, folder: false), "queryGroups"),
                Many(Translated("function", caption: true, folder: false), "functions"),
                Many(Translated("bindingInfo", caption: false, folder: false), "bindingInfoCollection"))),
        ],
    };

    private static readonly ModelType Culture = new("cultureInfo")
    {
        Alias = "culture",
        Children =
        [
            One(Translations),
            One(new("linguisticMetadata")
            {
                NameKey = null,
                Main = Dax("content"),
                Properties = [Word("contentType", "xml")],
                Children = [ExtendedProperties, Annotations],
            }),
            ExtendedProperties, Annotations,
        ],
    };

    // Only the provider type. The structured type is for Analysis Services, and is refused.
    private static readonly ModelType DataSource = new("dataSource")
    {
        Main = Word("type"),
        Properties =
        [
            Number("maxConnections", "10"), Text("connectionString"), Word("impersonationMode", "default"), Text("account"),
            Text("password"), Word("isolation", "readCommitted"), Number("timeout", "0"), Text("provider"),
        ],
        Children = [ExtendedProperties, Annotations],
    };

    public static ModelType Database { get; } = new("database")
    {
        Properties =
        [
            Text("id"), Number("compatibilityLevel"), Word("readWriteMode", "readWrite"),
            Word("unicodeCharacterBehavior", "codeUnits"), Word("compatibilityMode"), Number("language"),
        ],
    };

    /// <summary>The model. TMDL writes its children next to it rather than inside it, except for compact ones.</summary>
    public static ModelType Model { get; } = new("model")
    {
        Properties =
        [
            Word("defaultMode", "import"), Word("defaultDataView", "full"), Text("culture"), Text("collation"),
            Word("defaultPowerBIDataSourceVersion", "powerBI_V1"), Flag("forceUniqueNames"), Flag("discourageImplicitMeasures"),
            Word("dataSourceVariablesOverrideBehavior", "disallow"), Number("dataSourceDefaultMaxConnections", "10"),
            Text("sourceQueryCulture"), Text("mAttributes"), Flag("discourageCompositeModels"), Number("disableAutoExists", "-1"),
            Number("maxParallelismPerRefresh", "-1"), Number("maxParallelismPerQuery", "0"), Word("directLakeBehavior", "automatic"),
            Word("valueFilterBehavior", "automatic"), Word("selectionExpressionBehavior", "automatic"), Reference("defaultMeasure"),
        ],
        Children =
        [
            One(new("dataAccessOptions")
            {
                NameKey = null,
                Compact = true,
                Properties = [Flag("fastCombine"), Flag("legacyRedirects"), Flag("returnErrorValuesAsNull")],
            }),
            One(new("automaticAggregationOptions")
            {
                NameKey = null,
                Compact = true,
                Properties =
                [
                    Number("queryCoverage"), Number("detailTableMinRows"), Number("aggregationTableMaxRows"),
                    Number("aggregationTableSizeLimit"),
                ],
            }),
            Many(new("analyticsAIMetadata") { Properties = [Json("measureAnalysisDefinition")] }, "analyticsAIMetadata"),
            Many(new("queryGroup") { NameKey = "folder", Children = [Annotations] }, "queryGroups"),
            ExtendedProperties, ExcludedArtifacts,
            Many(
                new("bindingInfo")
                {
                    Properties = [Word("type"), Text("connectionId")],
                    Children = [ExtendedProperties, Annotations],
                },
                "bindingInfoCollection"),
            Annotations, Many(DataSource, "dataSources"), Many(Table, "tables"), Many(Relationship, "relationships"), Many(NamedExpression, "expressions"),
            Many(Function, "functions"), Many(Role, "roles"), Many(Perspective, "perspectives"), Many(Culture, "cultures"),
        ],
    };

    private static ModelType Expression(string keyword) => new(keyword) { NameKey = null, Main = Dax() };

    private static ModelType Translated(string keyword, bool caption, bool folder, params ModelChild[] children) => new(keyword)
    {
        Compact = true,
        Properties =
        [
            .. caption ? [Text("caption", null) with { Json = "translatedCaption" }] : Array.Empty<ModelProperty>(),
            LongText("description", null) with { Json = "translatedDescription" },
            .. folder ? [Text("displayFolder", null) with { Json = "translatedDisplayFolder" }] : Array.Empty<ModelProperty>(),
        ],
        Children = children,
    };

    private static ModelChild PerspectivePart(string keyword, string json) =>
        Many(new(keyword) { Children = [ExtendedProperties, Annotations] }, json);

    private static ModelChild One(ModelType type) => new(type, type.Keyword, Many: false);

    private static ModelChild Many(ModelType type, string json) => new(type, json, Many: true);

    private static ModelProperty Text(string name, string? value = "") => new(name, ValueKind.Text, value);

    private static ModelProperty LongText(string name, string? value) => new(name, ValueKind.LongText, value);

    private static ModelProperty Flag(string name, string value = "false") => new(name, ValueKind.Flag, value);

    private static ModelProperty Number(string name, string? value = null) => new(name, ValueKind.Number, value);

    private static ModelProperty Word(string name, string? value = null) => new(name, ValueKind.Word, value);

    private static ModelProperty Date(string name) => new(name, ValueKind.Date);

    private static ModelProperty Reference(string name) => new(name, ValueKind.Reference);

    private static ModelProperty References(string name, string json) => new(name, ValueKind.References) { Json = json };

    private static ModelProperty Dax(string name = "expression") => new(name, ValueKind.Expression, "");

    private static ModelProperty Json(string name) => new(name, ValueKind.Json);
}
