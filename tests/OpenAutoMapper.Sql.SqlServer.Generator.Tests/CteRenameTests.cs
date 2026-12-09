using System;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Xunit;

namespace OpenAutoMapper.Sql.SqlServer.Generator.Tests;

/// <summary>
/// A SqlSource&lt;T&gt;'s WITH list is hoisted in front of the composed statement and its CTEs renamed with a prefix of the
/// method's own (ADR 0004 D3). Security review round 3: the renaming must follow how SQL Server binds a table name to a
/// CTE, or a reference the renamer misses reads the table without the CTE's tenant filter.
/// <list type="bullet">
/// <item>F1: SQL Server compares names under the database collation, which may ignore case, width, accents, trailing
/// spaces, ß/ss or the Turkish dotted i. A reference that matches a CTE exactly (ignoring case and trailing spaces) is
/// renamed; one that matches only loosely is refused (OMSQL026): spell the CTE and its references identically.</item>
/// <item>F2: a CTE sees itself and the CTEs before it, not those after it, so only references in scope are renamed.</item>
/// <item>F3: a CTE name the prefix would push past 128 characters is refused (OMSQL027), not given a fallback name that a
/// user CTE could already have.</item>
/// </list>
/// </summary>
public sealed class CteRenameTests
{
    private static GeneratorRun Run(string sql, bool tenant = true)
    {
        var body = "public sealed record P(int ItemId, string Sku);\n[Sql(@\"" + sql.Replace("\"", "\"\"", StringComparison.Ordinal) + "\")]\npublic static partial SqlSource<P> Q(SqlServerSession session"
            + (tenant ? ", [SqlParam(\"varchar(10)\")] string t" : "") + ");";
        var source = GeneratorHarness.Usings + "\nusing OpenAutoMapper.Sql.SqlServer;\nnamespace Shop\n{\npublic static partial class ItemData\n{\n" + body + "\n}\n}\n" + GeneratorHarness.ODataAttributes;
        var extra = """

            [assembly: SqlColumn("dbo", "straße", "ItemId", "int", IsKey = true)]
            [assembly: SqlColumn("dbo", "straße", "Sku", "varchar(20)")]
            [assembly: SqlColumn("dbo", "straße", "WarehouseCode", "varchar(10)")]
            [assembly: SqlColumn("dbo", "café", "ItemId", "int", IsKey = true)]
            [assembly: SqlColumn("dbo", "café", "Sku", "varchar(20)")]
            """;
        return GeneratorHarness.Run(GeneratorHarness.Metadata + extra, source);
    }

    private static string Code(GeneratorRun run) => string.Concat(run.GeneratedSources);

    private static string Prefix(GeneratorRun run) => Regex.Match(Code(run), "oa[0-9a-f]{8}_").Value;

    // The reviewer's probe (fails at 5c918ad): SQL Server binds 'Item' to the CTE, the renamer (OrdinalIgnoreCase on the
    // name as written) left it alone, so the composed SELECT read table dbo.Item without the CTE's filter.
    [Theory]
    [InlineData("WITH [Item ] AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT ItemId, Sku FROM Item")]
    [InlineData("WITH Ｉtem AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT ItemId, Sku FROM Item")]
    public void A_reference_SQL_Server_binds_to_the_CTE_is_renamed_or_refused(string sql)
    {
        var run = Run(sql);
        var refused = run.GeneratorDiagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
        var code = Code(run);
        Assert.True(refused || !code.Contains("@\"SELECT ItemId, Sku FROM Item\"", StringComparison.Ordinal),
            "the composed SELECT reads table dbo.Item without the CTE's filter:\n" + code);
    }

    [Fact]
    public void A_trailing_space_is_ignored_as_SQL_Server_ignores_it_and_every_occurrence_gets_one_name()
    {
        var run = Run("WITH [Item ] AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT ItemId, Sku FROM Item");

        run.GeneratorDiagnostics.Should().BeEmpty();
        run.CompilationErrors.Should().BeEmpty();
        var prefix = Prefix(run);
        Code(run).Should().Contain("@\"[" + prefix + "Item] AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = \"")
            .And.Contain("@\"SELECT ItemId, Sku FROM " + prefix + "Item AS Item\"");
    }

    [Theory]
    // Width: a fullwidth letter (SQL Server's width-insensitive collations, the default _WS-less ones included).
    [InlineData("WITH Ｉtem AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT ItemId, Sku FROM Item", "Item", "Ｉtem")]
    [InlineData("WITH Item AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT i.ItemId, i.Sku FROM ＩTEM AS i", "ＩTEM", "Item")]
    // ß and ss (equal under SQL_Latin1_General_CP1_CI_AS), both ways.
    [InlineData("WITH straße AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT ItemId, Sku FROM strasse", "strasse", "straße")]
    [InlineData("WITH STRASSE AS (SELECT ItemId, Sku FROM dbo.straße WHERE WarehouseCode = @t) SELECT ItemId, Sku FROM straße", "straße", "STRASSE")]
    // The Turkish dotted capital I (equal to I under Turkish_CI_AS) and the dotless i.
    [InlineData("WITH İtem AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT ItemId, Sku FROM Item", "Item", "İtem")]
    [InlineData("WITH Item AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT ItemId, Sku FROM ıtem", "ıtem", "Item")]
    // Accents (equal under _AI collations).
    [InlineData("WITH cafe AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT ItemId, Sku FROM café", "café", "cafe")]
    // The Kelvin sign is K under compatibility folding.
    [InlineData("WITH Ka AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT ItemId, Sku FROM Ka", "Ka", "Ka")]
    // A zero-width space, which many collations give no weight.
    [InlineData("WITH Item AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT ItemId, Sku FROM [I\u200Btem]", "I\u200Btem", "Item")]
    // Inside a later CTE, in scope.
    [InlineData("WITH Item AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t), b AS (SELECT ItemId, Sku FROM Ｉtem) SELECT ItemId, Sku FROM b", "Ｉtem", "Item")]
    public void A_reference_that_matches_a_CTE_only_loosely_is_OMSQL026(string sql, string reference, string cte)
    {
        var run = Run(sql);

        var error = run.GeneratorDiagnostics.Should().ContainSingle(d => d.Id == "OMSQL026").Which;
        error.Severity.Should().Be(DiagnosticSeverity.Error);
        error.GetMessage(CultureInfo.InvariantCulture).Should().Be(
            $"The SQL of 'Shop.ItemData.Q' returns SqlSource<T>, and its table reference '{reference}' differs from the CTE '{cte}' only in a way the database's collation may ignore (case, width, accents, trailing spaces, ß and ss, a dotted or dotless i), so SQL Server may bind it to the CTE; spell the CTE and its references identically");
        Code(run).Should().NotContain("SqlSourceDescription", "a refused base generates no source");
    }

    [Theory]
    // Exact matches ignoring case (as before) are renamed, and a qualified name is always the table.
    [InlineData("WITH ITEMS AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT items.ItemId, Items.Sku FROM items")]
    [InlineData("WITH Item AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT i.ItemId, i.Sku FROM dbo.Item i JOIN Item ON Item.ItemId = i.ItemId")]
    [InlineData("WITH İtem AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT ItemId, Sku FROM İtem")]
    // A name unrelated to every CTE, accented or not, is left alone.
    [InlineData("WITH priced AS (SELECT ItemId, Sku FROM café) SELECT p.ItemId, p.Sku FROM priced p JOIN dbo.Item i ON i.ItemId = p.ItemId WHERE i.WarehouseCode = @t")]
    public void Exact_and_unrelated_names_need_no_diagnostic(string sql)
    {
        var run = Run(sql);

        run.GeneratorDiagnostics.Should().BeEmpty();
        run.CompilationErrors.Should().BeEmpty();
    }

    [Fact]
    public void A_CTE_does_not_see_the_CTEs_after_it_so_a_name_there_is_the_table()
    {
        // F2: in 'a', Item is defined after it, so SQL Server binds Item to table dbo.Item; renaming it to the CTE made every
        // request a 500 (Msg 208). The main query and later CTEs see Item, the CTE.
        var run = Run("WITH a AS (SELECT i.ItemId, i.Sku FROM Item AS i WHERE i.WarehouseCode = @t), Item AS (SELECT ItemId, Sku FROM a) SELECT x.ItemId, x.Sku FROM Item AS x");

        run.GeneratorDiagnostics.Should().BeEmpty();
        var prefix = Prefix(run);
        Code(run).Should().Contain("@\"" + prefix + "a AS (SELECT i.ItemId, i.Sku FROM Item AS i WHERE i.WarehouseCode = \"")
            .And.Contain(", " + prefix + "Item AS (SELECT ItemId, Sku FROM " + prefix + "a AS a)\"")
            .And.Contain("@\"SELECT x.ItemId, x.Sku FROM " + prefix + "Item AS x\"");
    }

    [Fact]
    public void A_recursive_CTE_sees_itself()
    {
        var run = Run("WITH Item AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t AND ItemId = 1 UNION ALL SELECT i.ItemId, i.Sku FROM dbo.Item i JOIN Item ON i.ItemId = Item.ItemId + 1 WHERE i.WarehouseCode = @t) SELECT ItemId, Sku FROM Item");

        run.GeneratorDiagnostics.Should().BeEmpty();
        var prefix = Prefix(run);
        Code(run).Should().Contain("FROM dbo.Item i JOIN " + prefix + "Item AS Item ON i.ItemId = Item.ItemId + 1")
            .And.Contain("@\"SELECT ItemId, Sku FROM " + prefix + "Item AS Item\"");
    }

    [Fact]
    public void A_CTE_name_the_prefix_would_push_past_128_characters_is_OMSQL027()
    {
        // F3: the fallback name (prefix + "cte" + index) could collide with a CTE the user named cte0 (Msg 239).
        var longest = new string('L', 117);
        var tooLong = new string('L', 118);
        Run("WITH " + longest + " AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT ItemId, Sku FROM " + longest).GeneratorDiagnostics.Should().BeEmpty();

        var run = Run("WITH " + tooLong + " AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t), cte0 AS (SELECT ItemId, Sku FROM dbo.Item) SELECT ItemId, Sku FROM " + tooLong);

        run.GeneratorDiagnostics.Should().ContainSingle().Which.GetMessage(CultureInfo.InvariantCulture).Should().Be(
            "The SQL of 'Shop.ItemData.Q' returns SqlSource<T>, and its CTE '" + tooLong + "' is renamed with an 11-character prefix when its WITH list is moved in front of the composed statement, which would exceed SQL Server's 128-character limit for a name; shorten the CTE name to at most 117 characters");
        Code(run).Should().NotContain("cte0 AS").And.NotContain("SqlSourceDescription");
    }
}
