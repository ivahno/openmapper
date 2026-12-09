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
    /// (an Edm.Int64 literal compared with an integer column stays bigint).
    /// </summary>
    internal static NpgsqlParameter FromStoreType(string? storeType, SqlValue value)
    {
        var type = TypeOf(storeType);
        NpgsqlParameter p = value.Kind switch
        {
            ValueKind.Boolean => new NpgsqlParameter<bool> { TypedValue = value.Boolean },

            // PostgreSQL has no single-byte integer: a byte travels as smallint.
            ValueKind.Byte or ValueKind.Int16 => new NpgsqlParameter<short> { TypedValue = (short)value.I64 },
            ValueKind.Int32 => new NpgsqlParameter<int> { TypedValue = (int)value.I64 },
            ValueKind.Int64 => new NpgsqlParameter<long> { TypedValue = value.I64 },
            ValueKind.Single => new NpgsqlParameter<float> { TypedValue = (float)value.Dbl },
            ValueKind.Double => new NpgsqlParameter<double> { TypedValue = value.Dbl },
            ValueKind.Decimal => new NpgsqlParameter<decimal> { TypedValue = value.Dec },
            ValueKind.String => new NpgsqlParameter<string> { TypedValue = value.Str },
            ValueKind.Guid => new NpgsqlParameter<Guid> { TypedValue = value.Uuid },

            // timestamptz parameters must be UTC (offset 0) in Npgsql 6+.
            ValueKind.DateTimeOffset => new NpgsqlParameter<DateTimeOffset> { TypedValue = value.Time.ToUniversalTime() },
            ValueKind.DateTime => new NpgsqlParameter<DateTime>
            {
                TypedValue = DateTime.SpecifyKind(value.DateTime, type == NpgsqlDbType.TimestampTz ? DateTimeKind.Utc : DateTimeKind.Unspecified),
            },
            ValueKind.DateOnly => new NpgsqlParameter<DateOnly> { TypedValue = value.DateOnly },
            ValueKind.TimeOnly => new NpgsqlParameter<TimeOnly> { TypedValue = value.TimeOnly },
            _ => throw new ArgumentOutOfRangeException(nameof(value), value.Kind, "Unsupported value kind."),
        };
        if (type is { } t && Fits(value, t))
        {
            p.NpgsqlDbType = t;
        }

        return p;
    }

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
