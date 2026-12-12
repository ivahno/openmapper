using System.Linq;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;
using static OpenAutoMapper.Sql.Postgres.Generator.Tests.GeneratorHarness;

namespace OpenAutoMapper.Sql.Postgres.Generator.Tests;

/// <summary>An edit elsewhere re-reads nothing and re-emits nothing; a changed description re-emits only its method.</summary>
public sealed class IncrementalityTests
{
    private const string FindSql = "select sku from shop.item where item_id = @id";
    private const string NameSql = "select name from shop.item where item_id = @id";

    private const string Queries = Usings + $$"""

        namespace Shop;

        public static partial class Q
        {
            [Sql("{{FindSql}}")]
            public static partial Task<string?> SkuAsync(this ISqlSession session, long id, CancellationToken cancellationToken);

            [Sql("{{NameSql}}")]
            public static partial Task<string?> NameAsync(this ISqlSession session, long id, CancellationToken cancellationToken);
        }
        """;

    private static string Descriptions(string nameNullability) => Usings + "\n" +
        Describe("Shop.Q.SkuAsync", FindSql, [("id", "bigint")], ("sku", "character varying", "not null")) + "\n" +
        Describe("Shop.Q.NameAsync", NameSql, [("id", "bigint")], ("name", "text", nameNullability));

    [Fact]
    public void An_unrelated_edit_leaves_every_step_and_output_cached()
    {
        var first = Run(Queries, Descriptions("null"), "class Other { }");
        var edited = Replace(first.Input, 2, "class Other { int _x; }");

        var result = first.Driver.RunGenerators(edited).GetRunResult().Results.Single();

        foreach (var step in new[] { "PgMethods", "PgDescriptionLists", "PgDescriptions", "PgEmitInput", "SqlNavigations" })
        {
            result.TrackedSteps[step].SelectMany(s => s.Outputs).Should().OnlyContain(
                o => o.Reason == IncrementalStepRunReason.Cached || o.Reason == IncrementalStepRunReason.Unchanged, step);
        }

        result.TrackedOutputSteps.SelectMany(s => s.Value).SelectMany(s => s.Outputs).Should().OnlyContain(o => o.Reason == IncrementalStepRunReason.Cached);
    }

    [Fact]
    public void An_unrelated_edit_leaves_a_source_cached()
    {
        const string sql = "select item_id, sku from shop.item where owner = @owner";
        var source = Usings + $$"""

            namespace Shop;

            [OpenAutoMapper.OData.ODataEntity]
            public sealed record ItemDto(long ItemId, string Sku, List<ItemDto> Children);

            public static partial class S
            {
                [Sql("{{sql}}")]
                public static partial SqlSource<ItemDto> Items(PostgresSession session, string owner);
            }
            """;
        var description = Usings + "\n" + Describe("Shop.S.Items", sql, [("owner", "text")], ("item_id", "bigint", "not null"), ("sku", "character varying", "not null"));
        var first = Run(source, description, "class Other { }", ODataAttributes);
        first.GeneratorDiagnostics.Should().BeEmpty();
        var edited = Replace(first.Input, 2, "class Other { int _x; }");

        var result = first.Driver.RunGenerators(edited).GetRunResult().Results.Single();

        result.TrackedSteps["PgEmitInput"].SelectMany(s => s.Outputs).Should().OnlyContain(o => o.Reason == IncrementalStepRunReason.Cached || o.Reason == IncrementalStepRunReason.Unchanged);
        result.TrackedOutputSteps.SelectMany(s => s.Value).SelectMany(s => s.Outputs).Should().OnlyContain(o => o.Reason == IncrementalStepRunReason.Cached);
    }

    [Fact]
    public void A_changed_description_re_emits_only_its_method()
    {
        var first = Run(Queries, Descriptions("null"), "class Other { }");
        var edited = Replace(first.Input, 1, Descriptions("not null"));

        var result = first.Driver.RunGenerators(edited).GetRunResult().Results.Single();

        var outputs = result.TrackedOutputSteps.SelectMany(s => s.Value).SelectMany(s => s.Outputs).Select(o => o.Reason).ToList();
        outputs.Should().ContainSingle(r => r == IncrementalStepRunReason.Modified).And.ContainSingle(r => r == IncrementalStepRunReason.Cached);
        result.GeneratedSources.Single(s => s.HintName.Contains("NameAsync")).SourceText.ToString().Should().Contain("__reader.GetString(0)");
    }

    private static Compilation Replace(Compilation compilation, int index, string source) => compilation.ReplaceSyntaxTree(
        compilation.SyntaxTrees.ElementAt(index),
        CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest), path: $"Source{index}.cs"));
}
