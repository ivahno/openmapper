using System;
using OpenAutoMapper.Sql.Generators;

namespace OpenAutoMapper.Sql.Postgres.Generator;

/// <summary>
/// PostgreSQL types of the generator: the type a parameter is sent as and the type an enum is read as. Which result
/// types fit which kinds is <see cref="PgTypeNames"/>, shared with the runtime describer.
/// </summary>
internal static class PgTypes
{
    /// <summary>The NpgsqlDbType member and PostgreSQL name a scalar kind is sent as; null when Npgsql infers it from the value.</summary>
    public static (string DbType, string Name)? Scalar(ClrKind kind) =>
        kind switch
        {
            ClrKind.Boolean => ("Boolean", "boolean"),
            ClrKind.Byte or ClrKind.Int16 => ("Smallint", "smallint"),
            ClrKind.Int32 => ("Integer", "integer"),
            ClrKind.Int64 => ("Bigint", "bigint"),
            ClrKind.Decimal => ("Numeric", "numeric"),
            ClrKind.Double => ("Double", "double precision"),
            ClrKind.Single => ("Real", "real"),
            ClrKind.String => ("Text", "text"),
            ClrKind.DateOnly => ("Date", "date"),
            ClrKind.DateTimeOffset => ("TimestampTz", "timestamp with time zone"),
            ClrKind.TimeSpan => ("Interval", "interval"),
            ClrKind.TimeOnly => ("Time", "time without time zone"),
            ClrKind.Guid => ("Uuid", "uuid"),
            ClrKind.Bytes => ("Bytea", "bytea"),
            ClrKind.UInt32 => ("Xid", "xid"),
            ClrKind.UInt64 => ("Xid8", "xid8"),
            _ => null,
        };

    /// <summary>The PostgreSQL name of a scalar kind; "" for DateTime (Npgsql picks timestamp or timestamptz by Kind); null if unsupported.</summary>
    public static string? ScalarName(ClrKind kind) => kind == ClrKind.DateTime ? "" : Scalar(kind)?.Name;

    /// <summary>The CLR type an enum is read as from an integer column of type <paramref name="type"/>.</summary>
    public static string? EnumStorage(string? type) =>
        type is null ? null : PgTypeNames.Normalize(type) switch
        {
            "smallint" => "short",
            "integer" => "int",
            "bigint" => "long",
            _ => null,
        };
}
