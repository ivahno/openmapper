using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using OpenAutoMapper.Sql.IntegrationTests.Data;
using OpenAutoMapper.Sql.IntegrationTests.Fixture;
using OpenAutoMapper.Sql.SqlServer;
using Xunit;
using Xunit.Abstractions;

namespace OpenAutoMapper.Sql.IntegrationTests;

/// <summary>Lists sent as one JSON array and read through OPENJSON(@p) WITH (…) (1.4.0 S5), against SQL Server.</summary>
[Collection(SqlServerGroup.Name)]
[Trait("Category", "SqlIntegration")]
public sealed class JsonParameterTests(SqlServerFixture fixture, ITestOutputHelper output)
{
    private static readonly CancellationToken _ct = CancellationToken.None;

    [SqlFact]
    public async Task Five_thousand_strings_find_their_rows_and_the_indexed_varchar_column_is_not_converted()
    {
        await using var connection = await fixture.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var session = new SqlServerSession(connection, transaction);
        var created = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Unspecified);
        var items = Enumerable.Range(1, 20_000).Select(i => new NewItem($"J-{i:D6}", null, "WH-NORTH", 1m, created, null, null, null)).ToList();
        (await session.AddItemsAsync(items, _ct)).Should().Be(20_000);

        // Half of them exist, the other half don't.
        var skus = Enumerable.Range(1, 2_500).Select(i => $"J-{i * 7:D6}").Concat(Enumerable.Range(1, 2_500).Select(i => $"X-{i:D6}")).ToList();
        var found = await session.ItemsBySkusAsync(skus, _ct);
        found.Select(r => r.Sku).Should().BeEquivalentTo(Enumerable.Range(1, 2_500).Select(i => $"J-{i * 7:D6}"));
        found.Select(r => r.ItemId).Should().BeInAscendingOrder();

        // The cached plan of the generated statement: the Sku index is used, and nothing converts the Sku column.
        var plan = await PlanAsync(session, "OPENJSON(@skus) WITH (value varchar(8000)");
        output.WriteLine("generated: " + Excerpt(plan));
        plan.Should().MatchRegex("PhysicalOp=\"Index Seek\"[^>]*>.*Index=\"\\[IX_Item_Sku\\]\"", "the Sku index is sought")
            .And.NotMatchRegex("CONVERT_IMPLICIT\\([^)]*\\[Sku\\]", "the Sku column isn't converted (only the parameter, to nvarchar(max))")
            .And.NotContain("PlanAffectingConvert");

        // The control: the same statement with nvarchar in WITH (which the generator refuses, OMSQL017) converts Sku.
        await using (var control = new SqlCommand("SELECT i.ItemId, i.Sku FROM dbo.Item AS i WHERE i.Sku IN (SELECT value FROM OPENJSON(@skus) WITH (value nvarchar(20) '$')) ORDER BY i.ItemId;", connection, transaction))
        {
            control.Parameters.Add(SqlServerParameters.Json("@skus", SqlJson.Array(skus, static (w, v) => w.WriteStringValue(v), "skus")));
            await using var reader = await control.ExecuteReaderAsync(_ct);
            while (await reader.ReadAsync(_ct))
            {
            }
        }

        var controlPlan = await PlanAsync(session, "OPENJSON(@skus) WITH (value nvarchar(20)");

        // A value longer than the column matches nothing (OPENJSON would cut it to an equal WITH length: OMSQL017).
        (await session.ItemsBySkusAsync(["J-000007" + new string('X', 20)], _ct)).Should().BeEmpty();
        output.WriteLine("control: " + Excerpt(controlPlan));
        controlPlan.Should().MatchRegex("CONVERT_IMPLICIT\\(nvarchar\\(20\\),[^)]*\\[Sku\\]", "the control shows what the check looks for");
        await transaction.RollbackAsync();
    }

    [SqlFact]
    public async Task A_thousand_rows_insert_in_one_statement_inside_a_transaction_that_rolls_back_on_a_later_failure()
    {
        await using var connection = await fixture.OpenAsync();
        var before = await CountShipmentsAsync(new SqlServerSession(connection));
        await using (var transaction = (SqlTransaction)await connection.BeginTransactionAsync())
        {
            var session = new SqlServerSession(connection, transaction);
            var rows = Enumerable.Range(1, 1_000).Select(i => new NewShipment($"JS-{i:D6}", 1, i)).ToList();
            (await session.AddShipmentsAsync(rows, _ct)).Should().Be(1_000);
            (await CountShipmentsAsync(session)).Should().Be(before + 1_000);
            (await session.AddShipmentsAsync([], _ct)).Should().Be(0, "an empty list is []");

            var failure = await Assert.ThrowsAsync<SqlException>(() => session.AddShipmentsAsync([new NewShipment("JS-000001", 1, 1)], _ct));
            failure.Number.Should().Be(2627, "the later statement violates the primary key");
            var tooLong = await Assert.ThrowsAsync<SqlException>(() => session.AddShipmentsAsync([new NewShipment("JS-" + new string('9', 30), 1, 1)], _ct));
            tooLong.Number.Should().Be(2628, "a value longer than the column fails, not inserted cut to fit");
            await transaction.RollbackAsync();
        }

        (await CountShipmentsAsync(new SqlServerSession(connection))).Should().Be(before, "the transaction rolled the 1,000 rows back");
        await Assert.ThrowsAsync<ArgumentNullException>(() => new SqlServerSession(connection).AddShipmentsAsync(null!, _ct));
    }

    [SqlFact]
    public async Task Values_round_trip_through_the_JSON()
    {
        await using var connection = await fixture.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var session = new SqlServerSession(connection, transaction);
        var at = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc).AddTicks(1234567);
        var updated = new DateTime(2026, 6, 30, 23, 59, 58, 120, DateTimeKind.Local);
        var id = Guid.Parse("b4f1c8de-0000-4000-8000-0000000000ff");
        var rows = new List<NewItem>
        {
            new("JV-1", "O'Brien \\ \"q\" é中", "WH-NORTH", 9999999999.99m, at, updated, new DateOnly(2026, 12, 31), id),
            new("JV-2", null, "WH-NORTH", 0.01m, at, null, null, null),
        };
        (await session.AddItemsAsync(rows, _ct)).Should().Be(2);

        var first = await session.ItemBySkuAsync("JV-1", _ct);
        first!.Name.Should().Be("O'Brien \\ \"q\" é中");
        first.Price.Should().Be(9999999999.99m);
        first.CreatedAt.Should().Be(new DateTime(at.Ticks), "the stored value, its Kind not applied");
        first.ShippedOn.Should().Be(new DateOnly(2026, 12, 31));
        first.ExternalId.Should().Be(id);
        var second = await session.ItemBySkuAsync("JV-2", _ct);
        second!.Name.Should().BeNull();
        second.Price.Should().Be(0.01m);
        second.ShippedOn.Should().BeNull();
        second.ExternalId.Should().BeNull();

        await using var command = new SqlCommand("SELECT UpdatedAt FROM dbo.Item WHERE Sku = 'JV-1';", connection, transaction);
        ((DateTime)(await command.ExecuteScalarAsync(_ct))!).Should().Be(new DateTime(updated.Ticks), "a datetime column takes the value to the millisecond");
        await transaction.RollbackAsync();
    }

    /// <summary>The plan's operators on Item and its conversions, for the log.</summary>
    private static string Excerpt(string plan) =>
        string.Join(" | ", System.Text.RegularExpressions.Regex.Matches(plan, "PhysicalOp=\"[^\"]+\"|Index=\"[^\"]+\"|<RangeExpressions><ScalarOperator ScalarString=\"[^\"]+\"|CONVERT_IMPLICIT\\([^)]*\\)[^\"]*")
            .Select(m => m.Value));

    private static async Task<int> CountShipmentsAsync(SqlServerSession session)
    {
        await using var command = session.CreateCommand("SELECT COUNT(*) FROM dbo.Shipment;");
        return (int)(await command.ExecuteScalarAsync(_ct))!;
    }

    /// <summary>The cached plan of the statement whose text holds <paramref name="marker"/>.</summary>
    private static async Task<string> PlanAsync(SqlServerSession session, string marker)
    {
        await using var command = session.CreateCommand(
            "SELECT TOP (1) CAST(qp.query_plan AS nvarchar(max)) FROM sys.dm_exec_query_stats AS qs CROSS APPLY sys.dm_exec_sql_text(qs.sql_handle) AS st "
            + "CROSS APPLY sys.dm_exec_query_plan(qs.plan_handle) AS qp WHERE st.text LIKE @marker AND st.text NOT LIKE '%dm_exec_query_stats%' ORDER BY qs.last_execution_time DESC;");
        command.Parameters.Add(new SqlParameter("@marker", System.Data.SqlDbType.NVarChar, 400) { Value = "%" + marker.Replace("[", "[[]", StringComparison.Ordinal) + "%" });
        var plan = await command.ExecuteScalarAsync(_ct) as string;
        plan.Should().NotBeNull($"the plan of the statement with '{marker}' is cached");
        return plan!;
    }
}
