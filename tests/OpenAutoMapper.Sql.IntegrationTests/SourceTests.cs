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
/// composer would (a hoisted WITH, then a derived table), run with its base parameters, and its columns checked against
/// what SQL Server describes for the composed query.
/// </summary>
[Collection(SqlServerGroup.Name)]
[Trait("Category", "SqlIntegration")]
public sealed class SourceTests(SqlServerFixture fixture)
{
    private static readonly CancellationToken _ct = CancellationToken.None;

    /// <summary><c>[WITH &lt;with&gt;] SELECT q.[c1], … FROM (&lt;sql&gt;) AS q</c>, each slot written by <paramref name="placeholder"/>.</summary>
    internal static string Compose(SqlSourceDescription description, Func<int, string> placeholder)
    {
        var sql = new StringBuilder();
        if (description.With is { } with)
        {
            sql.Append("WITH ");
            Append(sql, with, placeholder);
            sql.Append('\n');
        }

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
    public async Task A_hoisted_cte_named_like_a_table_shadows_no_other_base()
    {
        // K3 I2: OData writes the WITH lists of all the bases of a statement in front of it. A CTE named Item shadowed the
        // table that another base names without a schema; renamed per base, it doesn't.
        await using var connection = await fixture.OpenAsync();
        var session = new SqlServerSession(connection);
        var description = session.InactiveItems().Description;

        var sql = new StringBuilder("WITH ");
        Append(sql, description.With!, _ => throw new InvalidOperationException("no parameters"));
        sql.Append("\nSELECT (SELECT COUNT(*) FROM (\n");
        Append(sql, description.Sql, _ => throw new InvalidOperationException("no parameters"));
        sql.Append("\n) AS q) AS inactive, (SELECT COUNT(*) FROM Item AS other) AS every, (SELECT COUNT(*) FROM dbo.Item WHERE IsActive = 0) AS expected");
        await using var command = session.CreateCommand(sql.ToString());
        await using var reader = await command.ExecuteReaderAsync(_ct);
        (await reader.ReadAsync(_ct)).Should().BeTrue();
        var (inactive, every, expected) = (reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2));

        inactive.Should().Be(expected);
        every.Should().BeGreaterThan(inactive, "the other base reads the table dbo.Item, not the CTE");
    }

    [SqlFact]
    public async Task Hoisted_ctes_are_renamed_where_SQL_Server_binds_them_and_nowhere_else()
    {
        // Security review round 3: F1, a reference SQL Server binds to [Item ] (it ignores the trailing space) read the whole
        // table once the CTE was renamed and the reference wasn't; F2, a name inside a CTE that is defined only later was
        // renamed to it, and every request failed (Msg 208). Since round 4 that name must be qualified (dbo.Item, OMSQL026);
        // the CTE defined after it is still renamed where the query references it.
        await using var connection = await fixture.OpenAsync();
        var session = new SqlServerSession(connection);

        async Task<int> CountAsync(SqlSourceDescription description)
        {
            var sql = new StringBuilder("WITH ");
            Append(sql, description.With!, _ => throw new InvalidOperationException("no parameters"));
            sql.Append("\nSELECT COUNT(*) FROM (\n");
            Append(sql, description.Sql, _ => throw new InvalidOperationException("no parameters"));
            sql.Append("\n) AS q");
            await using var command = session.CreateCommand(sql.ToString());
            return Convert.ToInt32(await command.ExecuteScalarAsync(_ct), System.Globalization.CultureInfo.InvariantCulture);
        }

        async Task<int> ExpectedAsync(int active)
        {
            await using var command = session.CreateCommand("SELECT COUNT(*) FROM dbo.Item WHERE IsActive = " + active.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return Convert.ToInt32(await command.ExecuteScalarAsync(_ct), System.Globalization.CultureInfo.InvariantCulture);
        }

        var inactive = await ExpectedAsync(0);
        var active = await ExpectedAsync(1);
        inactive.Should().BeGreaterThan(0);
        active.Should().BeGreaterThan(0);
        (await CountAsync(session.InactiveItemsSpaced().Description)).Should().Be(inactive, "the query's Item is the CTE [Item ], with its filter");
        (await CountAsync(session.ActiveItemsForward().Description)).Should().Be(active, "dbo.Item inside 'active' is the table");
    }

    [SqlFact]
    public async Task A_source_with_a_cte_runs_with_its_with_list_hoisted()
    {
        await using var connection = await fixture.OpenAsync();
        var session = new SqlServerSession(connection);

        var source = session.Stock(QuantityLevel.Some, "WH-NORTH");

        source.Description.With.Should().NotBeNull();
        source.Description.With!.Segments[0].Should().MatchRegex("^oa[0-9a-f]{8}_shipped AS \\(", "each base's CTEs have a prefix of their own");
        source.Description.Sql.Segments[0].Should().StartWith("SELECT i.ItemId");
        source.Parameters.Select(p => p.Name).Should().Equal("level", "warehouse");

        (await RunAsync(session, source)).Should().ContainSingle().Which.Should().Equal(1, "SKU-0001", 3);
        (await RunAsync(session, session.Stock(QuantityLevel.Many, "WH-NORTH"))).Should().BeEmpty();
        await ColumnsMatchTheDatabase(session, source);
    }
}
