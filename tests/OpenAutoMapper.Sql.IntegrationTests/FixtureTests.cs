using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using OpenAutoMapper.Sql.IntegrationTests.Fixture;
using Xunit;

namespace OpenAutoMapper.Sql.IntegrationTests;

[Collection(SqlServerGroup.Name)]
[Trait("Category", "SqlIntegration")]
public sealed class FixtureTests(SqlServerFixture fixture)
{
    [SqlFact]
    public async Task Fixture_database_carries_the_fixture_marker()
    {
        await using var connection = await fixture.OpenAsync();
        await using var command = new SqlCommand(
            "SELECT CAST(value AS nvarchar(10)) FROM sys.extended_properties WHERE class = 0 AND name = N'oam.fixture';", connection);

        (await command.ExecuteScalarAsync()).Should().Be("1");
    }

    [SqlFact]
    public async Task Synthetic_schema_contains_every_hard_case()
    {
        await using var connection = await fixture.OpenAsync();
        await using var command = new SqlCommand(
            """
            SELECT
              (SELECT COUNT(*) FROM sys.tables WHERE name IN (N'Warehouse', N'Item', N'ItemAudit', N'Shipment')),
              (SELECT COUNT(*) FROM sys.views WHERE name = N'vw_ItemWithWarehouse'),
              (SELECT COUNT(*) FROM sys.procedures WHERE name IN (N'ItemsByIds', N'ItemTotalsWithTemp', N'ItemShapeByFlag')),
              (SELECT COUNT(*) FROM sys.triggers WHERE name = N'TR_Item_Audit' AND is_disabled = 0),
              (SELECT COUNT(*) FROM sys.table_types WHERE name = N'IntList'),
              (SELECT COUNT(*) FROM sys.columns WHERE name IN (N'Display Name', N'Region.Code'))
            """, connection);
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).Should().BeTrue();

        new[] { reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4), reader.GetInt32(5) }
            .Should().Equal(4, 1, 3, 1, 1, 3); // [Display Name] in Warehouse; [Region.Code] in Warehouse and the view
    }

    [SqlFact]
    public async Task Datetime2_values_round_trip_without_rounding()
    {
        await using var connection = await fixture.OpenAsync();
        await using var command = new SqlCommand("SELECT CreatedAt FROM dbo.Item WHERE Sku = @sku;", connection);
        command.Parameters.Add(new SqlParameter("@sku", System.Data.SqlDbType.VarChar, 20) { Value = "SKU-0001" });

        var value = (System.DateTime)(await command.ExecuteScalarAsync())!;

        value.Should().Be(new System.DateTime(2026, 1, 2, 3, 4, 5).AddTicks(1234567));
    }
}
