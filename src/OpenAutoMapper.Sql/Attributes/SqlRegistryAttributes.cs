#nullable enable

using System;

namespace OpenAutoMapper.Sql;

/// <summary>
/// Excludes a member of a result type from SQL mapping. Every other settable member must be bound
/// to a result column (strict by default).
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Parameter, AllowMultiple = false)]
public sealed class SqlIgnoreAttribute : Attribute
{
}

/// <summary>
/// Maps a member of a result type (or a positional constructor parameter) to a specific SQL result column name,
/// bypassing the default case/underscore-insensitive name match. Standard <c>[Column("name")]</c> from
/// <c>System.ComponentModel.DataAnnotations.Schema</c> is also recognized; <c>[SqlColumnName]</c> takes precedence.
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Parameter, AllowMultiple = false)]
public sealed class SqlColumnNameAttribute(string name) : Attribute
{
    /// <summary>The exact SQL column name (matched ignoring case).</summary>
    public string Name { get; } = name ?? throw new ArgumentNullException(nameof(name));
}

/// <summary>
/// The store type of a <c>SqlSource&lt;T&gt;</c> view-model member whose column the SQL Server generator can't type (a
/// computed expression, a source it can't see through): filters on it then send parameters of this type, so an indexed
/// <c>varchar</c> column isn't compared with <c>nvarchar(4000)</c> (1.4.0; settles warning OMSQL028). A column the
/// generator types keeps its own type.
/// </summary>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = false)]
public sealed class SqlStoreTypeAttribute(string storeType) : Attribute
{
    /// <summary>The SQL Server type, as in metadata: <c>varchar(20)</c>, <c>datetime2(3)</c>.</summary>
    public string StoreType { get; } = storeType;
}

/// <summary>What the SQL generators do with a navigation-shaped member of a [Sql] result type.</summary>
public enum SqlNavigationHandling
{
    /// <summary>It must be bound to a column, like any member (OMSQL011 otherwise); the default.</summary>
    Error = 0,

    /// <summary>
    /// It binds to no column and keeps its initializer (or <c>default</c> as a constructor argument): a member whose type
    /// is a class or an interface that isn't a supported scalar (<c>string</c>, <c>byte[]</c>, …), or a collection of
    /// such, as EF Core scaffolds navigations (<c>virtual ICollection&lt;Line&gt; Lines</c>, <c>virtual Customer? Customer</c>).
    /// Scalar members stay strict. Info diagnostic OMSQL026 (off by default) lists the members left out this way.
    /// </summary>
    Ignore = 1,
}

/// <summary>
/// The navigation handling of the result types of this assembly's [Sql] and [SqlReader] methods, wherever the types are
/// declared (<c>[assembly: SqlNavigations(SqlNavigationHandling.Ignore)]</c> goes in the project with the queries, not the
/// one with the entities), unless a type sets <see cref="SqlResultAttribute.Navigations"/>. Not for
/// <c>SqlSource&lt;T&gt;</c> view models, which follow the OData navigation rule.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = false)]
public sealed class SqlNavigationsAttribute(SqlNavigationHandling handling) : Attribute
{
    public SqlNavigationHandling Handling { get; } = handling;
}

/// <summary>Settings of one [Sql] result type (not inherited by derived types), in whichever assembly it is declared.</summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class SqlResultAttribute : Attribute
{
    /// <summary>What the generators do with the type's navigation-shaped members; when set, it wins over the assembly's.</summary>
    public SqlNavigationHandling Navigations { get; set; }
}

/// <summary>
/// Registry entry the generator writes for every [Sql] method, as constant data, so tests
/// (OpenAutoMapper.Sql.Testing) and tools (<c>oam sql verify</c>) can check each query against a
/// database without running user code. Not meant to be written by hand. The arrays of one group
/// (parameters, columns) have the same length and are read by index.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1819:Properties should not return arrays",
    Justification = "Attribute arguments can only be arrays; this is constant data written by the generator.")]
public sealed class SqlQueryAttribute : Attribute
{
    public SqlQueryAttribute(string name, string sql)
    {
        Name = name;
        Sql = sql;
    }

    /// <summary>Containing type and method, e.g. "Catalog.ItemQueries.FindBySkuAsync".</summary>
    public string Name { get; }

    /// <summary>The SQL text.</summary>
    public string Sql { get; }

    /// <summary>What the method reads: "row" (first row or null), "rows" (also the base query of a SqlSource&lt;T&gt;), "scalar", "rowcount" or "none".</summary>
    public string Returns { get; set; } = "none";

    /// <summary>Parameter names as written in the SQL ("@sku").</summary>
    public string[] ParameterNames { get; set; } = [];

    /// <summary>Each parameter's SQL type ("varchar(20)"); for a table-valued parameter, its table type ("dbo.IntList").</summary>
    public string[] ParameterTypes { get; set; } = [];

    /// <summary>Whether each parameter is table-valued.</summary>
    public bool[] ParameterIsTable { get; set; } = [];

    /// <summary>Whether each parameter's type was set with [SqlParam] rather than taken from a column.</summary>
    public bool[] ParameterIsExplicit { get; set; } = [];

    /// <summary>The result columns the reader expects, by name ("" for a scalar, read by position).</summary>
    public string[] ColumnNames { get; set; } = [];

    /// <summary>Each column's SQL type when known at build time, else "" (procedures, expressions, unions).</summary>
    public string[] ColumnTypes { get; set; } = [];

    /// <summary>
    /// What each column is read into: "Int32", "String", "DateOnly", "Enum", "Bytes" (byte[]) and so on,
    /// with "?" when it accepts NULL.
    /// </summary>
    public string[] ColumnTargets { get; set; } = [];

    /// <summary>
    /// Whether each column can be NULL, as the build knew it: "null", "not null", or "" when unknown
    /// (expressions, CAST, procedures). The schema check fails a nullable column only when the build said "not null".
    /// </summary>
    public string[] ColumnNullability { get; set; } = [];

    /// <summary>The provider whose generator wrote the entry: "sqlserver" (also when absent, as in 1.1) or "postgres".</summary>
    public string Provider { get; set; } = "sqlserver";

    /// <summary>
    /// PostgreSQL: the key of the description this query needs (<see cref="SqlDescribedAttribute"/>), a hash of its
    /// SQL and parameter types; "" for SQL Server.
    /// </summary>
    public string DescriptionKey { get; set; } = "";
}

/// <summary>
/// What a database reported about a query's result (PostgreSQL, ADR 0003 D1): written by <c>oam sql prepare</c>
/// into the project and read by the generator, which checks the query's result type against it at build time.
/// Not meant to be written by hand. The column arrays have the same length and are read by index.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Performance", "CA1819:Properties should not return arrays",
    Justification = "Attribute arguments can only be arrays; this is constant data written by oam.")]
public sealed class SqlDescribedAttribute : Attribute
{
    public SqlDescribedAttribute(string name, string key)
    {
        Name = name;
        Key = key;
    }

    /// <summary>The query's name, as in <see cref="SqlQueryAttribute.Name"/>.</summary>
    public string Name { get; }

    /// <summary>The <see cref="SqlQueryAttribute.DescriptionKey"/> it was described for; another key means it is stale.</summary>
    public string Key { get; }

    /// <summary>The result columns, in order; empty when the SQL returns no rows.</summary>
    public string[] ColumnNames { get; set; } = [];

    /// <summary>Each column's type, as the database names it ("bigint", "text", "timestamp with time zone", "integer[]").</summary>
    public string[] ColumnTypes { get; set; } = [];

    /// <summary>"not null", "null", or "" when the database can't tell (expressions, outer joins).</summary>
    public string[] ColumnNullability { get; set; } = [];
}
