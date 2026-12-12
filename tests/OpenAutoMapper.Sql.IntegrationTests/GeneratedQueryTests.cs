using System;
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

/// <summary>Methods written by the merged SQL Server generator, against a real SQL Server (OM4).</summary>
[Collection(SqlServerGroup.Name)]
[Trait("Category", "SqlIntegration")]
public sealed class GeneratedQueryTests(SqlServerFixture fixture)
{
    private static readonly CancellationToken _ct = CancellationToken.None;

    [SqlFact]
    public async Task A_row_maps_every_column_type_and_null()
    {
        await using var connection = await fixture.OpenAsync();
        var session = new SqlServerSession(connection);

        var kettle = await session.ItemBySkuAsync("SKU-0001", _ct);
        var bare = await session.ItemBySkuAsync("SKU-0002", _ct);
        var missing = await session.ItemBySkuAsync("SKU-9999", _ct);

        kettle.Should().NotBeNull();
        kettle!.Name.Should().Be("Kettle");
        kettle.Price.Should().Be(24.50m);
        kettle.Weight.Should().Be(1.250m);
        kettle.CreatedAt.Should().Be(new DateTime(2026, 1, 2, 3, 4, 5).AddTicks(1234567));
        kettle.ShippedOn.Should().Be(new DateOnly(2026, 1, 3));
        kettle.SyncedAt.Should().Be(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(1)).AddTicks(1234567));
        kettle.IsActive.Should().BeTrue();
        kettle.ExternalId.Should().Be(Guid.Parse("a3f1c8de-0000-4000-8000-000000000001"));
        kettle.RV.Should().HaveCount(8);
        bare!.Name.Should().BeNull();
        bare.Weight.Should().BeNull();
        bare.ShippedOn.Should().BeNull();
        missing.Should().BeNull();
    }

    [SqlFact]
    public async Task An_entity_shaped_as_EF_Core_scaffolds_it_reads_with_its_navigations_left_as_initialized()
    {
        await using var connection = await fixture.OpenAsync();
        var session = new SqlServerSession(connection);

        var kettle = await session.ItemEntityBySkuAsync("SKU-0001", _ct);
        var shipments = await session.ShipmentEntitiesAsync(_ct);

        kettle.Should().NotBeNull();
        kettle!.ItemId.Should().BePositive();
        kettle.Sku.Should().Be("SKU-0001");
        kettle.Name.Should().Be("Kettle");
        kettle.Price.Should().Be(24.50m);
        kettle.Shipments.Should().BeEmpty().And.BeOfType<System.Collections.Generic.List<ShipmentEntity>>("its initializer ran");
        kettle.WarehouseCodeNavigation.Should().BeNull("a reference navigation binds to no column");
        shipments.Should().NotBeEmpty().And.OnlyContain(s => s.ShipmentNo.Length > 0 && s.ItemId > 0 && s.Item == null);
    }

    [SqlFact]
    public async Task Lists_page_through_an_outer_join_and_views_with_spaced_and_dotted_names()
    {
        await using var connection = await fixture.OpenAsync();
        var session = new SqlServerSession(connection);

        var page = await session.ItemPageAsync(0, 10, _ct);
        var second = await session.ItemPageAsync(1, 1, _ct);
        var place = await session.ItemPlaceAsync("SKU-0002", _ct);

        page.Select(p => p.Sku).Should().Equal("SKU-0001", "SKU-0002");
        page[0].WarehouseName.Should().Be("North hub");
        second.Should().ContainSingle().Which.Sku.Should().Be("SKU-0002");
        place.Should().Be(new ItemPlace("SKU-0002", "Süd – Lager", "SOU"));
    }

    [SqlFact]
    public async Task Scalars_lists_of_scalars_and_row_counts()
    {
        await using var connection = await fixture.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var session = new SqlServerSession(connection, transaction);

        (await session.CountItemsAsync(true, _ct)).Should().Be(1);
        (await session.ShippedOnAsync(1, _ct)).Should().Be(new DateOnly(2026, 1, 3));
        (await session.ShippedOnAsync(2, _ct)).Should().BeNull();
        (await session.SkusSinceAsync(new DateTime(2026, 2, 1), _ct)).Should().Equal("SKU-0002");
        (await session.TouchWarehousesAsync("WH-%", _ct)).Should().Be(2, "the row count survives SET NOCOUNT ON");

        await transaction.RollbackAsync();
    }

    [SqlFact]
    public async Task Compare_and_set_through_OUTPUT_returns_the_new_version_or_null()
    {
        await using var connection = await fixture.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var session = new SqlServerSession(connection, transaction);

        var current = await session.ShipmentVersionAsync("SHP-2026-000001", _ct);
        var fresh = await session.SetQuantityAsync("SHP-2026-000001", 5, current!, _ct);
        var stale = await session.SetQuantityAsync("SHP-2026-000001", 6, current!, _ct);

        fresh.Should().NotBeNull().And.HaveCount(8).And.NotEqual(current);
        stale.Should().BeNull();
        await transaction.RollbackAsync();
    }

    [SqlFact]
    public async Task A_procedure_with_a_table_valued_parameter_maps_by_column_name()
    {
        await using var connection = await fixture.OpenAsync();
        var session = new SqlServerSession(connection);

        var some = await session.ItemsByIdsAsync([2, 1, 99], _ct);
        var none = await session.ItemsByIdsAsync([], _ct);

        some.OrderBy(r => r.ItemId).Should().Equal(new IdSku(1, "SKU-0001"), new IdSku(2, "SKU-0002"));
        none.Should().BeEmpty();
    }

    [SqlFact]
    public async Task Upsert_with_IF_ELSE_reports_the_rows_of_the_branch_that_ran()
    {
        await using var connection = await fixture.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var session = new SqlServerSession(connection, transaction);

        var updated = await session.UpsertShipmentAsync("SHP-2026-000001", 1, 7, _ct);
        var inserted = await session.UpsertShipmentAsync("SHP-2026-000002", 1, 2, _ct);

        updated.Should().Be(1);
        inserted.Should().Be(1);
        await transaction.RollbackAsync();
    }

    [SqlFact]
    public async Task Merge_outputs_its_action()
    {
        await using var connection = await fixture.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var session = new SqlServerSession(connection, transaction);

        var update = await session.MergeShipmentAsync("SHP-2026-000001", 1, 4, _ct);
        var insert = await session.MergeShipmentAsync("SHP-2026-000003", 2, 1, _ct);

        update!.MergeAction.Should().Be("UPDATE");
        insert!.MergeAction.Should().Be("INSERT");
        insert.ShipmentNo.Should().Be("SHP-2026-000003");
        await transaction.RollbackAsync();
    }

    [SqlFact]
    public async Task An_over_long_value_neither_matches_its_truncated_prefix_nor_inserts_truncated()
    {
        await using var connection = await fixture.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var session = new SqlServerSession(connection, transaction);
        const string Twenty = "SKU-TWENTY-CHARS-001";
        await session.AddItemAsync(Twenty, "WH-NORTH", 1m, new DateTime(2026, 3, 1), true, _ct);

        var exact = await session.ItemBySkuAsync(Twenty, _ct);
        var longer = await session.ItemBySkuAsync(Twenty + "-EXTRA", _ct);
        var insert = async () => await session.AddItemAsync(Twenty + "-EXTRA", "WH-NORTH", 1m, new DateTime(2026, 3, 1), true, _ct);

        exact.Should().NotBeNull();
        longer.Should().BeNull("SqlClient would send only the first 20 characters if the size were fixed at 20");
        (await insert.Should().ThrowAsync<SqlException>()).Which.Number.Should().BeOneOf(2628, 8152);
        await transaction.RollbackAsync();
    }

    [SqlFact]
    public async Task LIKE_on_a_char_column_matches_a_short_pattern()
    {
        await using var connection = await fixture.OpenAsync();
        var session = new SqlServerSession(connection);

        (await session.SkusInRegionAsync("N%", _ct)).Should().Equal("SKU-0001");
        (await session.SkusInRegionAsync("%O%", _ct)).Should().Equal("SKU-0001", "SKU-0002");

        // Control: the column's own type, char(3), pads the pattern to "N% ", and the trailing blank must match.
        var padded = session.CreateCommand("SELECT Sku FROM dbo.vw_ItemWithWarehouse WHERE [Region.Code] LIKE @pattern;");
        padded.Parameters.Add(SqlServerParameters.Char("@pattern", "N%", 3));
        (await SqlExecution.QueryListAsync(padded, r => r.GetString(0), _ct)).Should().BeEmpty();
    }

    [SqlFact]
    public async Task An_inline_table_valued_parameter_joins()
    {
        await using var connection = await fixture.OpenAsync();
        var session = new SqlServerSession(connection);

        (await session.ItemsInAsync([2, 99], _ct)).Should().Equal(new IdSku(2, "SKU-0002"));
    }

    [SqlFact]
    public async Task Date_time_offset_guid_and_time_parameters_round_trip()
    {
        await using var connection = await fixture.OpenAsync();
        var session = new SqlServerSession(connection);

        var sku = await session.SkuByTimesAsync(
            new DateOnly(2026, 1, 3),
            new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(1)).AddTicks(1234567),
            Guid.Parse("a3f1c8de-0000-4000-8000-000000000001"),
            new TimeOnly(3, 4),
            _ct);

        sku.Should().Be("SKU-0001");
    }

    [SqlFact]
    public async Task Compare_and_set_works_on_a_table_with_a_trigger()
    {
        await using var connection = await fixture.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var session = new SqlServerSession(connection, transaction);
        var audits = await session.AuditCountAsync(1, _ct);

        var current = await session.ItemVersionAsync(1, _ct);
        var fresh = await session.SetPriceAsync(25.00m, 1, current!, _ct);
        var stale = await session.SetPriceAsync(26.00m, 1, current!, _ct);

        fresh.Should().NotBeNull().And.HaveCount(8).And.NotEqual(current);
        stale.Should().BeNull();
        (await session.AuditCountAsync(1, _ct)).Should().Be(audits + 1, "the trigger ran for the one update that matched");

        // Control: the same statement with a plain OUTPUT clause fails on this table.
        var plain = session.CreateCommand("UPDATE dbo.Item SET Price = Price OUTPUT INSERTED.RV WHERE ItemId = 1;");
        var run = async () => await SqlExecution.ScalarAsync<byte[]>(plain, _ct);
        (await run.Should().ThrowAsync<SqlException>()).Which.Number.Should().Be(334);
        await transaction.RollbackAsync();
    }

    [SqlFact]
    public async Task OUTPUT_keeps_the_characters_of_a_column_in_another_collation()
    {
        await using var connection = await fixture.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var session = new SqlServerSession(connection, transaction);

        (await session.TouchLabelAsync(1, _ct)).Should().Be("Привет");
        await transaction.RollbackAsync();
    }

    [SqlFact]
    public async Task Insert_returns_the_new_identity_through_OUTPUT()
    {
        await using var connection = await fixture.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var session = new SqlServerSession(connection, transaction);

        var first = await session.AddLabelAsync("one", _ct);
        var second = await session.AddLabelAsync("two", _ct);

        first.Should().BeGreaterThan(1);
        second.Should().Be(first + 1);
        await transaction.RollbackAsync();
    }

    [SqlFact]
    public async Task SQL_Server_describes_each_rewritten_batch_as_the_registry_records_it()
    {
        // What OM4b's schema check will rely on: describe the SQL that is sent, compare with the registry.
        await using var connection = await fixture.OpenAsync();
        var rewritten = typeof(Queries).Assembly.GetCustomAttributes(typeof(SqlQueryAttribute), false).Cast<SqlQueryAttribute>()
            .Where(q => q.Sql.Contains("@__oam_output", StringComparison.Ordinal)).ToList();
        rewritten.Should().HaveCountGreaterThan(3);

        foreach (var query in rewritten)
        {
            await using var describe = connection.CreateCommand();
            describe.CommandText = "EXEC sys.sp_describe_first_result_set @tsql = @sql, @params = @params;";
            describe.Parameters.Add(SqlServerParameters.NVarChar("@sql", query.Sql, -1));
            describe.Parameters.Add(SqlServerParameters.NVarChar("@params", string.Join(", ", query.ParameterNames.Select((n, i) => n + " " + query.ParameterTypes[i] + (query.ParameterIsTable[i] ? " READONLY" : ""))), -1));
            var described = await SqlExecution.QueryListAsync(describe, r => (Name: r.GetString(r.GetOrdinal("name")), Type: r.GetString(r.GetOrdinal("system_type_name"))), _ct);

            described.Select(d => d.Name).Should().Equal(query.ColumnNames, query.Name);
            described.Select(d => d.Type.Replace(" ", "", StringComparison.Ordinal)).Should().Equal(query.ColumnTypes, query.Name);
        }
    }

    [SqlFact]
    public async Task A_reader_maps_SQL_built_at_runtime_and_reports_a_missing_column()
    {
        await using var connection = await fixture.OpenAsync();
        var session = new SqlServerSession(connection);
        var filter = "WHERE i.IsActive = 1";

        var command = session.CreateCommand($"SELECT i.Sku, i.ItemId FROM dbo.Item AS i {filter} ORDER BY i.ItemId;");
        var rows = await Queries.ReadIdSkusAsync(command, _ct);
        var broken = async () => await Queries.ReadIdSkusAsync(session.CreateCommand("SELECT ItemId FROM dbo.Item;"), _ct);

        rows.Should().Equal(new IdSku(1, "SKU-0001"));
        (await broken.Should().ThrowAsync<ShapeMismatchException>()).Which.Message.Should().Contain("Sku");
    }

    [SqlFact]
    public async Task What_resets_ROWCOUNT_before_the_appended_SELECT()
    {
        // Why the generator accepts Task<int> only when DML runs last (OMSQL002 otherwise).
        await using var connection = await fixture.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        var session = new SqlServerSession(connection, transaction);
        const string Update = "UPDATE dbo.Shipment SET Quantity = Quantity WHERE ShipmentNo = 'SHP-2026-000001';";

        var plain = await SqlServerExecution.RowCountAsync(session.CreateCommand(Update), _ct);
        var afterPrint = await SqlServerExecution.RowCountAsync(session.CreateCommand(Update + " PRINT 'x';"), _ct);
        var afterTry = await SqlServerExecution.RowCountAsync(session.CreateCommand("BEGIN TRY " + Update + " END TRY BEGIN CATCH THROW; END CATCH"), _ct);

        plain.Should().Be(1);
        afterPrint.Should().Be(0);
        afterTry.Should().Be(0);
        await transaction.RollbackAsync();
    }

    [SqlFact]
    public async Task Every_generated_query_is_in_the_assembly_registry()
    {
        await Task.CompletedTask;
        var registry = typeof(Queries).Assembly.GetCustomAttributes(typeof(SqlQueryAttribute), false).Cast<SqlQueryAttribute>().ToList();

        registry.Should().HaveCount(34, "every [Sql] method, SqlSource<T> ones included, and no [SqlReader]");
        var bySku = registry.Single(q => q.Name == "OpenAutoMapper.Sql.IntegrationTests.Data.Queries.ItemBySkuAsync");
        bySku.Returns.Should().Be("row");
        bySku.ParameterNames.Should().Equal("@sku");
        bySku.ParameterTypes.Should().Equal("varchar(20)");
        bySku.ParameterIsTable.Should().Equal(false);
        bySku.ColumnNames.Should().Equal("ItemId", "Sku", "Name", "Price", "Weight", "CreatedAt", "ShippedOn", "SyncedAt", "IsActive", "ExternalId", "RV");
        bySku.ColumnTypes.Should().Equal("int", "varchar(20)", "nvarchar(200)", "decimal(12,2)", "decimal(9,3)", "datetime2(7)", "date", "datetimeoffset(7)", "bit", "uniqueidentifier", "rowversion");
        bySku.ColumnTargets.Should().Equal("Int32", "String", "String?", "Decimal", "Decimal?", "DateTime", "DateOnly?", "DateTimeOffset?", "Boolean", "Guid?", "Bytes");
        registry.Single(q => q.Name.EndsWith(".TouchWarehousesAsync", StringComparison.Ordinal)).Returns.Should().Be("rowcount");
    }
}
