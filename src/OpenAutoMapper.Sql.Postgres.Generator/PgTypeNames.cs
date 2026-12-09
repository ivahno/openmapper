#nullable enable

using System;

namespace OpenAutoMapper.Sql.Postgres;

/// <summary>
/// Which PostgreSQL result types fit which C# kinds, by PostgreSQL's own type names (format_type: "integer",
/// "character varying", "timestamp with time zone", "integer[]"). The one table of the generator (the build's checks)
/// and the runtime describer (the schema checks, oam sql verify), which both compile this file. Kinds are named as the
/// generator's ClrKind members ("Int32", "String", "Array", ...).
/// </summary>
internal static class PgTypeNames
{
    /// <summary>
    /// Whether a column of <paramref name="type"/> can be read into <paramref name="kind"/>; an array fits "Array" when its
    /// element fits <paramref name="elementKind"/> (not checked when null). Types the rules don't know (enums, domains,
    /// composites, extensions) fit: Npgsql decides when the query runs.
    /// </summary>
    public static bool Fits(string type, string kind, string? elementKind = null)
    {
        var name = Normalize(type);
        if (name.EndsWith("[]", StringComparison.Ordinal))
        {
            var element = name.Substring(0, name.Length - 2);
            return kind == "Array" ? elementKind is null || Fits(element, elementKind) : !Known(element);
        }

        return name switch
        {
            "boolean" => kind == "Boolean",
            // PostgreSQL has no one-byte integer: a byte is sent as smallint and read from one (checked, so a value out
            // of range throws rather than wrapping).
            "smallint" => kind is "Byte" or "Int16" or "Int32" or "Int64" or "Enum",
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

    /// <summary>Whether the rules know the type (and so check it): a type they know fits no kind they don't list for it.</summary>
    public static bool Known(string type) => !Fits(type, "", "");

    /// <summary>Drops type modifiers ("character varying(20)" → "character varying", "numeric(12,2)[]" → "numeric[]").</summary>
    public static string Normalize(string type)
    {
        var open = type.IndexOf('(');
        if (open < 0)
        {
            return type.Trim();
        }

        var close = type.IndexOf(')', open);
        return type.Remove(open, (close < 0 ? type.Length : close + 1) - open).Trim();
    }
}
