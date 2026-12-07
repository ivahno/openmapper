using Microsoft.CodeAnalysis;
using OpenAutoMapper.Sql.Generators;

namespace OpenAutoMapper.Sql.SqlServer.Generator;

/// <summary>SQL Server's part of reading a [Sql] method: table-valued parameters for lists of int, long and Guid.</summary>
internal sealed class SqlServerRules : IProviderRules
{
    public static readonly SqlServerRules Instance = new();

    public string SessionTypeDisplay => "SqlServerSession";

    public string CommandTypeDisplay => "SqlCommand";

    // SQL Server has no unsigned integer types: uint and ulong stay unsupported, as in 1.1.
    public bool UnsignedIntegers => false;

    public SessionKind Session => SessionKind.SqlServer;

    public (ClrKind Kind, ClrKind ElementKind)? CollectionKind(ITypeSymbol type, bool result)
    {
        if (result)
        {
            return null;
        }

        ClrKind? kind = MethodReader.CollectionElement(type)?.ToDisplayString() switch
        {
            "int" => ClrKind.TableOfInt32,
            "long" => ClrKind.TableOfInt64,
            "System.Guid" => ClrKind.TableOfGuid,
            "Microsoft.Data.SqlClient.Server.SqlDataRecord" => ClrKind.TableOfRecords,
            _ => null,
        };

        return kind is { } k ? (k, ClrKind.Unsupported) : null;
    }
}
