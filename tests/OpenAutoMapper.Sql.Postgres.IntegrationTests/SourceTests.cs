using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Npgsql;
using OpenAutoMapper.Sql.Composition;
using OpenAutoMapper.Sql.Postgres.IntegrationTests.Data;
using OpenAutoMapper.Sql.Postgres.IntegrationTests.Fixture;
using OpenAutoMapper.Sql.Schema;
using Xunit;

namespace OpenAutoMapper.Sql.Postgres.IntegrationTests;

/// <summary>
/// Generated SqlSource&lt;T&gt; methods (ADR 0004 D3) against PostgreSQL: the base composed in the simplest way OData's
/// composer would (a derived table), run with its base parameters, and its columns checked against what PostgreSQL
/// describes for the composed query.
/// </summary>
[Collection(PostgresGroup.Name)]
public sealed class SourceTests(PostgresFixture fixture)
{
    private static readonly CancellationToken _none = CancellationToken.None;

    /// <summary><c>[WITH &lt;with&gt;] SELECT q."c1", … FROM (&lt;sql&gt;) AS q</c>, each slot written by <paramref name="placeholder"/>.</summary>
    internal static string Compose(SqlSourceDescription description, Func<int, string> placeholder)
    {
        var sql = new StringBuilder();
        if (description.With is { } with)
        {
            sql.Append("WITH ");
            Append(sql, with, placeholder);
            sql.Append('\n');
        }

        sql.Append("SELECT ").Append(string.Join(", ", description.Columns.Select(c => "q.\"" + c.Name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"")));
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

    /// <summary>Runs the composed base with positional placeholders ($1 is slot 0), its parameters created by the generated code.</summary>
    private static async Task<List<object[]>> RunAsync(PostgresSession session, SqlSource source)
    {
        await using var command = (NpgsqlCommand)session.CreateCommand(Compose(source.Description, slot => "$" + (slot + 1)));
        foreach (var parameter in source.Parameters)
        {
            command.Parameters.Add(parameter.CreateBaseParameter());
        }

        var rows = new List<object[]>();
        await using var reader = await command.ExecuteReaderAsync(_none);
        while (await reader.ReadAsync(_none))
        {
            var row = new object[reader.FieldCount];
            reader.GetValues(row);
            rows.Add(row);
        }

        return rows;
    }

    /// <summary>Each column's store type and nullability are what PostgreSQL describes for the composed query.</summary>
    private static async Task ColumnsMatchTheDatabase(PostgresSession session, SqlSource source)
    {
        var describer = new PostgresSchemaDescriber(session);
        var registered = QueryRegistry.Get(typeof(Sources).Assembly, source.Description.Name);
        var composed = registered with { Sql = Compose(source.Description, slot => "@" + source.Parameters[slot].Name) };

        var described = (await describer.DescribeAsync(composed, _none)).Columns;

        described.Select(c => c.Name).Should().Equal(source.Description.Columns.Select(c => c.Name));
        foreach (var (column, actual) in source.Description.Columns.Zip(described))
        {
            describer.SameType(column.StoreType, actual.StoreType).Should().BeTrue($"{column.Name} is {actual.StoreType} in the database, {column.StoreType} in the description");
            column.Nullable.Should().Be(!actual.NullabilityKnown || actual.IsNullable, column.Name);
        }
    }

    [PgFact]
    public async Task A_source_runs_composed_with_its_base_parameters()
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync(_none);
        var session = new PostgresSession(connection);

        var source = session.Items(9m, Grade.Best, ["SKU-1"]);

        source.Session.Should().BeSameAs(session);
        source.Dialect.Should().BeSameAs(PostgresDialect.Instance);
        source.Description.Name.Should().Be("OpenAutoMapper.Sql.Postgres.IntegrationTests.Data.Sources.Items");
        source.Description.Sql.Slots.Should().Equal(0, 0, 1, 2);
        source.Description.With.Should().BeNull("PostgreSQL nests a CTE in a derived table");
        source.Parameters.Select(p => p.Name).Should().Equal("minPrice", "grade", "skus");
        source.Description.Columns.Select(c => c.Member).Should().Equal("ItemId", "Sku", "Name", "Price", "Tags", "Grade");
        source.Description.FindColumn("Notes").Should().BeNull("a navigation binds to no column");
        source.Description.FindColumn("Name").Should().Be(new SqlSourceColumn("Name", "name", "text", true));

        var rows = await RunAsync(session, source);

        rows.Select(r => ((long)r[0], (string)r[1], (short)r[5])).Should().BeEquivalentTo([(1L, "SKU-1", (short)1), (3L, "SKU-3", (short)2)]);
        ((string[])rows.Single(r => (long)r[0] == 1)[4]).Should().Equal("kitchen", "steel");
        (await RunAsync(session, session.Items(30m, Grade.Best, []))).Should().ContainSingle().Which[1].Should().Be("SKU-3");
        await ColumnsMatchTheDatabase(session, source);
    }

    [PgFact]
    public async Task A_source_with_a_cte_runs_inside_the_derived_table()
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync(_none);
        var session = new PostgresSession(connection);

        var source = session.Notes("second note");

        source.Description.Sql.Segments[^1].Should().EndWith("\n", "the base ends in a comment, which must not swallow the closing parenthesis");
        var rows = await RunAsync(session, source);

        rows.Select(r => ((long)r[0], (string)r[1])).Should().BeEquivalentTo([(1L, "first note"), (3L, "toast")]);
        await ColumnsMatchTheDatabase(session, source);
    }
}
