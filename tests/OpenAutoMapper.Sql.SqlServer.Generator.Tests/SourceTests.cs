using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using VerifyXunit;
using Xunit;

namespace OpenAutoMapper.Sql.SqlServer.Generator.Tests;

/// <summary>[Sql] methods returning SqlSource&lt;T&gt; (ADR 0004 D3): the base query OData composes around.</summary>
public sealed class SourceTests
{
    private const string Model = """
        public enum Grade : byte { Low, High }

        [OpenAutoMapper.OData.ODataEntity]
        public sealed class ShipmentDto
        {
            public string ShipmentNo { get; init; } = "";
        }

        public sealed record ItemDto
        {
            public int ItemId { get; init; }
            public string Sku { get; init; } = "";
            public string? Name { get; init; }
            public Grade Grade { get; init; }

            // A navigation (ADR 0004 D8): an [ODataEntity] type, filled from its entity set, bound to no column.
            public List<ShipmentDto> Shipments { get; init; } = new();
        }

        public sealed record StockDto(int ItemId, string Sku, int Total);
        """;

    // @warehouse twice, an enum and a table-valued parameter.
    private const string Items = """
            [Sql(@"SELECT i.ItemId, i.Sku, i.Name, i.Grade
        FROM dbo.Item AS i
        WHERE i.WarehouseCode = @warehouse AND (i.Grade >= @grade OR i.Sku = @warehouse) AND i.ItemId IN (SELECT Value FROM @ids);")]
            public static partial SqlSource<ItemDto> Items(SqlServerSession session, string warehouse, Grade grade, [SqlParam("dbo.IntList", IsTableType = true)] IEnumerable<int> ids);
        """;

    // A WITH list is hoisted: SQL Server can't nest a CTE in the derived table OData composes.
    private const string Stock = """
            [Sql(@"WITH stock AS (SELECT s.ItemId, SUM(s.Quantity) AS Total FROM dbo.Shipment AS s WHERE s.Quantity > @min GROUP BY s.ItemId),
             named AS (SELECT i.ItemId, i.Sku FROM dbo.Item AS i WHERE i.WarehouseCode = @warehouse)
        SELECT n.ItemId, n.Sku, st.Total FROM named AS n JOIN stock AS st ON st.ItemId = n.ItemId WHERE n.Sku <> @warehouse
        -- stock per item")]
            public static partial SqlSource<StockDto> Stock(SqlServerSession session, string warehouse, int min);
        """;

    private static string Source(string body) => GeneratorHarness.Usings + """

        using OpenAutoMapper.Sql.SqlServer;

        namespace Shop
        {
        """ + Model + "\npublic static partial class ItemData\n{\n" + body + "\n}\n}\n" + GeneratorHarness.ODataAttributes;

    private static GeneratorRun Run(string body) => GeneratorHarness.Run(GeneratorHarness.Metadata, Source(body));

    [Fact]
    public Task Snapshot_of_a_source()
    {
        var run = Run(Items);

        Clean(run);
        return Verifier.Verify(run.GeneratedSources.Single(), extension: "cs").UseDirectory("Snapshots");
    }

    [Fact]
    public Task Snapshot_of_a_source_with_a_hoisted_cte()
    {
        var run = Run(Stock);

        Clean(run);
        return Verifier.Verify(run.GeneratedSources.Single(), extension: "cs").UseDirectory("Snapshots");
    }

    [Fact]
    public void Parameters_used_twice_share_a_slot_and_types_come_from_the_metadata()
    {
        var code = Run(Items).GeneratedSources.Single();

        code.Should().Contain("new int[] { 0, 1, 0, 2 }", "@warehouse, @grade, @warehouse, @ids");
        code.Should().Contain("new global::OpenAutoMapper.Sql.Composition.SqlSourceColumn(@\"Name\", @\"Name\", @\"nvarchar(200)\", true)");
        code.Should().Contain("new global::OpenAutoMapper.Sql.Composition.SqlSourceColumn(@\"Grade\", @\"Grade\", @\"tinyint\", false)");
        code.Should().Contain("SqlServerParameters.StructuredInts(\"@ids\", \"dbo.IntList\", ids)");
        code.Should().NotContain("Shipments");
        code.Should().NotContain("@\"\\n\"", "the trailing ';' is not part of the base");
    }

    [Fact]
    public void A_hoisted_cte_shares_the_parameter_numbering_and_its_columns_have_unknown_types()
    {
        var code = Run(Stock).GeneratedSources.Single();

        code.Should().Contain("new int[] { 1 }),\n            new global::OpenAutoMapper.Sql.Composition.SqlSourceColumn[]", "the SELECT uses @warehouse, numbered in the WITH list");
        code.Should().Contain("new int[] { 0, 1 }));", "the WITH list uses @min, then @warehouse");
        code.Should().Contain("new global::OpenAutoMapper.Sql.Composition.SqlSourceColumn(@\"Total\", @\"Total\", @\"\", true)", "a CTE's column types aren't known at build time");
        code.Should().Contain("WHERE n.Sku <> \", @\"\" }, new int[] { 1 })", "a trailing comment is outside the query");
    }

    [Theory]
    [InlineData("SET NOCOUNT ON; SELECT ItemId, Sku FROM dbo.Item;", "it has 2 statements")]
    [InlineData("UPDATE dbo.Item SET Name = Name OUTPUT INSERTED.ItemId, INSERTED.Sku;", "its statement is not a SELECT")]
    [InlineData("WITH XMLNAMESPACES ('urn:x' AS x) SELECT ItemId, Sku FROM dbo.Item;", "WITH XMLNAMESPACES")]
    public void OMSQL023_the_base_must_be_one_select(string sql, string reason)
    {
        var run = Run(IdSku(sql));

        run.GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "OMSQL023").Which.GetMessage(CultureInfo.InvariantCulture).Should().Contain(reason);
        run.GeneratedSources.Single().Should().Contain("throw new global::System.InvalidOperationException");
        run.CompilationErrors.Should().BeEmpty();
    }

    [Theory]
    [InlineData("SELECT TOP 5 ItemId, Sku FROM dbo.Item", "TOP")]
    [InlineData("SELECT ItemId, Sku FROM dbo.Item ORDER BY ItemId", "ORDER BY")]
    [InlineData("SELECT ItemId, Sku FROM dbo.Item ORDER BY ItemId OFFSET 0 ROWS FETCH NEXT 5 ROWS ONLY", "ORDER BY, OFFSET/FETCH")]
    [InlineData("SELECT ItemId, Sku INTO #copy FROM dbo.Item", "INTO")]
    [InlineData("SELECT ItemId, Sku FROM dbo.Item FOR JSON PATH", "FOR")]
    [InlineData("SELECT ItemId, Sku FROM dbo.Item OPTION (RECOMPILE)", "OPTION")]
    public void OMSQL024_the_base_neither_sorts_nor_pages_at_its_top_level(string sql, string clauses)
    {
        var run = Run(IdSku(sql));

        run.GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "OMSQL024").Which.GetMessage(CultureInfo.InvariantCulture).Should().Contain(clauses);
        run.CompilationErrors.Should().BeEmpty();
    }

    // Security review round 5, A: ScriptDom ends the query before a trailing FOR SYSTEM_TIME clause of an unaliased table
    // (before the last ')' of CONTAINED IN (…)), and the base is cut there, so the composed query lost the clause: wider
    // results ('EXCEPT … FOR SYSTEM_TIME ALL': [] written, [1] composed), or Msg 102. Whatever the parser leaves after the
    // query (or after the WITH list) other than whitespace, comments and ';' is now OMSQL023.
    [Theory]
    [InlineData("SELECT ItemId, Sku FROM dbo.Item FOR SYSTEM_TIME ALL", "'FOR SYSTEM_TIME ALL'")]
    [InlineData("SELECT ItemId, Sku FROM dbo.Item FOR SYSTEM_TIME ALL;", "'FOR SYSTEM_TIME ALL'")]
    [InlineData("SELECT ItemId, Sku FROM dbo.Item FOR SYSTEM_TIME ALL -- all versions", "'FOR SYSTEM_TIME ALL'")]
    [InlineData("SELECT ItemId, Sku FROM dbo.Item FOR SYSTEM_TIME ALL\\n;\\n/* done */", "'FOR SYSTEM_TIME ALL'")]
    [InlineData("SELECT ItemId, Sku FROM dbo.Item FOR SYSTEM_TIME CONTAINED IN ('2000-01-01', '2100-01-01')", "')'")]
    [InlineData("SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = 'A' EXCEPT SELECT ItemId, Sku FROM dbo.Item FOR SYSTEM_TIME ALL", "'FOR SYSTEM_TIME ALL'")]
    [InlineData("WITH mine AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = 'A') SELECT ItemId, Sku FROM mine EXCEPT SELECT ItemId, Sku FROM dbo.Item FOR SYSTEM_TIME ALL", "'FOR SYSTEM_TIME ALL'")]
    [InlineData("SELECT i.ItemId, i.Sku FROM dbo.Item i JOIN dbo.Item j ON j.ItemId = i.ItemId AND j.WarehouseCode = 'A' CROSS JOIN dbo.Shipment FOR SYSTEM_TIME ALL", "'FOR SYSTEM_TIME ALL'")]
    [InlineData("SELECT i.ItemId, i.Sku FROM dbo.Item i, dbo.Shipment FOR SYSTEM_TIME ALL", "'FOR SYSTEM_TIME ALL'")]
    [InlineData("WITH Item AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = 'A') SELECT ItemId, Sku FROM Item FOR SYSTEM_TIME ALL", "'FOR SYSTEM_TIME ALL'")]
    public void OMSQL023_text_the_parser_leaves_after_the_query_is_refused(string sql, string text)
    {
        var run = Run(IdSku(sql));

        var error = run.GeneratorDiagnostics.Should().ContainSingle().Which;
        error.Id.Should().Be("OMSQL023");
        error.GetMessage(CultureInfo.InvariantCulture).Should().Be(
            "The SQL of 'Shop.ItemData.M' returns SqlSource<T>, so it must be a single SELECT statement that OData can wrap: the SQL Server parser leaves "
            + text + " outside its query, so the query OData composes would lose it; give the table in front of it an alias (FROM dbo.t FOR SYSTEM_TIME ALL AS t), or move it into a CTE or a derived table");
        run.GeneratedSources.Single().Should().Contain("throw new global::System.InvalidOperationException").And.NotContain("SqlSourceDescription");
        run.CompilationErrors.Should().BeEmpty();
    }

    [Fact]
    public void A_top_level_clause_is_reported_as_such_before_the_text_after_it()
    {
        // OPTION is outside ScriptDom's query too: OMSQL024 names it, and nothing else.
        var run = Run(IdSku("SELECT ItemId, Sku FROM dbo.Item FOR SYSTEM_TIME ALL OPTION (RECOMPILE)"));

        run.GeneratorDiagnostics.Should().ContainSingle().Which.Id.Should().Be("OMSQL024");
    }

    [Theory]
    // An alias, a CTE or a derived table keeps the clause inside the query, and the base keeps it.
    [InlineData("SELECT ItemId, Sku FROM dbo.Item FOR SYSTEM_TIME ALL AS h", "FROM dbo.Item FOR SYSTEM_TIME ALL AS h\"")]
    [InlineData("SELECT ItemId, Sku FROM dbo.Item FOR SYSTEM_TIME CONTAINED IN ('2000-01-01', '2100-01-01') AS h", "CONTAINED IN ('2000-01-01', '2100-01-01') AS h\"")]
    [InlineData("SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = 'A' EXCEPT SELECT ItemId, Sku FROM dbo.Item FOR SYSTEM_TIME ALL AS h", "FOR SYSTEM_TIME ALL AS h\"")]
    [InlineData("SELECT ItemId, Sku FROM dbo.Item FOR SYSTEM_TIME ALL WHERE ItemId > 0", "FOR SYSTEM_TIME ALL WHERE ItemId > 0\"")]
    [InlineData("SELECT h.ItemId, h.Sku FROM (SELECT ItemId, Sku FROM dbo.Item FOR SYSTEM_TIME CONTAINED IN ('2000-01-01', '2100-01-01')) AS h", "'2100-01-01')) AS h\"")]
    [InlineData("WITH h AS (SELECT ItemId, Sku FROM dbo.Item FOR SYSTEM_TIME CONTAINED IN ('2000-01-01', '2100-01-01')) SELECT ItemId, Sku FROM h", "'2100-01-01'))\"")]
    // A trailing ';', comments and whitespace are not part of the base, and nothing else follows it.
    [InlineData("SELECT ItemId, Sku FROM dbo.Item;", "@\"SELECT ItemId, Sku FROM dbo.Item\"")]
    [InlineData("SELECT ItemId, Sku FROM dbo.Item ; -- done\\n/* really */ ;", "@\"SELECT ItemId, Sku FROM dbo.Item\"")]
    [InlineData("WITH a AS (SELECT ItemId, Sku FROM dbo.Item) /* between */ -- the query\\n SELECT ItemId, Sku FROM a; -- end", "AS a\"")]
    public void A_base_keeps_everything_but_trailing_whitespace_comments_and_semicolons(string sql, string kept)
    {
        var run = Run(IdSku(sql));

        Clean(run);
        run.GeneratedSources.Single().Should().Contain(kept);
    }

    [Theory]
    [InlineData("SELECT i.ItemId, i.Sku FROM (SELECT TOP 5 ItemId, Sku FROM dbo.Item ORDER BY ItemId) AS i")]
    [InlineData("WITH top5 AS (SELECT TOP 5 ItemId, Sku FROM dbo.Item ORDER BY ItemId) SELECT t.ItemId, t.Sku FROM top5 AS t")]
    [InlineData("SELECT ItemId, Sku FROM dbo.Item UNION SELECT TOP 1 ItemId, Sku FROM dbo.Item")]
    public void Sorting_and_paging_inside_a_subquery_or_a_cte_are_allowed(string sql)
    {
        var run = Run(IdSku(sql));

        Clean(run);
    }

    [Theory]
    [InlineData("SELECT * FROM dbo.Item", "OMSQL008")]
    [InlineData("SELECT ItemId, Sku, Price * 2 FROM dbo.Item", "OMSQL009")]
    [InlineData("SELECT ItemId, Sku, Sku FROM dbo.Item", "OMSQL019")]
    public void Star_unnamed_and_duplicate_columns_are_the_existing_errors(string sql, string id)
    {
        Run(IdSku(sql)).Ids().Should().Contain(id);
    }

    [Theory]
    [InlineData("public static partial SqlSource<IdSkuDto> M(ISqlSession session);", "takes SqlServerSession first, not ISqlSession")]
    [InlineData("public static partial SqlSource<IdSkuDto> M(SqlServerSession session, CancellationToken cancellationToken);", "takes no CancellationToken")]
    public void OMSQL002_the_shape_of_a_source(string declaration, string reason)
    {
        var body = $$"""
                [Sql("SELECT ItemId, Sku FROM dbo.Item")]
                {{declaration}}
            """;

        var run = Run("public sealed record IdSkuDto(int ItemId, string Sku);\n" + body);

        run.GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "OMSQL002").Which.GetMessage(CultureInfo.InvariantCulture).Should().Contain(reason);
        run.CompilationErrors.Should().BeEmpty();
    }

    [Fact]
    public void Each_base_renames_its_ctes_so_none_shadows_a_table_of_another_base()
    {
        // K3 I2: the hoisted WITH lists of the bases of one statement are written together, so a CTE named like a table
        // (Item) shadowed the unqualified table Item in another base. Each base's CTEs now carry a prefix of their own; an
        // unaliased reference keeps the old name as its alias, a quoted name stays quoted, and dbo.Item stays the table.
        var run = Run("""
                public sealed record IdSkuDto(int ItemId, string Sku);
                [Sql("WITH Item AS (SELECT i.ItemId, i.Sku FROM dbo.Item AS i WHERE i.IsActive = 1), [Active Items] AS (SELECT ItemId, Sku FROM Item) SELECT Item.ItemId, a.Sku FROM Item JOIN [Active Items] a ON a.ItemId = Item.ItemId")]
                public static partial SqlSource<IdSkuDto> Active(SqlServerSession session);
                [Sql("WITH Item AS (SELECT i.ItemId, i.Sku FROM dbo.Item AS i WHERE i.IsActive = 0) SELECT x.ItemId, x.Sku FROM Item AS x")]
                public static partial SqlSource<IdSkuDto> Inactive(SqlServerSession session);
            """);

        Clean(run);
        var active = run.GeneratedSources.Single(s => s.Contains("Active(", StringComparison.Ordinal) && !s.Contains("Inactive(", StringComparison.Ordinal));
        var inactive = run.GeneratedSources.Single(s => s.Contains("Inactive(", StringComparison.Ordinal));
        var prefix = System.Text.RegularExpressions.Regex.Match(active, "oa[0-9a-f]{8}_").Value;
        var other = System.Text.RegularExpressions.Regex.Match(inactive, "oa[0-9a-f]{8}_").Value;
        prefix.Should().NotBeEmpty().And.NotBe(other, "each method has its own prefix");
        active.Should().Contain("@\"" + prefix + "Item AS (SELECT i.ItemId, i.Sku FROM dbo.Item AS i WHERE i.IsActive = 1), [" + prefix + "Active Items] AS (SELECT ItemId, Sku FROM " + prefix + "Item AS Item)\"")
            .And.Contain("@\"SELECT Item.ItemId, a.Sku FROM " + prefix + "Item AS Item JOIN [" + prefix + "Active Items] a ON a.ItemId = Item.ItemId\"")
            .And.Contain("WITH Item AS (SELECT i.ItemId", "the registry keeps the SQL as written");
        inactive.Should().Contain("@\"SELECT x.ItemId, x.Sku FROM " + other + "Item AS x\"");
    }

    // ADR 0004 D8, one member rule: a SqlSource<T>'s members are T's OData members (public readable properties, own and
    // inherited, without [ODataIgnore] or [JsonIgnore], navigations aside), not its setters or constructor parameters.
    [Fact]
    public void A_computed_member_without_a_column_is_OMSQL011_suggesting_ODataIgnore()
    {
        // It built, and every request answered 501: the OData member had no column.
        var run = Run("""
                public sealed record LabelDto(int ItemId, string Sku) { public string Label => Sku + "!"; }
                [Sql("SELECT i.ItemId, i.Sku FROM dbo.Item AS i")]
                public static partial SqlSource<LabelDto> Labels(SqlServerSession session);
            """);

        run.GeneratorDiagnostics.Should().ContainSingle().Which.GetMessage(CultureInfo.InvariantCulture).Should().Be(
            "Member 'Shop.ItemData.LabelDto.Label' is not returned by the SQL of 'Shop.ItemData.Labels'; select it or mark the member [ODataIgnore]; a computed member needs the query to compute the column");
    }

    [Fact]
    public void A_computed_member_reads_the_column_the_base_query_computes()
    {
        var run = Run("""
                public sealed record LabelDto(int ItemId, string Sku)
                {
                    public string? Label => Sku + "!";
                    [System.Text.Json.Serialization.JsonIgnore] public string Cache { get; init; } = "";
                    [OpenAutoMapper.OData.ODataIgnore] public string Secret { get; init; } = "";
                }
                [Sql("SELECT i.ItemId, i.Sku, i.Sku + N' (' + i.WarehouseCode + N')' AS Label FROM dbo.Item AS i")]
                public static partial SqlSource<LabelDto> Labels(SqlServerSession session);
            """);

        Clean(run);
        run.GeneratedSources.Single(s => s.Contains("Labels", StringComparison.Ordinal)).Should().Contain("SqlSourceColumn(@\"Label\", @\"Label\", ");
    }

    [Fact]
    public void SqlIgnore_on_an_OData_member_is_OMSQL025()
    {
        // [SqlIgnore] built clean and the member then had no column: every request answered 501.
        var run = Run("""
                public sealed record LabelDto(int ItemId, string Sku) { [SqlIgnore] public string Label { get; init; } = ""; }
                [Sql("SELECT i.ItemId, i.Sku FROM dbo.Item AS i")]
                public static partial SqlSource<LabelDto> Labels(SqlServerSession session);
            """);

        run.GeneratorDiagnostics.Should().ContainSingle().Which.GetMessage(CultureInfo.InvariantCulture).Should().Be(
            "Member 'global::Shop.ItemData.LabelDto.Label' is marked [SqlIgnore], but 'Shop.ItemData.Labels' returns SqlSource<T>, whose members are the view model's OData members; mark it [ODataIgnore] to leave it out of OData, or select a column for it and remove [SqlIgnore]");
        run.CompilationErrors.Should().BeEmpty();
    }

    [Fact]
    public void An_unrelated_edit_leaves_a_source_cached()
    {
        var first = GeneratorHarness.Run(GeneratorHarness.Metadata, Source(Stock), "class Other { }");
        var edited = first.Input.ReplaceSyntaxTree(
            first.Input.SyntaxTrees.Last(),
            CSharpSyntaxTree.ParseText("class Other { int _x; }", new CSharpParseOptions(LanguageVersion.Latest), path: "Source2.cs"));

        var result = first.Driver.RunGenerators(edited).GetRunResult().Results.Single();

        result.TrackedSteps["SqlEmitInput"].SelectMany(s => s.Outputs).Should().OnlyContain(o => o.Reason == IncrementalStepRunReason.Cached || o.Reason == IncrementalStepRunReason.Unchanged);
        result.TrackedOutputSteps.SelectMany(s => s.Value).SelectMany(s => s.Outputs).Should().OnlyContain(o => o.Reason == IncrementalStepRunReason.Cached);
    }

    private static string IdSku(string sql) => $$"""
            public sealed record IdSkuDto(int ItemId, string Sku);
            [Sql("{{sql}}")]
            public static partial SqlSource<IdSkuDto> M(SqlServerSession session);
        """;

    private static void Clean(GeneratorRun run)
    {
        run.GeneratorDiagnostics.Should().BeEmpty();
        run.CompilationErrors.Should().BeEmpty();
        run.GeneratedCodeWarnings.Should().BeEmpty();
    }
}
