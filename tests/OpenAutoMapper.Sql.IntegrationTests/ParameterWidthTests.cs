using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using OpenAutoMapper.Sql.Composition;
using OpenAutoMapper.Sql.IntegrationTests.Fixture;
using OpenAutoMapper.Sql.SqlServer;
using Xunit;

namespace OpenAutoMapper.Sql.IntegrationTests;

/// <summary>
/// The composition dialect's typed parameters (what OData sends for a client value compared with a column) against
/// every integer and numeric column type: every value kind (an enum is its underlying byte, short, int or long), in
/// range and beyond it. The PostgreSQL twin found that an int-backed enum over smallint threw on a slim data source;
/// on SQL Server a value that fits is typed as the column (SqlClient converts an Int32 to the SmallInt or TinyInt it is
/// declared as) and one that doesn't is widened (SqlServerDialect.StoreTypeFor), so the comparison stays exact.
/// </summary>
[Collection(SqlServerGroup.Name)]
[Trait("Category", "SqlIntegration")]
public sealed class ParameterWidthTests(SqlServerFixture fixture)
{
    private static readonly (string Column, string StoreType, double[] Rows)[] _columns =
    [
        ("c_tinyint", "tinyint", [0, 2, 255]),
        ("c_smallint", "smallint", [-32768, 2, 32767]),
        ("c_int", "int", [-32768, 2, 32767]),
        ("c_bigint", "bigint", [-32768, 2, 32767]),
        ("c_decimal", "decimal(12,2)", [-32768, 2, 32767]),
        ("c_real", "real", [-32768, 2, 32767]),
        ("c_float", "float", [-32768, 2, 32767]),
    ];

    private static readonly SqlValue[] _values =
    [
        SqlValue.Of((byte)2), SqlValue.Of(byte.MaxValue),
        SqlValue.Of((short)2), SqlValue.Of((short)-1), SqlValue.Of(short.MinValue), SqlValue.Of(short.MaxValue),
        SqlValue.Of(2), SqlValue.Of(256), SqlValue.Of(-1), SqlValue.Of(70_000), SqlValue.Of(-70_000), SqlValue.Of(int.MaxValue),
        SqlValue.Of(2L), SqlValue.Of(256L), SqlValue.Of(70_000L), SqlValue.Of(5_000_000_000L), SqlValue.Of(long.MinValue),
        SqlValue.Of(2f), SqlValue.Of(2.5f),
        SqlValue.Of(2d), SqlValue.Of(1e300),
        SqlValue.Of(2m), SqlValue.Of(2.5m), SqlValue.Of(2.555m), SqlValue.Of(100_000_000_000_000_000_000m),
    ];

    [SqlFact]
    public async Task Every_value_kind_compares_with_every_integer_and_numeric_column()
    {
        await using var connection = await fixture.OpenAsync();
        await using (var create = new SqlCommand(
            """
            CREATE TABLE #widths (c_tinyint tinyint, c_smallint smallint, c_int int, c_bigint bigint, c_decimal decimal(12,2),
              c_real real, c_float float);
            INSERT INTO #widths VALUES (0, -32768, -32768, -32768, -32768, -32768, -32768), (2, 2, 2, 2, 2, 2, 2),
              (255, 32767, 32767, 32767, 32767, 32767, 32767);
            """, connection))
        {
            await create.ExecuteNonQueryAsync();
        }

        var failures = new List<string>();
        var ran = 0;
        foreach (var (column, storeType, rows) in _columns)
        {
            foreach (var value in _values)
            {
                var number = AsDouble(value);
                foreach (var (op, expected) in new[] { ("=", rows.Count(n => n == number)), ("<", rows.Count(n => n < number)) })
                {
                    ran++;
                    var scope = SqlServerDialect.Instance.CreateBatchScope();
                    var placeholder = scope.Placeholder(new SqlParam(value, storeType));
                    await using var command = new SqlCommand($"SELECT COUNT(*) FROM #widths WHERE {column} {op} {placeholder}", connection);
                    foreach (var p in scope.Parameters)
                    {
                        command.Parameters.Add(p);
                    }

                    var what = $"{value.Kind} {value} {op} {storeType} (sent as {scope.Describe().Single().Parameter.StoreType})";
                    try
                    {
                        var count = Convert.ToInt32(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
                        if (count != expected)
                        {
                            failures.Add($"{what}: {count} row(s), expected {expected}");
                        }
                    }
                    catch (Exception e) when (e is InvalidCastException or SqlException or OverflowException or FormatException or ArgumentException)
                    {
                        failures.Add($"{what}: {e.GetType().Name}: {e.Message}");
                    }
                }
            }
        }

        failures.Should().BeEmpty("{0} of {1} comparisons failed:\n{2}", failures.Count, ran, string.Join("\n", failures));
        ran.Should().Be(_columns.Length * _values.Length * 2);
    }

    private static double AsDouble(SqlValue v) => v.Kind switch
    {
        ValueKind.Single => (float)v.Dbl,
        ValueKind.Double => v.Dbl,
        ValueKind.Decimal => (double)v.Dec,
        _ => v.I64,
    };
}
