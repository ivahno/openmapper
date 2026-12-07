using System;
using OpenAutoMapper.Sql.Generators;

namespace OpenAutoMapper.Sql.Postgres.Generator;

/// <summary>
/// PostgreSQL type rules of the generator: the type a parameter is sent as, and which result types fit which C#
/// kinds. Type names are PostgreSQL's own (format_type): "integer", "character varying", "timestamp with time zone",
/// "integer[]". The runtime describer has the same rules (PostgresTypeRules); a test keeps them equal.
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

    /// <summary>
    /// Whether a column of PostgreSQL type <paramref name="type"/> can be read into <paramref name="kind"/>. Types the
    /// rules don't know (enums, domains, composites, extensions) are accepted: Npgsql decides when the query runs.
    /// </summary>
    public static bool Fits(string type, ClrKind kind, ClrKind elementKind)
    {
        var name = Normalize(type);
        if (name.EndsWith("[]", StringComparison.Ordinal))
        {
            return kind == ClrKind.Array ? Fits(name.Substring(0, name.Length - 2), elementKind, ClrKind.Unsupported) : !Known(name.Substring(0, name.Length - 2));
        }

        return name switch
        {
            "boolean" => kind == ClrKind.Boolean,
            "smallint" => kind is ClrKind.Int16 or ClrKind.Int32 or ClrKind.Int64 or ClrKind.Enum,
            "integer" => kind is ClrKind.Int32 or ClrKind.Int64 or ClrKind.Enum,
            "bigint" => kind is ClrKind.Int64 or ClrKind.Enum,
            "numeric" => kind == ClrKind.Decimal,
            "real" => kind is ClrKind.Single or ClrKind.Double,
            "double precision" => kind == ClrKind.Double,
            "text" or "character varying" or "character" or "\"char\"" or "name" or "citext" or "json" or "jsonb" or "xml" => kind == ClrKind.String,
            "uuid" => kind == ClrKind.Guid,
            "bytea" => kind == ClrKind.Bytes,
            "date" => kind is ClrKind.DateOnly or ClrKind.DateTime,
            "time without time zone" => kind is ClrKind.TimeOnly or ClrKind.TimeSpan,
            "timestamp without time zone" => kind == ClrKind.DateTime,
            "timestamp with time zone" => kind is ClrKind.DateTimeOffset or ClrKind.DateTime,
            "interval" => kind == ClrKind.TimeSpan,
            "xid" or "oid" => kind == ClrKind.UInt32,
            "xid8" => kind == ClrKind.UInt64,
            _ => true,
        };
    }

    /// <summary>Whether the rules know the type (and so check it).</summary>
    public static bool Known(string type) =>
        Normalize(type) switch
        {
            "boolean" or "smallint" or "integer" or "bigint" or "numeric" or "real" or "double precision" or "text"
                or "character varying" or "character" or "\"char\"" or "name" or "citext" or "json" or "jsonb" or "xml" or "uuid"
                or "bytea" or "date" or "time without time zone" or "timestamp without time zone" or "timestamp with time zone"
                or "interval" or "xid" or "oid" or "xid8" => true,
            var n => n.EndsWith("[]", StringComparison.Ordinal) && Known(n.Substring(0, n.Length - 2)),
        };

    /// <summary>The CLR type an enum is read as from an integer column of type <paramref name="type"/>.</summary>
    public static string? EnumStorage(string? type) =>
        type is null ? null : Normalize(type) switch
        {
            "smallint" => "short",
            "integer" => "int",
            "bigint" => "long",
            _ => null,
        };

    /// <summary>Drops type modifiers ("character varying(20)" → "character varying", "numeric(12,2)[]" → "numeric[]").</summary>
    public static string Normalize(string type)
    {
        var open = type.IndexOf('(');
        if (open < 0)
        {
            return type.Trim();
        }

        var close = type.IndexOf(')', open);
        return (type.Substring(0, open) + (close < 0 ? "" : type.Substring(close + 1))).Trim();
    }
}
