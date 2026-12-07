#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace OpenAutoMapper.Sql.Schema;

/// <summary>
/// A parameter of a registered query: its name as written ("@sku"), SQL type, whether it is table-valued, and
/// whether its type was set with [SqlParam] (a deliberate choice) rather than taken from a column.
/// </summary>
public sealed record RegisteredParameter(string Name, string StoreType, bool IsTable, bool IsExplicit = false);

/// <summary>
/// A result column a registered query's reader expects: its name ("" for a scalar, read by position), its SQL type
/// when known at build time ("" otherwise), and what it is read into ("Int32", "String?", ...; "?" accepts NULL).
/// </summary>
public sealed record RegisteredColumn(string Name, string StoreType, string Target, string Nullability = "")
{
    /// <summary>Whether the build knew the column can be NULL: true, false, or null when it didn't know (expressions, procedures).</summary>
    public bool? BuildNullable => Nullability switch
    {
        "null" => true,
        "not null" => false,
        _ => null,
    };

    /// <summary>Whether the member it is read into accepts NULL.</summary>
    public bool AcceptsNull => Target.EndsWith('?');

    /// <summary>The CLR kind without the nullable marker ("Int32", "String", "Enum", "Bytes", ...).</summary>
    public string Kind => AcceptsNull ? Target.Substring(0, Target.Length - 1) : Target;
}

/// <summary>One <see cref="SqlQueryAttribute"/> entry: a query the generator wrote, as the build recorded it.</summary>
public sealed record RegisteredQuery(
    string Name,
    string Sql,
    string Returns,
    IReadOnlyList<RegisteredParameter> Parameters,
    IReadOnlyList<RegisteredColumn> Columns)
{
    /// <summary>The query reads rows ("row" or "rows"), so its columns are matched by name.</summary>
    public bool ReturnsRows => Returns is "row" or "rows";

    /// <summary>The provider whose generator wrote it: "sqlserver" or "postgres".</summary>
    public string Provider { get; init; } = "sqlserver";

    /// <summary>PostgreSQL: the key its description must carry (see <see cref="SqlDescribedAttribute"/>); "" otherwise.</summary>
    public string DescriptionKey { get; init; } = "";

    /// <summary>Value equality, including the parameters and columns.</summary>
    public bool Equals(RegisteredQuery? other) =>
        other is not null && Name == other.Name && Sql == other.Sql && Returns == other.Returns
        && Provider == other.Provider && DescriptionKey == other.DescriptionKey
        && Parameters.SequenceEqual(other.Parameters) && Columns.SequenceEqual(other.Columns);

    public override int GetHashCode() => HashCode.Combine(Name, Sql, Returns, Parameters.Count, Columns.Count);

    public override string ToString() => Name;
}

/// <summary>
/// Reads the queries an assembly's generated code registered (<c>[assembly: SqlQuery(...)]</c>). Works on a
/// loaded assembly and on attribute data from a metadata-only load (System.Reflection.MetadataLoadContext), so
/// tools can read a built project without running it.
/// </summary>
public static class QueryRegistry
{
    private const string AttributeName = "OpenAutoMapper.Sql.SqlQueryAttribute";

    /// <summary>The registered queries of <paramref name="assembly"/>, ordered by name.</summary>
    public static IReadOnlyList<RegisteredQuery> Read(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        return Read(assembly.GetCustomAttributesData());
    }

    /// <summary>The registered queries among <paramref name="attributes"/> (other attributes are ignored), ordered by name.</summary>
    public static IReadOnlyList<RegisteredQuery> Read(IEnumerable<CustomAttributeData> attributes)
    {
        ArgumentNullException.ThrowIfNull(attributes);
        return Read(attributes.Where(a => a.AttributeType.FullName == AttributeName).Select(AttributeEntry.From));
    }

    /// <summary>
    /// The registered queries of the assembly file at <paramref name="path"/>, read from its metadata without loading
    /// it: it may target any runtime (a newer one than the reader's) and reference any package versions.
    /// </summary>
    public static IReadOnlyList<RegisteredQuery> ReadFile(string path) => Read(AttributeFile.Read(path));

    internal static IReadOnlyList<RegisteredQuery> Read(IEnumerable<AttributeEntry> attributes) =>
        attributes
            .Where(a => a.TypeName == AttributeName)
            .Select(Parse)
            .OrderBy(q => q.Name, StringComparer.Ordinal)
            .ToList();

    /// <summary>The names of the registered queries, for test frameworks' theory data (names serialize everywhere).</summary>
    public static IReadOnlyList<string> Names(Assembly assembly) => Read(assembly).Select(q => q.Name).ToList();

    /// <summary>The registered query named <paramref name="name"/>.</summary>
    public static RegisteredQuery Get(Assembly assembly, string name) =>
        Read(assembly).FirstOrDefault(q => q.Name == name)
            ?? throw new ArgumentException($"No query named '{name}' is registered in {assembly.GetName().Name}.", nameof(name));

    private static RegisteredQuery Parse(AttributeEntry attribute)
    {
        var name = (string)attribute.Positional[0]!;
        var sql = (string)attribute.Positional[1]!;
        string Text(string key) => attribute.Text(key) ?? "none";
        IReadOnlyList<T> Array<T>(string key) => attribute.Array<T>(key);

        var parameterNames = Array<string>("ParameterNames");
        var parameterTypes = Array<string>("ParameterTypes");
        var parameterIsTable = Array<bool>("ParameterIsTable");
        var parameterIsExplicit = Optional(Array<bool>("ParameterIsExplicit"), parameterNames.Count, false);
        var columnNames = Array<string>("ColumnNames");
        var columnTypes = Array<string>("ColumnTypes");
        var columnTargets = Array<string>("ColumnTargets");
        var columnNullability = Optional(Array<string>("ColumnNullability"), columnNames.Count, "");
        if (parameterTypes.Count != parameterNames.Count || parameterIsTable.Count != parameterNames.Count || parameterIsExplicit.Count != parameterNames.Count
            || columnTypes.Count != columnNames.Count || columnTargets.Count != columnNames.Count || columnNullability.Count != columnNames.Count)
        {
            throw new InvalidOperationException($"The registry entry of '{name}' is malformed: its parameter or column arrays differ in length.");
        }

        return new RegisteredQuery(
            name,
            sql,
            Text("Returns"),
            parameterNames.Select((n, i) => new RegisteredParameter(n, parameterTypes[i], parameterIsTable[i], parameterIsExplicit[i])).ToList(),
            columnNames.Select((n, i) => new RegisteredColumn(n, columnTypes[i], columnTargets[i], columnNullability[i])).ToList())
        {
            Provider = attribute.Text("Provider") ?? "sqlserver",
            DescriptionKey = attribute.Text("DescriptionKey") ?? "",
        };
    }

    // Arrays added after the first registry format may be absent; absent means "not recorded".
    private static IReadOnlyList<T> Optional<T>(IReadOnlyList<T> values, int count, T fallback) =>
        values.Count == 0 && count > 0 ? Enumerable.Repeat(fallback, count).ToList() : values;
}
