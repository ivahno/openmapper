using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Xunit;

namespace OpenAutoMapper.Sql.SqlServer.Generator.Tests;

/// <summary>
/// A SqlSource&lt;T&gt;'s WITH list is hoisted in front of the composed statement and its CTEs renamed with a prefix of the
/// method's own (ADR 0004 D3). The renaming must follow how SQL Server binds a table name to a CTE, or a reference the
/// renamer misses reads the table without the CTE's tenant filter. SQL Server compares names under the database's
/// collation, which no build-time folding can reproduce (security review rounds 3 and 4), so the rule doesn't try:
/// <list type="bullet">
/// <item>A table reference without a schema is renamed only when it is spelled exactly as a CTE it can see (ordinal
/// comparison; only trailing spaces, which SQL Server ignores, may differ). Such a name binds to that CTE under every
/// collation; a schema-qualified name never binds to a CTE, unless its last part starts with '#'.</item>
/// <item>Every other table reference without a schema in such a base, wherever it is (FROM, JOIN, APPLY, a subquery, a
/// CTE, a one-part table-valued function), is OMSQL026: qualify the table, or spell the CTE reference exactly.</item>
/// <item>Round 5: SQL Server ignores the server, database and schema in front of a name that starts with '#', so
/// tempdb..#x binds to a CTE named #x. A CTE whose name starts with '#', and a table reference whose last part does,
/// qualified or not, are OMSQL026 too (their own message).</item>
/// <item>Two CTEs whose names are equal ignoring case are OMSQL028.</item>
/// <item>F2: a CTE sees itself and the CTEs before it, not those after it. F3: a CTE name the prefix would push past 128
/// characters is OMSQL027.</item>
/// </list>
/// </summary>
public sealed class CteRenameTests
{
    private static GeneratorRun Run(string sql, params string[] tables)
    {
        var body = "public sealed record P(int ItemId, string Sku);\n[Sql(@\"" + sql.Replace("\"", "\"\"", StringComparison.Ordinal) + "\")]\npublic static partial SqlSource<P> Q(SqlServerSession session"
            + (sql.Contains("@t", StringComparison.Ordinal) ? ", [SqlParam(\"varchar(10)\")] string t" : "") + ");";
        return RunSource(body, tables);
    }

    private static GeneratorRun RunSource(string body, params string[] tables)
    {
        var source = GeneratorHarness.Usings + "\nusing OpenAutoMapper.Sql.SqlServer;\nnamespace Shop\n{\npublic static partial class ItemData\n{\n" + body + "\n}\n}\n" + GeneratorHarness.ODataAttributes;
        var extra = """

            [assembly: SqlColumn("dbo", "straße", "ItemId", "int", IsKey = true)]
            [assembly: SqlColumn("dbo", "straße", "Sku", "varchar(20)")]
            [assembly: SqlColumn("dbo", "straße", "WarehouseCode", "varchar(10)")]
            [assembly: SqlColumn("dbo", "café", "ItemId", "int", IsKey = true)]
            [assembly: SqlColumn("dbo", "café", "Sku", "varchar(20)")]

            """;
        foreach (var table in tables.Where(t => !string.Equals(t, "Item", StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.Ordinal))
        {
            foreach (var column in new[] { "\"ItemId\", \"int\", IsKey = true", "\"Sku\", \"varchar(20)\"", "\"WarehouseCode\", \"varchar(10)\"" })
            {
                extra += "[assembly: SqlColumn(\"dbo\", \"" + table + "\", " + column + ")]\n";
            }
        }

        return GeneratorHarness.Run(GeneratorHarness.Metadata + extra, source);
    }

    private static string Code(GeneratorRun run) => string.Concat(run.GeneratedSources);

    private static string Prefix(GeneratorRun run) => Regex.Match(Code(run), "oa[0-9a-f]{8}_").Value;

    private static string Quote(string name) => "[" + name.Replace("]", "]]", StringComparison.Ordinal) + "]";

    private static string Unqualified(string reference) =>
        $"The SQL of 'Shop.ItemData.Q' returns SqlSource<T> and has a WITH list, and its table reference '{reference}' has no schema but is not spelled exactly as a CTE it can see; SQL Server may still bind it to a CTE under the database's collation, and the CTEs are renamed when the WITH list is moved in front of the composed statement, so qualify the table (e.g. dbo.orders), or spell the CTE reference exactly as the CTE is named";

    private static string SameName(string first, string second) =>
        $"The SQL of 'Shop.ItemData.Q' returns SqlSource<T>, and its CTEs '{first}' and '{second}' have the same name ignoring case and trailing spaces; SQL Server refuses them under a case-insensitive collation, and under a case-sensitive one a reference to one may be meant for the other, so give each CTE a name of its own";

    private static string TempName(string kind, string name) =>
        $"The SQL of 'Shop.ItemData.Q' returns SqlSource<T> and has a WITH list, and its {kind} '{name}' has a name that starts with '#'; SQL Server ignores the server, database and schema in front of such a name, so a reference to it, qualified or not (#x, dbo.#x, tempdb..#x), may refer to a CTE named #x, which is renamed when the WITH list is moved in front of the composed statement, and the reference would then read a temporary table instead of the CTE; don't start a CTE's name with '#', and read temporary tables only in a base query without a WITH";

    private static string[] Messages(GeneratorRun run, string id) =>
        run.GeneratorDiagnostics.Where(d => d.Id == id).Select(d => d.GetMessage(CultureInfo.InvariantCulture)).ToArray();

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

    /// <summary>
    /// A CTE and a reference to it spelled differently (the CTE's name, then the reference), keyed by an ASCII label so
    /// that a noncharacter or a lone surrogate never reaches a test name. Each binds to the CTE under at least one
    /// collation (security review rounds 3 and 4, run on SQL Server), or is a different object under a case-sensitive one.
    /// </summary>
    private static readonly Dictionary<string, (string Cte, string Reference)> _spellings = new(StringComparer.Ordinal)
    {
        // Round 4, F1: accepted at 698fb32 (no diagnostic, not renamed), and SQL Server binds them to the CTE, so the
        // composed query read the whole table.
        ["ae"] = ("Præmie", "Praemie"),                          // æ/ae, SQL_Latin1_General_CP1_CI_AS and most others
        ["ae-reverse"] = ("Praemie", "Præmie"),
        ["ae-word"] = ("Encyclopædia", "Encyclopaedia"),
        ["oe"] = ("Œuvre", "Oeuvre"),                            // Œ/Oe
        ["oe-word"] = ("manœuvre", "manoeuvre"),
        ["katakana-hiragana"] = ("アイテム", "あいてむ"),   // アイテム/あいてむ, kana-insensitive
        ["hiragana-katakana"] = ("あいてむ", "アイテム"),
        ["small-capital-i"] = ("ɪtem", "Item"),                  // ɪ, the default collation
        ["small-capital-i-sample"] = ("order_lɪnes", "order_lines"),   // the sample's cross-tenant read (180 for 60)
        ["small-capital-j"] = ("ᴊobs", "Jobs"),
        ["s-comma"] = ("ItemȘ", "Item"),                         // Ș: no weight under SQL_Latin1_General_CP1_CI_AS
        ["emoji"] = ("Item😀", "Item"),                     // U+1F600, no weight there either
        ["tag-character"] = ("It󠁁em", "Item"),             // U+E0041
        ["heta"] = ("ItͰem", "Item"),                            // _100 collations
        ["thorn"] = ("Þor", "Thor"),                             // Þ/Th, CI collations
        ["l-stroke"] = ("łodz", "lodz"),                         // ł, CI_AI
        ["d-stroke"] = ("Đak", "Dak"),                           // Đ, CI_AI
        ["h-bar"] = ("ħa", "ha"),                                // ħ, CI_AI
        ["hungarian-ssz"] = ("Asszony", "Aszszony"),                  // ssz/szsz, pure ASCII, Hungarian_CI_AS
        ["hungarian-ssz-reverse"] = ("Aszszony", "Asszony"),

        // Refused at 698fb32 only on a build host with ICU: under invariant globalization Normalize(FormKD) did nothing.
        ["fi-ligature"] = ("ﬁle", "file"),
        ["superscript-two"] = ("Item²", "Item2"),
        ["kelvin"] = ("Ka", "Ka"),
        ["s-caron"] = ("Škoda", "Skoda"),
        ["o-macron"] = ("Ōrder", "Order"),

        // Refused at 698fb32 by the loose key (round 3, F1).
        ["fullwidth"] = ("Ｉtem", "Item"),
        ["fullwidth-reference"] = ("Item", "ＩTEM"),
        ["dotted-capital-i"] = ("İtem", "Item"),
        ["dotless-i"] = ("Item", "ıtem"),
        ["sharp-s"] = ("straße", "strasse"),
        ["sharp-s-upper"] = ("STRASSE", "straße"),
        ["accent"] = ("café", "cafe"),
        ["accent-reverse"] = ("cafe", "café"),
        ["zero-width"] = ("Item", "I​tem"),
        ["combining-accent"] = ("état", "état"),

        // Renamed at 698fb32 (equal ignoring case), though under a case-sensitive collation the reference is the table.
        ["case"] = ("ITEM", "Item"),
        ["case-lower"] = ("Item", "item"),

        // OMSQL018 at 698fb32: Normalize threw on them.
        ["noncharacter-fffe"] = ("Item￾", "Item"),
        ["noncharacter-fffe-reference"] = ("Item", "Item￾"),
        ["lone-surrogate"] = ("It\uD800em", "Item"),
        ["lone-surrogate-reference"] = ("Item", "It\uD800em"),
    };

    public static TheoryData<string> SpellingLabels => new(_spellings.Keys);

    [Theory]
    [MemberData(nameof(SpellingLabels))]
    public void A_reference_spelled_otherwise_than_its_CTE_is_OMSQL026(string label)
    {
        var (cte, reference) = _spellings[label];
        var run = Run($"WITH {Quote(cte)} AS (SELECT ItemId, Sku FROM dbo.{Quote(reference)} WHERE WarehouseCode = @t) SELECT ItemId, Sku FROM {Quote(reference)}", reference);

        var error = run.GeneratorDiagnostics.Should().ContainSingle().Which;
        error.Id.Should().Be("OMSQL026");
        error.Severity.Should().Be(DiagnosticSeverity.Error);
        var message = error.GetMessage(CultureInfo.InvariantCulture);
        message.Should().Be(Unqualified(reference));
        message.Should().Contain("'" + reference + "'", "the reference reaches the generator as written, whatever its characters");
        Code(run).Should().NotContain("SqlSourceDescription", "a refused base generates no source");
    }

    [Theory]
    // FROM, JOIN, EXISTS, a scalar subquery, APPLY, a derived table, IN, UNION: every one-part table name, wherever it is.
    [InlineData("WITH a AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT a.ItemId, a.Sku FROM a JOIN Item AS i ON i.ItemId = a.ItemId", "Item")]
    [InlineData("WITH a AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT a.ItemId, a.Sku FROM a WHERE EXISTS (SELECT 1 FROM Item AS i WHERE i.ItemId = a.ItemId)", "Item")]
    [InlineData("WITH a AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT a.ItemId, (SELECT MAX(i.Sku) FROM Item AS i WHERE i.ItemId = a.ItemId) AS Sku FROM a", "Item")]
    [InlineData("WITH a AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT a.ItemId, x.Sku FROM a CROSS APPLY (SELECT TOP 1 i.Sku FROM Item AS i WHERE i.ItemId = a.ItemId) AS x", "Item")]
    [InlineData("WITH a AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT d.ItemId, d.Sku FROM (SELECT i.ItemId, i.Sku FROM Item AS i JOIN a ON a.ItemId = i.ItemId) AS d", "Item")]
    [InlineData("WITH a AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT a.ItemId, a.Sku FROM a WHERE a.ItemId IN (SELECT ItemId FROM Item) UNION ALL SELECT ItemId, Sku FROM Item WHERE 1 = 0", "Item")]
    // Inside a CTE.
    [InlineData("WITH a AS (SELECT ItemId, Sku FROM Item WHERE WarehouseCode = @t) SELECT ItemId, Sku FROM a", "Item")]
    [InlineData("WITH Item AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t), b AS (SELECT ItemId, Sku FROM Ｉtem) SELECT ItemId, Sku FROM b", "Ｉtem")]
    // F2: inside 'a', the CTE Item is not defined yet, so SQL Server binds Item to a table (formerly left alone).
    [InlineData("WITH a AS (SELECT i.ItemId, i.Sku FROM Item AS i WHERE i.WarehouseCode = @t), Item AS (SELECT ItemId, Sku FROM a) SELECT x.ItemId, x.Sku FROM Item AS x", "Item")]
    [InlineData("WITH a AS (SELECT ItemId, Sku FROM Item WHERE WarehouseCode = @t), Item AS (SELECT ItemId, Sku FROM a UNION ALL SELECT i.ItemId + 100, i.Sku FROM Item i WHERE i.ItemId < 0) SELECT ItemId, Sku FROM Item", "Item")]
    // A table unrelated to every CTE, an accented one included (formerly left alone).
    [InlineData("WITH priced AS (SELECT ItemId, Sku FROM café) SELECT p.ItemId, p.Sku FROM priced p JOIN dbo.Item i ON i.ItemId = p.ItemId WHERE i.WarehouseCode = @t", "café")]
    // A one-part table-valued function, a full-text table. (A temporary table, '#t', is the '#' rule's: see below.)
    [InlineData("WITH a AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT a.ItemId, a.Sku FROM a CROSS APPLY fn(a.ItemId) AS f", "fn")]
    [InlineData("WITH a AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT a.ItemId, a.Sku FROM a JOIN CONTAINSTABLE(Item, Sku, 'x') AS k ON k.[KEY] = a.ItemId", "Item")]
    // Case (formerly renamed): under a case-sensitive collation 'items' is the table.
    [InlineData("WITH ITEMS AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT items.ItemId, Items.Sku FROM items", "items")]
    public void Every_other_table_name_without_a_schema_in_a_base_with_a_WITH_is_OMSQL026(string sql, string reference)
    {
        var run = Run(sql);

        Messages(run, "OMSQL026").Should().Equal(new[] { Unqualified(reference) }, "one error per name, however often it is used");
        Code(run).Should().NotContain("SqlSourceDescription");
    }

    private static void RefusedForHash(GeneratorRun run, params string[] messages)
    {
        run.GeneratorDiagnostics.Should().OnlyContain(d => d.Id == "OMSQL026" && d.Severity == DiagnosticSeverity.Error);
        Messages(run, "OMSQL026").Should().Equal(messages, "the CTE and each reference, once per name, in the order they are written");
        Code(run).Should().NotContain("SqlSourceDescription", "a refused base generates no source");
    }

    // Security review round 5, B (accepted at 230e606): SQL Server ignores the server, database and schema in front of a
    // name that starts with '#', so each of these binds to the CTE named [#Item] or [##Item] (run on SQL Server: written
    // [1,2]). Qualified, the reference was neither renamed nor refused, so the composed query read a temporary table: Msg
    // 208 without one, every row with a session's #Item or a global ##Item another session created (the sample: 180 lines
    // for tenant 2's 60). The CTE's name and the reference are each refused.
    [Theory]
    [InlineData("tempdb..#Item", "tempdb..#Item")]
    [InlineData("tempdb.dbo.#Item", "tempdb.dbo.#Item")]
    [InlineData("dbo.#Item", "dbo.#Item")]
    [InlineData("nosuch.#Item", "nosuch.#Item")]
    [InlineData(".#Item", ".#Item")]
    [InlineData("..#Item", "..#Item")]
    [InlineData("...#Item", "...#Item")]
    [InlineData("nosrv.tempdb.dbo.#Item", "nosrv.tempdb.dbo.#Item")]
    [InlineData("tempdb..[#Item]", "tempdb..[#Item]")]
    [InlineData("tempdb..[#Item ]", "tempdb..[#Item ]")]
    [InlineData("[tempdb].[dbo].[#Item]", "[tempdb].[dbo].[#Item]")]
    [InlineData("tempdb..#Item AS i", "tempdb..#Item")]
    [InlineData("tempdb..##Item", "tempdb..##Item")]
    [InlineData("dbo.##Item", "dbo.##Item")]
    [InlineData(".##Item", ".##Item")]
    public void A_qualified_reference_to_a_CTE_named_with_a_hash_is_OMSQL026(string from, string reference)
    {
        var cte = from.Contains("##", StringComparison.Ordinal) ? "##Item" : "#Item";
        var run = Run($"WITH [{cte}] AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT ItemId, Sku FROM {from}");

        RefusedForHash(run, TempName("CTE", cte), TempName("table reference", reference));
    }

    [Theory]
    // The reviewer's other positions: a JOIN, an EXISTS, a later CTE's body.
    [InlineData("WITH [#Item] AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT i.ItemId, i.Sku FROM dbo.Item d JOIN tempdb..#Item AS i ON i.ItemId = d.ItemId",
        "#Item", "tempdb..#Item")]
    [InlineData("WITH [#mine] AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT d.ItemId, d.Sku FROM dbo.Item d WHERE EXISTS (SELECT 1 FROM dbo.#mine m WHERE m.ItemId = d.ItemId)",
        "#mine", "dbo.#mine")]
    [InlineData("WITH [#mine] AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t), b AS (SELECT ItemId, Sku FROM tempdb..#mine) SELECT ItemId, Sku FROM b",
        "#mine", "tempdb..#mine")]
    // Spelled exactly (formerly renamed), quoted either way: the '#' rule needs no collation either.
    [InlineData("WITH [#Item] AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT ItemId, Sku FROM [#Item]", "#Item", "[#Item]")]
    [InlineData("WITH \"#Item\" AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT ItemId, Sku FROM \"#Item\"", "#Item", "\"#Item\"")]
    public void A_CTE_named_with_a_hash_and_its_references_are_OMSQL026_wherever_they_are(string sql, string cte, string reference)
    {
        RefusedForHash(Run(sql), TempName("CTE", cte), TempName("table reference", reference));
    }

    [Theory]
    // A CTE whose name starts with '#', referenced only by later CTEs that never mention it, or not at all.
    [InlineData("WITH [#mine] AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t), b AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT ItemId, Sku FROM b", "#mine")]
    [InlineData("WITH b AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t), [##g] AS (SELECT ItemId, Sku FROM b) SELECT ItemId, Sku FROM b", "##g")]
    [InlineData("WITH [#] AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t), b AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT ItemId, Sku FROM b", "#")]
    public void A_CTE_named_with_a_hash_is_OMSQL026(string sql, string cte)
    {
        RefusedForHash(Run(sql), TempName("CTE", cte));
    }

    [Theory]
    // No CTE starts with '#': the reference is refused all the same, qualified or not, since the CTE rule alone depends on
    // the CTE's first character, and a collation may equate a CTE such as [<zero-width space>#Item] with #Item.
    [InlineData("WITH a AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT a.ItemId, a.Sku FROM a JOIN #t AS t ON t.ItemId = a.ItemId", "#t")]
    [InlineData("WITH a AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT a.ItemId, a.Sku FROM a JOIN tempdb..#t AS t ON t.ItemId = a.ItemId", "tempdb..#t")]
    [InlineData("WITH a AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT a.ItemId, a.Sku FROM a JOIN dbo.##t AS t ON t.ItemId = a.ItemId", "dbo.##t")]
    [InlineData("WITH a AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT a.ItemId, a.Sku FROM a JOIN [tempdb].[dbo].[#t] AS t ON t.ItemId = a.ItemId", "[tempdb].[dbo].[#t]")]
    [InlineData("WITH [​#Item] AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT ItemId, Sku FROM tempdb..#Item", "tempdb..#Item")]
    // Used twice: one error. In a full-text table: refused there too.
    [InlineData("WITH a AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT a.ItemId, a.Sku FROM a JOIN tempdb..#t AS t ON t.ItemId = a.ItemId WHERE EXISTS (SELECT 1 FROM tempdb..#t AS u WHERE u.ItemId = a.ItemId)", "tempdb..#t")]
    [InlineData("WITH a AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT a.ItemId, a.Sku FROM a JOIN CONTAINSTABLE(tempdb..#t, Sku, 'x') AS k ON k.[KEY] = a.ItemId", "tempdb..#t")]
    public void A_temporary_table_in_a_base_with_a_WITH_is_OMSQL026_qualified_or_not(string sql, string reference)
    {
        RefusedForHash(Run(sql), TempName("table reference", reference));
    }

    [Fact]
    public void The_hash_rule_applies_only_to_a_source_with_a_WITH()
    {
        // No WITH: nothing is hoisted from this base, and every hoisted CTE's name starts with its prefix ("oa").
        Run("SELECT t.ItemId, t.Sku FROM tempdb..#t AS t JOIN dbo.Item AS i ON i.ItemId = t.ItemId WHERE i.WarehouseCode = @t").GeneratorDiagnostics.Should().BeEmpty();

        // Not a source: the SQL runs as written.
        var run = RunSource("""
            public sealed record P(int ItemId, string Sku);
            [Sql("WITH [#Item] AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT ItemId, Sku FROM tempdb..#Item")]
            public static partial Task<IReadOnlyList<P>> Q(ISqlSession session, [SqlParam("varchar(10)")] string t, CancellationToken ct);
            """);
        run.GeneratorDiagnostics.Should().BeEmpty();
        run.CompilationErrors.Should().BeEmpty();
    }

    [Fact]
    public void An_exact_reference_is_renamed()
    {
        var run = Run("WITH Item AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t), [Active Items] AS (SELECT ItemId, Sku FROM Item) SELECT a.ItemId, a.Sku FROM [Active Items] AS a JOIN Item ON Item.ItemId = a.ItemId");

        run.GeneratorDiagnostics.Should().BeEmpty();
        run.CompilationErrors.Should().BeEmpty();
        var prefix = Prefix(run);
        Code(run).Should().Contain("@\"" + prefix + "Item AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = \"")
            .And.Contain(", [" + prefix + "Active Items] AS (SELECT ItemId, Sku FROM " + prefix + "Item AS Item)\"")
            .And.Contain("@\"SELECT a.ItemId, a.Sku FROM [" + prefix + "Active Items] AS a JOIN " + prefix + "Item AS Item ON Item.ItemId = a.ItemId\"");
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

    [Fact]
    public void A_reference_that_differs_only_in_trailing_spaces_is_renamed_and_keeps_its_spelling_as_the_alias()
    {
        var run = Run("WITH Item AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT ItemId, Sku FROM [Item ]");

        run.GeneratorDiagnostics.Should().BeEmpty();
        run.CompilationErrors.Should().BeEmpty();
        var prefix = Prefix(run);
        Code(run).Should().Contain("@\"" + prefix + "Item AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = \"")
            .And.Contain("@\"SELECT ItemId, Sku FROM [" + prefix + "Item] AS [Item ]\"");
    }

    [Theory]
    // A schema-qualified name whose last part doesn't start with '#' never binds to a CTE, whatever its spelling: it stays
    // the table.
    [InlineData("WITH item AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT i.ItemId, i.Sku FROM dbo.item AS i JOIN item ON item.ItemId = i.ItemId",
        "FROM dbo.item AS i JOIN {0}item AS item ON item.ItemId = i.ItemId")]
    [InlineData("WITH Item AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT x.ItemId, x.Sku FROM ..Item AS x JOIN Item ON Item.ItemId = x.ItemId",
        "FROM ..Item AS x JOIN {0}Item AS Item ON Item.ItemId = x.ItemId")]
    // An exact name that is not ASCII; built-in rowset functions, which take no schema.
    [InlineData("WITH İtem AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT ItemId, Sku FROM İtem", "FROM {0}İtem AS İtem")]
    [InlineData("WITH Item AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT ItemId, Sku FROM Item WHERE Sku IN (SELECT value FROM STRING_SPLIT('A1,A2', ','))",
        "FROM {0}Item AS Item WHERE Sku IN (SELECT value FROM STRING_SPLIT('A1,A2', ','))")]
    [InlineData("WITH Item AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT ItemId, Sku FROM Item WHERE ItemId IN (SELECT CAST(value AS int) FROM OPENJSON('[1,2]'))",
        "FROM {0}Item AS Item WHERE ItemId IN (SELECT CAST(value AS int) FROM OPENJSON('[1,2]'))")]
    // Names that differ in more than case are two CTEs, each referenced exactly.
    [InlineData("WITH [アイ] AS (SELECT ItemId, Sku FROM dbo.Item), [あい] AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT ItemId, Sku FROM [あい]",
        "FROM [{0}あい] AS [あい]")]
    public void Qualified_names_and_exact_references_need_no_diagnostic(string sql, string expected)
    {
        var run = Run(sql);

        run.GeneratorDiagnostics.Should().BeEmpty();
        run.CompilationErrors.Should().BeEmpty();
        Code(run).Should().Contain(string.Format(CultureInfo.InvariantCulture, expected, Prefix(run)));
    }

    [Fact]
    public void A_CTE_does_not_see_the_CTEs_after_it_so_the_table_there_keeps_its_schema()
    {
        // F2: in 'a', Item is defined after it, so SQL Server binds a name there to the table; renaming it to the CTE made
        // every request a 500 (Msg 208). Unqualified, that name is now OMSQL026; qualified, it stays the table, and the
        // query and later CTEs see Item, the CTE.
        var run = Run("WITH a AS (SELECT i.ItemId, i.Sku FROM dbo.Item AS i WHERE i.WarehouseCode = @t), Item AS (SELECT ItemId, Sku FROM a) SELECT x.ItemId, x.Sku FROM Item AS x");

        run.GeneratorDiagnostics.Should().BeEmpty();
        run.CompilationErrors.Should().BeEmpty();
        var prefix = Prefix(run);
        Code(run).Should().Contain("@\"" + prefix + "a AS (SELECT i.ItemId, i.Sku FROM dbo.Item AS i WHERE i.WarehouseCode = \"")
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

    [Theory]
    // Round 4: the lookup took the first CTE equal ignoring case, so under a case-sensitive collation (or Turkish_CI_AS)
    // the reference to [Item] was renamed to the unfiltered [item].
    [InlineData("WITH [item] AS (SELECT ItemId, Sku FROM dbo.Item), [Item] AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT ItemId, Sku FROM [Item]", "item", "Item")]
    [InlineData("WITH [ITEM] AS (SELECT ItemId, Sku FROM dbo.Item), [item] AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT ItemId, Sku FROM [item]", "ITEM", "item")]
    [InlineData("WITH [σa] AS (SELECT ItemId, Sku FROM dbo.Item), [ςa] AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT ItemId, Sku FROM [ςa]", "σa", "ςa")]
    [InlineData("WITH [Äpfel] AS (SELECT ItemId, Sku FROM dbo.Item), [äpfel] AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT ItemId, Sku FROM [äpfel]", "Äpfel", "äpfel")]
    // Trailing spaces and identical names: SQL Server refuses them under every collation (Msg 239).
    [InlineData("WITH [Item] AS (SELECT ItemId, Sku FROM dbo.Item), [Item ] AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT ItemId, Sku FROM [Item ]", "Item", "Item ")]
    [InlineData("WITH a AS (SELECT ItemId, Sku FROM dbo.Item), a AS (SELECT ItemId, Sku FROM dbo.Item WHERE WarehouseCode = @t) SELECT ItemId, Sku FROM a", "a", "a")]
    public void Two_CTEs_named_alike_ignoring_case_are_OMSQL028(string sql, string first, string second)
    {
        var run = Run(sql);

        var error = run.GeneratorDiagnostics.Should().ContainSingle().Which;
        error.Id.Should().Be("OMSQL028");
        error.Severity.Should().Be(DiagnosticSeverity.Error);
        error.GetMessage(CultureInfo.InvariantCulture).Should().Be(SameName(first, second));
        Code(run).Should().NotContain("SqlSourceDescription");
    }

    [Fact]
    public void The_rule_applies_only_to_a_source_with_a_WITH()
    {
        // No WITH: nothing is hoisted from this base, and other bases' CTEs carry their own prefix.
        Run("SELECT i.ItemId, i.Sku FROM Item AS i WHERE i.WarehouseCode = @t").GeneratorDiagnostics.Should().BeEmpty();

        // Not a source: the SQL runs as written.
        var run = RunSource("""
            public sealed record P(int ItemId, string Sku);
            [Sql("WITH a AS (SELECT ItemId, Sku FROM Item WHERE WarehouseCode = @t) SELECT a.ItemId, a.Sku FROM a JOIN ITEM AS i ON i.ItemId = a.ItemId")]
            public static partial Task<IReadOnlyList<P>> Q(ISqlSession session, [SqlParam("varchar(10)")] string t, CancellationToken ct);
            """);
        run.GeneratorDiagnostics.Should().BeEmpty();
        run.CompilationErrors.Should().BeEmpty();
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
