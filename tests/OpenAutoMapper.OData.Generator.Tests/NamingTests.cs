using FluentAssertions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace OpenAutoMapper.OData.Generator.Tests;

/// <summary>
/// Lower camel case naming (1.3.2 S1): <c>[assembly: ODataNaming(…)]</c>, <c>[ODataEntity(Naming = …)]</c> (the type
/// wins) and <c>[JsonPropertyName]</c> (wins over both); collisions; incrementality. The algorithm itself is compared
/// with System.Text.Json and Microsoft.OData.ModelBuilder in OpenAutoMapper.OData.Parity.Tests (NamingTests).
/// </summary>
public sealed class NamingTests
{
    private const string Shop = GeneratorHarness.Usings + """

        namespace Shop;

        [ODataEntity]
        public sealed partial record OrderDto
        {
            public int Id { get; init; }
            public string CustomerName { get; init; } = "";
            public int HTTPStatus { get; init; }
            [JsonPropertyName("Note_Text")] public string? Note { get; init; }
            public List<LineDto> OrderLines { get; init; } = new();
        }

        [ODataEntity]
        public sealed partial class LineDto
        {
            [Key] public int ID { get; set; }
            public int OrderId { get; set; }
            public OrderDto? Order { get; set; }
        }
        """;

    private static string[] Names(GeneratorRun run, string type)
    {
        var source = run.Source(type);
        return [.. System.Text.RegularExpressions.Regex.Matches(source, @"new\(\d+, ""([^""]+)"", ""([^""]+)""").Select(m => m.Groups[1].Value + "<-" + m.Groups[2].Value)];
    }

    [Fact]
    public void The_assembly_policy_renames_members_and_navigations_but_not_types_or_JsonPropertyName()
    {
        var run = GeneratorHarness.Run("[assembly: OpenAutoMapper.OData.ODataNaming(OpenAutoMapper.OData.ODataNamingPolicy.CamelCase)]", Shop);
        run.GeneratorDiagnostics.Should().BeEmpty();
        run.CompilationErrors.Should().BeEmpty();
        Names(run, "OrderDto").Should().Equal("id<-Id", "customerName<-CustomerName", "httpStatus<-HTTPStatus", "Note_Text<-Note");
        Names(run, "LineDto").Should().Equal("id<-ID", "orderId<-OrderId");
        run.Source("OrderDto").Should().Contain("new(\"orderLines\", true, \"OrderId\"").And.Contain("\"Shop\", \"OrderDto\", __odata_members");
        run.Source("LineDto").Should().Contain("new(\"order\", false, \"OrderId\"");
    }

    [Fact]
    public void Without_a_policy_the_output_is_unchanged()
    {
        var plain = GeneratorHarness.Run(Shop);
        var declared = GeneratorHarness.Run("[assembly: OpenAutoMapper.OData.ODataNaming(OpenAutoMapper.OData.ODataNamingPolicy.AsDeclared)]", Shop);
        Names(plain, "OrderDto").Should().Equal("Id<-Id", "CustomerName<-CustomerName", "HTTPStatus<-HTTPStatus", "Note_Text<-Note");
        declared.GeneratedSources.Should().Equal(plain.GeneratedSources);
    }

    [Fact]
    public void The_types_naming_wins_over_the_assemblys()
    {
        var run = GeneratorHarness.Run(
            "[assembly: OpenAutoMapper.OData.ODataNaming(OpenAutoMapper.OData.ODataNamingPolicy.CamelCase)]",
            Swap(Shop, "[ODataEntity]\npublic sealed partial class LineDto", "[ODataEntity(Naming = ODataNamingPolicy.AsDeclared)]\npublic sealed partial class LineDto"));
        Names(run, "OrderDto").Should().StartWith(["id<-Id"]);
        Names(run, "LineDto").Should().Equal("ID<-ID", "OrderId<-OrderId");

        var typeOnly = GeneratorHarness.Run(Swap(Shop, "[ODataEntity]\npublic sealed partial record OrderDto", "[ODataEntity(Naming = ODataNamingPolicy.CamelCase)]\npublic sealed partial record OrderDto"));
        Names(typeOnly, "OrderDto").Should().StartWith(["id<-Id", "customerName<-CustomerName"]);
        Names(typeOnly, "LineDto").Should().Equal("ID<-ID", "OrderId<-OrderId");
    }

    [Fact]
    public void Two_members_the_policy_gives_one_name_are_OMODATA005_and_the_type_gets_its_shell()
    {
        const string clash = GeneratorHarness.Usings + """

            [ODataEntity]
            public sealed partial class Thing
            {
                public int Id { get; set; }
                public string? URL { get; set; }
                public string? Url { get; set; }
            }
            """;
        GeneratorHarness.Run(clash).GeneratorDiagnostics.Should().BeEmpty("URL and Url differ as declared");
        var run = GeneratorHarness.Run("[assembly: OpenAutoMapper.OData.ODataNaming(OpenAutoMapper.OData.ODataNamingPolicy.CamelCase)]", clash);
        var diagnostic = run.GeneratorDiagnostics.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be("OMODATA005");
        diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Should().Contain("'url'");
        run.CompilationErrors.Should().BeEmpty("the shell still implements IODataEntity<Thing>");
        run.Source("Thing").Should().Contain("has OData build errors");
    }

    [Fact]
    public void The_attribute_generates_what_JsonPropertyName_on_every_member_generates()
    {
        // 1.3.1's way, then 1.3.2's: the same generated code for Order (Line keeps its attribute in both).
        const string byHand = GeneratorHarness.Usings + """

            namespace Shop;

            [ODataEntity]
            public sealed partial class Order
            {
                [JsonPropertyName("id")] public int Id { get; init; }
                [JsonPropertyName("customerName")] public string CustomerName { get; init; } = "";
                [JsonPropertyName("httpStatus")] public int HTTPStatus { get; init; }
                [JsonPropertyName("lines")] public List<Line> Lines { get; init; } = new();
            }

            [ODataEntity]
            public sealed partial class Line
            {
                [JsonPropertyName("id")] public int Id { get; init; }
                [JsonPropertyName("orderId")] public int OrderId { get; init; }
            }
            """;
        var text = byHand.ReplaceLineEndings("\n");
        var split = text.IndexOf("[ODataEntity]\npublic sealed partial class Line", StringComparison.Ordinal);
        split.Should().BePositive();
        var order = Swap(text[..split], "[ODataEntity]\npublic sealed partial class Order", "[ODataEntity(Naming = ODataNamingPolicy.CamelCase)]\npublic sealed partial class Order");
        foreach (var name in new[] { "\"id\"", "\"customerName\"", "\"httpStatus\"", "\"lines\"" })
        {
            order = order.Replace("[JsonPropertyName(" + name + ")] ", "", StringComparison.Ordinal);
        }

        var withAttribute = order + text[split..];
        withAttribute.Should().NotContain("JsonPropertyName(\"customerName\")").And.Contain("[JsonPropertyName(\"orderId\")]").And.Contain("ODataNamingPolicy.CamelCase");
        var expected = GeneratorHarness.Run(text).Source("Order");
        GeneratorHarness.Run(withAttribute).Source("Order").Should().Be(expected);
    }

    [Fact]
    public void Changing_the_assembly_policy_in_another_file_regenerates_the_types()
    {
        var first = GeneratorHarness.Run(Shop, "// no policy");
        var edited = first.Input.ReplaceSyntaxTree(
            first.Input.SyntaxTrees.Last(),
            CSharpSyntaxTree.ParseText("[assembly: OpenAutoMapper.OData.ODataNaming(OpenAutoMapper.OData.ODataNamingPolicy.CamelCase)]", new CSharpParseOptions(LanguageVersion.CSharp11), path: "Source1.cs"));
        var result = first.Driver.RunGenerators(edited).GetRunResult().Results.Single();
        result.GeneratedSources.Single(s => s.HintName.Contains("OrderDto", StringComparison.Ordinal)).SourceText.ToString().Should().Contain("\"customerName\"");

        // And an unrelated edit afterwards keeps everything cached.
        var driver = first.Driver.RunGenerators(edited);
        var again = edited.ReplaceSyntaxTree(edited.SyntaxTrees.First(), CSharpSyntaxTree.ParseText(Shop + "\nclass Other { }", new CSharpParseOptions(LanguageVersion.CSharp11), path: "Source0.cs"));
        driver.RunGenerators(again).GetRunResult().Results.Single().TrackedSteps["ODataResolved"].SelectMany(s => s.Outputs)
            .Should().OnlyContain(o => o.Reason == IncrementalStepRunReason.Cached || o.Reason == IncrementalStepRunReason.Unchanged);
    }

    [Theory]
    [InlineData("HTTPStatus", "httpStatus")]
    [InlineData("ID", "id")]
    [InlineData("IOStream", "ioStream")]
    [InlineData("A", "a")]
    [InlineData("aB", "aB")]
    [InlineData("Name2", "name2")]
    [InlineData("SKU2Code", "skU2Code")]
    [InlineData("_Under", "_Under")]
    [InlineData("XMLHttpRequest", "xmlHttpRequest")]
    [InlineData("ÉCOLE", "école")]
    [InlineData("MyURL", "myurl")]
    [InlineData("IsHTTP", "ishttp")]
    [InlineData("MyHTTPRequest", "myhttpRequest")]
    [InlineData("A_B", "a_b")]
    [InlineData("B2BOrder", "b2bOrder")]
    public void The_algorithm_is_Microsoft_OData_ModelBuilders(string name, string camel) =>
        EntityReader.CamelCase(name).Should().Be(camel);

    /// <summary>Replaces <paramref name="from"/>, which must occur, whatever the checkout's line endings (CRLF on Windows).</summary>
    private static string Swap(string source, string from, string to)
    {
        var text = source.ReplaceLineEndings("\n");
        text.Should().Contain(from);
        return text.Replace(from, to, StringComparison.Ordinal);
    }
}
