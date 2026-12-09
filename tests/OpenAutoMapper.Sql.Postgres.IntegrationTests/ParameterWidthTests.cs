using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Npgsql;
using OpenAutoMapper.Sql.Composition;
using OpenAutoMapper.Sql.Postgres.IntegrationTests.Fixture;
using Xunit;

namespace OpenAutoMapper.Sql.Postgres.IntegrationTests;

/// <summary>
/// The composition dialect's typed parameters (what OData sends for a client value compared with a column) on a real
/// <see cref="NpgsqlSlimDataSourceBuilder"/> data source, which writes no conversion it isn't given: every value kind
/// (an enum is its underlying byte, short, int or long) against every column type of its family, in range and beyond
/// it. Before the dialect sent a value at the column's width, an Int32 typed smallint threw "Writing values of
/// 'System.Int32' is not supported for parameters having NpgsqlDbType 'Smallint'" (an int-backed enum over a smallint
/// column, K5 round 2), and so did every narrower or wider integer, an integer against numeric and a single against
/// double precision.
/// </summary>
[Collection(PostgresGroup.Name)]
public sealed class ParameterWidthTests(PostgresFixture fixture)
{
    // The numeric columns hold the same three numbers.
    private static readonly double[] _numbers = [-32768, 2, 32767];

    private static readonly (string Column, string StoreType)[] _numericColumns =
    [
        ("c_smallint", "smallint"), ("c_integer", "integer"), ("c_bigint", "bigint"), ("c_numeric", "numeric(12,2)"),
        ("c_real", "real"), ("c_double", "double precision"),
    ];

    private static readonly SqlValue[] _numericValues =
    [
        SqlValue.Of((byte)2), SqlValue.Of(byte.MaxValue),
        SqlValue.Of((short)2), SqlValue.Of(short.MinValue), SqlValue.Of(short.MaxValue),
        SqlValue.Of(2), SqlValue.Of(70_000), SqlValue.Of(-70_000), SqlValue.Of(int.MaxValue),
        SqlValue.Of(2L), SqlValue.Of(70_000L), SqlValue.Of(5_000_000_000L), SqlValue.Of(long.MinValue),
        SqlValue.Of(2f), SqlValue.Of(2.5f),
        SqlValue.Of(2d), SqlValue.Of(1e300),
        SqlValue.Of(2m), SqlValue.Of(2.5m), SqlValue.Of(100_000_000_000_000_000_000m),
    ];

    private static readonly Guid _guid = Guid.Parse("01234567-89ab-cdef-0123-456789abcdef");

    // (column, store type, value, rows equal to it): one row holds 'ab', the GUID, true and the instants below.
    private static readonly (string Column, string StoreType, SqlValue Value, int Equal)[] _otherCases =
    [
        ("c_text", "text", SqlValue.Of("ab"), 1), ("c_text", "text", SqlValue.Of("zz"), 0),
        ("c_varchar", "character varying(20)", SqlValue.Of("ab"), 1), ("c_varchar", "character varying(20)", SqlValue.Of("a much longer value than twenty"), 0),
        ("c_char", "character(2)", SqlValue.Of("ab"), 1), ("c_char", "character(2)", SqlValue.Of("abc"), 0),
        ("c_uuid", "uuid", SqlValue.Of(_guid), 1), ("c_uuid", "uuid", SqlValue.Of(Guid.Empty), 0),
        ("c_bool", "boolean", SqlValue.Of(true), 1), ("c_bool", "boolean", SqlValue.Of(false), 0),
        ("c_date", "date", SqlValue.Of(new DateOnly(2026, 1, 2)), 1), ("c_date", "date", SqlValue.Of(DateOnly.MaxValue), 0),
        ("c_time", "time without time zone", SqlValue.Of(new TimeOnly(3, 4, 5)), 1),
        ("c_timestamp", "timestamp without time zone", SqlValue.Of(new DateTime(2026, 1, 2, 3, 4, 5)), 1),
        ("c_timestamp", "timestamp without time zone", SqlValue.Of(DateTime.MinValue), 0),
        ("c_timestamptz", "timestamp with time zone", SqlValue.Of(new DateTimeOffset(2026, 1, 2, 5, 4, 5, TimeSpan.FromHours(2))), 1),
        ("c_timestamptz", "timestamp with time zone", SqlValue.Of(new DateTime(2026, 1, 2, 3, 4, 5)), 1),
        ("c_timestamptz", "timestamp with time zone", SqlValue.Of(DateTimeOffset.MaxValue), 0),
    ];

    [PgFact]
    public async Task Every_value_kind_compares_with_every_column_of_its_family_on_a_slim_data_source()
    {
        await using var slim = new NpgsqlSlimDataSourceBuilder(fixture.ConnectionString).Build();
        await using var connection = await slim.OpenConnectionAsync();
        await using (var create = new NpgsqlCommand(
            """
            CREATE TEMP TABLE widths (c_smallint smallint, c_integer integer, c_bigint bigint, c_numeric numeric(12,2),
              c_real real, c_double double precision);
            INSERT INTO widths VALUES (-32768, -32768, -32768, -32768, -32768, -32768), (2, 2, 2, 2, 2, 2),
              (32767, 32767, 32767, 32767, 32767, 32767);
            CREATE TEMP TABLE others (c_text text, c_varchar varchar(20), c_char char(2), c_uuid uuid, c_bool boolean,
              c_date date, c_time time, c_timestamp timestamp, c_timestamptz timestamptz);
            INSERT INTO others VALUES ('ab', 'ab', 'ab', '01234567-89ab-cdef-0123-456789abcdef', true, '2026-01-02',
              '03:04:05', '2026-01-02 03:04:05', '2026-01-02 03:04:05+00');
            """, connection))
        {
            await create.ExecuteNonQueryAsync();
        }

        var failures = new List<string>();
        var ran = 0;
        foreach (var (column, storeType) in _numericColumns)
        {
            foreach (var value in _numericValues)
            {
                var number = AsDouble(value);
                foreach (var (op, expected) in new[] { ("=", _numbers.Count(n => n == number)), ("<", _numbers.Count(n => n < number)) })
                {
                    ran++;
                    await CheckAsync(connection, "widths", column, op, storeType, value, expected, failures);
                }
            }
        }

        foreach (var (column, storeType, value, equal) in _otherCases)
        {
            ran++;
            await CheckAsync(connection, "others", column, "=", storeType, value, equal, failures);
        }

        failures.Should().BeEmpty("{0} of {1} comparisons failed:\n{2}", failures.Count, ran, string.Join("\n", failures));
        ran.Should().Be((_numericColumns.Length * _numericValues.Length * 2) + _otherCases.Length);
    }

    private static async Task CheckAsync(NpgsqlConnection connection, string table, string column, string op, string storeType, SqlValue value, int expected, List<string> failures)
    {
        var scope = PostgresDialect.Instance.CreateStatementScope(PostgresDialect.Instance.CreateBatchScope());
        var placeholder = scope.Placeholder(new SqlParam(value, storeType));
        await using var command = new NpgsqlCommand($"SELECT count(*) FROM {table} WHERE {column} {op} {placeholder}", connection);
        foreach (var p in scope.Parameters)
        {
            command.Parameters.Add(p);
        }

        var what = $"{value.Kind} {value} {op} {storeType}";
        try
        {
            var count = Convert.ToInt32(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
            if (count != expected)
            {
                failures.Add($"{what}: {count} row(s), expected {expected}");
            }
        }
        catch (Exception e) when (e is InvalidCastException or NpgsqlException or NotSupportedException)
        {
            failures.Add($"{what}: {e.GetType().Name}: {e.Message}");
        }
    }

    private static double AsDouble(SqlValue v) => v.Kind switch
    {
        ValueKind.Single => (float)v.Dbl,
        ValueKind.Double => v.Dbl,
        ValueKind.Decimal => (double)v.Dec,
        _ => v.I64,
    };
}
