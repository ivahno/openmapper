using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace OpenAutoMapper.OData.Generator.Tests;

/// <summary>An edit elsewhere leaves the models equal and the output cached; an edit to a view model regenerates it.</summary>
public sealed class IncrementalityTests
{
    private const string Entities = GeneratorHarness.Usings + """

        namespace Shop;

        [ODataEntity]
        public sealed partial record OrderDto
        {
            public int Id { get; init; }
            public Status Status { get; init; }
            public List<LineDto> Lines { get; init; } = new();
        }

        [ODataEntity]
        public sealed partial class LineDto
        {
            public int Id { get; set; }
            public int OrderId { get; set; }
            public OrderDto? Order { get; set; }
        }

        public enum Status { New, Paid }
        """;

    [Fact]
    public void An_unrelated_edit_leaves_every_output_cached()
    {
        var first = GeneratorHarness.Run(Entities, "class Other { }");
        var edited = first.Input.ReplaceSyntaxTree(first.Input.SyntaxTrees.Last(), Parse("class Other { int _x; }", "Source1.cs"));

        var result = first.Driver.RunGenerators(edited).GetRunResult().Results.Single();

        result.TrackedSteps["ODataEntities"].SelectMany(s => s.Outputs).Should().HaveCount(2)
            .And.OnlyContain(o => o.Reason == IncrementalStepRunReason.Cached || o.Reason == IncrementalStepRunReason.Unchanged);
        result.TrackedOutputSteps.SelectMany(s => s.Value).SelectMany(s => s.Outputs).Should().OnlyContain(o => o.Reason == IncrementalStepRunReason.Cached);
    }

    [Fact]
    public void Editing_a_view_model_regenerates_it()
    {
        var first = GeneratorHarness.Run(Entities);
        var edited = first.Input.ReplaceSyntaxTree(
            first.Input.SyntaxTrees.Single(),
            Parse(Entities.Replace("public Status Status { get; init; }", "public Status Status { get; init; }\n    public string? Note { get; init; }", StringComparison.Ordinal), "Source0.cs"));

        var result = first.Driver.RunGenerators(edited).GetRunResult().Results.Single();

        result.TrackedSteps["ODataEntities"].SelectMany(s => s.Outputs).Should().Contain(o => o.Reason == IncrementalStepRunReason.Modified);
        result.GeneratedSources.Single(s => s.HintName.Contains("OrderDto", StringComparison.Ordinal)).SourceText.ToString().Should().Contain("\"Note\"");
    }

    [Fact]
    public void Removing_ODataEntity_from_a_navigation_target_reports_the_navigation()
    {
        var first = GeneratorHarness.Run(Entities, """
            namespace Shop;
            [OpenAutoMapper.OData.ODataEntity] public sealed partial class Extra { public int Id { get; set; } }
            """);
        // A Windows checkout gives the raw string CRLF line endings: match on LF, and fail if the edit misses.
        var source = Entities.ReplaceLineEndings("\n");
        var withoutAttribute = source.Replace("[ODataEntity]\npublic sealed partial class LineDto", "public sealed partial class LineDto", StringComparison.Ordinal);
        withoutAttribute.Should().NotBe(source);
        var edited = first.Input.ReplaceSyntaxTree(first.Input.SyntaxTrees.First(), Parse(withoutAttribute, "Source0.cs"));

        var result = first.Driver.RunGenerators(edited).GetRunResult().Results.Single();

        result.Diagnostics.Select(d => d.Id).Should().Equal("OMODATA004");
    }

    [Fact]
    public void Renaming_a_foreign_key_in_another_file_reports_the_navigation_that_uses_it()
    {
        var first = GeneratorHarness.Run(GeneratorHarness.Usings + """

            namespace Shop;
            [ODataEntity] public sealed partial class Order { public int Id { get; set; } public List<Line> Lines { get; set; } = new(); }
            """, GeneratorHarness.Usings + """

            namespace Shop;
            [ODataEntity] public sealed partial class Line { public int Id { get; set; } public int OrderId { get; set; } }
            """);
        first.GeneratorDiagnostics.Should().BeEmpty();
        var edited = first.Input.ReplaceSyntaxTree(
            first.Input.SyntaxTrees.Last(),
            Parse(first.Input.SyntaxTrees.Last().ToString().Replace("OrderId", "OrderNumber", StringComparison.Ordinal), "Source1.cs"));

        var result = first.Driver.RunGenerators(edited).GetRunResult().Results.Single();

        result.Diagnostics.Select(d => (d.Id, d.Location.GetLineSpan().Path)).Should().Equal(("OMODATA009", "Source0.cs"));
    }

    private static SyntaxTree Parse(string text, string path) =>
        CSharpSyntaxTree.ParseText(text, new CSharpParseOptions(LanguageVersion.CSharp11), path: path);
}
