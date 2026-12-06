using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using OpenAutoMapper.Sql.IntegrationTests.Data;
using OpenAutoMapper.Sql.IntegrationTests.Fixture;
using OpenAutoMapper.Sql.Schema;
using OpenAutoMapper.Sql.SqlServer;
using OpenAutoMapper.Sql.Testing;
using Xunit;
using Xunit.Abstractions;

namespace OpenAutoMapper.Sql.IntegrationTests;

/// <summary>OM4b: the schema check against the fixture, and the drift it must catch.</summary>
[Collection(SqlServerGroup.Name)]
[Trait("Category", "SqlIntegration")]
public sealed class SchemaCheckTests(SqlServerFixture fixture, ITestOutputHelper output)
{
    private static readonly System.Reflection.Assembly _assembly = typeof(Queries).Assembly;
    private static readonly CancellationToken _ct = CancellationToken.None;

    public static IEnumerable<object[]> QueryNames => QueryRegistry.Names(_assembly).Select(n => new object[] { n });

    public static IEnumerable<object[]> TableNames => MetadataRegistry.Names(_assembly).Select(n => new object[] { n });

    [SqlTheory]
    [MemberData(nameof(TableNames))]
    public async Task Every_table_in_the_metadata_matches_the_fixture(string name)
    {
        await using var connection = await fixture.OpenAsync();
        var verifier = new SchemaVerifier(new SqlServerSchemaDescriber(new SqlServerSession(connection)));

        var report = await verifier.VerifyAsync(MetadataRegistry.Get(_assembly, name), _ct);

        output.WriteLine(report.ToString());
        report.ThrowIfFailed();
        report.Findings.Should().BeEmpty();
    }

    [SqlFact]
    public async Task Metadata_drift_behind_an_OUTPUT_table_variable_is_caught_by_the_metadata_check()
    {
        // The rewritten batch declares its own table variable, so describing the query can't see the change.
        await using var connection = await fixture.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var session = new SqlServerSession(connection, transaction);
        await Execute(session, "ALTER TABLE dbo.Label ALTER COLUMN Text varchar(80) COLLATE Cyrillic_General_CI_AS NULL;");
        var verifier = new SchemaVerifier(new SqlServerSchemaDescriber(session));

        var table = await verifier.VerifyAsync(MetadataRegistry.Get(_assembly, "dbo.Label"), _ct);

        output.WriteLine(table.ToString());
        table.Outcome.Should().Be(QueryOutcome.Failed);
        table.Errors.Select(e => e.Message).Should().Contain(m => m.Contains("Column 'Text' is varchar(80) in the database but varchar(40) in the metadata", StringComparison.Ordinal));
        table.Errors.Select(e => e.Message).Should().Contain(m => m.Contains("Column 'Text' can be NULL in the database but not in the metadata", StringComparison.Ordinal));
        await transaction.RollbackAsync();
    }

    [SqlFact]
    public async Task A_parameter_used_twice_is_covered_by_the_metadata_check()
    {
        await using var connection = await fixture.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var session = new SqlServerSession(connection, transaction);
        await Execute(session, "ALTER TABLE dbo.Item ALTER COLUMN Description nvarchar(500) NULL;");
        var verifier = new SchemaVerifier(new SqlServerSchemaDescriber(session));

        var query = await verifier.VerifyAsync(QueryRegistry.Get(_assembly, Name(nameof(Queries.ItemsByOptionalDescriptionAsync))), _ct);
        var table = await verifier.VerifyAsync(MetadataRegistry.Get(_assembly, "dbo.Item"), _ct);

        output.WriteLine(query.ToString());
        output.WriteLine(table.ToString());
        query.Findings.Should().Contain(f => f.Severity == FindingSeverity.Info && f.Message.Contains("@description", StringComparison.Ordinal));
        table.Errors.Should().ContainSingle().Which.Message.Should().Contain("Column 'Description' is nvarchar(500) in the database but varchar(500) in the metadata");
        await transaction.RollbackAsync();
    }

    [SqlFact]
    public async Task A_login_without_permission_to_run_a_statement_gets_an_inconclusive_report()
    {
        await using var connection = await fixture.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var session = new SqlServerSession(connection, transaction);
        await Execute(session, "CREATE USER oam_reader WITHOUT LOGIN; ALTER ROLE db_datareader ADD MEMBER oam_reader; EXECUTE AS USER = 'oam_reader';");

        var report = await new SchemaVerifier(new SqlServerSchemaDescriber(session)).VerifyAsync(QueryRegistry.Get(_assembly, Name(nameof(Queries.SetQuantityAsync))), _ct);

        await Execute(session, "REVERT;");
        output.WriteLine(report.ToString());
        report.Outcome.Should().Be(QueryOutcome.Inconclusive);
        report.Findings.Should().ContainSingle().Which.Message.Should().Contain("permission");
        await transaction.RollbackAsync();
    }

    [SqlTheory]
    [MemberData(nameof(QueryNames))]
    public async Task Every_registered_query_matches_the_fixture(string name)
    {
        await using var connection = await fixture.OpenAsync();
        var verifier = new SchemaVerifier(new SqlServerSchemaDescriber(new SqlServerSession(connection)));

        var report = await verifier.VerifyAsync(QueryRegistry.Get(_assembly, name), _ct);

        output.WriteLine(report.ToString());
        report.ThrowIfFailed();
        report.Outcome.Should().Be(QueryOutcome.Passed);
    }

    [SqlFact]
    public async Task A_dropped_column_fails_the_check()
    {
        var report = await VerifyAfterAsync("ALTER TABLE dbo.Item DROP COLUMN Description;", nameof(Queries.ItemsByDescriptionAsync));

        report.Outcome.Should().Be(QueryOutcome.Failed);
        report.Errors.Should().ContainSingle().Which.Message.Should().Contain("no longer compiles").And.Contain("Description");
    }

    [SqlFact]
    public async Task A_type_change_fails_the_check_for_the_column_and_the_parameter()
    {
        var report = await VerifyAfterAsync("ALTER TABLE dbo.Item ALTER COLUMN Description nvarchar(500) NULL;", nameof(Queries.ItemsByDescriptionAsync));

        report.Outcome.Should().Be(QueryOutcome.Failed);
        report.Errors.Select(e => e.Message).Should().Contain(m => m.Contains("Column 'Description' is nvarchar(500) in the database but was varchar(500)", StringComparison.Ordinal));
        report.Errors.Select(e => e.Message).Should().Contain(m => m.Contains("Parameter '@description' is sent as varchar(500), but the database expects nvarchar(500)", StringComparison.Ordinal));
    }

    [SqlFact]
    public async Task A_column_that_became_nullable_fails_the_check()
    {
        var report = await VerifyAfterAsync("ALTER TABLE dbo.Item ALTER COLUMN Price decimal(12, 2) NULL;", nameof(Queries.ItemsByDescriptionAsync));

        report.Outcome.Should().Be(QueryOutcome.Failed);
        report.Errors.Should().ContainSingle().Which.Message.Should().Contain("Column 'Price' can be NULL in the database");
    }

    [SqlFact]
    public async Task An_undescribable_query_is_run_on_the_fixture_and_rolled_back()
    {
        await using var connection = await fixture.OpenAsync();
        var verifier = new SchemaVerifier(new SqlServerSchemaDescriber(new SqlServerSession(connection)));

        var report = await verifier.VerifyAsync(QueryRegistry.Get(_assembly, Name(nameof(Queries.ItemTotalsAsync))), _ct);

        output.WriteLine(report.ToString());
        report.Outcome.Should().Be(QueryOutcome.Passed);
        report.CheckedBy.Should().Be("run on a fixture (rolled back)");
    }

    [SqlFact]
    public async Task Inside_a_callers_transaction_the_run_rolls_back_to_a_savepoint_and_the_transaction_lives_on()
    {
        await using var connection = await fixture.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var session = new SqlServerSession(connection, transaction);
        await Execute(session, "UPDATE dbo.Shipment SET Quantity = 42 WHERE ShipmentNo = 'SHP-2026-000001';");

        var report = await new SchemaVerifier(new SqlServerSchemaDescriber(session)).VerifyAsync(QueryRegistry.Get(_assembly, Name(nameof(Queries.ItemTotalsAsync))), _ct);

        report.Outcome.Should().Be(QueryOutcome.Passed);
        report.CheckedBy.Should().Be("run on a fixture (rolled back)");
        await using var check = session.CreateCommand("SELECT Quantity FROM dbo.Shipment WHERE ShipmentNo = 'SHP-2026-000001';");
        (await check.ExecuteScalarAsync()).Should().Be(42, "the caller's own change survives the savepoint rollback");
        await transaction.RollbackAsync();
    }

    [SqlFact]
    public async Task An_undescribable_query_is_not_run_on_a_database_without_the_fixture_marker()
    {
        await using var connection = await fixture.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var session = new SqlServerSession(connection, transaction);
        await Execute(session, "EXEC sys.sp_dropextendedproperty @name = N'oam.fixture';");
        var describer = new SqlServerSchemaDescriber(session);
        var query = QueryRegistry.Get(_assembly, Name(nameof(Queries.ItemTotalsAsync)));

        var report = await new SchemaVerifier(describer).VerifyAsync(query, _ct);
        var run = async () => await describer.ExecuteForShapeAsync(query, _ct);

        report.Outcome.Should().Be(QueryOutcome.Inconclusive);
        report.CheckedBy.Should().Be("not checked");
        report.Findings.Should().ContainSingle().Which.Message.Should().Contain("not a fixture database");
        (await run.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("Refusing to run");
        await transaction.RollbackAsync();
    }

    private async Task<QueryReport> VerifyAfterAsync(string ddl, string method)
    {
        await using var connection = await fixture.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var session = new SqlServerSession(connection, transaction);
        await Execute(session, ddl);

        var report = await new SchemaVerifier(new SqlServerSchemaDescriber(session)).VerifyAsync(QueryRegistry.Get(_assembly, Name(method)), _ct);

        output.WriteLine(report.ToString());
        await transaction.RollbackAsync();
        return report;
    }

    private static async Task Execute(SqlServerSession session, string sql)
    {
        await using var command = session.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    private static string Name(string method) => typeof(Queries).FullName + "." + method;
}
