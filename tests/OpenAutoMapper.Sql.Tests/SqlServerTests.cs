using System;
using System.Data;
using System.Linq;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using OpenAutoMapper.Sql.SqlServer;
using Xunit;

namespace OpenAutoMapper.Sql.Tests;

public class SqlServerParametersTests
{
    [Fact]
    public void Character_types_carry_their_type_and_length()
    {
        Check(SqlServerParameters.VarChar("@a", "x", 20), SqlDbType.VarChar, 20, "x");
        Check(SqlServerParameters.NVarChar("@a", "x", 50), SqlDbType.NVarChar, 50, "x");
        Check(SqlServerParameters.Char("@a", "x", 3), SqlDbType.Char, 3, "x");
        Check(SqlServerParameters.NChar("@a", "x", 3), SqlDbType.NChar, 3, "x");
        Check(SqlServerParameters.VarChar("@a", "x", -1), SqlDbType.VarChar, -1, "x");
    }

    [Fact]
    public void Nulls_become_DBNull_but_keep_the_type()
    {
        Check(SqlServerParameters.VarChar("@a", null, 20), SqlDbType.VarChar, 20, DBNull.Value);
        Check(SqlServerParameters.Int("@a", null), SqlDbType.Int, 0, DBNull.Value);
        Check(SqlServerParameters.DateTime2("@a", null), SqlDbType.DateTime2, 0, DBNull.Value);
        Check(SqlServerParameters.RowVersion("@a", null), SqlDbType.Timestamp, 0, DBNull.Value);
    }

    [Fact]
    public void Date_and_time_types_are_distinct()
    {
        var value = new DateTime(2026, 1, 2, 3, 4, 5);
        SqlServerParameters.DateTime("@a", value).SqlDbType.Should().Be(SqlDbType.DateTime);
        SqlServerParameters.SmallDateTime("@a", value).SqlDbType.Should().Be(SqlDbType.SmallDateTime);
        SqlServerParameters.Date("@a", value).SqlDbType.Should().Be(SqlDbType.Date);
        SqlServerParameters.Date("@a", DateOnly.FromDateTime(value)).SqlDbType.Should().Be(SqlDbType.Date);

        var dt2 = SqlServerParameters.DateTime2("@a", value, 3);
        dt2.SqlDbType.Should().Be(SqlDbType.DateTime2);
        dt2.Scale.Should().Be(3);

        var dto = SqlServerParameters.DateTimeOffset("@a", DateTimeOffset.UnixEpoch, 5);
        dto.SqlDbType.Should().Be(SqlDbType.DateTimeOffset);
        dto.Scale.Should().Be(5);
    }

    [Fact]
    public void Decimal_carries_precision_and_scale()
    {
        var p = SqlServerParameters.Decimal("@a", 12.34m, 9, 2);

        p.SqlDbType.Should().Be(SqlDbType.Decimal);
        p.Precision.Should().Be(9);
        p.Scale.Should().Be(2);
    }

    [Fact]
    public void Structured_sets_the_type_name_and_passes_an_empty_list_as_null()
    {
        var withRows = SqlServerParameters.Structured("@ids", "dbo.IntList", SqlServerTvp.Ints([1, 2]));
        withRows.SqlDbType.Should().Be(SqlDbType.Structured);
        withRows.TypeName.Should().Be("dbo.IntList");
        ((System.Collections.Generic.IEnumerable<Microsoft.Data.SqlClient.Server.SqlDataRecord>)withRows.Value).Should().HaveCount(2);

        SqlServerParameters.Structured("@ids", "dbo.IntList", SqlServerTvp.Ints([])).Value.Should().BeNull();

        // Already-materialized collections are passed through without copying into a second list.
        var existing = SqlServerTvp.Ints([7, 8]);
        SqlServerParameters.Structured("@ids", "dbo.IntList", existing).Value.Should().BeSameAs(existing);
    }

    [Fact]
    public void Streaming_tvp_helpers_yield_values_and_pass_empty_as_null()
    {
        var streamed = SqlServerParameters.StructuredInts("@ids", "dbo.IntList", Enumerable.Range(10, 3));
        streamed.SqlDbType.Should().Be(SqlDbType.Structured);
        streamed.TypeName.Should().Be("dbo.IntList");
        var seen = new System.Collections.Generic.List<int>();
        foreach (var record in (System.Collections.Generic.IEnumerable<Microsoft.Data.SqlClient.Server.SqlDataRecord>)streamed.Value)
        {
            seen.Add(record.GetInt32(0));
        }

        seen.Should().Equal(10, 11, 12);
        SqlServerParameters.StructuredInts("@ids", "dbo.IntList", Enumerable.Empty<int>()).Value.Should().BeNull();
        SqlServerParameters.StructuredBigInts("@ids", "dbo.BigIntList", []).Value.Should().BeNull();
        SqlServerParameters.StructuredGuids("@ids", "dbo.GuidList", []).Value.Should().BeNull();
    }

    [Fact]
    public void An_over_long_value_widens_the_size_instead_of_being_truncated()
    {
        var longer = new string('x', 25);

        SqlServerParameters.VarChar("@s", "short", 20).Size.Should().Be(20);
        SqlServerParameters.VarChar("@s", null, 20).Size.Should().Be(20);
        SqlServerParameters.VarChar("@s", longer, 20).Size.Should().Be(-1);
        SqlServerParameters.NVarChar("@s", longer, 20).Size.Should().Be(-1);
        SqlServerParameters.Char("@s", longer, 20).Size.Should().Be(8000);
        SqlServerParameters.NChar("@s", longer, 20).Size.Should().Be(4000);
        SqlServerParameters.VarBinary("@b", new byte[9], 8).Size.Should().Be(-1);
        SqlServerParameters.FromStoreType("@s", "varchar(20)", longer).Size.Should().Be(-1);
        SqlServerParameters.SizeFor(longer, 25, -1).Should().Be(25);
    }

    [Fact]
    public void SqlServerSession_From_validates_DbConnection_and_supports_VerifyShape()
    {
        using var conn = new Microsoft.Data.SqlClient.SqlConnection();
        System.Data.Common.DbConnection dbConn = conn;
        var session = dbConn.AsSqlServerSession();
        session.Connection.Should().BeSameAs(conn);
        session.VerifyShape.Should().BeTrue();
        var fast = new SqlServerSession(conn) { VerifyShape = false };
        fast.VerifyShape.Should().BeFalse();
        ((ISqlSession)fast).VerifyShape.Should().BeFalse();
    }

    private static void Check(SqlParameter p, SqlDbType type, int size, object value)
    {
        p.SqlDbType.Should().Be(type);
        if (size != 0)
        {
            p.Size.Should().Be(size);
        }

        p.Value.Should().Be(value);
    }
}

public class SqlServerTvpTests
{
    [Fact]
    public void Rows_carry_a_single_typed_column()
    {
        var rows = SqlServerTvp.VarChars(["a", "b"], 10).ToList();

        rows.Should().HaveCount(2);
        rows[0].GetSqlMetaData(0).SqlDbType.Should().Be(SqlDbType.VarChar);
        rows[0].GetSqlMetaData(0).MaxLength.Should().Be(10);
        rows[0].GetSqlMetaData(0).Name.Should().Be("Value");
        rows[1].GetString(0).Should().Be("b");
    }

    [Fact]
    public void Each_list_type_maps_to_its_sql_type()
    {
        SqlServerTvp.Ints([1]).Single().GetSqlMetaData(0).SqlDbType.Should().Be(SqlDbType.Int);
        SqlServerTvp.BigInts([1L]).Single().GetSqlMetaData(0).SqlDbType.Should().Be(SqlDbType.BigInt);
        SqlServerTvp.Guids([Guid.Empty]).Single().GetSqlMetaData(0).SqlDbType.Should().Be(SqlDbType.UniqueIdentifier);
        SqlServerTvp.NVarChars(["x"], 5, "Name").Single().GetSqlMetaData(0).Name.Should().Be("Name");
    }
}

public class SqlServerTransientErrorsTests
{
    [Theory]
    [InlineData(1205)] // deadlock victim
    [InlineData(-2)]   // timeout
    [InlineData(40613)] // database unavailable (Azure)
    [InlineData(4060)] // cannot open database
    public void Listed_numbers_are_transient(int number) =>
        SqlServerTransientErrors.IsTransientErrorNumber(number).Should().BeTrue();

    [Theory]
    [InlineData(50000)] // RAISERROR / THROW user error
    [InlineData(2627)]  // unique key violation
    [InlineData(547)]   // constraint violation
    public void Other_numbers_are_not(int number) =>
        SqlServerTransientErrors.IsTransientErrorNumber(number).Should().BeFalse();

    [Fact]
    public void Error_203_is_transient_only_with_a_win32_inner_exception()
    {
        SqlServerTransientErrors.IsTransientErrorNumber(203).Should().BeFalse();
        SqlServerTransientErrors.IsTransientErrorNumber(203, new System.ComponentModel.Win32Exception()).Should().BeTrue();
    }

    [Fact]
    public void Timeouts_are_transient_and_other_exceptions_are_not()
    {
        SqlServerTransientErrors.IsTransient(new TimeoutException()).Should().BeTrue();
        SqlServerTransientErrors.IsTransient(new InvalidOperationException()).Should().BeFalse();
        SqlServerTransientErrors.IsTransient(null).Should().BeFalse();
    }
}

public class SqlServerSessionTests
{
    [Fact]
    public void Commands_are_bound_to_the_connection_and_timeout()
    {
        using var connection = new SqlConnection();
        var session = new SqlServerSession(connection, commandTimeout: 7);

        using var command = session.CreateCommand("SELECT 1");

        command.Connection.Should().BeSameAs(connection);
        command.CommandText.Should().Be("SELECT 1");
        command.CommandTimeout.Should().Be(7);
        command.Transaction.Should().BeNull();
    }

    [Theory]
    [InlineData(null, null, false)]
    [InlineData(true, null, true)]
    [InlineData(false, null, false)]
    [InlineData(false, "1", true)]
    [InlineData(true, "false", false)]
    [InlineData(null, "TRUE", true)]
    public void Invariant_globalization_is_detected_from_the_switch_and_the_environment(bool? appContextSwitch, string? environment, bool expected) =>
        GlobalizationGuard.IsInvariant(appContextSwitch, environment).Should().Be(expected);
}

public class SqlServerStoreTypeTests
{
    [Theory]
    [InlineData("varchar(20)", SqlDbType.VarChar, 20, 0, 0)]
    [InlineData("NVARCHAR(MAX)", SqlDbType.NVarChar, -1, 0, 0)]
    [InlineData(" char(3) ", SqlDbType.Char, 3, 0, 0)]
    [InlineData("decimal(9, 2)", SqlDbType.Decimal, 0, 9, 2)]
    [InlineData("numeric", SqlDbType.Decimal, 0, 18, 0)]
    [InlineData("datetime2(3)", SqlDbType.DateTime2, 0, 0, 3)]
    [InlineData("datetime2", SqlDbType.DateTime2, 0, 0, 7)]
    [InlineData("datetimeoffset(7)", SqlDbType.DateTimeOffset, 0, 0, 7)]
    [InlineData("smalldatetime", SqlDbType.SmallDateTime, 0, 0, 0)]
    [InlineData("bigint", SqlDbType.BigInt, 0, 0, 0)]
    [InlineData("rowversion", SqlDbType.Timestamp, 0, 0, 0)]
    [InlineData("uniqueidentifier", SqlDbType.UniqueIdentifier, 0, 0, 0)]
    public void Parses_sql_server_type_names(string text, SqlDbType type, int size, byte precision, byte scale) =>
        SqlServerStoreType.Parse(text).Should().Be(new SqlServerStoreType(type, size, precision, scale));

    [Theory]
    [InlineData("")]
    [InlineData("varchar(")]
    [InlineData("varchar(abc)")]
    [InlineData("varchar(0)")]
    [InlineData("char(max)")]
    [InlineData("decimal(300,0)")]
    [InlineData("decimal(39,0)")]
    [InlineData("decimal(5,6)")]
    [InlineData("datetime2(8)")]
    [InlineData("timestamptz")]
    [InlineData("geography")]
    public void Rejects_unknown_or_malformed_names(string text)
    {
        SqlServerStoreType.TryParse(text, out _).Should().BeFalse();
        var act = () => SqlServerStoreType.Parse(text);
        act.Should().Throw<FormatException>();
    }

    [Fact]
    public void FromStoreType_builds_a_typed_parameter()
    {
        var p = SqlServerParameters.FromStoreType("@price", "decimal(12,2)", 1.5m);

        p.SqlDbType.Should().Be(SqlDbType.Decimal);
        p.Precision.Should().Be(12);
        p.Scale.Should().Be(2);
        SqlServerParameters.FromStoreType("@sku", "varchar(20)", null).Value.Should().Be(DBNull.Value);
    }
}
