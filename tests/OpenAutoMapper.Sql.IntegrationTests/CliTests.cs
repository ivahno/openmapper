using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using OpenAutoMapper.Cli;
using OpenAutoMapper.Cli.Scaffold;
using OpenAutoMapper.Sql.IntegrationTests.Fixture;
using OpenAutoMapper.Sql.SqlServer;
using Xunit;
using Xunit.Abstractions;

namespace OpenAutoMapper.Sql.IntegrationTests;

/// <summary>OM5a: the oam tool against the SQL Server fixture.</summary>
[Collection(SqlServerGroup.Name)]
[Trait("Category", "SqlIntegration")]
public sealed class CliTests(SqlServerFixture fixture, ITestOutputHelper log) : IDisposable
{
    private readonly string _output = Directory.CreateTempSubdirectory("oam-cli-").FullName;

    public void Dispose() => Directory.Delete(_output, recursive: true);

    [SqlFact]
    public async Task Scaffolded_metadata_is_the_hand_written_fixture_metadata_and_verifies_clean()
    {
        await using var connection = await fixture.OpenAsync();
        var session = new SqlServerSession(connection);

        var (exit, text) = await Oam(session, "sql", "scaffold", "--output", _output, "--namespace", "Fixture.Data");
        var (verify, report) = await Oam(session, "sql", "scaffold", "--verify-types", "--output", _output);

        exit.Should().Be(0, text);
        Directory.GetFiles(_output).Select(Path.GetFileName).Should().BeEquivalentTo(
            "SqlMetadata.cs", "Item.cs", "ItemAudit.cs", "Label.cs", "Place.cs", "Shipment.cs", "Warehouse.cs", "VwItemWithWarehouse.cs");

        // Line for line within each table, flags included: key, identity, rowversion, computed, view, CLR types.
        static Dictionary<string, List<string>> Tables(string path)
        {
            var tables = new Dictionary<string, List<string>>();
            List<string>? current = null;
            foreach (var line in File.ReadAllLines(path).Select(l => l.Trim()))
            {
                if (line.StartsWith("[assembly: SqlTable(", StringComparison.Ordinal))
                {
                    tables[line] = current = [];
                }
                else if (line.StartsWith("[assembly: SqlColumn(", StringComparison.Ordinal))
                {
                    current!.Add(line);
                }
            }

            return tables;
        }

        var scaffolded = Tables(Path.Combine(_output, "SqlMetadata.cs"));
        var handWritten = Tables(HandWrittenMetadata());
        scaffolded.Keys.Should().BeEquivalentTo(handWritten.Keys);
        foreach (var (table, columns) in handWritten)
        {
            scaffolded[table].Should().Equal(columns, "scaffolding the fixture writes exactly the metadata written by hand for {0}", table);
        }
        verify.Should().Be(0, report);
        report.Should().Contain("The metadata matches the database (7 table(s) and view(s)).");
        File.ReadAllText(Path.Combine(_output, "Place.cs")).Should()
            .Contain("// Column [Location] (geography) has no supported C# type and was skipped.")
            .And.Contain("// Column [Node] (hierarchyid) has no supported C# type and was skipped.");
        File.ReadAllText(Path.Combine(_output, "Warehouse.cs")).Should().Contain("public string? DisplayName { get; set; }").And.Contain("select it AS DisplayName");
    }

    [SqlFact]
    public async Task Filters_select_schemas_tables_and_views()
    {
        await using var connection = await fixture.OpenAsync();

        var (exit, text) = await Oam(new SqlServerSession(connection), "sql", "scaffold", "--schema", "dbo", "--table", "Item*", "--view", "vw_*", "--metadata-only", "--output", _output);
        var (none, noneText) = await Oam(new SqlServerSession(connection), "sql", "scaffold", "--schema", "sales", "--output", _output);

        exit.Should().Be(0, text);
        MetadataFileReader.Read([Path.Combine(_output, "SqlMetadata.cs")]).Tables.Select(t => t.Name).Should().Equal("dbo.Item", "dbo.ItemAudit", "dbo.vw_ItemWithWarehouse");
        none.Should().Be(2);
        noneText.Should().Contain("Nothing matched");
    }

    [SqlFact]
    public async Task A_broken_view_is_skipped_and_named_and_the_rest_is_written()
    {
        await using var connection = await fixture.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var session = new SqlServerSession(connection, transaction);
        foreach (var ddl in new[] { "CREATE VIEW dbo.vw_Descriptions AS SELECT ItemId, Description FROM dbo.Item;", "ALTER TABLE dbo.Item DROP COLUMN Description;" })
        {
            await using var command = session.CreateCommand(ddl);
            await command.ExecuteNonQueryAsync();
        }

        var (exit, text) = await Oam(session, "sql", "scaffold", "--metadata-only", "--output", _output);
        await transaction.RollbackAsync();

        exit.Should().Be(1, text);
        text.Should().Contain("warning: skipped dbo.vw_Descriptions:").And.Contain("Skipped 1 object(s)");
        MetadataFileReader.Read([Path.Combine(_output, "SqlMetadata.cs")]).Tables.Should().HaveCount(7);
    }

    [SqlFact]
    public async Task Proc_template_resolves_the_connection_too()
    {
        var output = new StringWriter();

        var exit = await OamCli.RunAsync(["sql", "proc-template", "--procedure", "dbo.ItemsByIds", "--connection-env", "OAM_NOT_SET"], output, output, new CliServices { Environment = _ => null }, CancellationToken.None);

        exit.Should().Be(2);
        output.ToString().Should().Contain("The environment variable OAM_NOT_SET is not set.");
    }

    [SqlFact]
    public async Task Verify_types_fails_on_drift_and_cannot_pass_on_nothing()
    {
        await using var connection = await fixture.OpenAsync();
        (await Oam(new SqlServerSession(connection), "sql", "scaffold", "--metadata-only", "--output", _output)).Exit.Should().Be(0);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var session = new SqlServerSession(connection, transaction);
        await using (var alter = session.CreateCommand("ALTER TABLE dbo.Label ALTER COLUMN Text varchar(80) COLLATE Cyrillic_General_CI_AS NULL;"))
        {
            await alter.ExecuteNonQueryAsync();
        }

        var (drift, report) = await Oam(session, "sql", "scaffold", "--verify-types", "--output", _output);
        var (empty, emptyReport) = await Oam(session, "sql", "scaffold", "--verify-types", "--output", Directory.CreateTempSubdirectory("oam-empty-").FullName);

        drift.Should().Be(1, report);
        report.Should().Contain("dbo.Label: failed").And.Contain("Column 'Text' is varchar(80) in the database but varchar(40) in the metadata");
        empty.Should().Be(2);
        emptyReport.Should().Contain("no [assembly: SqlColumn] metadata").And.Contain("oam sql verify");
        Directory.GetFiles(_output).Select(Path.GetFileName).Should().Equal("SqlMetadata.cs");
        await transaction.RollbackAsync();
    }

    [SqlFact]
    public async Task Procedure_result_types_are_described_or_stubbed_and_never_overwritten_without_force()
    {
        await using var connection = await fixture.OpenAsync();
        var session = new SqlServerSession(connection);

        var (exit, text) = await Oam(session, "sql", "scaffold", "--procedure", "dbo.ItemsByIds", "--procedure", "ItemTotals*", "--records", "--output", _output);
        var (again, againText) = await Oam(session, "sql", "scaffold", "--procedure", "dbo.ItemsByIds", "--output", _output);

        exit.Should().Be(0, text);
        text.Should().Contain("warning: dbo.ItemTotalsWithTemp: SQL Server can't describe its result without running it");
        File.ReadAllText(Path.Combine(_output, "ItemsByIdsResult.cs")).Should()
            .Contain("public sealed record ItemsByIdsResult(int ItemId, string Sku);")
            .And.Contain("[SqlParam(\"dbo.IntList\", IsTableType = true)]");
        File.Exists(Path.Combine(_output, "SqlMetadata.cs")).Should().BeFalse("scaffolding procedures alone leaves the metadata file alone");
        File.ReadAllText(Path.Combine(_output, "ItemTotalsWithTempResult.cs")).Should().Contain("TODO: one property per result column");
        again.Should().Be(2);
        againText.Should().Contain("add --force to overwrite");
    }

    [SqlFact]
    public async Task Proc_template_runs_an_undescribable_procedure_only_when_asked_and_only_on_the_fixture()
    {
        await using var connection = await fixture.OpenAsync();
        var session = new SqlServerSession(connection);

        var (stub, stubText) = await Oam(session, "sql", "proc-template", "--procedure", "dbo.ItemTotalsWithTemp", "--output", _output);
        var (ran, ranText) = await Oam(session, "sql", "proc-template", "--procedure", "dbo.ItemTotalsWithTemp", "--run-on-fixture", "--force", "--output", _output);
        var written = File.ReadAllText(Path.Combine(_output, "ItemTotalsWithTempResult.cs"));

        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        await using (var drop = connection.CreateCommand())
        {
            drop.Transaction = transaction;
            drop.CommandText = "EXEC sys.sp_dropextendedproperty @name = N'oam.fixture';";
            await drop.ExecuteNonQueryAsync();
        }

        var (refused, refusedText) = await Oam(new SqlServerSession(connection, transaction), "sql", "proc-template", "--procedure", "dbo.ItemTotalsWithTemp", "--run-on-fixture", "--force", "--output", _output);
        await transaction.RollbackAsync();

        stub.Should().Be(1, stubText);
        stubText.Should().Contain("add --run-on-fixture");
        ran.Should().Be(0, ranText);
        written.Should().Contain("public string Sku { get; set; }").And.Contain("public decimal Total { get; set; }");
        refused.Should().Be(1, refusedText);
        refusedText.Should().Contain("It was not run: the database has no fixture marker");
    }

    [SqlFact]
    public async Task A_statement_template_takes_declared_parameters()
    {
        await using var connection = await fixture.OpenAsync();

        var (exit, text) = await Oam(new SqlServerSession(connection), "sql", "proc-template", "--sql", "SELECT ItemId, Sku, Name FROM dbo.Item WHERE Sku LIKE @prefix;", "--param", "@prefix varchar(20)", "--name", "SkuRow", "--records", "--output", _output);

        exit.Should().Be(0, text);
        File.ReadAllText(Path.Combine(_output, "SkuRow.cs")).Should().Contain("public sealed record SkuRow(int ItemId, string Sku, string? Name);");
    }

    [SqlFact]
    public async Task The_real_connection_path_works_and_never_prints_the_password()
    {
        var password = new SqlConnectionStringBuilder(fixture.ConnectionString).Password;
        var services = new CliServices { Environment = name => name == "OAM_FIXTURE" ? fixture.ConnectionString : null };
        var output = new StringWriter();

        var exit = await OamCli.RunAsync(["sql", "scaffold", "--connection-env", "OAM_FIXTURE", "--metadata-only", "--output", _output], output, output, services, CancellationToken.None);
        var verifyExit = await OamCli.RunAsync(["sql", "scaffold", "--connection-env", "OAM_FIXTURE", "--verify-types", "--output", _output], output, output, services, CancellationToken.None);
        var bad = new SqlConnectionStringBuilder(fixture.ConnectionString) { InitialCatalog = "NoSuchDatabase" }.ConnectionString;
        var badExit = await OamCli.RunAsync(["sql", "scaffold", "--connection", bad, "--output", _output], output, output, services, CancellationToken.None);

        log.WriteLine(output.ToString());
        exit.Should().Be(0);
        verifyExit.Should().Be(0);
        badExit.Should().Be(2);
        password.Should().NotBeNullOrEmpty();
        output.ToString().Should().NotContain(password).And.NotContain(fixture.ConnectionString);
    }

    private async Task<(int Exit, string Text)> Oam(SqlServerSession session, params string[] args)
    {
        var output = new StringWriter();
        var exit = await OamCli.RunAsync(args, output, output, new CliServices { Session = session }, CancellationToken.None);
        log.WriteLine($"oam {string.Join(' ', args)} -> {exit}\n{output}");
        return (exit, output.ToString());
    }

    private static string HandWrittenMetadata([CallerFilePath] string here = "") => Path.Combine(Path.GetDirectoryName(here)!, "Data", "SchemaMetadata.cs");
}
