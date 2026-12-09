using System.Data.Common;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Npgsql;
using OpenAutoMapper.OData.Composition;
using OpenAutoMapper.Sql;
using OpenAutoMapper.Sql.Composition;
using OpenAutoMapper.Sql.Postgres;
using OpenAutoMapper.Sql.SqlServer;
using Xunit;

namespace OpenAutoMapper.OData.Tests;

/// <summary>
/// Shapes the real generators produce that the sample's stand-ins don't: template slots in order of first appearance (a
/// parameter used twice, one used only in the hoisted WITH), an entity type built anew on each access, and a column of
/// unknown nullability under a non-nullable member.
/// </summary>
public class IntegrationShapeTests
{
    private static SqlSource<TProduct> Repeated(ISqlDialect dialect)
    {
        var pg = dialect is PostgresDialect;
        SqlParam P(string name, long value) => pg
            ? new SqlParam(name, () => new NpgsqlParameter<long> { TypedValue = value })
            : new SqlParam(name, () => SqlServerParameters.BigInt("@" + name, value));
        var description = new SqlSourceDescription(
            "Test.Data.Repeated",
            new SqlTemplate(["SELECT p.id, p.name FROM recent p WHERE p.a = ", " OR p.b = ", " OR p.c = ", "\n-- trailing comment\n"], [0, 1, 0]),
            [new SqlSourceColumn("Id", "id", "", true), new SqlSourceColumn("Name", "name", "", true)],
            with: new SqlTemplate(["recent AS (SELECT * FROM products WHERE since > ", ")"], [2]));
        return new SqlSource<TProduct>(new FakeSession(), dialect, description, [P("a", 1), P("b", 2), P("c", 3)]);
    }

    [Fact]
    public void Slots_in_order_of_first_appearance_and_a_parameter_only_in_WITH_on_PostgreSQL()
    {
        var (sql, ps) = Composer.Sql(Composer.Query<TProduct>("$select=Id&$filter=Name eq 'x'&$count=true").ApplyTo(Repeated(PostgresDialect.Instance)));
        var statements = sql.Split(";\n");
        statements.Should().HaveCount(2);
        foreach (var s in statements)
        {
            s.Should().StartWith("WITH recent AS (SELECT * FROM products WHERE since > $3)\n");
            s.Should().Contain("WHERE p.a = $1 OR p.b = $2 OR p.c = $1\n-- trailing comment\n\n) AS q WHERE");
        }

        ps.Where(p => p.Parameter.IsBaseParameter).Select(p => (p.Placeholder, p.Parameter.Name)).Distinct().Should().Equal(("$1", "a"), ("$2", "b"), ("$3", "c"));
    }

    [Fact]
    public void Slots_in_order_of_first_appearance_and_a_parameter_only_in_WITH_on_SQL_Server()
    {
        var (sql, _) = Composer.Sql(Composer.Query<TProduct>("$select=Id&$count=true").ApplyTo(Repeated(SqlServerDialect.Instance)));
        sql.Should().Be(
            "WITH recent AS (SELECT * FROM products WHERE since > @c)\nSELECT COUNT_BIG(*) FROM (\nSELECT p.id, p.name FROM recent p WHERE p.a = @a OR p.b = @b OR p.c = @a\n-- trailing comment\n\n) AS q;\n" +
            "WITH recent AS (SELECT * FROM products WHERE since > @c)\nSELECT q.[id] FROM (\nSELECT p.id, p.name FROM recent p WHERE p.a = @a OR p.b = @b OR p.c = @a\n-- trailing comment\n\n) AS q ORDER BY q.[id] OFFSET 0 ROWS FETCH NEXT @p1 ROWS ONLY");
    }

    [Theory]
    [InlineData("postgres")]
    [InlineData("sqlserver")]
    public async Task A_NULL_is_written_as_null_whatever_the_members_nullability(string dialect)
    {
        // SQL Server describes a column read through a CTE or an expression as of unknown nullability, and binds it to a
        // non-nullable member: a NULL can arrive there. The entity path's generated writer read it with the typed getter
        // (a 500), where $apply wrote null.
        var row = Table.Of(
            ["id", "name", "total", "status", "flags", "created_at", "uid", "small", "big"],
            [typeof(int), typeof(string), typeof(decimal), typeof(int), typeof(short), typeof(DateTimeOffset), typeof(Guid), typeof(byte), typeof(long)],
            [1, null, null, null, null, null, null, null, null]);
        var src = new Sources(new FakeSession(), new CannedDialect(dialect == "postgres" ? PostgresDialect.Instance : SqlServerDialect.Instance, _ => [row]));
        var query = Composer.Query<TOrder>("$select=Id,Name,Total,Status,Flags,Created,Uid,Small,Big", Language.ODataRequestKind.Entity, "1");

        using var response = await src.All(query, src.Orders(unknownTypes: true)).ExecuteAsync(null, default);

        Encoding.UTF8.GetString(response.Body.Span).Should().EndWith(
            "/$entity\",\"Id\":1,\"Name\":null,\"Total\":null,\"Status\":null,\"Flags\":null,\"Created\":null,\"Uid\":null,\"Small\":null,\"Big\":null}");
    }

    [Theory]
    [InlineData("datetime2(3)", "2026-01-01T10:00:00.0005", "datetime2(7)")]
    [InlineData("datetime2(3)", "2026-01-01T10:00:00.001", "datetime2(3)")]
    [InlineData("datetime", "2026-01-01T10:00:00.5", "datetime2(7)")]
    [InlineData("datetime", "2026-01-01T10:00:00", "datetime")]
    [InlineData("smalldatetime", "2026-01-01T10:00:30", "datetime2(7)")]
    public void SQL_Server_temporal_parameters_widen_past_the_column_scale(string storeType, string value, string sent)
    {
        var scope = SqlServerDialect.Instance.CreateBatchScope();
        scope.Placeholder(new SqlParam(SqlValue.Of(DateTime.Parse(value, System.Globalization.CultureInfo.InvariantCulture)), storeType));
        scope.Describe().Single().Parameter.StoreType.Should().Be(sent);
    }

    [Fact]
    public void SQL_Server_time_and_datetimeoffset_parameters_widen_past_the_column_scale()
    {
        string Sent(SqlValue v, string storeType)
        {
            var scope = SqlServerDialect.Instance.CreateBatchScope();
            scope.Placeholder(new SqlParam(v, storeType));
            return scope.Describe().Single().Parameter.StoreType!;
        }

        Sent(SqlValue.Of(new TimeOnly(10, 0, 0, 500)), "time(0)").Should().Be("time(7)");
        Sent(SqlValue.Of(new TimeOnly(10, 0, 1)), "time(0)").Should().Be("time(0)");
        Sent(SqlValue.Of(new DateTimeOffset(2026, 1, 1, 10, 0, 0, 1, TimeSpan.Zero)), "datetimeoffset(0)").Should().Be("datetimeoffset(7)");
        Sent(SqlValue.Of(new DateTimeOffset(2026, 1, 1, 10, 0, 0, TimeSpan.Zero)), "datetimeoffset(0)").Should().Be("datetimeoffset(0)");
    }
}
