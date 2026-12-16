using System.Linq;
using FluentAssertions;
using Xunit;

namespace OpenAutoMapper.Sql.SqlServer.Generator.Tests;

public sealed class GeneratedCodeTests
{
    private const string Queries = GeneratorHarness.Usings + """

        namespace Shop.Data;

        public sealed class ItemRow
        {
            public int ItemId { get; set; }
            public string Sku { get; set; } = "";
            public string? Name { get; set; }
            public decimal Price { get; set; }
            public DateOnly? ShippedOn { get; set; }
            public bool IsActive { get; set; }

            [SqlIgnore]
            public string Note { get; set; } = "";
        }

        public sealed record ItemWithWarehouse(int ItemId, string Sku, string? WarehouseName);

        public static partial class ItemQueries
        {
            [Sql("SELECT ItemId, Sku, Name, Price, ShippedOn, IsActive FROM dbo.Item WHERE Sku = @sku;")]
            public static partial Task<ItemRow?> BySkuAsync(ISqlSession session, string sku, CancellationToken cancellationToken);

            [Sql("SELECT i.ItemId, i.Sku, w.[Display Name] AS WarehouseName FROM dbo.Item AS i LEFT JOIN dbo.Warehouse AS w ON w.WarehouseCode = i.WarehouseCode WHERE i.Price >= @minPrice ORDER BY i.ItemId OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;")]
            public static partial Task<IReadOnlyList<ItemWithWarehouse>> PageAsync(ISqlSession session, decimal minPrice, int skip, int take, CancellationToken cancellationToken);

            [Sql("SELECT COUNT(*) FROM dbo.Item WHERE IsActive = @active;")]
            public static partial Task<int> CountAsync(ISqlSession session, bool active, CancellationToken cancellationToken);

            [Sql("SELECT Sku FROM dbo.Item WHERE CreatedAt >= @since;")]
            public static partial Task<IReadOnlyList<string>> SkusSinceAsync(ISqlSession session, DateTime since, CancellationToken cancellationToken);

            [Sql("SET NOCOUNT ON; UPDATE dbo.Item SET Name = @name WHERE ItemId = @id;")]
            public static partial Task<int> RenameAsync(ISqlSession session, int id, string? name, CancellationToken cancellationToken);

            [Sql("DELETE FROM dbo.Item WHERE ItemId = @id;")]
            public static partial Task DeleteAsync(ISqlSession session, int id, CancellationToken cancellationToken);

            [Sql("UPDATE dbo.Shipment SET Quantity = @quantity OUTPUT INSERTED.RV WHERE ShipmentNo = @no AND RV = @rv;")]
            public static partial Task<byte[]?> SetQuantityAsync(ISqlSession session, string no, int quantity, byte[] rv, CancellationToken cancellationToken);

            [Sql("EXEC dbo.ItemsByIds @ids;")]
            public static partial Task<IReadOnlyList<ItemRow>> ByIdsAsync(ISqlSession session, [SqlParam("dbo.IntList", IsTableType = true)] IEnumerable<int> ids, CancellationToken cancellationToken);

            [Sql("INSERT INTO dbo.Shipment (ShipmentNo, ItemId, Quantity) VALUES (@no, @itemId, @quantity);")]
            public static partial Task AddShipmentAsync(OpenAutoMapper.Sql.SqlServer.SqlServerSession session, string no, int itemId, int quantity, CancellationToken cancellationToken);
        }
        """;

    [Fact]
    public void Every_method_shape_generates_code_that_compiles_without_warnings()
    {
        var run = GeneratorHarness.Run(GeneratorHarness.Metadata, Queries);

        run.GeneratorDiagnostics.Should().BeEmpty();
        run.CompilationErrors.Should().BeEmpty();
        run.GeneratedCodeWarnings.Should().BeEmpty();
        run.GeneratedSources.Should().HaveCount(9);
    }

    [Fact]
    public void Parameters_take_the_exact_type_of_the_column_they_meet()
    {
        var source = Generated("BySkuAsync");

        source.Should().Contain("new global::Microsoft.Data.SqlClient.SqlParameter(\"@sku\", global::System.Data.SqlDbType.VarChar) { Size = global::OpenAutoMapper.Sql.SqlServer.SqlServerParameters.SizeFor(sku, 20, -1), Value = (object?)sku ?? global::System.DBNull.Value }");
    }

    [Fact]
    public void Decimal_parameters_carry_precision_and_scale_and_paging_parameters_are_int()
    {
        var source = Generated("PageAsync");

        source.Should().Contain("SqlDbType.Decimal) { Precision = 12, Scale = 2, Value = minPrice }");
        source.Should().Contain("(\"@skip\", global::System.Data.SqlDbType.Int) { Value = skip }");
        source.Should().Contain("(\"@take\", global::System.Data.SqlDbType.Int) { Value = take }");
    }

    [Fact]
    public void Rows_are_read_by_compile_time_ordinals_with_shape_verification()
    {
        var source = Generated("BySkuAsync");

        source.Should().Contain("new string[] { @\"ItemId\", @\"Sku\", @\"Name\", @\"Price\", @\"ShippedOn\", @\"IsActive\" }");
        source.Should().Contain("Name = __reader.IsDBNull(2) ? null : __reader.GetString(2)");
        source.Should().Contain("ShippedOn = __reader.IsDBNull(4) ? null : __reader.GetFieldValue<global::System.DateOnly>(4)");
        source.Should().NotContain("Note =", "[SqlIgnore] members are not mapped");
    }

    [Fact]
    public void Positional_records_are_built_through_their_constructor_and_outer_joined_columns_are_nullable()
    {
        var source = Generated("PageAsync");

        source.Should().Contain("new global::Shop.Data.ItemWithWarehouse(__reader.GetInt32(0), __reader.GetString(1), __reader.IsDBNull(2) ? null : __reader.GetString(2))");
    }

    [Fact]
    public void Data_modification_returning_int_reports_the_row_count()
    {
        Generated("RenameAsync").Should().Contain("SELECT @@ROWCOUNT;").And.Contain("SqlExecution.ScalarAsync<int>(");
        Generated("DeleteAsync").Should().Contain("SqlExecution.ExecuteAsync(");
        Generated("AddShipmentAsync").Should().Contain("(\"@no\", global::System.Data.SqlDbType.VarChar) { Size = global::OpenAutoMapper.Sql.SqlServer.SqlServerParameters.SizeFor(no, 16, -1),");
    }

    [Fact]
    public void Table_valued_parameters_use_the_declared_table_type()
    {
        var source = Generated("ByIdsAsync");

        source.Should().Contain("SqlServerParameters.StructuredInts(\"@ids\", \"dbo.IntList\", ids)");
    }

    [Fact]
    public void Every_query_is_registered_for_the_schema_check_and_the_cli()
    {
        var source = Generated("BySkuAsync");

        source.Should().Contain("[assembly: global::OpenAutoMapper.Sql.SqlQueryAttribute(@\"Shop.Data.ItemQueries.BySkuAsync\", @\"SELECT ItemId, Sku, Name, Price, ShippedOn, IsActive FROM dbo.Item WHERE Sku = @sku;\", Returns = \"row\", ParameterNames = new string[] { @\"@sku\" }, ParameterTypes = new string[] { @\"varchar(20)\" }, ParameterIsTable = new bool[] { false }, ParameterIsExplicit = new bool[] { false }, ColumnNames = new string[] { @\"ItemId\", @\"Sku\", @\"Name\", @\"Price\", @\"ShippedOn\", @\"IsActive\" }, ColumnTypes = new string[] { @\"int\", @\"varchar(20)\", @\"nvarchar(200)\", @\"decimal(12,2)\", @\"date\", @\"bit\" }, ColumnTargets = new string[] { @\"Int32\", @\"String\", @\"String?\", @\"Decimal\", @\"DateOnly?\", @\"Boolean\" }, ColumnNullability = new string[] { @\"not null\", @\"not null\", @\"null\", @\"not null\", @\"null\", @\"not null\" })]");
    }

    [Fact]
    public void Metadata_from_a_referenced_project_is_used()
    {
        var models = GeneratorHarness.CreateCompilation([GeneratorHarness.Metadata], [], "Models");
        using var image = new System.IO.MemoryStream();
        models.Emit(image).Success.Should().BeTrue();
        var reference = Microsoft.CodeAnalysis.MetadataReference.CreateFromImage(image.ToArray());

        var run = GeneratorHarness.Run([Queries], [reference]);

        run.GeneratorDiagnostics.Should().BeEmpty();
        run.CompilationErrors.Should().BeEmpty();
        run.GeneratedSources.Single(s => s.Contains("BySkuAsync(", System.StringComparison.Ordinal)).Should().Contain("SizeFor(sku, 20, -1)");
    }

    [Fact]
    public void ValueTask_and_SqlColumnName_generate_cleanly_on_SqlServer()
    {
        const string source = """
            using System.Collections.Generic;
            using System.ComponentModel.DataAnnotations.Schema;
            using System.Threading;
            using System.Threading.Tasks;
            using OpenAutoMapper.Sql;

            namespace Shop;

            public sealed record MappedItem(
                [SqlColumnName("ItemId")] int Key,
                [property: Column("Sku")] string Code);

            public static partial class FastQueries
            {
                [Sql("SELECT ItemId, Sku FROM dbo.Item WHERE Sku = @sku;")]
                public static partial ValueTask<MappedItem?> FindAsync(this ISqlSession session, string sku, CancellationToken ct);

                [Sql("UPDATE dbo.Item SET Name = @name WHERE ItemId = @id;")]
                public static partial ValueTask<int> RenameAsync(this ISqlSession session, string name, int id, CancellationToken ct);

                [Sql("DELETE FROM dbo.Item WHERE ItemId = @id;")]
                public static partial ValueTask DeleteAsync(this ISqlSession session, int id, CancellationToken ct);
            }
            """;

        var run = GeneratorHarness.Run(GeneratorHarness.Metadata, source);

        run.GeneratorDiagnostics.Should().BeEmpty();
        run.CompilationErrors.Should().BeEmpty();
        run.GeneratedSources.Single(s => s.Contains("FindAsync(", System.StringComparison.Ordinal))
            .Should().Contain("QueryFirstOrDefaultValueTaskAsync<global::Shop.MappedItem>(__command, session.VerifyShape ?")
            .And.Contain("new global::Shop.MappedItem(__reader.GetInt32(0), __reader.GetString(1))");
        run.GeneratedSources.Single(s => s.Contains("RenameAsync(", System.StringComparison.Ordinal))
            .Should().Contain("SqlExecution.ScalarValueTaskAsync<int>(");
        run.GeneratedSources.Single(s => s.Contains("DeleteAsync(", System.StringComparison.Ordinal))
            .Should().Contain("SqlExecution.ExecuteValueTaskAsync(");
    }

    private static string Generated(string method) =>
        GeneratorHarness.Run(GeneratorHarness.Metadata, Queries).GeneratedSources
            .Single(s => s.Contains($" {method}(", System.StringComparison.Ordinal));
}
