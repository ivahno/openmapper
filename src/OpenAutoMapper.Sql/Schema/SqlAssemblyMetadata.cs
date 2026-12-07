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
    /// <summary>Reads the queries, table metadata and marker of the assembly file at <paramref name="path"/> in one PE pass.</summary>
    public static SqlAssemblyMetadata ReadFile(string path)
    {
        var attributes = AttributeFile.Read(path);
        var hasMarker = attributes.Any(a => a.TypeName == "OpenAutoMapper.Sql.SqlMetadataAttribute");
        return new SqlAssemblyMetadata(
            QueryRegistry.Read(attributes),
            MetadataRegistry.Read(attributes),
            hasMarker);
    }
}
