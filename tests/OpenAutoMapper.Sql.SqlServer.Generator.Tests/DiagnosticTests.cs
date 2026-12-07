using System.Linq;
using FluentAssertions;
using Xunit;

namespace OpenAutoMapper.Sql.SqlServer.Generator.Tests;

/// <summary>Each OMSQL diagnostic, from a minimal declaration that should raise it (and only it).</summary>
public sealed class DiagnosticTests
{
    [Theory]
    [InlineData("OMSQL001", """[Sql("SELEC ItemId FROM dbo.Item;")] public static partial Task<IReadOnlyList<int>> M(ISqlSession s, CancellationToken ct);""")]
    [InlineData("OMSQL002", """[Sql("SELECT ItemId FROM dbo.Item;")] public static partial Task<IReadOnlyList<int>> M(ISqlSession s);""")]
    [InlineData("OMSQL002", """[Sql("SELECT ItemId FROM dbo.Item;")] public static partial IReadOnlyList<int> M(ISqlSession s, CancellationToken ct);""")]
    [InlineData("OMSQL002", """[Sql("DELETE FROM dbo.Item WHERE ItemId = @id;")] public static partial Task<IReadOnlyList<int>> M(ISqlSession s, int id, CancellationToken ct);""")]
    [InlineData("OMSQL003", """[Sql("SELECT ItemId FROM dbo.Item WHERE Sku = @sku;")] public static partial Task<IReadOnlyList<int>> M(ISqlSession s, CancellationToken ct);""")]
    [InlineData("OMSQL004", """[Sql("SELECT ItemId FROM dbo.Item;")] public static partial Task<IReadOnlyList<int>> M(ISqlSession s, string sku, CancellationToken ct);""")]
    [InlineData("OMSQL005", """[Sql("SELECT ItemId FROM dbo.Item WHERE LEN(Sku) = @n;")] public static partial Task<IReadOnlyList<int>> M(ISqlSession s, int n, CancellationToken ct);""")]
    [InlineData("OMSQL006", """[Sql("SELECT ItemId FROM dbo.Itemz;")] public static partial Task<IReadOnlyList<int>> M(ISqlSession s, CancellationToken ct);""")]
    [InlineData("OMSQL006", """[Sql("SELECT Skew FROM dbo.Item;")] public static partial Task<IReadOnlyList<string>> M(ISqlSession s, CancellationToken ct);""")]
    [InlineData("OMSQL007", """[Sql("SELECT WarehouseCode FROM dbo.Item AS i JOIN dbo.Warehouse AS w ON w.WarehouseCode = i.WarehouseCode;")] public static partial Task<IReadOnlyList<string>> M(ISqlSession s, CancellationToken ct);""")]
    [InlineData("OMSQL008", """[Sql("SELECT * FROM dbo.Shipment;")] public static partial Task<IReadOnlyList<Row>> M(ISqlSession s, CancellationToken ct);""")]
    [InlineData("OMSQL009", """[Sql("SELECT ShipmentNo, ItemId, Quantity * 2 FROM dbo.Shipment;")] public static partial Task<IReadOnlyList<Row>> M(ISqlSession s, CancellationToken ct);""")]
    [InlineData("OMSQL010", """[Sql("SELECT ShipmentNo, ItemId, Quantity, RV FROM dbo.Shipment;")] public static partial Task<IReadOnlyList<Row>> M(ISqlSession s, CancellationToken ct);""")]
    [InlineData("OMSQL011", """[Sql("SELECT ShipmentNo, ItemId FROM dbo.Shipment;")] public static partial Task<IReadOnlyList<Row>> M(ISqlSession s, CancellationToken ct);""")]
    [InlineData("OMSQL012", """[Sql("SELECT ShipmentNo, ItemId, CAST(Quantity AS varchar(10)) AS Quantity FROM dbo.Shipment;")] public static partial Task<IReadOnlyList<Row>> M(ISqlSession s, CancellationToken ct);""")]
    [InlineData("OMSQL012", """[Sql("SELECT Name FROM dbo.Item;")] public static partial Task<IReadOnlyList<NameRow>> M(ISqlSession s, CancellationToken ct);""")]
    [InlineData("OMSQL012", """[Sql("SELECT ItemId FROM dbo.Item WHERE Sku = @sku;")] public static partial Task<IReadOnlyList<int>> M(ISqlSession s, int sku, CancellationToken ct);""")]
    [InlineData("OMSQL013", """[Sql("SELECT ShipmentNo, ItemId, Quantity FROM dbo.Shipment;")] public static partial Task<Row> M(ISqlSession s, CancellationToken ct);""")]
    [InlineData("OMSQL014", """[Sql("SELECT ItemId FROM dbo.Item; SELECT ItemId FROM dbo.Shipment;")] public static partial Task<IReadOnlyList<int>> M(ISqlSession s, CancellationToken ct);""")]
    [InlineData("OMSQL015", """[Sql("SELECT ItemId FROM dbo.Item WHERE Sku = @sku;")] public static partial Task<IReadOnlyList<int>> M(ISqlSession s, System.Uri sku, CancellationToken ct);""")]
    // uint and ulong are PostgreSQL's (xid, xid8): SQL Server keeps rejecting them, as in 1.1, instead of reading 0.
    [InlineData("OMSQL015", """[Sql("SELECT ItemId FROM dbo.Item WHERE ItemId = @id;")] public static partial Task<IReadOnlyList<int>> M(ISqlSession s, uint id, CancellationToken ct);""")]
    [InlineData("OMSQL002", """[Sql("SELECT ItemId FROM dbo.Item;")] public static partial Task<IReadOnlyList<uint>> M(ISqlSession s, CancellationToken ct);""")]
    [InlineData("OMSQL016", """[Sql("SELECT ItemId FROM dbo.Item WHERE LEN(Sku) = @n;")] public static partial Task<IReadOnlyList<int>> M(ISqlSession s, [SqlParam("integer")] int n, CancellationToken ct);""")]
    [InlineData("OMSQL020", """[Sql(Text.Query)] public static partial Task<IReadOnlyList<int>> M(ISqlSession s, CancellationToken ct);""")]
    [InlineData("OMSQL020", """[Sql("SELECT ItemId " + "FROM dbo.Item;")] public static partial Task<IReadOnlyList<int>> M(ISqlSession s, CancellationToken ct);""")]
    [InlineData("OMSQL002", """[SqlReader] public static partial Task<IReadOnlyList<int>> M(ISqlSession s, CancellationToken ct);""")]
    [InlineData("OMSQL002", """[SqlReader] public static partial Task M(System.Data.Common.DbCommand command, CancellationToken ct);""")]
    [InlineData("OMSQL002", """[Sql("SELECT ItemId FROM dbo.Item WHERE ItemId = @id;")] public static partial Task<IReadOnlyList<int>> M(ISqlSession s, out int id, CancellationToken ct);""")]
    [InlineData("OMSQL002", """[Sql("SELECT ItemId FROM dbo.Item;")][SqlReader] public static partial Task<IReadOnlyList<int>> M(ISqlSession s, CancellationToken ct);""")]
    public void Raises(string id, string member)
    {
        var run = GeneratorHarness.Run(GeneratorHarness.Metadata, Wrap(member));

        run.Ids().Should().Equal([id], "the declaration has exactly one problem: {0}", string.Join(" | ", run.GeneratorDiagnostics.Select(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture))));
        run.CompilationErrors.Where(d => !d.Id.StartsWith("OMSQL", System.StringComparison.Ordinal)).Should().BeEmpty("a method with errors still gets a body that compiles (ADR 0001 D5: no CS8795)");
    }

    [Fact]
    public void Diagnostics_point_at_the_Sql_attribute()
    {
        var run = GeneratorHarness.Run(GeneratorHarness.Metadata, Wrap("""[Sql("SELECT ItemId FROM dbo.Itemz;")] public static partial Task<IReadOnlyList<int>> M(ISqlSession s, CancellationToken ct);"""));

        var location = run.GeneratorDiagnostics.Single().Location;
        var tree = run.Input.SyntaxTrees.Single(t => t.FilePath == location.GetLineSpan().Path);
        tree.GetText().ToString(location.SourceSpan).Should().StartWith("Sql(\"SELECT ItemId FROM dbo.Itemz;\")");
    }

    [Fact]
    public void SqlParam_overrides_an_unresolvable_parameter()
    {
        var run = GeneratorHarness.Run(GeneratorHarness.Metadata, Wrap("""[Sql("SELECT ItemId FROM dbo.Item WHERE LEN(Sku) = @n;")] public static partial Task<IReadOnlyList<int>> M(ISqlSession s, [SqlParam("int")] int n, CancellationToken ct);"""));

        run.GeneratorDiagnostics.Should().BeEmpty();
        run.CompilationErrors.Should().BeEmpty();
    }

    [Fact]
    public void Common_table_expressions_and_variables_declared_in_the_batch_are_not_parameters()
    {
        var run = GeneratorHarness.Run(GeneratorHarness.Metadata, Wrap("""
            [Sql("DECLARE @limit int = 10; WITH recent AS (SELECT ItemId, Sku FROM dbo.Item WHERE CreatedAt >= @since) SELECT TOP (@limit) r.ItemId, r.Sku FROM recent AS r;")]
            public static partial Task<IReadOnlyList<IdSku>> M(ISqlSession s, DateTime since, CancellationToken ct);
            """));

        run.GeneratorDiagnostics.Should().BeEmpty();
        run.CompilationErrors.Should().BeEmpty();
    }

    [Fact]
    public void Shape_errors_stop_before_the_sql_is_examined()
    {
        var run = GeneratorHarness.Run(GeneratorHarness.Metadata, Wrap("""[Sql("SELEC nonsense")] public static partial Task<IReadOnlyList<int>> M(string s, CancellationToken ct);"""));

        run.Ids().Should().Equal("OMSQL002");
    }

    private static string Wrap(string member) => GeneratorHarness.Usings + $$"""

        namespace Probe;

        public sealed class Row
        {
            public string ShipmentNo { get; set; } = "";
            public int ItemId { get; set; }
            public int Quantity { get; set; }
        }

        public sealed class NameRow
        {
            public string Name { get; set; } = "";
        }

        public sealed record IdSku(int ItemId, string Sku);

        public static class Text
        {
            public const string Query = "SELECT ItemId FROM dbo.Item;";
        }

        public static partial class Q
        {
            {{member}}
        }
        """;
}
