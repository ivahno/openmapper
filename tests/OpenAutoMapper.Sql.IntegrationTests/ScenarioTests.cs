using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using OpenAutoMapper.Sql.IntegrationTests.Data;
using OpenAutoMapper.Sql.IntegrationTests.Fixture;
using OpenAutoMapper.Sql.SqlServer;
using Xunit;

namespace OpenAutoMapper.Sql.IntegrationTests;

/// <summary>OM6: the end-to-end scenarios of plan §5 not covered elsewhere, on generated methods.</summary>
[Collection(SqlServerGroup.Name)]
[Trait("Category", "SqlIntegration")]
public sealed class ScenarioTests(SqlServerFixture fixture)
{
    private static readonly CancellationToken _ct = CancellationToken.None;

    [SqlFact]
    public async Task The_generated_varchar_parameter_needs_no_implicit_conversion_in_the_cached_plan()
    {
        await using var connection = await fixture.OpenAsync();
        var session = new SqlServerSession(connection);
        // This database's plans only: another run may share the server (OAM_SQLSERVER_CONNECTION).
        await Execute(session, "ALTER DATABASE SCOPED CONFIGURATION CLEAR PROCEDURE_CACHE;");

        (await session.ItemBySkuAsync("SKU-0001", _ct)).Should().NotBeNull();
        await using (var nvarcharCommand = session.CreateCommand("SELECT ItemId, Sku, Name, Price, Weight, CreatedAt, ShippedOn, SyncedAt, IsActive, ExternalId, RV FROM dbo.Item WHERE Sku = @sku;"))
        {
            nvarcharCommand.Parameters.Add(SqlServerParameters.NVarChar("@sku", "SKU-0001", 4000));
            await nvarcharCommand.ExecuteNonQueryAsync();
        }

        var plans = await PlansAsync(session, "%FROM dbo.Item WHERE Sku = @sku;");

        var generated = plans.Where(p => p.Text.StartsWith("(@sku varchar(", StringComparison.Ordinal)).ToList();
        var control = plans.Where(p => p.Text.StartsWith("(@sku nvarchar(", StringComparison.Ordinal)).ToList();
        generated.Should().NotBeEmpty("the generated method sends @sku as the column's type, varchar");
        generated.Should().OnlyContain(p => !p.Plan.Contains("CONVERT_IMPLICIT", StringComparison.Ordinal));
        control.Should().ContainSingle().Which.Plan.Should().Contain("CONVERT_IMPLICIT", "the control shows what an nvarchar parameter costs");
    }

    [SqlFact]
    public async Task A_large_table_valued_parameter_list_works()
    {
        await using var connection = await fixture.OpenAsync();
        var session = new SqlServerSession(connection);
        var ids = Enumerable.Range(1, 20_000).ToArray();

        (await session.ItemsInAsync(ids, _ct)).Select(r => r.ItemId).Should().Equal(1, 2);
        (await session.ItemsByIdsAsync(ids, _ct)).Should().HaveCount(2);
        (await session.ItemIdsByIdsAsync(ids, _ct)).Should().BeEquivalentTo([1, 2]);
    }

    [SqlFact]
    public async Task A_datetime2_value_round_trips_to_the_tick()
    {
        await using var connection = await fixture.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var session = new SqlServerSession(connection, transaction);
        var created = new DateTime(2026, 3, 1, 1, 2, 3).AddTicks(1_234_567);

        await session.AddItemAsync("SKU-TICKS", "WH-NORTH", 1m, created, true, _ct);
        var read = await session.ItemBySkuAsync("SKU-TICKS", _ct);

        read!.CreatedAt.Should().Be(created);
        read.CreatedAt.Ticks.Should().Be(created.Ticks);
        await transaction.RollbackAsync();
    }

    [SqlFact]
    public async Task A_procedure_whose_result_changed_after_the_build_fails_with_a_shape_mismatch()
    {
        await using var connection = await fixture.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var session = new SqlServerSession(connection, transaction);
        await Execute(session, "ALTER PROCEDURE dbo.ItemsByIds @ids dbo.IntList READONLY AS SELECT i.ItemId FROM dbo.Item AS i JOIN @ids AS x ON x.Value = i.ItemId;");

        var call = async () => await session.ItemsByIdsAsync([1], _ct);

        var mismatch = (await call.Should().ThrowAsync<ShapeMismatchException>()).Which;
        mismatch.Message.Should().Contain("Sku").And.Contain("ItemsByIdsAsync");
        await transaction.RollbackAsync();
    }

    private static async Task<List<(string Text, string Plan)>> PlansAsync(SqlServerSession session, string like)
    {
        await using var command = session.CreateCommand(
            "SELECT st.text, CAST(qp.query_plan AS nvarchar(max)) FROM sys.dm_exec_cached_plans AS cp " +
            "CROSS APPLY sys.dm_exec_sql_text(cp.plan_handle) AS st CROSS APPLY sys.dm_exec_query_plan(cp.plan_handle) AS qp " +
            "CROSS APPLY sys.dm_exec_plan_attributes(cp.plan_handle) AS pa " +
            "WHERE pa.attribute = 'dbid' AND CAST(pa.value AS int) = DB_ID() " +
            "AND st.text LIKE @like AND st.text NOT LIKE '%dm_exec%';");
        command.Parameters.Add(SqlServerParameters.NVarChar("@like", like, 4000));
        return (await SqlExecution.QueryListAsync(command, r => (Text: r.GetString(0), Plan: r.IsDBNull(1) ? "" : r.GetString(1)), _ct)).ToList();
    }

    private static async Task Execute(SqlServerSession session, string sql)
    {
        await using var command = session.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }
}
