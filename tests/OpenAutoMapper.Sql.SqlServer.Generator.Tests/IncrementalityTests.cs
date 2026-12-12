using System.Linq;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace OpenAutoMapper.Sql.SqlServer.Generator.Tests;

/// <summary>Edits elsewhere must not re-run the binder or re-emit (ADR 0001 D4).</summary>
public sealed class IncrementalityTests
{
    private const string Query = GeneratorHarness.Usings + """

        namespace Probe;

        public static partial class Q
        {
            [Sql("SELECT Sku FROM dbo.Item WHERE ItemId = @id;")]
            public static partial Task<string?> M(ISqlSession s, int id, CancellationToken ct);
        }
        """;

    [Fact]
    public void An_unrelated_edit_leaves_every_output_cached()
    {
        var first = GeneratorHarness.Run(GeneratorHarness.Metadata, Query, "class Other { }");
        var edited = first.Input.ReplaceSyntaxTree(
            first.Input.SyntaxTrees.Last(),
            CSharpSyntaxTree.ParseText("class Other { int _x; }", new CSharpParseOptions(LanguageVersion.Latest), path: "Source2.cs"));

        var result = first.Driver.RunGenerators(edited).GetRunResult().Results.Single();

        result.TrackedSteps["SqlMethods"].SelectMany(s => s.Outputs).Should().OnlyContain(o => o.Reason == IncrementalStepRunReason.Cached || o.Reason == IncrementalStepRunReason.Unchanged);
        result.TrackedSteps["SqlMetadata"].SelectMany(s => s.Outputs).Should().OnlyContain(o => o.Reason == IncrementalStepRunReason.Unchanged || o.Reason == IncrementalStepRunReason.Cached);
        result.TrackedSteps["SqlNavigations"].SelectMany(s => s.Outputs).Should().OnlyContain(o => o.Reason == IncrementalStepRunReason.Unchanged || o.Reason == IncrementalStepRunReason.Cached);
        result.TrackedOutputSteps.SelectMany(s => s.Value).SelectMany(s => s.Outputs).Should().OnlyContain(o => o.Reason == IncrementalStepRunReason.Cached);
    }

    [Fact]
    public void A_metadata_edit_regenerates()
    {
        var first = GeneratorHarness.Run(GeneratorHarness.Metadata, Query);
        var changed = GeneratorHarness.Metadata.Replace("\"Item\", \"Sku\", \"varchar(20)\"", "\"Item\", \"Sku\", \"varchar(40)\"", System.StringComparison.Ordinal);
        var edited = first.Input.ReplaceSyntaxTree(
            first.Input.SyntaxTrees.First(),
            CSharpSyntaxTree.ParseText(changed, new CSharpParseOptions(LanguageVersion.Latest), path: "Source0.cs"));

        var result = first.Driver.RunGenerators(edited).GetRunResult().Results.Single();

        result.TrackedOutputSteps.SelectMany(s => s.Value).SelectMany(s => s.Outputs).Should().Contain(o => o.Reason == IncrementalStepRunReason.Modified);
        result.GeneratedSources.Single().SourceText.ToString().Should().Contain("varchar(40)");
    }
}
