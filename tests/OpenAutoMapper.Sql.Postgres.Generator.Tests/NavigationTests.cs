using System;
using System.Globalization;
using System.Linq;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Xunit;
using static OpenAutoMapper.Sql.Postgres.Generator.Tests.GeneratorHarness;

namespace OpenAutoMapper.Sql.Postgres.Generator.Tests;

/// <summary>
/// Navigation-shaped members of [Sql] result types (1.4.0 S3) in the PostgreSQL generator: described queries are checked
/// at build time, undescribed ones bind by name at run time; under the opt-in navigations take part in neither.
/// </summary>
public sealed class NavigationTests
{
    private const string Entities = """
        public sealed class Warehouse { public string Code { get; set; } = ""; }
        public sealed class Note { public string Body { get; set; } = ""; }

        public partial class Item
        {
            public long ItemId { get; set; }
            public string Sku { get; set; } = "";
            public string? Name { get; set; }
            public virtual Warehouse? Warehouse { get; set; }
            public virtual ICollection<Note> Notes { get; set; } = new List<Note>();
        }
        """;

    private const string FindSql = "select item_id, sku, name from shop.item where sku = @sku";

    private const string Find = $$"""
            [Sql("{{FindSql}}")]
            public static partial Task<Item?> FindAsync(this ISqlSession session, string sku, CancellationToken cancellationToken);
        """;

    private static readonly string _described = Usings + "\n" + Describe("Shop.Q.FindAsync", FindSql, [("sku", "text")],
        ("item_id", "bigint", "not null"), ("sku", "text", "not null"), ("name", "text", "null"));

    private static string Queries(string attributes, string entities = Entities) =>
        Usings + "\n" + attributes + "\nnamespace Shop;\n" + entities + "\npublic static partial class Q\n{\n" + Find + "\n}\n";

    [Fact]
    public void Without_the_opt_in_a_described_query_reports_each_navigation_with_a_hint()
    {
        var run = Run(Queries(""), _described);
        var messages = run.GeneratorDiagnostics.Where(d => d.Id == "OMSQL011").Select(d => d.GetMessage(CultureInfo.InvariantCulture)).ToList();
        messages.Should().HaveCount(2).And.Contain(m => m.Contains("'Shop.Item.Notes'", StringComparison.Ordinal));
        messages.Should().OnlyContain(m => m.Contains("[assembly: SqlNavigations(SqlNavigationHandling.Ignore)]", StringComparison.Ordinal));
    }

    [Fact]
    public void Under_the_assembly_opt_in_a_described_query_builds_and_leaves_them_to_their_initializers()
    {
        var run = Run(Queries("[assembly: SqlNavigations(SqlNavigationHandling.Ignore)]"), _described);
        run.GeneratorDiagnostics.Should().BeEmpty();
        run.CompilationErrors.Should().BeEmpty();
        var code = run.GeneratedSources.Single();
        code.Should().Contain("new global::Shop.Item { ItemId = __reader.GetInt64(0), Sku = __reader.GetString(1), Name = __reader.IsDBNull(2) ? null : __reader.GetString(2) }");
    }

    [Fact]
    public void Under_the_types_opt_in_an_undescribed_query_doesnt_look_them_up_by_name()
    {
        var withType = Entities.Replace("public partial class Item", "[SqlResult(Navigations = SqlNavigationHandling.Ignore)]\npublic partial class Item", StringComparison.Ordinal);
        var run = Run(Queries("", withType));
        run.Ids().Should().Equal("OMSQL021");
        run.CompilationErrors.Should().BeEmpty();
        var code = run.GeneratedSources.Single();
        code.Should().NotContain("\"Warehouse\"").And.NotContain("\"Notes\"").And.Contain("\"ItemId\"");

        var without = Run(Queries(""));
        without.Ids().Should().Equal(["OMSQL012", "OMSQL012"], "without the opt-in an undescribed query rejects a navigation's type, as before");
        without.GeneratedSources.Single().Should().Contain("has build errors");
    }

    [Fact]
    public void Scalars_stay_strict_under_the_opt_in()
    {
        var entities = Entities.Replace("public string? Name { get; set; }", "public string? Name { get; set; }\n    public decimal Price { get; set; }", StringComparison.Ordinal);
        var run = Run(Queries("[assembly: SqlNavigations(SqlNavigationHandling.Ignore)]", entities), _described);
        run.GeneratorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Id + " " + d.GetMessage(CultureInfo.InvariantCulture))
            .Should().ContainSingle().Which.Should().Contain("OMSQL011").And.Contain("Item.Price'").And.NotContain("SqlNavigations", "a scalar gets no navigation hint");
    }

    [Fact]
    public void OMSQL026_is_off_by_default_and_lists_the_members_when_turned_on()
    {
        var sources = new[] { Queries("[assembly: SqlNavigations(SqlNavigationHandling.Ignore)]"), _described };
        Run(sources).Ids().Should().BeEmpty();
        var on = Run(sources, withSqlServer: false, diagnosticOptions: [new("OMSQL026", ReportDiagnostic.Info)]);
        on.GeneratorDiagnostics.Where(d => d.Id == "OMSQL026").Select(d => d.GetMessage(CultureInfo.InvariantCulture)).Should().BeEquivalentTo(
            "Member 'Shop.Item.Warehouse' of 'Shop.Q.FindAsync' binds to no column: its type is a class, an interface or a collection of one, and the navigation handling is Ignore",
            "Member 'Shop.Item.Notes' of 'Shop.Q.FindAsync' binds to no column: its type is a class, an interface or a collection of one, and the navigation handling is Ignore");
    }

    [Fact]
    public void A_column_selected_into_a_navigation_is_a_type_mismatch()
    {
        const string sql = "select item_id, sku, name, code as warehouse from shop.item where sku = @sku";
        var source = Queries("[assembly: SqlNavigations(SqlNavigationHandling.Ignore)]").Replace(FindSql, sql, StringComparison.Ordinal);
        var description = Usings + "\n" + Describe("Shop.Q.FindAsync", sql, [("sku", "text")],
            ("item_id", "bigint", "not null"), ("sku", "text", "not null"), ("name", "text", "null"), ("warehouse", "text", "null"));
        Run(source, description).Ids().Should().Equal("OMSQL012");
    }

    [Fact]
    public void A_reader_under_the_opt_in_doesnt_look_navigations_up()
    {
        const string reader = """
                [SqlReader]
                public static partial Task<IReadOnlyList<Item>> ReadAsync(System.Data.Common.DbCommand command, CancellationToken cancellationToken);
            """;
        var source = Queries("[assembly: SqlNavigations(SqlNavigationHandling.Ignore)]").Replace(Find, reader, StringComparison.Ordinal);
        var run = Run(source);
        run.GeneratorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        run.CompilationErrors.Should().BeEmpty();
        run.GeneratedSources.Single().Should().Contain("\"ItemId\"").And.NotContain("\"Notes\"").And.NotContain("\"Warehouse\"");
    }

    [Fact]
    public void A_view_model_doesnt_take_the_setting()
    {
        const string model = """
            namespace Shop
            {
            public sealed class NoteDto { public string Text { get; init; } = ""; }

            public sealed record ItemDto
            {
                public long ItemId { get; init; }
                public string Sku { get; init; } = "";
                public NoteDto? Note { get; init; }
            }

            public static partial class Views
            {
                [Sql("select item_id, sku from shop.item")]
                public static partial SqlSource<ItemDto> Items(OpenAutoMapper.Sql.Postgres.PostgresSession session);
            }
            }
            """;
        var view = Usings + "\n" + model + "\n" + ODataAttributes;
        var described = Usings + "\n" + Describe("Shop.Views.Items", "select item_id, sku from shop.item", [], ("item_id", "bigint", "not null"), ("sku", "text", "not null"));
        var plain = Run(view, described);
        var optedIn = Run(view, described, "[assembly: OpenAutoMapper.Sql.SqlNavigations(OpenAutoMapper.Sql.SqlNavigationHandling.Ignore)]");
        plain.Ids().Should().Contain("OMSQL011");
        optedIn.Ids().Should().Equal(plain.Ids());
        optedIn.GeneratedSources.Should().Equal(plain.GeneratedSources);
    }

    [Fact]
    public void With_the_opt_in_an_unrelated_edit_leaves_every_output_cached()
    {
        var first = Run(Queries("[assembly: SqlNavigations(SqlNavigationHandling.Ignore)]"), _described, "class Other { }");
        var edited = first.Input.ReplaceSyntaxTree(first.Input.SyntaxTrees.Last(), Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText("class Other { int _x; }", (Microsoft.CodeAnalysis.CSharp.CSharpParseOptions)first.Input.SyntaxTrees.First().Options, path: "Source2.cs"));
        var result = first.Driver.RunGenerators(edited).GetRunResult().Results.Single();
        result.TrackedSteps["SqlNavigations"].SelectMany(s => s.Outputs).Should().NotBeEmpty().And.OnlyContain(o => o.Reason == IncrementalStepRunReason.Cached || o.Reason == IncrementalStepRunReason.Unchanged);
        result.TrackedOutputSteps.SelectMany(s => s.Value).SelectMany(s => s.Outputs).Should().NotBeEmpty().And.OnlyContain(o => o.Reason == IncrementalStepRunReason.Cached);
    }
}
