using System;
using System.Data;
using System.Linq;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using Xunit;

namespace OpenAutoMapper.Sql.Tests;

public class SqlParametersTests
{
    [Fact]
    public void Character_types_carry_their_type_and_length()
    {
        Check(SqlParameters.VarChar("@a", "x", 20), SqlDbType.VarChar, 20, "x");
        Check(SqlParameters.NVarChar("@a", "x", 50), SqlDbType.NVarChar, 50, "x");
        Check(SqlParameters.Char("@a", "x", 3), SqlDbType.Char, 3, "x");
        Check(SqlParameters.NChar("@a", "x", 3), SqlDbType.NChar, 3, "x");
        Check(SqlParameters.VarChar("@a", "x", -1), SqlDbType.VarChar, -1, "x");
    }

    [Fact]
    public void Nulls_become_DBNull_but_keep_the_type()
    {
        Check(SqlParameters.VarChar("@a", null, 20), SqlDbType.VarChar, 20, DBNull.Value);
        Check(SqlParameters.Int("@a", null), SqlDbType.Int, 0, DBNull.Value);
        Check(SqlParameters.DateTime2("@a", null), SqlDbType.DateTime2, 0, DBNull.Value);
        Check(SqlParameters.RowVersion("@a", null), SqlDbType.Timestamp, 0, DBNull.Value);
    }

    [Fact]
    public void Date_and_time_types_are_distinct()
    {
        var value = new DateTime(2026, 1, 2, 3, 4, 5);
        SqlParameters.DateTime("@a", value).SqlDbType.Should().Be(SqlDbType.DateTime);
        SqlParameters.SmallDateTime("@a", value).SqlDbType.Should().Be(SqlDbType.SmallDateTime);
        SqlParameters.Date("@a", value).SqlDbType.Should().Be(SqlDbType.Date);
        SqlParameters.Date("@a", DateOnly.FromDateTime(value)).SqlDbType.Should().Be(SqlDbType.Date);

        var dt2 = SqlParameters.DateTime2("@a", value, 3);
        dt2.SqlDbType.Should().Be(SqlDbType.DateTime2);
        dt2.Scale.Should().Be(3);

        var dto = SqlParameters.DateTimeOffset("@a", DateTimeOffset.UnixEpoch, 5);
        dto.SqlDbType.Should().Be(SqlDbType.DateTimeOffset);
        dto.Scale.Should().Be(5);
    }

    [Fact]
    public void Decimal_carries_precision_and_scale()
    {
        var p = SqlParameters.Decimal("@a", 12.34m, 9, 2);

        p.SqlDbType.Should().Be(SqlDbType.Decimal);
        p.Precision.Should().Be(9);
        p.Scale.Should().Be(2);
    }

    [Fact]
    public void Structured_sets_the_type_name_and_passes_an_empty_list_as_null()
    {
        var withRows = SqlParameters.Structured("@ids", "dbo.IntList", SqlTvp.Ints([1, 2]));
        withRows.SqlDbType.Should().Be(SqlDbType.Structured);
        withRows.TypeName.Should().Be("dbo.IntList");
        ((System.Collections.Generic.IEnumerable<Microsoft.Data.SqlClient.Server.SqlDataRecord>)withRows.Value).Should().HaveCount(2);

        SqlParameters.Structured("@ids", "dbo.IntList", SqlTvp.Ints([])).Value.Should().BeNull();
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

public class SqlTvpTests
{
    [Fact]
    public void Rows_carry_a_single_typed_column()
    {
        var rows = SqlTvp.VarChars(["a", "b"], 10).ToList();

        rows.Should().HaveCount(2);
        rows[0].GetSqlMetaData(0).SqlDbType.Should().Be(SqlDbType.VarChar);
        rows[0].GetSqlMetaData(0).MaxLength.Should().Be(10);
        rows[0].GetSqlMetaData(0).Name.Should().Be("Value");
        rows[1].GetString(0).Should().Be("b");
    }

    [Fact]
    public void Each_list_type_maps_to_its_sql_type()
    {
        SqlTvp.Ints([1]).Single().GetSqlMetaData(0).SqlDbType.Should().Be(SqlDbType.Int);
        SqlTvp.BigInts([1L]).Single().GetSqlMetaData(0).SqlDbType.Should().Be(SqlDbType.BigInt);
        SqlTvp.Guids([Guid.Empty]).Single().GetSqlMetaData(0).SqlDbType.Should().Be(SqlDbType.UniqueIdentifier);
        SqlTvp.NVarChars(["x"], 5, "Name").Single().GetSqlMetaData(0).Name.Should().Be("Name");
    }
}

public class SqlTransientErrorsTests
{
    [Theory]
    [InlineData(1205)] // deadlock victim
    [InlineData(-2)]   // timeout
    [InlineData(40613)] // database unavailable (Azure)
    [InlineData(4060)] // cannot open database
    public void Listed_numbers_are_transient(int number) =>
        SqlTransientErrors.IsTransientErrorNumber(number).Should().BeTrue();

    [Theory]
    [InlineData(50000)] // RAISERROR / THROW user error
    [InlineData(2627)]  // unique key violation
    [InlineData(547)]   // constraint violation
    public void Other_numbers_are_not(int number) =>
        SqlTransientErrors.IsTransientErrorNumber(number).Should().BeFalse();

    [Fact]
    public void Error_203_is_transient_only_with_a_win32_inner_exception()
    {
        SqlTransientErrors.IsTransientErrorNumber(203).Should().BeFalse();
        SqlTransientErrors.IsTransientErrorNumber(203, new System.ComponentModel.Win32Exception()).Should().BeTrue();
    }

    [Fact]
    public void Timeouts_are_transient_and_other_exceptions_are_not()
    {
        SqlTransientErrors.IsTransient(new TimeoutException()).Should().BeTrue();
        SqlTransientErrors.IsTransient(new InvalidOperationException()).Should().BeFalse();
        SqlTransientErrors.IsTransient(null).Should().BeFalse();
    }
}

public class SqlSessionTests
{
    [Fact]
    public void Commands_are_bound_to_the_connection_and_timeout()
    {
        using var connection = new SqlConnection();
        var session = new SqlSession(connection, commandTimeout: 7);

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
