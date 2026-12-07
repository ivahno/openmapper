#nullable enable

using System;

namespace OpenAutoMapper.Sql.Postgres;

/// <summary>
/// PostgreSQL type rules of the schema checks: which result types fit which C# kinds, by PostgreSQL's own type names
/// (format_type). They match the generator's rules; a test keeps the two equal.
/// </summary>
internal static class PostgresTypeRules
{
    /// <summary>
    /// Whether a column of <paramref name="type"/> can be read into <paramref name="kind"/> ("Int32", "String",
    /// "Array", ...). Types the rules don't know (enums, domains, composites, extensions) fit: Npgsql decides.
    /// </summary>
    public static bool Fits(string type, string kind)
    {
        var name = Normalize(type);
        if (name.EndsWith("[]", StringComparison.Ordinal))
        {
            return kind == "Array" || !Known(name);
        }

        return name switch
        {
            "boolean" => kind == "Boolean",
            "smallint" => kind is "Int16" or "Int32" or "Int64" or "Enum",
            "integer" => kind is "Int32" or "Int64" or "Enum",
            "bigint" => kind is "Int64" or "Enum",
            "numeric" => kind == "Decimal",
            "real" => kind is "Single" or "Double",
            "double precision" => kind == "Double",
            "text" or "character varying" or "character" or "\"char\"" or "name" or "citext" or "json" or "jsonb" or "xml" => kind == "String",
            "uuid" => kind == "Guid",
            "bytea" => kind == "Bytes",
            "date" => kind is "DateOnly" or "DateTime",
            "time without time zone" => kind is "TimeOnly" or "TimeSpan",
            "timestamp without time zone" => kind == "DateTime",
            "timestamp with time zone" => kind is "DateTimeOffset" or "DateTime",
            "interval" => kind == "TimeSpan",
            "xid" or "oid" => kind == "UInt32",
            "xid8" => kind == "UInt64",
            _ => true,
        };
    }

    /// <summary>Whether the rules know the type (and so check it).</summary>
    public static bool Known(string type)
    {
        var name = Normalize(type);
        if (name.EndsWith("[]", StringComparison.Ordinal))
        {
            return Known(name.Substring(0, name.Length - 2));
        }

        return name is "boolean" or "smallint" or "integer" or "bigint" or "numeric" or "real" or "double precision" or "text"
            or "character varying" or "character" or "\"char\"" or "name" or "citext" or "json" or "jsonb" or "xml" or "uuid"
            or "bytea" or "date" or "time without time zone" or "timestamp without time zone" or "timestamp with time zone"
            or "interval" or "xid" or "oid" or "xid8";
    }

    /// <summary>Drops type modifiers ("character varying(20)" → "character varying", "numeric(12,2)[]" → "numeric[]").</summary>
    public static string Normalize(string type)
    {
        var open = type.IndexOf('(', StringComparison.Ordinal);
        if (open < 0)
        {
            return type.Trim();
        }

        var close = type.IndexOf(')', open);
        return string.Concat(type.AsSpan(0, open), close < 0 ? default : type.AsSpan(close + 1)).Trim();
    }
}
