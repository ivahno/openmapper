using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Npgsql;
using OpenAutoMapper.Cli;
using OpenAutoMapper.Sql.Postgres.IntegrationTests.Data;
using OpenAutoMapper.Sql.Postgres.IntegrationTests.Fixture;
using OpenAutoMapper.Sql.Schema;
using OpenAutoMapper.Sql.Testing;
using Xunit;

namespace OpenAutoMapper.Sql.Postgres.IntegrationTests;

/// <summary>The describer, the schema checks and oam sql prepare/verify against the fixture schema.</summary>
[Collection(PostgresGroup.Name)]
public sealed class SchemaTests(PostgresFixture fixture)
{
    private static readonly CancellationToken _none = CancellationToken.None;

    private static Assembly Assembly => typeof(Queries).Assembly;

    [PgFact]
    public async Task Every_query_matches_the_database()
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync(_none);
        var verifier = new SchemaVerifier(new PostgresSchemaDescriber(new PostgresSession(connection)));
        foreach (var query in QueryRegistry.Read(Assembly))
        {
            query.Provider.Should().Be("postgres");
            (await verifier.VerifyAsync(query, _none)).ThrowIfFailed();
        }
    }

    [PgFact]
    public async Task Nullability_is_what_the_database_can_promise()
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync(_none);
        var describer = new PostgresSchemaDescriber(new PostgresSession(connection));
        async Task<string[]> Nullability(string sql) =>
            (await describer.DescribeAsync(new RegisteredQuery("q", sql, "rows", [], []), _none)).Columns
                .Select(c => !c.NullabilityKnown ? "?" : c.IsNullable ? "null" : "not null").ToArray();

        (await Nullability("select sku, name, xmin from shop.item")).Should().Equal("not null", "null", "not null");
        (await Nullability("select i.sku, n.body from shop.item i left join shop.note n on n.item_id = i.item_id")).Should().Equal("?", "?");
        (await Nullability("select upper(sku) as s, count(*) over () as c from shop.item")).Should().Equal("?", "?");
        (await Nullability("select sku from shop.item_summary")).Should().ContainSingle().Which.Should().Be("?", "a view says nothing about NULL");
        (await Nullability("with x as (select sku from shop.item) select sku from x")).Should().Equal("not null");
    }

    [PgFact]
    public async Task Describing_runs_nothing()
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync(_none);
        var session = new PostgresSession(connection);
        var describer = new PostgresSchemaDescriber(session);
        await using var count = session.CreateCommand("select count(*) from shop.item");
        var before = (long)(await count.ExecuteScalarAsync(_none))!;

        await describer.DescribeAsync(new RegisteredQuery("q", "delete from shop.item", "rowcount", [], []), _none);
        await describer.DescribeAsync(new RegisteredQuery("q", "insert into shop.item (sku, price) values ('X', 1) returning item_id", "scalar", [], []), _none);

        ((long)(await count.ExecuteScalarAsync(_none))!).Should().Be(before);
    }

    [PgFact]
    public async Task A_broken_query_is_a_compile_error()
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync(_none);
        var describer = new PostgresSchemaDescriber(new PostgresSession(connection));
        var act = () => describer.DescribeAsync(new RegisteredQuery("q", "select nope from shop.item", "rows", [], []), _none);
        (await act.Should().ThrowAsync<SqlDescribeException>()).Which.Failure.Should().Be(DescribeFailure.CompileError);
    }

    [PgFact]
    public async Task The_committed_descriptions_are_what_the_database_reports()
    {
        // oam sql prepare --check against the fixture: the file in the repository must be current.
        var file = Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "DescriptionsFile").Value!;
        await using var connection = await fixture.DataSource.OpenConnectionAsync(_none);
        using var output = new StringWriter();
        var exit = await OamCli.RunAsync(
            ["sql", "prepare", "--assembly", Assembly.Location, "--output", file, "--check"],
            output, output, new CliServices { Session = new PostgresSession(connection) }, _none);

        exit.Should().Be(0, output.ToString());
        output.ToString().Should().Contain("is up to date (23 queries)");
    }

    [PgFact]
    public async Task Oam_scaffold_writes_row_types_with_PostgreSQL_types()
    {
        var directory = Directory.CreateTempSubdirectory("oam-scaffold-").FullName;
        try
        {
            await using var connection = await fixture.DataSource.OpenConnectionAsync(_none);
            using var output = new StringWriter();
            var exit = await OamCli.RunAsync(
                ["sql", "scaffold", "--provider", "postgres", "--schema", "shop", "--records", "--namespace", "Shop.Data", "--output", directory],
                output, output, new CliServices { Session = new PostgresSession(connection) }, _none);

            exit.Should().Be(0, output.ToString());
            var item = await File.ReadAllTextAsync(Path.Combine(directory, "Item.cs"), _none);
            item.Should().Contain("public sealed record Item(long ItemId, string Sku, string? Name, decimal Price, string[] Tags, string? Attrs, short Grade, global::System.DateTimeOffset CreatedAt, global::System.DateOnly? ShippedOn, global::System.Guid? ExternalId, byte[]? Photo);");
            var summary = await File.ReadAllTextAsync(Path.Combine(directory, "ItemSummary.cs"), _none);
            summary.Should().Contain("long? ItemId", "a view's columns are all nullable: PostgreSQL never marks them NOT NULL");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [PgFact]
    public async Task Oam_verify_checks_every_query()
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync(_none);
        using var output = new StringWriter();
        var exit = await OamCli.RunAsync(["sql", "verify", "--assembly", Assembly.Location], output, output, new CliServices { Session = new PostgresSession(connection) }, _none);

        exit.Should().Be(0, output.ToString());
        output.ToString().Should().Contain("23 checked: 23 passed").And.NotContain("not checked at build time");
    }
}
