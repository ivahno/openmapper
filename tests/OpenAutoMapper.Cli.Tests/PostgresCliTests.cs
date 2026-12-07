using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using OpenAutoMapper.Cli.Commands;
using OpenAutoMapper.Cli.Infrastructure;
using OpenAutoMapper.Cli.Scaffold;
using OpenAutoMapper.Sql.Postgres;
using OpenAutoMapper.Sql.Schema;
using Xunit;

namespace OpenAutoMapper.Cli.Tests;

/// <summary>The tool's PostgreSQL parts that need no database.</summary>
public sealed class PostgresCliTests
{
    [Theory]
    [InlineData("Host=db;Database=shop;Username=app;Password=x", true)]
    [InlineData("host = db ; database = shop", true)]
    [InlineData("Server=db;Port=5432;Database=shop;Username=app", true)]
    [InlineData("postgres://app:x@db:5432/shop", true)]
    [InlineData("postgresql://app:x@db/shop", true)]
    [InlineData("Server=db;Database=shop;Integrated Security=true", false)]
    [InlineData("Data Source=db;Initial Catalog=shop", false)]
    [InlineData("not a connection string at all", false)]
    public void The_provider_of_a_connection_string(string connectionString, bool postgres) =>
        Providers.Detect(connectionString).Should().Be(postgres ? SqlProvider.Postgres : SqlProvider.SqlServer);

    [Fact]
    public void The_provider_of_registered_queries()
    {
        static RegisteredQuery Query(string provider) => new("q", "select 1", "scalar", [], []) { Provider = provider };

        Providers.Of([]).Should().BeNull();
        Providers.Of([Query("postgres"), Query("postgres")]).Should().Be(SqlProvider.Postgres);
        Providers.Of([Query("sqlserver")]).Should().Be(SqlProvider.SqlServer);
        var mixed = () => Providers.Of([Query("postgres"), Query("sqlserver")]);
        mixed.Should().Throw<CliException>().WithMessage("*both SQL Server and PostgreSQL*");
    }

    [Theory]
    [InlineData("Host=db;Username=app;Password='p;a ss'", "p;a ss")]
    [InlineData("Host=db;Username=app;PSW=Sup3rS3cret", "Sup3rS3cret")]
    [InlineData("Host=db;Username=app;Password=Sup3rS3cret;SSL Mode=Require", "Sup3rS3cret")]
    [InlineData("postgres://app:Sup3rS3cret@db:5432/shop", "Sup3rS3cret")]
    [InlineData("postgresql://app:p%21ss%40word@db/shop", "p!ss@word")]
    public void An_Npgsql_password_is_masked(string connectionString, string password)
    {
        var redactor = new Redactor();
        redactor.AddConnectionString(connectionString);

        var redacted = redactor.Redact("failed: " + connectionString + " / " + password);
        redacted.Should().NotContain(password);
        redacted.Should().NotContain("p%21ss%40word");
    }

    [Theory]
    [InlineData("integer", "int")]
    [InlineData("character varying(20)", "string")]
    [InlineData("timestamp with time zone", "global::System.DateTimeOffset")]
    [InlineData("text[]", "string[]")]
    [InlineData("numeric(12,2)[]", "decimal[]")]
    [InlineData("xid", "uint")]
    [InlineData("bytea[]", null)]
    [InlineData("integer[][]", null)]
    [InlineData("text[][]", null)]
    [InlineData("shop.status", null)]
    public void PostgreSQL_types_to_CSharp(string type, string? expected) =>
        Names.PostgresClrType(type).Should().Be(expected);

    [Fact]
    public void Every_PostgreSQL_type_the_scaffold_writes_fits_the_schema_check()
    {
        var describer = new PostgresSchemaDescriber(new PostgresSession(new Npgsql.NpgsqlConnection()));
        var kinds = new Dictionary<string, string>
        {
            ["bool"] = "Boolean",
            ["short"] = "Int16",
            ["int"] = "Int32",
            ["long"] = "Int64",
            ["decimal"] = "Decimal",
            ["float"] = "Single",
            ["double"] = "Double",
            ["string"] = "String",
            ["global::System.Guid"] = "Guid",
            ["byte[]"] = "Bytes",
            ["global::System.DateOnly"] = "DateOnly",
            ["global::System.TimeOnly"] = "TimeOnly",
            ["global::System.DateTime"] = "DateTime",
            ["global::System.DateTimeOffset"] = "DateTimeOffset",
            ["global::System.TimeSpan"] = "TimeSpan",
            ["uint"] = "UInt32",
            ["ulong"] = "UInt64",
        };
        foreach (var type in new[] { "boolean", "smallint", "integer", "bigint", "numeric", "real", "double precision", "text", "character varying", "jsonb", "uuid", "bytea", "date", "time without time zone", "timestamp without time zone", "timestamp with time zone", "interval", "xid", "xid8", "integer[]" })
        {
            var clr = Names.PostgresClrType(type)!;
            var kind = clr.EndsWith("[]", System.StringComparison.Ordinal) && clr != "byte[]" ? "Array" : kinds[clr];
            describer.Fits(type, kind).Should().BeTrue($"{type} is written as {clr}");
        }
    }

    [Fact]
    public void A_snake_case_column_needs_no_alias_note_in_a_PostgreSQL_row_type()
    {
        var columns = new[] { new CatalogColumn("item_id", "bigint", false), new CatalogColumn("Display Name", "text", true) };

        var code = CSharpWriter.RowType("ItemRow", "A row of table shop.item", columns, new WriterOptions("Shop", Records: true, NullableAnnotations: true, Postgres: true));

        code.Should().Contain("public sealed record ItemRow(long ItemId, string? DisplayName);");
        code.Should().NotContain("item_id", "item_id meets ItemId ignoring underscores");
        code.Should().Contain("select it AS DisplayName", "a name with a space still needs an alias");
    }

    [Fact]
    public void The_check_names_the_queries_whose_descriptions_drifted()
    {
        static QueryDescription Columns(params (string Name, string Type)[] columns) =>
            new(columns.Select((c, i) => new DescribedColumn(i, c.Name, c.Type, false)).ToList(), null, null);
        static RegisteredQuery Query(string name) => new(name, "select 1", "rows", [], []) { Provider = "postgres", DescriptionKey = "k" };

        var before = PrepareCommand.Render([(Query("A.Same"), Columns(("id", "bigint"))), (Query("A.Changed"), Columns(("id", "integer"))), (Query("A.Gone"), Columns(("id", "bigint")))]);
        var after = PrepareCommand.Render([(Query("A.Same"), Columns(("id", "bigint"))), (Query("A.Changed"), Columns(("id", "bigint"))), (Query("A.New"), Columns(("id", "bigint")))]);

        PrepareCommand.Changes(before, after).Should().Equal("  changed: A.Changed", "  missing: A.New", "  no longer a query: A.Gone");
        PrepareCommand.Changes(after, after).Should().BeEmpty();
        PrepareCommand.Changes(before, after, new HashSet<string> { "A.Gone" }).Should().NotContain(c => c.Contains("A.Gone"), "a query that failed to describe was reported as failed");
        PrepareCommand.Changes(after.Replace("Commit this file", "commit it", StringComparison.OrdinalIgnoreCase), after).Should().BeEmpty("the header's wording isn't a description");
        PrepareCommand.Changes(after + "\n\n", after).Should().BeEmpty("trailing blank lines at EOF are not a drift");
        PrepareCommand.Changes(after.Replace("\n", "\r\n", StringComparison.Ordinal), after).Should().BeEmpty("CRLF checkouts are not a drift");
        PrepareCommand.Changes(after.Replace("\n", "\r", StringComparison.Ordinal), after).Should().BeEmpty("lone CR line endings are not a drift");

        static RegisteredQuery Keyed(string name, string key) => new(name, "select 1", "rows", [], []) { Provider = "postgres", DescriptionKey = key };
        var overloaded = PrepareCommand.Render([(Keyed("A.Find", "k1"), Columns(("id", "bigint"))), (Keyed("A.Find", "k2"), Columns(("sku", "text")))]);
        PrepareCommand.Changes(overloaded, overloaded).Should().BeEmpty("overloaded queries with distinct keys are both preserved");
        var overloadedDrifted = PrepareCommand.Render([(Keyed("A.Find", "k1"), Columns(("id", "integer"))), (Keyed("A.Find", "k2"), Columns(("sku", "text")))]);
        PrepareCommand.Changes(overloaded, overloadedDrifted).Should().Equal("  changed: A.Find");
    }
}
