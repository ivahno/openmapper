#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace OpenAutoMapper.Sql.Schema;

/// <summary>A column of the [SqlColumn] metadata the code was built with.</summary>
public sealed record MetadataColumn(string Column, string StoreType, bool IsNullable);

/// <summary>A table or view of the [SqlColumn] metadata, with its columns in declaration order.</summary>
public sealed record TableMetadata(string Schema, string Table, IReadOnlyList<MetadataColumn> Columns)
{
    /// <summary>"schema.table".</summary>
    public string Name => Schema + "." + Table;

    /// <summary>Value equality, including the columns.</summary>
    public bool Equals(TableMetadata? other) =>
        other is not null && Schema == other.Schema && Table == other.Table && Columns.SequenceEqual(other.Columns);

    public override int GetHashCode() => HashCode.Combine(Schema, Table, Columns.Count);

    public override string ToString() => Name;
}

/// <summary>
/// Reads the table metadata an assembly declares (<c>[assembly: SqlColumn(...)]</c>), from a loaded assembly or
/// from metadata-only attribute data, so it can be compared with a database (schema checks, <c>oam sql verify</c>).
/// </summary>
public static class MetadataRegistry
{
    private const string AttributeName = "OpenAutoMapper.Sql.SqlColumnAttribute";

    /// <summary>The tables and views of <paramref name="assembly"/>'s metadata, ordered by name.</summary>
    public static IReadOnlyList<TableMetadata> Read(Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);
        return Read(assembly.GetCustomAttributesData());
    }

    /// <summary>The tables and views among <paramref name="attributes"/> (other attributes are ignored), ordered by name.</summary>
    public static IReadOnlyList<TableMetadata> Read(IEnumerable<CustomAttributeData> attributes)
    {
        ArgumentNullException.ThrowIfNull(attributes);
        return attributes
            .Where(a => a.AttributeType.FullName == AttributeName && a.ConstructorArguments.Count == 4)
            .Select(a => (
                Schema: (string)a.ConstructorArguments[0].Value!,
                Table: (string)a.ConstructorArguments[1].Value!,
                Column: new MetadataColumn(
                    (string)a.ConstructorArguments[2].Value!,
                    (string)a.ConstructorArguments[3].Value!,
                    a.NamedArguments.Any(n => n.MemberName == "IsNullable" && n.TypedValue.Value is true))))
            .GroupBy(c => (c.Schema, c.Table))
            .Select(g => new TableMetadata(g.Key.Schema, g.Key.Table, g.Select(c => c.Column).ToList()))
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>The "schema.table" names, for test frameworks' theory data.</summary>
    public static IReadOnlyList<string> Names(Assembly assembly) => Read(assembly).Select(t => t.Name).ToList();

    /// <summary>The table named <paramref name="name"/> ("schema.table").</summary>
    public static TableMetadata Get(Assembly assembly, string name) =>
        Read(assembly).FirstOrDefault(t => t.Name == name)
            ?? throw new ArgumentException($"No table named '{name}' is in the metadata of {assembly.GetName().Name}.", nameof(name));
}
