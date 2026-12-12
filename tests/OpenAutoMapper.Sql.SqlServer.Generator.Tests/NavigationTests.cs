using System;
using System.Linq;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace OpenAutoMapper.Sql.SqlServer.Generator.Tests;

/// <summary>
/// Navigation-shaped members of [Sql] result types (1.4.0 S3): <c>[assembly: SqlNavigations(SqlNavigationHandling.Ignore)]</c>
/// or <c>[SqlResult(Navigations = …)]</c> (the type wins) leaves EF-scaffold-shaped navigations unbound; scalars stay
/// strict; without the opt-in nothing changes (OMSQL011).
/// </summary>
public sealed class NavigationTests
{
    private const string Entities = """

        namespace Probe;

        public interface ITagged { }
        public sealed class Warehouse { public string WarehouseCode { get; set; } = ""; }
        public sealed class Shipment { public string ShipmentNo { get; set; } = ""; }
        public struct Money { public decimal Amount; }

        // As EF Core scaffolds an entity: virtual navigations, a collection initialized.
        public partial class Item
        {
            public int ItemId { get; set; }
            public string Sku { get; set; } = "";
            public string? Name { get; set; }
            public virtual Warehouse? Warehouse { get; set; }
            public virtual ICollection<Shipment> Shipments { get; set; } = new List<Shipment>();
            public virtual Shipment[]? Recent { get; set; }
            public virtual IReadOnlyList<ITagged> Tags { get; set; } = Array.Empty<ITagged>();
            public ITagged? Tag { get; set; }
        }

        public sealed record ItemRecord(int ItemId, string Sku, Warehouse? Warehouse);
        """;

    private static GeneratorRun Run(string attributes, string members, string entities = Entities) => GeneratorHarness.Run(
        GeneratorHarness.Metadata,
        GeneratorHarness.Usings + "\n" + attributes + "\n" + entities + $$"""

        public static partial class Q
        {
            {{members}}
        }
        """);

    private const string Query = """
        [Sql("SELECT ItemId, Sku, Name FROM dbo.Item WHERE ItemId = @id;")]
        public static partial Task<Item?> Get(ISqlSession s, int id, CancellationToken ct);
        """;

    [Fact]
    public void Without_the_opt_in_each_navigation_is_OMSQL011_as_before()
    {
        var run = Run("", Query);
        run.Ids().Where(id => id == "OMSQL011").Should().HaveCount(5);
        run.GeneratorDiagnostics.Select(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)).Should().Contain(m => m.Contains("'Probe.Item.Warehouse'", StringComparison.Ordinal));
    }

    [Fact]
    public void Under_the_opt_in_navigations_bind_to_no_column_and_keep_their_initializers()
    {
        var run = Run("[assembly: SqlNavigations(SqlNavigationHandling.Ignore)]", Query);
        run.GeneratorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        run.CompilationErrors.Should().BeEmpty();
        var source = run.GeneratedSources.Single();
        source.Should().Contain("new global::Probe.Item { ItemId = ").And.NotContain("Warehouse =").And.NotContain("Shipments =");
        source.Should().NotContain("throw new global::System.InvalidOperationException", "the method is generated, not a stub");

        // OMSQL026 is off by default; turned on, it lists them.
        run.Ids().Should().NotContain("OMSQL026");
        var compilation = GeneratorHarness.CreateCompilation([GeneratorHarness.Metadata, GeneratorHarness.Usings + "\n[assembly: SqlNavigations(SqlNavigationHandling.Ignore)]\n" + Entities + "\npublic static partial class Q {\n" + Query + "\n}"], []);
        compilation = compilation.WithOptions(compilation.Options.WithSpecificDiagnosticOptions([new("OMSQL026", ReportDiagnostic.Info)]));
        CSharpGeneratorDriver.Create(new SqlServerGenerator().AsSourceGenerator()).RunGeneratorsAndUpdateCompilation(compilation, out _, out var reported);
        reported.Where(d => d.Id == "OMSQL026").Select(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture))
            .Should().HaveCount(5).And.Contain("Member 'Probe.Item.Shipments' of 'Probe.Q.Get' binds to no column: its type is a class, an interface or a collection of one, and the navigation handling is Ignore");
    }

    [Fact]
    public void Scalars_and_value_types_stay_strict_under_the_opt_in()
    {
        var entities = Entities.Replace("public ITagged? Tag { get; set; }", "public ITagged? Tag { get; set; }\n    public decimal Price { get; set; }\n    public Money Total { get; set; }", StringComparison.Ordinal);
        var run = Run("[assembly: SqlNavigations(SqlNavigationHandling.Ignore)]", Query, entities);
        run.GeneratorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Id + " " + d.GetMessage(System.Globalization.CultureInfo.InvariantCulture))
            .Should().HaveCount(2).And.Contain(m => m.Contains("Item.Price'", StringComparison.Ordinal)).And.Contain(m => m.Contains("Item.Total'", StringComparison.Ordinal));
    }

    [Fact]
    public void The_types_setting_wins_over_the_assemblys()
    {
        var optedOut = Run("[assembly: SqlNavigations(SqlNavigationHandling.Ignore)]", Query, Entities.Replace("public partial class Item", "[SqlResult(Navigations = SqlNavigationHandling.Error)]\npublic partial class Item", StringComparison.Ordinal));
        optedOut.Ids().Where(id => id == "OMSQL011").Should().HaveCount(5);
        var optedIn = Run("", Query, Entities.Replace("public partial class Item", "[SqlResult(Navigations = SqlNavigationHandling.Ignore)]\npublic partial class Item", StringComparison.Ordinal));
        optedIn.GeneratorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
    }

    [Fact]
    public void A_record_gets_default_for_its_navigation_parameter()
    {
        var run = Run("[assembly: SqlNavigations(SqlNavigationHandling.Ignore)]", """
            [Sql("SELECT ItemId, Sku FROM dbo.Item;")]
            public static partial Task<IReadOnlyList<ItemRecord>> All(ISqlSession s, CancellationToken ct);
            """);
        run.GeneratorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        run.CompilationErrors.Should().BeEmpty();
        run.GeneratedSources.Single().Should().Contain("new global::Probe.ItemRecord(").And.Contain("default!)");
    }

    [Fact]
    public void Changing_the_assembly_setting_in_another_file_regenerates_the_methods()
    {
        var first = GeneratorHarness.Run(GeneratorHarness.Metadata, GeneratorHarness.Usings + Entities + "\npublic static partial class Q {\n" + Query + "\n}", "// none");
        first.Ids().Should().Contain("OMSQL011");
        var edited = first.Input.ReplaceSyntaxTree(first.Input.SyntaxTrees.Last(), CSharpSyntaxTree.ParseText("[assembly: OpenAutoMapper.Sql.SqlNavigations(OpenAutoMapper.Sql.SqlNavigationHandling.Ignore)]", (CSharpParseOptions)first.Input.SyntaxTrees.First().Options, path: "Source2.cs"));
        var result = first.Driver.RunGenerators(edited).GetRunResult().Results.Single();
        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        result.GeneratedSources.Single(s => s.HintName.Contains("Get", StringComparison.Ordinal)).SourceText.ToString().Should().Contain("new global::Probe.Item { ItemId = ");
    }

    [Fact]
    public void A_record_with_and_without_defaults_on_its_navigations_compiles()
    {
        var run = Run("[assembly: SqlNavigations(SqlNavigationHandling.Ignore)]", """
            [Sql("SELECT ItemId, Sku FROM dbo.Item;")]
            public static partial Task<IReadOnlyList<Mixed>> All(ISqlSession s, CancellationToken ct);
            """, Entities + "\npublic sealed record Mixed(int ItemId, string Sku, Warehouse? Warehouse, IReadOnlyList<Shipment>? Shipments = null);\n");
        run.GeneratorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        run.CompilationErrors.Should().BeEmpty();
        run.GeneratedSources.Single().Should().Contain("Warehouse: default!").And.NotContain("Shipments:");
    }

    [Fact]
    public void A_required_navigation_is_set_to_default()
    {
        var run = Run("[assembly: SqlNavigations(SqlNavigationHandling.Ignore)]", Query,
            Entities.Replace("public virtual Warehouse? Warehouse { get; set; }", "public required virtual Warehouse Warehouse { get; set; }", StringComparison.Ordinal));
        run.GeneratorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        run.CompilationErrors.Should().BeEmpty();
        run.GeneratedSources.Single().Should().Contain("Warehouse = default!");
    }

    [Fact]
    public void A_column_selected_into_a_navigation_is_a_type_mismatch_not_a_column_without_member()
    {
        var run = Run("[assembly: SqlNavigations(SqlNavigationHandling.Ignore)]", """
            [Sql("SELECT ItemId, Sku, Name, WarehouseCode AS Warehouse FROM dbo.Item WHERE ItemId = @id;")]
            public static partial Task<Item?> Get(ISqlSession s, int id, CancellationToken ct);
            """);
        run.Ids().Where(id => id.StartsWith("OMSQL01", StringComparison.Ordinal)).Should().Equal("OMSQL012");
    }

    [Fact]
    public void A_reader_under_the_opt_in_doesnt_look_navigations_up()
    {
        const string reader = """
            [SqlReader]
            public static partial Task<IReadOnlyList<Item>> Read(System.Data.Common.DbCommand command, CancellationToken ct);
            """;
        var optedIn = Run("[assembly: SqlNavigations(SqlNavigationHandling.Ignore)]", reader);
        optedIn.GeneratorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        optedIn.CompilationErrors.Should().BeEmpty();
        optedIn.GeneratedSources.Single().Should().Contain("\"ItemId\"").And.NotContain("\"Shipments\"").And.NotContain("\"Warehouse\"");
        Run("", reader).Ids().Should().Contain("OMSQL012", "without the opt-in a reader rejects a navigation's type, as before");
    }

    [Fact]
    public void With_the_opt_in_an_unrelated_edit_leaves_every_output_cached()
    {
        var first = GeneratorHarness.Run(GeneratorHarness.Metadata, GeneratorHarness.Usings + "\n[assembly: SqlNavigations(SqlNavigationHandling.Ignore)]\n" + Entities + "\npublic static partial class Q {\n" + Query + "\n}", "class Other { }");
        var edited = first.Input.ReplaceSyntaxTree(first.Input.SyntaxTrees.Last(), CSharpSyntaxTree.ParseText("class Other { int _x; }", (CSharpParseOptions)first.Input.SyntaxTrees.First().Options, path: "Source2.cs"));
        var result = first.Driver.RunGenerators(edited).GetRunResult().Results.Single();
        result.TrackedSteps["SqlNavigations"].SelectMany(s => s.Outputs).Should().NotBeEmpty().And.OnlyContain(o => o.Reason == IncrementalStepRunReason.Cached || o.Reason == IncrementalStepRunReason.Unchanged);
        result.TrackedOutputSteps.SelectMany(s => s.Value).SelectMany(s => s.Outputs).Should().NotBeEmpty().And.OnlyContain(o => o.Reason == IncrementalStepRunReason.Cached);
    }

    [Fact]
    public void A_constructor_that_sets_required_members_keeps_them()
    {
        var run = Run("[assembly: SqlNavigations(SqlNavigationHandling.Ignore)]", Query, Entities.Replace(
            "public virtual ICollection<Shipment> Shipments { get; set; } = new List<Shipment>();",
            "[System.Diagnostics.CodeAnalysis.SetsRequiredMembers] public Item() { Shipments = new List<Shipment>(); }\n    public required virtual ICollection<Shipment> Shipments { get; set; }",
            StringComparison.Ordinal));
        run.GeneratorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        run.CompilationErrors.Should().BeEmpty();
        run.GeneratedSources.Single().Should().NotContain("Shipments = default!", "the constructor set it; the initializer would overwrite it with null");
    }

    [Fact]
    public void Keyword_named_and_SqlIgnore_required_members_compile()
    {
        var run = Run("[assembly: SqlNavigations(SqlNavigationHandling.Ignore)]", Query, Entities.Replace(
            "public ITagged? Tag { get; set; }",
            "public ITagged? Tag { get; set; }\n    public required Warehouse @event { get; set; }\n    [SqlIgnore] public required string Note { get; set; }",
            StringComparison.Ordinal));
        run.GeneratorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        run.CompilationErrors.Should().BeEmpty();
        run.GeneratedSources.Single().Should().Contain("@event = default!").And.Contain("Note = default!");

        var withoutOptIn = Run("", """
            [Sql("SELECT ItemId, Sku FROM dbo.Item;")]
            public static partial Task<IReadOnlyList<Tagged>> All(ISqlSession s, CancellationToken ct);
            """, Entities + "\npublic sealed class Tagged { public int ItemId { get; set; } public string Sku { get; set; } = \"\"; [SqlIgnore] public required string Note { get; set; } }\n");
        withoutOptIn.CompilationErrors.Should().BeEmpty("a required [SqlIgnore] property is set to default! (CS9035 before)");
    }

    [Fact]
    public void A_SqlIgnore_property_that_hides_a_base_one_leaves_it_bound_as_in_1_3_1()
    {
        var run = Run("", """
            [Sql("SELECT ItemId, Sku FROM dbo.Item;")]
            public static partial Task<IReadOnlyList<HidingRow>> All(ISqlSession s, CancellationToken ct);
            """, Entities + "\npublic class BaseRow { public int ItemId { get; set; } public virtual string Sku { get; set; } = \"\"; }\npublic sealed class HidingRow : BaseRow { [SqlIgnore] public override string Sku { get; set; } = \"\"; }\n");
        run.GeneratorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        run.CompilationErrors.Should().BeEmpty();
        run.GeneratedSources.Single().Should().Contain("Sku = ", "the base property's name is bound, as the 1.3.1 generator did");
    }

    [Fact]
    public void A_required_SqlIgnore_override_of_a_navigation_compiles_under_the_opt_in()
    {
        var run = Run("[assembly: SqlNavigations(SqlNavigationHandling.Ignore)]", """
            [Sql("SELECT ItemId FROM dbo.Item;")]
            public static partial Task<IReadOnlyList<Derived>> All(ISqlSession s, CancellationToken ct);
            """, Entities + "\npublic class BaseRow { public int ItemId { get; set; } public virtual Warehouse? Wh { get; set; } }\npublic sealed class Derived : BaseRow { [SqlIgnore] public required override Warehouse? Wh { get; set; } }\n");
        run.GeneratorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();
        run.CompilationErrors.Should().BeEmpty("the required member is set to default! (CS9035 otherwise)");
        run.GeneratedSources.Single().Should().Contain("Wh = default!");
    }
}
