using System.Linq;
using FluentAssertions;
using Xunit;

namespace OpenAutoMapper.Sql.SqlServer.Generator.Tests;

/// <summary>Name resolution and parameter typing on SQL shapes beyond a single SELECT.</summary>
public sealed class BindingTests
{
    [Fact]
    public void A_correlated_subquery_sees_the_outer_table_without_ambiguity()
    {
        var run = Run("""
            [Sql("SELECT ItemId FROM dbo.Item WHERE EXISTS (SELECT 1 FROM dbo.Shipment AS s WHERE s.ItemId = Item.ItemId AND s.Quantity > @min);")]
            public static partial Task<IReadOnlyList<int>> M(ISqlSession s, int min, CancellationToken ct);
            """);

        Clean(run);
        Source(run).Should().Contain("(\"@min\", global::System.Data.SqlDbType.Int)");
    }

    [Fact]
    public void Subqueries_that_reuse_an_alias_each_bind_to_their_own_table()
    {
        var run = Run("""
            [Sql("SELECT ItemId FROM dbo.Item WHERE ItemId IN (SELECT x.ItemId FROM dbo.Shipment AS x WHERE x.ShipmentNo = @no) AND Sku IN (SELECT x.Sku FROM dbo.Item AS x WHERE x.Quantity = @q);")]
            public static partial Task<IReadOnlyList<int>> M(ISqlSession s, string no, short q, CancellationToken ct);
            """);

        Clean(run);
        Source(run).Should().Contain("(\"@no\", global::System.Data.SqlDbType.VarChar)").And.Contain("(\"@q\", global::System.Data.SqlDbType.SmallInt)");
    }

    [Fact]
    public void Set_columns_resolve_against_the_updated_table_only()
    {
        var run = Run("""
            [Sql("UPDATE s SET Quantity = @q FROM dbo.Shipment AS s JOIN dbo.Item AS i ON i.ItemId = s.ItemId WHERE i.Sku = @sku;")]
            public static partial Task<int> M(ISqlSession s, int q, string sku, CancellationToken ct);
            """);

        Clean(run);
        Source(run).Should().Contain("(\"@q\", global::System.Data.SqlDbType.Int)");
    }

    [Fact]
    public void Upsert_with_IF_ELSE_binds_both_branches_and_reports_a_row_count()
    {
        var run = Run("""
            [Sql("IF EXISTS (SELECT 1 FROM dbo.Shipment WHERE ShipmentNo = @no) BEGIN DECLARE @now datetime2 = SYSUTCDATETIME(); UPDATE dbo.Shipment SET Quantity = @quantity WHERE ShipmentNo = @no; END ELSE INSERT INTO dbo.Shipment (ShipmentNo, ItemId, Quantity) VALUES (@no, @itemId, @quantity);")]
            public static partial Task<int> M(ISqlSession s, string no, int itemId, int quantity, CancellationToken ct);
            """);

        Clean(run);
        Source(run).Should().Contain("SELECT @@ROWCOUNT;").And.Contain("SqlExecution.ScalarAsync<int>(");
    }

    [Fact]
    public void Merge_binds_its_actions_and_outputs_rows_with_action_pseudo_column()
    {
        var run = Run("""
            [Sql("MERGE dbo.Shipment AS t USING (SELECT @no AS ShipmentNo) AS src ON t.ShipmentNo = src.ShipmentNo WHEN MATCHED THEN UPDATE SET Quantity = @quantity WHEN NOT MATCHED THEN INSERT (ShipmentNo, ItemId, Quantity) VALUES (@no, @itemId, @quantity) OUTPUT $action AS MergeAction, INSERTED.ShipmentNo;")]
            public static partial Task<MergeResult?> M(ISqlSession s, string no, int itemId, int quantity, CancellationToken ct);
            """);

        Clean(run);
        Source(run).Should().Contain("(\"@no\", global::System.Data.SqlDbType.VarChar)");
    }

    [Fact]
    public void Named_procedure_arguments_are_not_parameters()
    {
        var run = Run("""
            [Sql("EXEC dbo.ItemTotals @itemId = @id;")]
            public static partial Task<IReadOnlyList<int>> M(ISqlSession s, [SqlParam("int")] int id, CancellationToken ct);
            """);

        Clean(run);
    }

    [Fact]
    public void Lists_of_nullable_scalars_compile()
    {
        var run = Run("""
            [Sql("SELECT ShippedOn FROM dbo.Item;")]
            public static partial Task<IReadOnlyList<DateOnly?>> Dates(ISqlSession s, CancellationToken ct);

            [Sql("SELECT Name FROM dbo.Item;")]
            public static partial Task<IReadOnlyList<string?>> Names(ISqlSession s, CancellationToken ct);
            """);

        Clean(run);
    }

    [Fact]
    public void Single_scalars_use_typed_reads()
    {
        var run = Run("""
            [Sql("SELECT ShippedOn FROM dbo.Item WHERE ItemId = @id;")]
            public static partial Task<DateOnly?> Shipped(ISqlSession s, int id, CancellationToken ct);

            [Sql("SELECT StockedAt FROM dbo.Item WHERE ItemId = @id;")]
            public static partial Task<TimeOnly?> Stocked(ISqlSession s, int id, CancellationToken ct);

            [Sql("SELECT Grade FROM dbo.Item WHERE ItemId = @id;")]
            public static partial Task<Grade> GradeOf(ISqlSession s, int id, CancellationToken ct);
            """);

        Clean(run);
        var all = string.Join("\n", run.GeneratedSources);
        all.Should().Contain("GetFieldValue<global::System.DateOnly>(0)").And.Contain("GetFieldValue<global::System.TimeOnly>(0)");
        all.Should().Contain("(global::Probe.Grade)__reader.GetByte(0)");
        all.Should().NotContain("ScalarAsync");
    }

    [Fact]
    public void Extension_methods_keep_this_and_instance_methods_keep_their_modifiers()
    {
        var run = Run("""
            [Sql("SELECT Sku FROM dbo.Item WHERE ItemId = @id;")]
            public static partial Task<string?> SkuOf(this ISqlSession s, int id, CancellationToken ct = default);
            """);

        Clean(run);
        Source(run).Should().Contain("public static partial global::System.Threading.Tasks.Task<string?> SkuOf(this global::OpenAutoMapper.Sql.ISqlSession s, int id, global::System.Threading.CancellationToken ct)");
    }

    [Fact]
    public void A_parameter_meeting_columns_of_different_types_asks_for_SqlParam()
    {
        var run = Run("""
            [Sql("SELECT ItemId FROM dbo.Item WHERE Sku = @v OR ItemId = @v;")]
            public static partial Task<IReadOnlyList<int>> M(ISqlSession s, string v, CancellationToken ct);
            """);

        run.Ids().Should().Equal("OMSQL017");
    }

    [Fact]
    public void Columns_of_one_string_type_and_different_lengths_take_the_longer()
    {
        var run = Run("""
            [Sql("SELECT i.ItemId FROM dbo.Item AS i JOIN dbo.Shipment AS s ON s.ItemId = i.ItemId WHERE i.Sku = @v OR s.ShipmentNo = @v;")]
            public static partial Task<IReadOnlyList<int>> M(ISqlSession s, string v, CancellationToken ct);
            """);

        Clean(run);
        Source(run).Should().Contain("SizeFor(v, 20, -1)", "varchar(20) holds every varchar(16) value too");
    }

    [Fact]
    public void Duplicate_result_columns_are_reported_not_left_to_the_compiler()
    {
        var run = Run("""
            [Sql("SELECT i.Name, w.[Display Name] AS Name FROM dbo.Item AS i JOIN dbo.Warehouse AS w ON w.WarehouseCode = i.WarehouseCode;")]
            public static partial Task<IReadOnlyList<NameRow>> M(ISqlSession s, CancellationToken ct);
            """);

        run.Ids().Should().Equal("OMSQL019");
        run.CompilationErrors.Where(d => !d.Id.StartsWith("OMSQL", System.StringComparison.Ordinal)).Should().BeEmpty();
    }

    [Fact]
    public void Temp_tables_created_in_the_batch_are_known_and_others_are_not_reported()
    {
        var run = Run("""
            [Sql("CREATE TABLE #ids (Id int NOT NULL); INSERT INTO #ids (Id) VALUES (@id); SELECT i.Sku FROM dbo.Item AS i JOIN #ids AS x ON x.Id = i.ItemId JOIN #elsewhere AS e ON e.Id = i.ItemId;")]
            public static partial Task<IReadOnlyList<string>> M(ISqlSession s, int id, CancellationToken ct);
            """);

        Clean(run);
        Source(run).Should().Contain("(\"@id\", global::System.Data.SqlDbType.Int)");
    }

    [Fact]
    public void Case_colliding_parameter_names_do_not_crash_the_generator()
    {
        var run = Run("""
            [Sql("SELECT ItemId FROM dbo.Item WHERE ItemId = @id;")]
            public static partial Task<IReadOnlyList<int>> M(ISqlSession s, int id, int Id, CancellationToken ct);
            """);

        run.Ids().Should().NotContain("OMSQL018");
    }

    // Integration of the OData sample (1.3.0): the same snake_case SQL binds on PostgreSQL and on SQL Server, as the
    // runtime and oam sql verify already matched it (SqlColumnNames).
    [Fact]
    public void Snake_case_columns_meet_members_ignoring_underscores()
    {
        var run = Run("""
            [Sql("SELECT ItemId AS item_id, Sku AS sku, Name AS display_name, CreatedAt AS created_at FROM dbo.Item;")]
            public static partial Task<IReadOnlyList<SnakeRow>> M(ISqlSession s, CancellationToken ct);
            """);

        Clean(run);
        Source(run).Should().Contain("ItemId = __reader.GetInt32(0)").And.Contain("DisplayName = ").And.Contain("CreatedAt = ");
    }

    [Fact]
    public void A_column_of_a_members_exact_name_wins_over_one_that_matches_only_ignoring_underscores()
    {
        var run = Run("""
            [Sql("SELECT ItemId AS Item_Id, ItemId FROM dbo.Item;")]
            public static partial Task<IReadOnlyList<TwinRow>> M(ISqlSession s, CancellationToken ct);
            """);

        Clean(run);
        Source(run).Should().Contain("Item_Id = __reader.GetInt32(0)").And.Contain("ItemId = __reader.GetInt32(1)");
    }

    [Fact]
    public void A_column_that_matches_two_members_only_ignoring_underscores_is_an_error()
    {
        var run = Run("""
            [Sql("SELECT ItemId AS item__id FROM dbo.Item;")]
            public static partial Task<IReadOnlyList<TwinRow>> M(ISqlSession s, CancellationToken ct);
            """);

        run.Ids().Should().Equal("OMSQL002");
        run.GeneratorDiagnostics.Single().GetMessage(System.Globalization.CultureInfo.InvariantCulture).Should().Contain("'item__id' matches members ItemId and Item_Id");
        run.CompilationErrors.Where(d => !d.Id.StartsWith("OMSQL", System.StringComparison.Ordinal)).Should().BeEmpty();
    }

    [Fact]
    public void A_member_left_unbound_is_still_reported_when_a_column_matches_it_only_ignoring_underscores()
    {
        // ItemId binds to ItemId by its exact name; Item_Id would otherwise stay at its default without a word.
        var run = Run("""
            [Sql("SELECT ItemId FROM dbo.Item;")]
            public static partial Task<IReadOnlyList<TwinRow>> M(ISqlSession s, CancellationToken ct);
            """);

        run.Ids().Should().Equal("OMSQL011");
        run.GeneratorDiagnostics.Single().GetMessage(System.Globalization.CultureInfo.InvariantCulture).Should().Contain("Item_Id");
    }

    [Fact]
    public void Two_columns_that_meet_one_member_are_a_duplicate()
    {
        var run = Run("""
            [Sql("SELECT ItemId, Sku AS item_id FROM dbo.Item;")]
            public static partial Task<IReadOnlyList<IdRow>> M(ISqlSession s, CancellationToken ct);
            """);

        run.Ids().Should().Equal("OMSQL019");
        run.CompilationErrors.Where(d => !d.Id.StartsWith("OMSQL", System.StringComparison.Ordinal)).Should().BeEmpty();
    }

    [Fact]
    public void A_snake_case_base_query_binds_its_columns_to_the_members_they_fill()
    {
        var run = Run("""
            [Sql("SELECT i.ItemId AS item_id, i.Name AS display_name, i.CreatedAt AS created_at, i.Sku AS sku FROM dbo.Item AS i WHERE i.WarehouseCode = @warehouse")]
            public static partial SqlSource<SnakeRow> Items(OpenAutoMapper.Sql.SqlServer.SqlServerSession session, string warehouse);
            """);

        Clean(run);
        Source(run).Should()
            .Contain("SqlSourceColumn(@\"ItemId\", @\"item_id\", @\"int\", false)")
            .And.Contain("SqlSourceColumn(@\"DisplayName\", @\"display_name\", @\"nvarchar(200)\", true)")
            .And.Contain("SqlSourceColumn(@\"CreatedAt\", @\"created_at\", @\"datetime2(7)\", false)");
    }

    private static GeneratorRun Run(string members) => GeneratorHarness.Run(GeneratorHarness.Metadata, GeneratorHarness.Usings + $$"""

        namespace Probe;

        public enum Grade : byte { None = 0, A = 1, B = 2 }

        public sealed class NameRow
        {
            public string? Name { get; set; }
        }

        public sealed class MergeResult
        {
            public string MergeAction { get; set; } = "";
            public string ShipmentNo { get; set; } = "";
        }

        public sealed class SnakeRow
        {
            public int ItemId { get; set; }
            public string Sku { get; set; } = "";
            public string? DisplayName { get; set; }
            public DateTime CreatedAt { get; set; }
        }

        public sealed class TwinRow
        {
            public int ItemId { get; set; }
            public int Item_Id { get; set; }
        }

        public sealed class IdRow
        {
            public int ItemId { get; set; }
        }

        public static partial class Q
        {
            {{members}}
        }
        """);

    private static void Clean(GeneratorRun run)
    {
        run.GeneratorDiagnostics.Should().BeEmpty();
        run.CompilationErrors.Should().BeEmpty();
        run.GeneratedCodeWarnings.Should().BeEmpty();
    }

    private static string Source(GeneratorRun run) => run.GeneratedSources.Single();
}
