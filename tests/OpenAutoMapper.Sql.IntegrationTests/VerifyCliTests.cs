using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using OpenAutoMapper.Cli;
using OpenAutoMapper.Sql.IntegrationTests.Data;
using OpenAutoMapper.Sql.IntegrationTests.Fixture;
using OpenAutoMapper.Sql.SqlServer;
using Xunit;
using Xunit.Abstractions;

namespace OpenAutoMapper.Sql.IntegrationTests;

/// <summary>OM5b: oam sql verify on this very assembly, against the fixture.</summary>
[Collection(SqlServerGroup.Name)]
[Trait("Category", "SqlIntegration")]
public sealed class VerifyCliTests(SqlServerFixture fixture, ITestOutputHelper log)
{
    private static readonly string _self = typeof(Queries).Assembly.Location;

    [SqlFact]
    public async Task A_built_assembly_passes_against_the_fixture_with_fixture_runs()
    {
        await using var connection = await fixture.OpenAsync();

        var (exit, text) = await Oam(new SqlServerSession(connection), "sql", "verify", "--assembly", _self, "--fixture");

        exit.Should().Be(0, text);
        text.Should().Contain("ok: dbo.Item").And.Contain("ok: OpenAutoMapper.Sql.IntegrationTests.Data.Queries.ItemBySkuAsync").And.Contain("0 failed, 0 not checked.");
        text.Should().Contain("ok: OpenAutoMapper.Sql.IntegrationTests.Data.Queries.ItemEntityBySkuAsync", "a query whose result has navigations left unbound checks as its columns (1.4.0 S3)");
    }

    [SqlFact]
    public async Task Without_fixture_runs_an_undescribable_query_is_not_checked_and_that_is_exit_2_unless_allowed()
    {
        await using var connection = await fixture.OpenAsync();
        var session = new SqlServerSession(connection);

        var (strict, strictText) = await Oam(session, "sql", "verify", "--assembly", _self);
        var (allowed, allowedText) = await Oam(session, "sql", "verify", "--assembly", _self, "--allow-inconclusive");

        strict.Should().Be(2, strictText);
        strictText.Should().Contain("ItemTotalsAsync: inconclusive").And.Contain("--fixture lets queries");
        allowed.Should().Be(0, allowedText);
    }

    [SqlFact]
    public async Task Drift_is_exit_1_and_names_the_table_and_the_queries()
    {
        await using var connection = await fixture.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var session = new SqlServerSession(connection, transaction);
        await using (var alter = session.CreateCommand("ALTER TABLE dbo.Item ALTER COLUMN Description nvarchar(500) NULL;"))
        {
            await alter.ExecuteNonQueryAsync();
        }

        var (exit, text) = await Oam(session, "sql", "verify", "--assembly", _self, "--fixture");
        await transaction.RollbackAsync();

        exit.Should().Be(1, text);
        text.Should().Contain("dbo.Item: failed").And.Contain("ItemsByDescriptionAsync: failed").And.Contain("Column 'Description' is nvarchar(500)");
    }

    [SqlFact]
    public async Task With_fixture_runs_but_no_marker_nothing_runs()
    {
        await using var connection = await fixture.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var session = new SqlServerSession(connection, transaction);
        await using (var drop = session.CreateCommand("EXEC sys.sp_dropextendedproperty @name = N'oam.fixture';"))
        {
            await drop.ExecuteNonQueryAsync();
        }

        var (exit, text) = await Oam(session, "sql", "verify", "--assembly", _self, "--fixture");
        await transaction.RollbackAsync();

        exit.Should().Be(2, text);
        text.Should().Contain("ItemTotalsAsync: inconclusive").And.Contain("not a fixture database, so it was not run");
    }

    [SqlFact]
    public async Task Allow_inconclusive_does_not_accept_a_run_where_nothing_could_be_checked()
    {
        await using var connection = await fixture.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var session = new SqlServerSession(connection, transaction);
        await using (var nobody = session.CreateCommand("CREATE USER oam_nobody WITHOUT LOGIN; EXECUTE AS USER = 'oam_nobody';"))
        {
            await nobody.ExecuteNonQueryAsync();
        }

        var (exit, text) = await Oam(session, "sql", "verify", "--assembly", _self, "--allow-inconclusive");

        await using (var revert = session.CreateCommand("REVERT;"))
        {
            await revert.ExecuteNonQueryAsync();
        }

        await transaction.RollbackAsync();
        exit.Should().Be(2, text);
        text.Should().Contain("0 passed").And.Contain("Nothing could be checked");
    }

    [SqlFact]
    public async Task An_assembly_built_for_another_runtime_is_checked_without_being_loaded()
    {
        // On net8.0 this reads the net11.0 build: a newer runtime than the tool's.
        var current = Path.GetFileName(Path.GetDirectoryName(_self)!);
        var other = current == "net8.0" ? "net11.0" : "net8.0";
        var path = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(_self)!)!, other, Path.GetFileName(_self));
        File.Exists(path).Should().BeTrue($"the {other} build of this project sits next to the {current} one: {path}");
        await using var connection = await fixture.OpenAsync();

        var (exit, text) = await Oam(new SqlServerSession(connection), "sql", "verify", "--assembly", path, "--fixture");

        exit.Should().Be(0, text);
        AppDomain.CurrentDomain.GetAssemblies().Where(a => !a.IsDynamic).Select(a => a.Location)
            .Should().NotContain(l => string.Equals(Path.GetFullPath(l), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase));
    }

    [SqlFact]
    public async Task A_project_is_found_and_its_existing_build_checked()
    {
        await using var connection = await fixture.OpenAsync();
        var framework = Path.GetFileName(Path.GetDirectoryName(_self)!);

        var (exit, text) = await Oam(new SqlServerSession(connection), "sql", "verify", "--project", ProjectFile(), "--framework", framework, "--configuration", Configuration, "--no-build", "--fixture");

        exit.Should().Be(0, text);
        text.Should().Contain("Checking OpenAutoMapper.Sql.IntegrationTests.dll");
    }

#if DEBUG
    private const string Configuration = "Debug";
#else
    private const string Configuration = "Release";
#endif

    private static string ProjectFile([CallerFilePath] string here = "") => Path.Combine(Path.GetDirectoryName(here)!, "OpenAutoMapper.Sql.IntegrationTests.csproj");

    private async Task<(int Exit, string Text)> Oam(SqlServerSession session, params string[] args)
    {
        var output = new StringWriter();
        var exit = await OamCli.RunAsync(args, output, output, new CliServices { Session = session }, CancellationToken.None);
        log.WriteLine($"oam {string.Join(' ', args)} -> {exit}\n{output}");
        return (exit, output.ToString());
    }
}
