using System.Globalization;
using FluentAssertions;
using Npgsql;
using NpgsqlTypes;
using OpenAutoMapper.Sql.Composition;
using OpenAutoMapper.Sql.Postgres;
using Xunit;

namespace OpenAutoMapper.OData.Tests;

/// <summary>
/// A client value compared with a column is sent as the column's own CLR width when it fits (an int-backed enum over a
/// smallint column is a short), else as a type that holds it. The pair (CLR type, PostgreSQL type) must be one that
/// <see cref="NpgsqlSlimDataSourceBuilder"/> writes without EnableExtraConversions: before this, an Int32 value typed
/// Smallint threw "Writing values of 'System.Int32' is not supported for parameters having NpgsqlDbType 'Smallint'" on
/// every enum comparison (K5 round 2). The integration tests run the same matrix on a real slim data source.
/// </summary>
public class PostgresParameterWidthTests
{
    // The CLR types Npgsql's basic (slim) resolvers write for each PostgreSQL type the dialect can ask for.
    private static readonly Dictionary<NpgsqlDbType, Type[]> _native = new()
    {
        [NpgsqlDbType.Boolean] = [typeof(bool)],
        [NpgsqlDbType.Smallint] = [typeof(short)],
        [NpgsqlDbType.Integer] = [typeof(int)],
        [NpgsqlDbType.Bigint] = [typeof(long)],
        [NpgsqlDbType.Numeric] = [typeof(decimal)],
        [NpgsqlDbType.Real] = [typeof(float)],
        [NpgsqlDbType.Double] = [typeof(double)],
        [NpgsqlDbType.Text] = [typeof(string)],
        [NpgsqlDbType.Varchar] = [typeof(string)],
        [NpgsqlDbType.Char] = [typeof(string)],
        [NpgsqlDbType.Uuid] = [typeof(Guid)],
        [NpgsqlDbType.Date] = [typeof(DateOnly)],
        [NpgsqlDbType.Time] = [typeof(TimeOnly)],
        [NpgsqlDbType.Timestamp] = [typeof(DateTime)],
        [NpgsqlDbType.TimestampTz] = [typeof(DateTime), typeof(DateTimeOffset)],
    };

    private static readonly string?[] _storeTypes =
    [
        null, "", "jsonb", "boolean", "smallint", "int2", "integer", "int4", "bigint", "int8", "numeric", "numeric(12,2)",
        "real", "double precision", "text", "character varying(20)", "character(2)", "uuid", "date",
        "time without time zone", "timestamp without time zone", "timestamp with time zone",
    ];

    // Enums travel as their underlying kind (the OData generator maps byte, short, int and long; sbyte is OMODATA004).
    private static readonly SqlValue[] _values =
    [
        SqlValue.Of(true),
        SqlValue.Of((byte)0), SqlValue.Of((byte)2), SqlValue.Of(byte.MaxValue),
        SqlValue.Of((short)2), SqlValue.Of(short.MinValue), SqlValue.Of(short.MaxValue),
        SqlValue.Of(2), SqlValue.Of(-2), SqlValue.Of(short.MaxValue + 1), SqlValue.Of(short.MinValue - 1), SqlValue.Of(int.MinValue), SqlValue.Of(int.MaxValue),
        SqlValue.Of(2L), SqlValue.Of((long)short.MaxValue + 1), SqlValue.Of((long)int.MaxValue + 1), SqlValue.Of((long)int.MinValue - 1), SqlValue.Of(long.MinValue), SqlValue.Of(long.MaxValue),
        SqlValue.Of(2.5f), SqlValue.Of(float.MaxValue), SqlValue.Of(float.PositiveInfinity), SqlValue.Of(float.NaN),
        SqlValue.Of(2.5), SqlValue.Of(1e300), SqlValue.Of(double.NegativeInfinity),
        SqlValue.Of(2.5m), SqlValue.Of(decimal.MaxValue),
        SqlValue.Of("ab"), SqlValue.Of(Guid.Parse("01234567-89ab-cdef-0123-456789abcdef")),
        SqlValue.Of(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(2))), SqlValue.Of(new DateTime(2026, 1, 2, 3, 4, 5)),
        SqlValue.Of(new DateOnly(2026, 1, 2)), SqlValue.Of(new TimeOnly(3, 4, 5)),
    ];

    public static TheoryData<string?> StoreTypes()
    {
        var data = new TheoryData<string?>();
        foreach (var s in _storeTypes)
        {
            data.Add(s);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(StoreTypes))]
    public void Every_value_kind_is_sent_as_a_pair_a_slim_data_source_writes(string? storeType)
    {
        var failures = new List<string>();
        foreach (var value in _values)
        {
            var p = PostgresParameters.FromStoreType(storeType, value);
            var clr = p.GetType().GetGenericArguments().Single();
            var type = p.NpgsqlDbType;
            if (!_native.TryGetValue(type, out var writes) || !writes.Contains(clr))
            {
                failures.Add($"{value.Kind} {value} over '{storeType}': NpgsqlParameter<{clr.Name}> typed {type}");
            }
            else if (!SameValue(value, p.Value!))
            {
                failures.Add($"{value.Kind} {value} over '{storeType}': sent {Convert.ToString(p.Value, CultureInfo.InvariantCulture)}");
            }
        }

        failures.Should().BeEmpty();
    }

    [Theory]
    // An enum (or integer) value that fits the column travels as the column's width: smallint is short, integer int,
    // bigint long, numeric decimal.
    [InlineData(ValueKind.Int32, 2, "smallint", typeof(short), NpgsqlDbType.Smallint)]
    [InlineData(ValueKind.Int64, 2, "smallint", typeof(short), NpgsqlDbType.Smallint)]
    [InlineData(ValueKind.Byte, 2, "smallint", typeof(short), NpgsqlDbType.Smallint)]
    [InlineData(ValueKind.Int16, 2, "smallint", typeof(short), NpgsqlDbType.Smallint)]
    [InlineData(ValueKind.Byte, 2, "integer", typeof(int), NpgsqlDbType.Integer)]
    [InlineData(ValueKind.Int16, 2, "integer", typeof(int), NpgsqlDbType.Integer)]
    [InlineData(ValueKind.Int32, 2, "integer", typeof(int), NpgsqlDbType.Integer)]
    [InlineData(ValueKind.Int64, 2, "integer", typeof(int), NpgsqlDbType.Integer)]
    [InlineData(ValueKind.Byte, 2, "bigint", typeof(long), NpgsqlDbType.Bigint)]
    [InlineData(ValueKind.Int16, 2, "bigint", typeof(long), NpgsqlDbType.Bigint)]
    [InlineData(ValueKind.Int32, 2, "bigint", typeof(long), NpgsqlDbType.Bigint)]
    [InlineData(ValueKind.Int64, 2, "bigint", typeof(long), NpgsqlDbType.Bigint)]
    [InlineData(ValueKind.Int32, 2, "numeric(12,2)", typeof(decimal), NpgsqlDbType.Numeric)]
    // A value beyond the column's range keeps a type that holds it, so the comparison stays exact (no match, no error).
    [InlineData(ValueKind.Int32, 70_000, "smallint", typeof(int), NpgsqlDbType.Integer)]
    [InlineData(ValueKind.Int64, 70_000, "smallint", typeof(long), NpgsqlDbType.Bigint)]
    [InlineData(ValueKind.Int64, 5_000_000_000, "integer", typeof(long), NpgsqlDbType.Bigint)]
    [InlineData(ValueKind.Int64, 5_000_000_000, "smallint", typeof(long), NpgsqlDbType.Bigint)]
    public void Integers_take_the_column_width_when_they_fit(ValueKind kind, long number, string storeType, Type clr, NpgsqlDbType sent)
    {
        var value = kind switch
        {
            ValueKind.Byte => SqlValue.Of((byte)number),
            ValueKind.Int16 => SqlValue.Of((short)number),
            ValueKind.Int32 => SqlValue.Of((int)number),
            _ => SqlValue.Of(number),
        };
        var p = PostgresParameters.FromStoreType(storeType, value);
        p.GetType().Should().Be(typeof(NpgsqlParameter<>).MakeGenericType(clr));
        p.NpgsqlDbType.Should().Be(sent);
        Convert.ToInt64(p.Value, CultureInfo.InvariantCulture).Should().Be(number);
    }

    [Fact]
    public void A_single_over_double_precision_is_sent_as_a_double()
    {
        var p = PostgresParameters.FromStoreType("double precision", SqlValue.Of(2.5f));
        p.Should().BeOfType<NpgsqlParameter<double>>().Which.TypedValue.Should().Be(2.5);
        p.NpgsqlDbType.Should().Be(NpgsqlDbType.Double);
    }

    private static bool SameValue(SqlValue value, object sent) => value.Kind switch
    {
        ValueKind.Boolean => sent is bool b && b == value.Boolean,
        ValueKind.Byte or ValueKind.Int16 or ValueKind.Int32 or ValueKind.Int64 => sent is short or int or long or decimal
            && Convert.ToDecimal(sent, CultureInfo.InvariantCulture) == value.I64,
        ValueKind.Single => sent is float or double && (Convert.ToDouble(sent, CultureInfo.InvariantCulture).Equals((double)(float)value.Dbl)),
        ValueKind.Double => sent is double d && d.Equals(value.Dbl),
        ValueKind.Decimal => sent is decimal m && m == value.Dec,
        ValueKind.String => sent is string s && s == value.Str,
        ValueKind.Guid => sent is Guid g && g == value.Uuid,
        ValueKind.DateTimeOffset => sent is DateTimeOffset o && o == value.Time,
        ValueKind.DateTime => sent is DateTime t && t.Ticks == value.DateTime.Ticks,
        ValueKind.DateOnly => sent is DateOnly date && date == value.DateOnly,
        ValueKind.TimeOnly => sent is TimeOnly time && time == value.TimeOnly,
        _ => false,
    };
}
