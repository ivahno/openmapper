using FluentAssertions;
using Npgsql;
using NpgsqlTypes;
using OpenAutoMapper.Sql.Composition;
using OpenAutoMapper.Sql.Postgres;
using OpenAutoMapper.Sql.SqlServer;
using Xunit;

namespace OpenAutoMapper.OData.Tests;

/// <summary>Typed parameters per provider: the column's store type when the value fits it, else a type that holds it.</summary>
public class DialectTests
{
    public static TheoryData<SqlValue, string?, NpgsqlDbType> PostgresTypes => new()
    {
        { SqlValue.Of(true), "boolean", NpgsqlDbType.Boolean },
        { SqlValue.Of((byte)3), "smallint", NpgsqlDbType.Smallint },
        { SqlValue.Of((short)3), "smallint", NpgsqlDbType.Smallint },
        { SqlValue.Of(3), "integer", NpgsqlDbType.Integer },
        { SqlValue.Of(3), "int4", NpgsqlDbType.Integer },
        { SqlValue.Of(3L), "bigint", NpgsqlDbType.Bigint },
        { SqlValue.Of(3.5f), "real", NpgsqlDbType.Real },
        { SqlValue.Of(3.5), "double precision", NpgsqlDbType.Double },
        { SqlValue.Of(3.5m), "numeric", NpgsqlDbType.Numeric },
        { SqlValue.Of(3.5m), "numeric(12,2)", NpgsqlDbType.Numeric },
        { SqlValue.Of("a"), "character varying", NpgsqlDbType.Varchar },
        { SqlValue.Of("a"), "character varying(20)", NpgsqlDbType.Varchar },
        { SqlValue.Of("a"), "text", NpgsqlDbType.Text },
        { SqlValue.Of(Guid.Empty), "uuid", NpgsqlDbType.Uuid },
        { SqlValue.Of(DateTimeOffset.UnixEpoch), "timestamp with time zone", NpgsqlDbType.TimestampTz },
        { SqlValue.Of(new DateTime(2026, 1, 1)), "timestamp without time zone", NpgsqlDbType.Timestamp },
        { SqlValue.Of(new DateOnly(2026, 1, 1)), "date", NpgsqlDbType.Date },
        { SqlValue.Of(new TimeOnly(10, 0)), "time without time zone", NpgsqlDbType.Time },
    };

    [Theory]
    [MemberData(nameof(PostgresTypes))]
    public void PostgreSQL_parameters_take_the_store_type_of_format_type_names(SqlValue value, string? storeType, NpgsqlDbType expected)
    {
        var p = PostgresParameters.FromStoreType(storeType, value);
        p.NpgsqlDbType.Should().Be(expected);
        p.ParameterName.Should().BeEmpty();
    }

    [Fact]
    public void PostgreSQL_parameters_follow_the_value_when_it_does_not_fit_the_column()
    {
        // The column's type is not forced on a value it can't hold; Npgsql types the parameter from its CLR type.
        var wide = PostgresParameters.FromStoreType("integer", SqlValue.Of(99_999_999_999L));
        wide.Should().BeOfType<NpgsqlParameter<long>>();
        wide.NpgsqlDbType.Should().NotBe(NpgsqlDbType.Integer);
        PostgresParameters.FromStoreType("smallint", SqlValue.Of(70_000)).Should().BeOfType<NpgsqlParameter<int>>().Which.NpgsqlDbType.Should().NotBe(NpgsqlDbType.Smallint);
        PostgresParameters.FromStoreType("", SqlValue.Of("a")).Should().BeOfType<NpgsqlParameter<string>>();
        PostgresParameters.FromStoreType(null, SqlValue.Of((byte)1)).Should().BeOfType<NpgsqlParameter<short>>();
        var utc = (NpgsqlParameter<DateTimeOffset>)PostgresParameters.FromStoreType(null, SqlValue.Of(new DateTimeOffset(2026, 1, 1, 10, 0, 0, TimeSpan.FromHours(2))));
        utc.TypedValue.Offset.Should().Be(TimeSpan.Zero);
        utc.TypedValue.UtcDateTime.Should().Be(new DateTime(2026, 1, 1, 8, 0, 0));
        ((NpgsqlParameter<DateTime>)PostgresParameters.FromStoreType("timestamp with time zone", SqlValue.Of(new DateTime(2026, 1, 1)))).TypedValue.Kind.Should().Be(DateTimeKind.Utc);
        ((NpgsqlParameter<DateTime>)PostgresParameters.FromStoreType("timestamp without time zone", SqlValue.Of(new DateTime(2026, 1, 1)))).TypedValue.Kind.Should().Be(DateTimeKind.Unspecified);
    }

    [Theory]
    [InlineData(ValueKind.Decimal, "decimal(12,2)", "1000.001", "decimal(38,3)")]   // more decimals than the column
    [InlineData(ValueKind.Decimal, "decimal(12,2)", "12345678901234567890.5", "decimal(38,1)")]   // more integer digits
    [InlineData(ValueKind.Decimal, "decimal(12,2)", "10.5", "decimal(12,2)")]
    [InlineData(ValueKind.Int64, "int", "99999999999", "bigint")]
    [InlineData(ValueKind.Int64, "bigint", "5", "bigint")]
    [InlineData(ValueKind.Int32, "tinyint", "300", "int")]
    [InlineData(ValueKind.Byte, "tinyint", "3", "tinyint")]
    [InlineData(ValueKind.String, "varchar(20)", "abc", "varchar(20)")]
    [InlineData(ValueKind.String, "varchar(20)", "café", "nvarchar(4000)")]   // a varchar can't hold every character
    [InlineData(ValueKind.String, "nvarchar(2)", "USA", "nvarchar(2)")]       // SqlServerParameters widens the size
    [InlineData(ValueKind.String, "", "abc", "nvarchar(4000)")]               // unknown (a column read through a CTE)
    [InlineData(ValueKind.DateTime, "datetime", "1600-01-01", "datetime2(7)")]
    [InlineData(ValueKind.DateTime, "datetime", "2026-01-01", "datetime")]
    [InlineData(ValueKind.Double, "real", "1.5", "float")]
    [InlineData(ValueKind.Single, "real", "1.5", "real")]
    public void SQL_Server_parameters_use_the_column_type_only_when_the_value_fits(ValueKind kind, string storeType, string text, string sent)
    {
        var value = kind switch
        {
            ValueKind.Decimal => SqlValue.Of(decimal.Parse(text, System.Globalization.CultureInfo.InvariantCulture)),
            ValueKind.Int64 => SqlValue.Of(long.Parse(text, System.Globalization.CultureInfo.InvariantCulture)),
            ValueKind.Int32 => SqlValue.Of(int.Parse(text, System.Globalization.CultureInfo.InvariantCulture)),
            ValueKind.Byte => SqlValue.Of(byte.Parse(text, System.Globalization.CultureInfo.InvariantCulture)),
            ValueKind.DateTime => SqlValue.Of(DateTime.Parse(text, System.Globalization.CultureInfo.InvariantCulture)),
            ValueKind.Double => SqlValue.Of(double.Parse(text, System.Globalization.CultureInfo.InvariantCulture)),
            ValueKind.Single => SqlValue.Of(float.Parse(text, System.Globalization.CultureInfo.InvariantCulture)),
            _ => SqlValue.Of(text),
        };
        var scope = SqlServerDialect.Instance.CreateBatchScope();
        scope.Placeholder(new SqlParam(value, storeType)).Should().Be("@p1");
        scope.Describe().Single().Parameter.StoreType.Should().Be(sent);
        scope.Parameters.Single().ParameterName.Should().Be("@p1");
    }

    [Fact]
    public void SQL_Server_names_base_parameters_and_keeps_names_unique()
    {
        var scope = SqlServerDialect.Instance.CreateBatchScope();
        var a = new SqlParam("p1", () => SqlServerParameters.Int("@whatever", 1));
        var b = new SqlParam("p1", () => SqlServerParameters.Int("@whatever", 2));
        scope.Placeholder(a).Should().Be("@p1");
        scope.Placeholder(b).Should().Be("@p12");
        scope.Placeholder(new SqlParam(SqlValue.Of(1))).Should().Be("@p2");   // client values skip names in use
        scope.Placeholder(a).Should().Be("@p1");
        scope.Parameters.Select(p => p.ParameterName).Should().Equal("@p1", "@p12", "@p2");
    }

    [Fact]
    public void PostgreSQL_classifies_data_exceptions_as_client_errors()
    {
        PostgresDialect.Instance.IsDataError(new PostgresException("division by zero", "ERROR", "ERROR", "22012")).Should().BeTrue();
        PostgresDialect.Instance.IsDataError(new PostgresException("numeric field overflow", "ERROR", "ERROR", "22003")).Should().BeTrue();
        PostgresDialect.Instance.IsDataError(new PostgresException("relation does not exist", "ERROR", "ERROR", "42P01")).Should().BeFalse();
        SqlServerDialect.Instance.IsDataError(new FakeDataError()).Should().BeFalse();
    }

    [Fact]
    public void Identifiers_are_quoted_with_their_quotes_doubled()
    {
        var sb = new System.Text.StringBuilder();
        PostgresDialect.Instance.AppendIdentifier(sb, "a\"b");
        SqlServerDialect.Instance.AppendIdentifier(sb, "a]b");
        sb.ToString().Should().Be("\"a\"\"b\"[a]]b]");
    }
}
