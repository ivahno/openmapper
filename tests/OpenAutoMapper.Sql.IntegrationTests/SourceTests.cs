using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using OpenAutoMapper.Sql.Composition;
using OpenAutoMapper.Sql.IntegrationTests.Data;
using OpenAutoMapper.Sql.IntegrationTests.Fixture;
using OpenAutoMapper.Sql.Schema;
using OpenAutoMapper.Sql.SqlServer;
using Xunit;

namespace OpenAutoMapper.Sql.IntegrationTests;

/// <summary>
/// Generated SqlSource&lt;T&gt; methods (ADR 0004 D3) against SQL Server: the base composed in the simplest way OData's
/// composer would (a derived table), run with its base parameters, and its columns checked against
/// what SQL Server describes for the composed query.
/// </summary>
[Collection(SqlServerGroup.Name)]
[Trait("Category", "SqlIntegration")]
public sealed class SourceTests(SqlServerFixture fixture)
{
    private static readonly CancellationToken _ct = CancellationToken.None;

    /// <summary><c>SELECT q.[c1], … FROM (&lt;sql&gt;) AS q</c>, each slot written by <paramref name="placeholder"/>.</summary>
    internal static string Compose(SqlSourceDescription description, Func<int, string> placeholder)
    {
        var sql = new StringBuilder();
        sql.Append("SELECT ").Append(string.Join(", ", description.Columns.Select(c => "q.[" + c.Name.Replace("]", "]]", StringComparison.Ordinal) + "]")));
        sql.Append(" FROM (\n");
        Append(sql, description.Sql, placeholder);
        return sql.Append("\n) AS q").ToString();
    }

    private static void Append(StringBuilder sql, SqlTemplate template, Func<int, string> placeholder)
    {
        for (var i = 0; i < template.Slots.Length; i++)
        {
            sql.Append(template.Segments[i]).Append(placeholder(template.Slots[i]));
        }

        sql.Append(template.Segments[^1]);
    }

    /// <summary>Runs the composed base, slot i as @p{i}: each parameter created by the generated code, then named.</summary>
    private static async Task<List<object[]>> RunAsync(SqlServerSession session, SqlSource source)
    {
        await using var command = session.CreateCommand(Compose(source.Description, slot => "@p" + slot));
        for (var i = 0; i < source.Parameters.Length; i++)
        {
            var parameter = source.Parameters[i].CreateBaseParameter();
            parameter.ParameterName = "@p" + i;
            command.Parameters.Add(parameter);
        }

        var rows = new List<object[]>();
        await using var reader = await command.ExecuteReaderAsync(_ct);
        while (await reader.ReadAsync(_ct))
        {
            var row = new object[reader.FieldCount];
            reader.GetValues(row);
            rows.Add(row);
        }

        return rows;
    }

    /// <summary>
    /// A known store type and its nullability are what SQL Server describes for the composed query; a column the build
    /// couldn't type (through a CTE) has no store type and is nullable.
    /// </summary>
    private static async Task ColumnsMatchTheDatabase(SqlServerSession session, SqlSource source)
    {
        var describer = new SqlServerSchemaDescriber(session);
        var registered = QueryRegistry.Get(typeof(Sources).Assembly, source.Description.Name);
        var composed = registered with { Sql = Compose(source.Description, slot => "@" + source.Parameters[slot].Name) };

        var described = (await describer.DescribeAsync(composed, _ct)).Columns;

        described.Select(c => c.Name).Should().Equal(source.Description.Columns.Select(c => c.Name));
        foreach (var (column, actual) in source.Description.Columns.Zip(described))
        {
            if (column.StoreType.Length == 0)
            {
                column.Nullable.Should().BeTrue($"{column.Name} has no type at build time, so it may be NULL");
                continue;
            }

            describer.SameType(column.StoreType, actual.StoreType).Should().BeTrue($"{column.Name} is {actual.StoreType} in the database, {column.StoreType} in the description");
            column.Nullable.Should().Be(actual.IsNullable, column.Name);
        }
    }

    [SqlFact]
    public async Task A_source_runs_composed_with_its_base_parameters()
    {
        await using var connection = await fixture.OpenAsync();
        var session = new SqlServerSession(connection);

        var source = session.Items([1, 2], 10m, "WH-NORTH");

        source.Dialect.Should().BeSameAs(SqlServerDialect.Instance);
        source.Description.Sql.Slots.Should().Equal(0, 1, 2, 1);
        source.Description.Sql.Segments[^1].Should().NotContain(";", "the statement's terminator is not part of the base");
        source.Parameters.Select(p => p.Name).Should().Equal("ids", "minPrice", "warehouse");
        source.Description.FindColumn("Shipments").Should().BeNull("a navigation binds to no column");
        source.Description.FindColumn("Name").Should().Be(new SqlSourceColumn("Name", "Name", "nvarchar(200)", true));

        (await RunAsync(session, source)).Select(r => (string)r[1]).Should().Equal("SKU-0001");
        (await RunAsync(session, session.Items([1, 2], 10m, "WH-SOUTH"))).Select(r => (string)r[1]).Should().BeEquivalentTo(["SKU-0001", "SKU-0002"]);
        await ColumnsMatchTheDatabase(session, source);
    }

    [SqlFact]
    public async Task A_source_with_a_derived_table_and_enum_parameter_runs_composed()
    {
        await using var connection = await fixture.OpenAsync();
        var session = new SqlServerSession(connection);

        var source = session.Stock(QuantityLevel.Some, "WH-NORTH");

        source.Description.Sql.Segments[0].Should().StartWith("SELECT i.ItemId");
        source.Parameters.Select(p => p.Name).Should().Equal("level", "warehouse");

        (await RunAsync(session, source)).Should().ContainSingle().Which.Should().Equal(1, "SKU-0001", 3);
        (await RunAsync(session, session.Stock(QuantityLevel.Many, "WH-NORTH"))).Should().BeEmpty();
        await ColumnsMatchTheDatabase(session, source);
    }

    [SqlFact]
    public async Task A_derived_tables_columns_keep_their_store_types_and_type_the_base_parameter()
    {
        await using var connection = await fixture.OpenAsync();
        var session = new SqlServerSession(connection);

        var source = session.DerivedSkus("SKU-0002");

        // What OData's filters on these members send: varchar(20) and nvarchar(200), not nvarchar(4000).
        source.Description.Columns.Select(c => (c.Member, c.StoreType, c.Nullable)).Should().Equal(
            ("ItemId", "int", false), ("Sku", "varchar(20)", false), ("Name", "nvarchar(200)", true));
        var parameter = (Microsoft.Data.SqlClient.SqlParameter)source.Parameters.Single().CreateBaseParameter();
        (parameter.SqlDbType, parameter.Size).Should().Be((System.Data.SqlDbType.VarChar, 20));

        (await RunAsync(session, source)).Select(r => r[1]).Should().Equal("SKU-0001");
        await ColumnsMatchTheDatabase(session, source);
    }
}
