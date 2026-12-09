using System;
using System.Globalization;
using Npgsql;
using NpgsqlTypes;
using OpenAutoMapper.Sql.Composition;

namespace OpenAutoMapper.Sql.Postgres;

/// <summary>
/// Typed runtime parameters for SQL built at runtime from metadata (OData composition): an unnamed (positional)
/// <see cref="NpgsqlParameter{T}"/> from a value and, when known, the store type of the column it is compared with.
/// Generated <c>[Sql]</c> methods create their parameters directly.
/// </summary>
internal static class PostgresParameters
{
    /// <summary>
    /// A parameter for <paramref name="value"/>. <paramref name="storeType"/> ("integer", "character varying(20)",
    /// "timestamp with time zone") sets the PostgreSQL type when the value fits it; otherwise the type follows the value
    /// (an Edm.Int64 literal compared with an integer column stays bigint, an int-backed enum value beyond a smallint
    /// column's range stays integer), so the comparison stays exact. The parameter's CLR type is always the one Npgsql
    /// writes for that PostgreSQL type without EnableExtraConversions (NpgsqlSlimDataSourceBuilder): a value that fits a
    /// smallint column travels as a short, whatever its own width (an int-backed enum over smallint).
    /// </summary>
    internal static NpgsqlParameter FromStoreType(string? storeType, SqlValue value)
    {
        var column = TypeOf(storeType);
        var type = column is { } c && Fits(value, c) ? c : OwnType(value.Kind);
        NpgsqlParameter p = type switch
        {
            NpgsqlDbType.Boolean => new NpgsqlParameter<bool> { TypedValue = value.Boolean },

            // PostgreSQL has no single-byte integer: a byte travels as smallint.
            NpgsqlDbType.Smallint => new NpgsqlParameter<short> { TypedValue = (short)value.I64 },
            NpgsqlDbType.Integer => new NpgsqlParameter<int> { TypedValue = (int)value.I64 },
            NpgsqlDbType.Bigint => new NpgsqlParameter<long> { TypedValue = value.I64 },
            NpgsqlDbType.Numeric => new NpgsqlParameter<decimal> { TypedValue = value.Kind == ValueKind.Decimal ? value.Dec : value.I64 },
            NpgsqlDbType.Real => new NpgsqlParameter<float> { TypedValue = (float)value.Dbl },
            NpgsqlDbType.Double => new NpgsqlParameter<double> { TypedValue = value.Kind == ValueKind.Single ? (float)value.Dbl : value.Dbl },
            NpgsqlDbType.Text or NpgsqlDbType.Varchar or NpgsqlDbType.Char => new NpgsqlParameter<string> { TypedValue = value.Str },
            NpgsqlDbType.Uuid => new NpgsqlParameter<Guid> { TypedValue = value.Uuid },

            // timestamptz parameters must be UTC (offset 0) in Npgsql 6+.
            NpgsqlDbType.TimestampTz when value.Kind == ValueKind.DateTime => new NpgsqlParameter<DateTime> { TypedValue = DateTime.SpecifyKind(value.DateTime, DateTimeKind.Utc) },
            NpgsqlDbType.TimestampTz => new NpgsqlParameter<DateTimeOffset> { TypedValue = value.Time.ToUniversalTime() },
            NpgsqlDbType.Timestamp => new NpgsqlParameter<DateTime> { TypedValue = DateTime.SpecifyKind(value.DateTime, DateTimeKind.Unspecified) },
            NpgsqlDbType.Date => new NpgsqlParameter<DateOnly> { TypedValue = value.DateOnly },
            NpgsqlDbType.Time => new NpgsqlParameter<TimeOnly> { TypedValue = value.TimeOnly },
            _ => throw new ArgumentOutOfRangeException(nameof(value), value.Kind, "Unsupported value kind."),
        };
        p.NpgsqlDbType = type;
        return p;
    }

    /// <summary>The PostgreSQL type a value has on its own (when it doesn't fit the compared column, or there is none).</summary>
    private static NpgsqlDbType OwnType(ValueKind kind) => kind switch
    {
        ValueKind.Boolean => NpgsqlDbType.Boolean,
        ValueKind.Byte or ValueKind.Int16 => NpgsqlDbType.Smallint,
        ValueKind.Int32 => NpgsqlDbType.Integer,
        ValueKind.Int64 => NpgsqlDbType.Bigint,
        ValueKind.Single => NpgsqlDbType.Real,
        ValueKind.Double => NpgsqlDbType.Double,
        ValueKind.Decimal => NpgsqlDbType.Numeric,
        ValueKind.String => NpgsqlDbType.Text,
        ValueKind.Guid => NpgsqlDbType.Uuid,
        ValueKind.DateTimeOffset => NpgsqlDbType.TimestampTz,
        ValueKind.DateTime => NpgsqlDbType.Timestamp,
        ValueKind.DateOnly => NpgsqlDbType.Date,
        ValueKind.TimeOnly => NpgsqlDbType.Time,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unsupported value kind."),
    };

    /// <summary>
    /// Npgsql sends <see cref="DateTime"/>, <see cref="DateTimeOffset"/> and <see cref="DateOnly"/> MinValue and MaxValue
    /// as -infinity and infinity (unless an application turns that off for the whole process), which compare wrongly
    /// and make EXTRACT fail (0A000). Such a value goes as text, with the SQL type to cast it to; null for any other value.
    /// Fractions are cut to microseconds, as Npgsql cuts every other value.
    /// </summary>
    internal static (string Text, string SqlType)? TextForInfinity(string? storeType, SqlValue value)
    {
        const string Timestamp = "yyyy-MM-dd HH:mm:ss.ffffff";
        switch (value.Kind)
        {
            case ValueKind.DateTimeOffset:
                {
                    var utc = value.Time.UtcDateTime;
                    return utc == DateTime.MinValue || utc == DateTime.MaxValue
                        ? (utc.ToString(Timestamp, CultureInfo.InvariantCulture) + "+00", "timestamp with time zone")
                        : null;
                }

            case ValueKind.DateTime:
                {
                    var dt = value.DateTime;
                    if (dt != DateTime.MinValue && dt != DateTime.MaxValue)
                    {
                        return null;
                    }

                    var text = dt.ToString(Timestamp, CultureInfo.InvariantCulture);
                    return TypeOf(storeType) == NpgsqlDbType.TimestampTz ? (text + "+00", "timestamp with time zone") : (text, "timestamp without time zone");
                }

            case ValueKind.DateOnly:
                {
                    var d = value.DateOnly;
                    return d == DateOnly.MinValue || d == DateOnly.MaxValue ? (d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "date") : null;
                }

            default:
                return null;
        }
    }

    private static bool Fits(SqlValue value, NpgsqlDbType type) => value.Kind switch
    {
        ValueKind.Boolean => type == NpgsqlDbType.Boolean,
        ValueKind.Byte or ValueKind.Int16 or ValueKind.Int32 or ValueKind.Int64 => type switch
        {
            NpgsqlDbType.Smallint => value.I64 is >= short.MinValue and <= short.MaxValue,
            NpgsqlDbType.Integer => value.I64 is >= int.MinValue and <= int.MaxValue,
            NpgsqlDbType.Bigint or NpgsqlDbType.Numeric => true,
            _ => false,
        },
        ValueKind.Single => type is NpgsqlDbType.Real or NpgsqlDbType.Double && float.IsFinite((float)value.Dbl),
        ValueKind.Double => type == NpgsqlDbType.Double && double.IsFinite(value.Dbl),
        ValueKind.Decimal => type == NpgsqlDbType.Numeric,
        ValueKind.String => type is NpgsqlDbType.Text or NpgsqlDbType.Varchar or NpgsqlDbType.Char,
        ValueKind.Guid => type == NpgsqlDbType.Uuid,
        ValueKind.DateTimeOffset => type == NpgsqlDbType.TimestampTz,
        ValueKind.DateTime => type is NpgsqlDbType.Timestamp or NpgsqlDbType.TimestampTz,
        ValueKind.DateOnly => type == NpgsqlDbType.Date,
        ValueKind.TimeOnly => type == NpgsqlDbType.Time,
        _ => false,
    };

    /// <summary>The PostgreSQL type of a store type name (format_type's names and their short aliases), or null.</summary>
    private static NpgsqlDbType? TypeOf(string? storeType)
    {
        if (string.IsNullOrWhiteSpace(storeType))
        {
            return null;
        }

        var name = storeType;
        var open = name.IndexOf('(', StringComparison.Ordinal);
        if (open >= 0)
        {
            var close = name.IndexOf(')', open);
            name = name.Remove(open, (close < 0 ? name.Length : close + 1) - open);
        }

        return name.Trim().ToLowerInvariant() switch
        {
            "boolean" or "bool" => NpgsqlDbType.Boolean,
            "smallint" or "int2" => NpgsqlDbType.Smallint,
            "integer" or "int" or "int4" => NpgsqlDbType.Integer,
            "bigint" or "int8" => NpgsqlDbType.Bigint,
            "numeric" or "decimal" => NpgsqlDbType.Numeric,
            "real" or "float4" => NpgsqlDbType.Real,
            "double precision" or "float8" => NpgsqlDbType.Double,
            "text" => NpgsqlDbType.Text,
            "character varying" or "varchar" => NpgsqlDbType.Varchar,
            "character" or "char" or "bpchar" => NpgsqlDbType.Char,
            "uuid" => NpgsqlDbType.Uuid,
            "date" => NpgsqlDbType.Date,
            "time without time zone" or "time" => NpgsqlDbType.Time,
            "timestamp without time zone" or "timestamp" => NpgsqlDbType.Timestamp,
            "timestamp with time zone" or "timestamptz" => NpgsqlDbType.TimestampTz,
            _ => null,
        };
    }
}
