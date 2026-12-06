using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using OpenAutoMapper.Sql.IntegrationTests.Fixture;
using OpenAutoMapper.Sql.SqlServer;
using Xunit;

namespace OpenAutoMapper.Sql.IntegrationTests;

/// <summary>The OpenAutoMapper.Sql runtime against a real SQL Server (OM3).</summary>
[Collection(SqlServerGroup.Name)]
[Trait("Category", "SqlIntegration")]
public sealed class RuntimeTests(SqlServerFixture fixture)
{
    [SqlFact]
    public async Task Typed_varchar_parameter_needs_no_implicit_conversion_but_nvarchar_does()
    {
        await using var connection = await fixture.OpenAsync();
        var session = new SqlServerSession(connection);

        var typedPlan = await ActualPlanAsync(session, SqlServerParameters.VarChar("@sku", "SKU-0001", 20));
        var untypedPlan = await ActualPlanAsync(session, SqlServerParameters.NVarChar("@sku", "SKU-0001", 4000));

        typedPlan.Should().NotContain("CONVERT_IMPLICIT");
        untypedPlan.Should().Contain("CONVERT_IMPLICIT", "the control must show what an nvarchar parameter costs on a varchar key");
    }

    [SqlFact]
    public async Task Table_valued_parameter_filters_and_an_empty_list_returns_no_rows()
    {
        await using var connection = await fixture.OpenAsync();
        var session = new SqlServerSession(connection);

        var some = await ItemsByIdsAsync(session, [1, 2, 99]);
        var none = await ItemsByIdsAsync(session, []);

        some.Should().BeEquivalentTo(["SKU-0001", "SKU-0002"]);
        none.Should().BeEmpty();
    }

    [SqlFact]
    public async Task Compare_and_set_returns_the_new_rowversion_or_null_on_conflict()
    {
        await using var connection = await fixture.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var session = new SqlServerSession(connection, transaction);

        var current = await SqlExecution.ScalarAsync<byte[]>(
            Command(session, "SELECT RV FROM dbo.Shipment WHERE ShipmentNo = @no;", SqlServerParameters.VarChar("@no", "SHP-2026-000001", 16)),
            CancellationToken.None);

        var fresh = await CompareAndSetAsync(session, current!);
        var stale = await CompareAndSetAsync(session, current!);

        fresh.Should().NotBeNull().And.HaveCount(8);
        stale.Should().BeNull("a stale rowversion matches no row: a conflict, not an exception");

        await transaction.RollbackAsync();
    }

    [SqlFact]
    public async Task Row_count_is_reported_under_NOCOUNT_ON()
    {
        await using var connection = await fixture.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var session = new SqlServerSession(connection, transaction);

        var count = await SqlServerExecution.RowCountAsync(
            Command(session, "SET NOCOUNT ON; UPDATE dbo.Warehouse SET [Display Name] = [Display Name] WHERE WarehouseCode LIKE @prefix;",
                SqlServerParameters.VarChar("@prefix", "WH-%", 10)),
            CancellationToken.None);

        count.Should().Be(2);
        await transaction.RollbackAsync();
    }

    [SqlFact]
    public async Task Shape_check_accepts_the_expected_columns_and_rejects_drift()
    {
        await using var connection = await fixture.OpenAsync();
        var session = new SqlServerSession(connection);
        const string Sql = "SELECT ItemId, Sku FROM dbo.Item WHERE Sku = @sku;";

        var ok = await SqlExecution.QueryFirstOrDefaultAsync(
            Command(session, Sql, SqlServerParameters.VarChar("@sku", "SKU-0001", 20)),
            reader =>
            {
                SqlShape.Verify(reader, ["ItemId", "Sku"], "Items.BySku");
                return reader.GetString(1);
            },
            CancellationToken.None);

        var drift = async () => await SqlExecution.QueryFirstOrDefaultAsync(
            Command(session, Sql, SqlServerParameters.VarChar("@sku", "SKU-0001", 20)),
            reader =>
            {
                SqlShape.Verify(reader, ["ItemId", "Sku", "Name"], "Items.BySku");
                return reader.GetString(1);
            },
            CancellationToken.None);

        ok.Should().Be("SKU-0001");
        (await drift.Should().ThrowAsync<ShapeMismatchException>()).Which.ExpectedColumnCount.Should().Be(3);
    }

    private static SqlCommand Command(SqlServerSession session, string sql, params SqlParameter[] parameters)
    {
        var command = session.CreateCommand(sql);
        command.Parameters.AddRange(parameters);
        return command;
    }

    private static async Task<string> ActualPlanAsync(SqlServerSession session, SqlParameter sku)
    {
        await using var command = Command(session, "SET STATISTICS XML ON; SELECT ItemId FROM dbo.Item WHERE Sku = @sku; SET STATISTICS XML OFF;", sku);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
        }

        (await reader.NextResultAsync()).Should().BeTrue("STATISTICS XML returns the plan as a second result set");
        (await reader.ReadAsync()).Should().BeTrue();
        return reader.GetString(0);
    }

    private static async Task<IReadOnlyList<string>> ItemsByIdsAsync(SqlServerSession session, int[] ids)
    {
        var command = Command(session, "EXEC dbo.ItemsByIds @ids;", SqlServerParameters.Structured("@ids", "dbo.IntList", SqlServerTvp.Ints(ids)));
        return await SqlExecution.QueryListAsync(command, reader => reader.GetString(1), CancellationToken.None);
    }

    private static Task<byte[]?> CompareAndSetAsync(SqlServerSession session, byte[] expected) =>
        SqlExecution.QueryFirstOrDefaultAsync(
            Command(session,
                "UPDATE dbo.Shipment SET Quantity = Quantity + 1 OUTPUT INSERTED.RV WHERE ShipmentNo = @no AND RV = @rv;",
                SqlServerParameters.VarChar("@no", "SHP-2026-000001", 16),
                SqlServerParameters.RowVersion("@rv", expected)),
            reader => (byte[])reader[0],
            CancellationToken.None);
}
