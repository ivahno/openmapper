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

    private const string Stock = """
            [Sql(@"SELECT n.ItemId, n.Sku, st.Total
        FROM (SELECT i.ItemId, i.Sku FROM dbo.Item AS i WHERE i.WarehouseCode = @warehouse) AS n
        JOIN (SELECT s.ItemId, SUM(s.Quantity) AS Total FROM dbo.Shipment AS s WHERE s.Quantity > @min GROUP BY s.ItemId) AS st ON st.ItemId = n.ItemId
        WHERE n.Sku <> @warehouse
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
    public void A_view_model_doesnt_take_the_SQL_navigation_setting()
    {
        // 1.3.2 S3: [assembly: SqlNavigations(Ignore)] is for [Sql] result types; a SqlSource<T>'s members follow OData.
        var withNote = Source(Items).Replace("public Grade Grade { get; init; }", "public Grade Grade { get; init; }\n    public NoteDto? Note { get; init; }", StringComparison.Ordinal)
            + "\nnamespace Shop { public sealed class NoteDto { public string Text { get; init; } = \"\"; } }\n";
        var plain = GeneratorHarness.Run(GeneratorHarness.Metadata, withNote);
        var optedIn = GeneratorHarness.Run(GeneratorHarness.Metadata, withNote, "[assembly: OpenAutoMapper.Sql.SqlNavigations(OpenAutoMapper.Sql.SqlNavigationHandling.Ignore)]");

        plain.Ids().Should().Contain("OMSQL011");
        optedIn.Ids().Should().Equal(plain.Ids());
        optedIn.GeneratorDiagnostics.Select(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture))
            .Should().Contain(m => m.Contains("'Shop.ItemDto.Note'", StringComparison.Ordinal)).And.NotContain(m => m.Contains("SqlNavigations", StringComparison.Ordinal));
    }

    [Fact]
    public Task Snapshot_of_a_source()
    {
        var run = Run(Items);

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
    public void Derived_tables_keep_parameters_and_drop_trailing_comment()
    {
        var code = Run(Stock).GeneratedSources.Single();

        code.Should().Contain("new int[] { 0, 1, 0 })", "@warehouse, @min, @warehouse");
        code.Should().Contain("WHERE n.Sku <> \", @\"\" }, new int[] { 0, 1, 0 })", "a trailing comment is outside the query");
    }

    [Theory]
    [InlineData("SET NOCOUNT ON; SELECT ItemId, Sku FROM dbo.Item;", "it has 2 statements")]
    [InlineData("UPDATE dbo.Item SET Name = Name OUTPUT INSERTED.ItemId, INSERTED.Sku;", "its statement is not a SELECT")]
    [InlineData("WITH active AS (SELECT ItemId, Sku FROM dbo.Item) SELECT ItemId, Sku FROM active;", "WITH (CTE)")]
    [InlineData("WITH XMLNAMESPACES ('urn:x' AS x) SELECT ItemId, Sku FROM dbo.Item;", "WITH (CTE)")]
    public void OMSQL023_the_base_must_be_one_select(string sql, string reason)
    {
        var run = Run(IdSku(sql));

        run.GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "OMSQL023").Which.GetMessage(CultureInfo.InvariantCulture).Should().Contain(reason);
        run.GeneratedSources.Single().Should().Contain("throw new global::System.InvalidOperationException");
        run.CompilationErrors.Should().BeEmpty();
    }

    [Theory]
    [InlineData("SELECT TOP 5 ItemId, Sku FROM dbo.Item", "TOP")]
    [InlineData("(SELECT TOP 5 ItemId, Sku FROM dbo.Item)", "TOP")]
    [InlineData("SELECT ItemId, Sku FROM dbo.Item ORDER BY ItemId", "ORDER BY")]
    [InlineData("(SELECT ItemId, Sku FROM dbo.Item) ORDER BY ItemId", "ORDER BY")]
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
    // query other than whitespace, comments and ';' is now OMSQL023.
    [Theory]
    [InlineData("SELECT ItemId, Sku FROM dbo.Item FOR SYSTEM_TIME ALL", "'FOR SYSTEM_TIME ALL'")]
    [InlineData("SELECT ItemId, Sku FROM dbo.Item FOR SYSTEM_TIME ALL;", "'FOR SYSTEM_TIME ALL'")]
    [InlineData("SELECT ItemId, Sku FROM dbo.Item FOR SYSTEM_TIME ALL -- all versions", "'FOR SYSTEM_TIME ALL'")]
    [InlineData("SELECT ItemId, Sku FROM dbo.Item FOR SYSTEM_TIME ALL\\n;\\n/* done */", "'FOR SYSTEM_TIME ALL'")]
    [InlineData("SELECT ItemId, Sku FROM dbo.Item FOR SYSTEM_TIME CONTAINED IN ('2000-01-01', '2100-01-01')", "')'")]
    [InlineData("SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = 'A' EXCEPT SELECT ItemId, Sku FROM dbo.Item FOR SYSTEM_TIME ALL", "'FOR SYSTEM_TIME ALL'")]
    [InlineData("SELECT i.ItemId, i.Sku FROM dbo.Item i JOIN dbo.Item j ON j.ItemId = i.ItemId AND j.WarehouseCode = 'A' CROSS JOIN dbo.Shipment FOR SYSTEM_TIME ALL", "'FOR SYSTEM_TIME ALL'")]
    [InlineData("SELECT i.ItemId, i.Sku FROM dbo.Item i, dbo.Shipment FOR SYSTEM_TIME ALL", "'FOR SYSTEM_TIME ALL'")]
    public void OMSQL023_text_the_parser_leaves_after_the_query_is_refused(string sql, string text)
    {
        var run = Run(IdSku(sql));

        var error = run.GeneratorDiagnostics.Should().ContainSingle().Which;
        error.Id.Should().Be("OMSQL023");
        error.GetMessage(CultureInfo.InvariantCulture).Should().Be(
            "The SQL of 'Shop.ItemData.M' returns SqlSource<T>, so it must be a single SELECT statement that OData can wrap: the SQL Server parser leaves "
            + text + " outside its query, so the query OData composes would lose it; give the table in front of it an alias (FROM dbo.t FOR SYSTEM_TIME ALL AS t), or move it into a derived table");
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
    // An alias or a derived table keeps the clause inside the query, and the base keeps it.
    [InlineData("SELECT ItemId, Sku FROM dbo.Item FOR SYSTEM_TIME ALL AS h", "FROM dbo.Item FOR SYSTEM_TIME ALL AS h\"")]
    [InlineData("SELECT ItemId, Sku FROM dbo.Item FOR SYSTEM_TIME CONTAINED IN ('2000-01-01', '2100-01-01') AS h", "CONTAINED IN ('2000-01-01', '2100-01-01') AS h\"")]
    [InlineData("SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = 'A' EXCEPT SELECT ItemId, Sku FROM dbo.Item FOR SYSTEM_TIME ALL AS h", "FOR SYSTEM_TIME ALL AS h\"")]
    [InlineData("SELECT ItemId, Sku FROM dbo.Item FOR SYSTEM_TIME ALL WHERE ItemId > 0", "FOR SYSTEM_TIME ALL WHERE ItemId > 0\"")]
    [InlineData("SELECT h.ItemId, h.Sku FROM (SELECT ItemId, Sku FROM dbo.Item FOR SYSTEM_TIME CONTAINED IN ('2000-01-01', '2100-01-01')) AS h", "'2100-01-01')) AS h\"")]
    // A trailing ';', comments and whitespace are not part of the base, and nothing else follows it.
    [InlineData("SELECT ItemId, Sku FROM dbo.Item;", "@\"SELECT ItemId, Sku FROM dbo.Item\"")]
    [InlineData("SELECT ItemId, Sku FROM dbo.Item ; -- done\\n/* really */ ;", "@\"SELECT ItemId, Sku FROM dbo.Item\"")]
    public void A_base_keeps_everything_but_trailing_whitespace_comments_and_semicolons(string sql, string kept)
    {
        var run = Run(IdSku(sql));

        Clean(run);
        run.GeneratedSources.Single().Should().Contain(kept);
    }

    [Theory]
    [InlineData("SELECT i.ItemId, i.Sku FROM (SELECT TOP 5 ItemId, Sku FROM dbo.Item ORDER BY ItemId) AS i")]
    [InlineData("SELECT ItemId, Sku FROM dbo.Item UNION SELECT TOP 1 ItemId, Sku FROM dbo.Item")]
    public void Sorting_and_paging_inside_a_subquery_are_allowed(string sql)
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
