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
        return Read(attributes.Where(a => a.AttributeType.FullName == AttributeName).Select(AttributeEntry.From));
    }

    /// <summary>The metadata of the assembly file at <paramref name="path"/>, read without loading it.</summary>
    public static IReadOnlyList<TableMetadata> ReadFile(string path) => Read(AttributeFile.Read(path));

    /// <summary>
    /// Whether the assembly file carries [assembly: SqlMetadata], which makes the generator use its metadata in the
    /// projects that reference it.
    /// </summary>
    public static bool HasMetadataMarker(string path) => AttributeFile.Read(path).Any(a => a.TypeName == "OpenAutoMapper.Sql.SqlMetadataAttribute");

    /// <summary>The simple names of the assemblies the file references (where referenced metadata may live).</summary>
    public static IReadOnlyList<string> ReferencedAssemblies(string path) => AttributeFile.References(path);

    internal static IReadOnlyList<TableMetadata> Read(IEnumerable<AttributeEntry> attributes) =>
        attributes
            .Where(a => a.TypeName == AttributeName && a.Positional.Count == 4)
            .Select(a => (
                Schema: (string)a.Positional[0]!,
                Table: (string)a.Positional[1]!,
                Column: new MetadataColumn((string)a.Positional[2]!, (string)a.Positional[3]!, a.Flag("IsNullable"))))
            .GroupBy(c => (c.Schema, c.Table))
            .Select(g => new TableMetadata(g.Key.Schema, g.Key.Table, g.Select(c => c.Column).ToList()))
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ToList();

    /// <summary>The "schema.table" names, for test frameworks' theory data.</summary>
    public static IReadOnlyList<string> Names(Assembly assembly) => Read(assembly).Select(t => t.Name).ToList();

    /// <summary>The table named <paramref name="name"/> ("schema.table").</summary>
    public static TableMetadata Get(Assembly assembly, string name) =>
        Read(assembly).FirstOrDefault(t => t.Name == name)
            ?? throw new ArgumentException($"No table named '{name}' is in the metadata of {assembly.GetName().Name}.", nameof(name));
}
