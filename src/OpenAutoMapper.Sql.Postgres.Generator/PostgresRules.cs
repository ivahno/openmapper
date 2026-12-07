using Microsoft.CodeAnalysis;
using OpenAutoMapper.Sql.Generators;

namespace OpenAutoMapper.Sql.Postgres.Generator;

/// <summary>PostgreSQL's part of reading a [Sql] method: arrays instead of table-valued parameters.</summary>
internal sealed class PostgresRules : IProviderRules
{
    public static readonly PostgresRules Instance = new();

    public string SessionTypeDisplay => "PostgresSession";

    public string CommandTypeDisplay => "NpgsqlCommand";

    public bool UnsignedIntegers => true;

    public SessionKind Session => SessionKind.Postgres;

    /// <summary>
    /// <c>T[]</c> and <c>List&lt;T&gt;</c> of a scalar Npgsql writes and reads as an array; a parameter may also be an
    /// <c>IReadOnlyList&lt;T&gt;</c>, <c>IReadOnlyCollection&lt;T&gt;</c> or <c>IEnumerable&lt;T&gt;</c> (copied to an array).
    /// </summary>
    public (ClrKind Kind, ClrKind ElementKind)? CollectionKind(ITypeSymbol type, bool result)
    {
        var element = MethodReader.CollectionElement(type);
        if (element is null)
        {
            return null;
        }

        var isArrayOrList = type is IArrayTypeSymbol
            || type is INamedTypeSymbol named && named.ConstructedFrom.ToDisplayString() == "System.Collections.Generic.List<T>";
        if (result && !isArrayOrList)
        {
            return null;
        }

        var (kind, _, _, _, _) = MethodReader.Classify(element, unsignedIntegers: true);
        return PgTypes.ScalarName(kind) is null || kind is ClrKind.Byte or ClrKind.Bytes or ClrKind.Enum ? null : (ClrKind.Array, kind);
    }
}
