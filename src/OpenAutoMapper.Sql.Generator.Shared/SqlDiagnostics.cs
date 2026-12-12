using System.Linq;
using Microsoft.CodeAnalysis;

namespace OpenAutoMapper.Sql.Generators;

internal static class SqlDiagnostics
{
    private const string Category = "OpenAutoMapper.Sql";

    public static readonly DiagnosticDescriptor ParseError = Error("OMSQL001", "SQL does not parse",
        "The SQL of '{0}' does not parse: {1}");

    public static readonly DiagnosticDescriptor InvalidMethod = Error("OMSQL002", "Unsupported [Sql] method shape",
        "[Sql] method '{0}': {1}");

    public static readonly DiagnosticDescriptor SqlParameterNotDeclared = Error("OMSQL003", "SQL parameter without a method parameter",
        "The SQL of '{0}' uses '{1}', but the method has no parameter with that name");

    public static readonly DiagnosticDescriptor MethodParameterUnused = Error("OMSQL004", "Method parameter not used in the SQL",
        "Parameter '{1}' of '{0}' is not used in its SQL");

    public static readonly DiagnosticDescriptor ParameterTypeUnresolved = Error("OMSQL005", "Parameter type unresolved",
        "Parameter '{1}' of '{0}' can't be bound to a column; add [SqlParam(\"<type>\")] to the parameter");

    public static readonly DiagnosticDescriptor UnknownObject = Error("OMSQL006", "Table or column not in the SQL metadata",
        "'{1}' in the SQL of '{0}' is not in the SQL metadata ({2}); scaffold it with 'oam sql scaffold'");

    public static readonly DiagnosticDescriptor AmbiguousColumn = Error("OMSQL007", "Ambiguous column",
        "Column '{1}' in the SQL of '{0}' exists in more than one table of the statement; qualify it");

    public static readonly DiagnosticDescriptor SelectStar = Error("OMSQL008", "SELECT * is not allowed",
        "The SQL of '{0}' uses '*'; list the columns so they can be checked against the result type");

    public static readonly DiagnosticDescriptor UnaliasedExpression = Error("OMSQL009", "Unaliased expression in the result",
        "Result expression '{1}' in the SQL of '{0}' needs an alias (AS Name)");

    public static readonly DiagnosticDescriptor ColumnWithoutMember = Error("OMSQL010", "Result column without a member",
        "Result column '{1}' of '{0}' has no member on '{2}'");

    public static readonly DiagnosticDescriptor MemberWithoutColumn = Error("OMSQL011", "Member without a result column",
        "Member '{2}.{1}' is not returned by the SQL of '{0}'; select it or mark the member {3}{4}");

    public static readonly DiagnosticDescriptor TypeMismatch = Error("OMSQL012", "Column type or nullability doesn't fit the member",
        "'{1}' ({2}) in the SQL of '{0}' doesn't fit '{3}' ({4})");

    public static readonly DiagnosticDescriptor NullableResultRequired = Error("OMSQL013", "First-or-default result must be nullable",
        "'{0}' returns null when no row matches; declare the result as Task<{1}?>");

    public static readonly DiagnosticDescriptor MultipleResultSets = Error("OMSQL014", "More than one result set",
        "The SQL of '{0}' returns more than one result set, which is not supported");

    public static readonly DiagnosticDescriptor UnsupportedParameterType = Error("OMSQL015", "Unsupported parameter type",
        "Parameter '{1}' of '{0}' has an unsupported type: {2}");

    public static readonly DiagnosticDescriptor ConflictingParameterTypes = Error("OMSQL017", "Parameter meets columns of different types",
        "Parameter '{1}' of '{0}' is compared with or assigned to columns of different types ({2}); add [SqlParam(\"<type>\")] to choose one");

    public static readonly DiagnosticDescriptor GeneratorFailure = Error("OMSQL018", "SQL generator failure",
        "The SQL generator failed on '{0}': {1}. Please report this with the SQL that triggers it.");

    public static readonly DiagnosticDescriptor DuplicateResultColumn = Error("OMSQL019", "Duplicate result column",
        "Result column '{1}' appears more than once in the SQL of '{0}'; give each column a distinct alias");

    public static readonly DiagnosticDescriptor NonLiteralSql = Error("OMSQL020", "SQL is not a string literal",
        "The SQL of '{0}' must be a string literal (raw and verbatim literals allowed), not a constant, a concatenation or an interpolation, so it can be read where it is declared");

    public static readonly DiagnosticDescriptor UnknownStoreType = Error("OMSQL016", "Unknown store type",
        "'{1}' used by '{0}' is not a SQL Server type this generator supports");

    public static readonly DiagnosticDescriptor NotDescribed = new("OMSQL021", "Query not described",
        "The SQL of '{0}' {1}, so {2}; run 'oam sql prepare' to check it at build time",
        Category, DiagnosticSeverity.Warning, isEnabledByDefault: true);

    public static readonly DiagnosticDescriptor AmbiguousProvider = Error("OMSQL022", "Provider is ambiguous",
        "'{0}' takes ISqlSession, and the project has both the SQL Server and the PostgreSQL generator; take SqlServerSession or PostgresSession instead");

    // ADR 0004 D3: the base query of a SqlSource<T> is wrapped as a derived table (SELECT … FROM (<base>) AS q …), so it
    // must be one SELECT, and nothing at its top level may sort, page or redirect its rows. SELECT *, unnamed and
    // duplicate columns are OMSQL008, OMSQL009 and OMSQL019, as for any other row result.
    public static readonly DiagnosticDescriptor BaseNotSingleSelect = Error("OMSQL023", "Base query is not a single SELECT",
        "The SQL of '{0}' returns SqlSource<T>, so it must be a single SELECT statement that OData can wrap: {1}");

    public static readonly DiagnosticDescriptor BaseTopLevelClause = Error("OMSQL024", "Base query sorts, pages or redirects its rows",
        "The SQL of '{0}' returns SqlSource<T>, so it can't use {1} at its top level: OData composes the sorting and paging around it; move it into a subquery or drop it");

    // ADR 0004 D8: a SqlSource<T>'s members are T's OData members, so [SqlIgnore] can't leave one out.
    public static readonly DiagnosticDescriptor SqlIgnoreOnSource = Error("OMSQL025", "[SqlIgnore] on a member of a SqlSource<T> view model",
        "Member '{2}.{1}' is marked [SqlIgnore], but '{0}' returns SqlSource<T>, whose members are the view model's OData members; mark it [ODataIgnore] to leave it out of OData, or select a column for it and remove [SqlIgnore]");

    // 1.3.2: [assembly: SqlNavigations(SqlNavigationHandling.Ignore)] / [SqlResult(Navigations = …)]; off by default.
    public static readonly DiagnosticDescriptor NavigationIgnored = new("OMSQL026", "Navigation-shaped member left unbound",
        "Member '{2}.{1}' of '{0}' binds to no column: its type is a class, an interface or a collection of one, and the navigation handling is Ignore",
        Category, DiagnosticSeverity.Info, isEnabledByDefault: false);

    // 1.3.2 S5: a list parameter without a table type is sent as one JSON array (SQL Server) or jsonb (PostgreSQL rows),
    // which the SQL must read through OPENJSON(@p) WITH (…) / jsonb_to_recordset(@p) AS r(…) only.
    public static readonly DiagnosticDescriptor CollectionNotReadAsJson = Error("OMSQL027", "List parameter not read as its JSON",
        "List parameter '{1}' of '{0}' {2}");

    // OMSQL017 for a WITH column of OPENJSON(@p) whose type differs from the column it meets (SQL Server would convert
    // the table's column on every row); its own advice, under the same id as a parameter's conflicting types.
    public static readonly DiagnosticDescriptor JsonColumnTypeMismatch = Error("OMSQL017", "Parameter meets columns of different types",
        "Column '{2}' of OPENJSON({1}) in the SQL of '{0}' is {3} but meets a {4} column; declare it {5} in the WITH clause{6}");

    // 1.3.2 S6: a SqlSource<T> string or date member whose column the SQL Server generator can't type.
    public static readonly DiagnosticDescriptor UntypedSourceMember = new("OMSQL028", "View-model member without a store type",
        "Member '{2}.{1}' of '{0}' reads a column whose type the generator can't tell, so filters on it send {3}; select a typed column, or give the member [SqlStoreType(\"<type>\")]",
        Category, DiagnosticSeverity.Warning, isEnabledByDefault: true);

    // OMSQL028 for a [SqlStoreType] the generator sets aside: the column's own type is known and differs.
    public static readonly DiagnosticDescriptor StoreTypeSetAside = new("OMSQL028", "View-model member without a store type",
        "Member '{2}.{1}' of '{0}' has [SqlStoreType(\"{3}\")], but its column is {4}, which its filters use; remove the attribute",
        Category, DiagnosticSeverity.Warning, isEnabledByDefault: true);

    private static readonly System.Collections.Generic.Dictionary<string, DiagnosticDescriptor> _byId = new[]
    {
        ParseError, InvalidMethod, SqlParameterNotDeclared, MethodParameterUnused, ParameterTypeUnresolved, UnknownObject,
        AmbiguousColumn, SelectStar, UnaliasedExpression, ColumnWithoutMember, MemberWithoutColumn, TypeMismatch,
        NullableResultRequired, MultipleResultSets, UnsupportedParameterType, UnknownStoreType, ConflictingParameterTypes,
        GeneratorFailure, DuplicateResultColumn, NonLiteralSql, NotDescribed, AmbiguousProvider, BaseNotSingleSelect,
        BaseTopLevelClause, SqlIgnoreOnSource, NavigationIgnored, CollectionNotReadAsJson, UntypedSourceMember,
    }.ToDictionary(d => d.Id);

    /// <summary>The descriptor of an id carried through the pipeline as text (equatable models).</summary>
    public static DiagnosticDescriptor ById(string id) => _byId.TryGetValue(id, out var descriptor) ? descriptor : GeneratorFailure;

    private static DiagnosticDescriptor Error(string id, string title, string message) =>
        new(id, title, message, Category, DiagnosticSeverity.Error, isEnabledByDefault: true);
}
