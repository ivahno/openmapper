#nullable enable

using System.Collections.Generic;
using System.Linq;

namespace OpenAutoMapper.Sql.Schema;

/// <summary>
/// Everything OpenAutoMapper.Sql recorded in an assembly file's metadata (queries, table metadata and whether
/// <c>[assembly: SqlMetadata]</c> is present), read in a single pass without loading the assembly.
/// </summary>
public sealed record SqlAssemblyMetadata(
    IReadOnlyList<RegisteredQuery> Queries,
    IReadOnlyList<TableMetadata> Tables,
    bool HasMetadataMarker)
{
    /// <summary>
    /// PostgreSQL: the descriptions compiled into the assembly (<c>[assembly: SqlDescribed]</c>), query name to the key it
    /// was described for. A query is checked at build time when its <see cref="RegisteredQuery.DescriptionKey"/> matches.
    /// </summary>
    public IReadOnlyDictionary<string, string> DescriptionKeys { get; init; } = new Dictionary<string, string>();

    /// <summary>
    /// PostgreSQL: all <c>(Name, Key)</c> description pairs compiled into the assembly, preserving multiple keys when
    /// overloaded <c>[Sql]</c> methods share a query name.
    /// </summary>
    public IReadOnlySet<(string Name, string Key)> DescribedPairs { get; init; } = new HashSet<(string Name, string Key)>();

    /// <summary>Reads the queries, table metadata and marker of the assembly file at <paramref name="path"/> in one PE pass.</summary>
    public static SqlAssemblyMetadata ReadFile(string path)
    {
        var attributes = AttributeFile.Read(path);
        var hasMarker = attributes.Any(a => a.TypeName == "OpenAutoMapper.Sql.SqlMetadataAttribute");
        var keys = new Dictionary<string, string>(System.StringComparer.Ordinal);
        var pairs = new HashSet<(string Name, string Key)>();
        foreach (var described in attributes.Where(a => a.TypeName == "OpenAutoMapper.Sql.SqlDescribedAttribute" && a.Positional.Count == 2))
        {
            if (described.Positional[0] is string name && described.Positional[1] is string key)
            {
                keys[name] = key;
                pairs.Add((name, key));
            }
        }

        return new SqlAssemblyMetadata(
            QueryRegistry.Read(attributes),
            MetadataRegistry.Read(attributes),
            hasMarker)
        {
            DescriptionKeys = keys,
            DescribedPairs = pairs,
        };
    }
}
