using System.Globalization;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Xunit;

namespace OpenAutoMapper.OData.Generator.Tests;

/// <summary>One test per OMODATA diagnostic: an error at the type or member, and no generated code for that type.</summary>
public sealed class DiagnosticTests
{
    [Fact]
    public void OMODATA001_a_type_that_is_not_partial()
    {
        var run = Run("[ODataEntity] public sealed class Order { public int Id { get; set; } }");

        Single(run, "OMODATA001").GetMessage(CultureInfo.InvariantCulture).Should().Contain("'Order' must be partial");
        run.GeneratedSources.Should().BeEmpty();
    }

    [Fact]
    public void OMODATA001_a_containing_type_that_is_not_partial()
    {
        var run = Run("public static class Api { [ODataEntity] public sealed partial class Order { public int Id { get; set; } } }");

        Single(run, "OMODATA001").GetMessage(CultureInfo.InvariantCulture).Should().Contain("'Api' must be partial");
    }

    [Fact]
    public void OMODATA002_a_generic_type_or_one_nested_in_a_generic_type()
    {
        Single(Run("[ODataEntity] public partial class Page<T> { public int Id { get; set; } }"), "OMODATA002").GetMessage(CultureInfo.InvariantCulture).Should().Contain("'Page<T>' is generic");
        Single(Run("public partial class Outer<T> { [ODataEntity] public partial class Order { public int Id { get; set; } } }"), "OMODATA002");
    }

    [Fact]
    public void OMODATA003_no_key_or_a_nullable_one()
    {
        Single(Run("[ODataEntity] public partial class Order { public int Number { get; set; } }"), "OMODATA003").GetMessage(CultureInfo.InvariantCulture).Should().Contain("'Order' has no key");
        Single(Run("[ODataEntity] public partial class Order { public int? Id { get; set; } }"), "OMODATA003");
        Single(Run("[ODataEntity] public partial class Order { [Key, ODataIgnore] public int Code { get; set; } public int Number { get; set; } }"), "OMODATA003");
    }

    [Theory]
    [InlineData("TimeSpan", "System.TimeSpan")]
    [InlineData("byte[]", "byte[]")]
    [InlineData("List<int>", "System.Collections.Generic.List<int>")]
    [InlineData("Address", "Address")]
    [InlineData("Small", "Small")]
    public void OMODATA004_a_member_type_OData_cannot_expose(string type, string shown)
    {
        var run = Run($$"""
            [ODataEntity] public partial class Order { public int Id { get; set; } public {{type}} Value { get; set; } = default!; }
            public sealed class Address { public string City { get; set; } = ""; }
            public enum Small : sbyte { A }
            """);

        var diagnostic = Single(run, "OMODATA004");
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Be($"Member 'Order.Value' has type '{shown}', which OData can't expose; mark it [ODataIgnore] (complex types are not supported yet)");
        diagnostic.Location.SourceSpan.Should().Be(Span(run, "Value"));
    }

    [Fact]
    public void OMODATA004_is_silenced_by_ODataIgnore()
    {
        var run = Run("[ODataEntity] public partial class Order { public int Id { get; set; } [ODataIgnore] public TimeSpan Value { get; set; } }");

        run.GeneratorDiagnostics.Should().BeEmpty();
        run.CompilationErrors.Should().BeEmpty();
    }

    [Fact]
    public void OMODATA005_two_members_with_the_same_OData_name()
    {
        Single(Run("""[ODataEntity] public partial class Order { public int Id { get; set; } public string Name { get; set; } = ""; [JsonPropertyName("Name")] public string Other { get; set; } = ""; }"""), "OMODATA005")
            .GetMessage(CultureInfo.InvariantCulture).Should().Contain("Members 'Name' and 'Other' of 'Order' have the same OData name 'Name'");
        Single(Run("""
            [ODataEntity] public partial class Order { public int Id { get; set; } [JsonPropertyName("Line")] public int Count { get; set; } public Line? Line { get; set; } }
            [ODataEntity] public partial class Line { public int Id { get; set; } }
            """), "OMODATA005");
    }

    [Fact]
    public void OMODATA006_a_static_or_abstract_type()
    {
        Single(Run("[ODataEntity] public static partial class Order { }"), "OMODATA006").GetMessage(CultureInfo.InvariantCulture).Should().Contain("'Order' is static");
        Single(Run("[ODataEntity] public abstract partial class Order { public int Id { get; set; } }"), "OMODATA006").GetMessage(CultureInfo.InvariantCulture).Should().Contain("'Order' is abstract");
    }

    [Fact]
    public void OMODATA007_no_constructor_the_reader_can_call()
    {
        var run = Run("[ODataEntity] public partial class Order { public Order(int id, string tenant) { Id = id; } public int Id { get; } }");

        Single(run, "OMODATA007").GetMessage(CultureInfo.InvariantCulture).Should().Contain("'Order' has no parameterless constructor and no constructor whose parameters all match members");
    }

    [Fact]
    public void OMODATA008_an_OData_name_that_is_not_an_identifier()
    {
        var run = Run("""[ODataEntity] public partial class Order { public int Id { get; set; } [JsonPropertyName("first-name")] public string FirstName { get; set; } = ""; }""");

        Single(run, "OMODATA008").GetMessage(CultureInfo.InvariantCulture).Should().Contain("The OData name 'first-name' of 'Order' is not an OData identifier");
    }

    [Fact]
    public void A_type_with_errors_does_not_stop_the_others()
    {
        var run = Run("""
            [ODataEntity] public partial class Good { public int Id { get; set; } }
            [ODataEntity] public partial class Bad { public int Number { get; set; } }
            """);

        run.Ids().Should().Equal("OMODATA003");
        run.GeneratedSources.Should().ContainSingle().Which.Should().Contain("partial class Good");
    }

    private static GeneratorRun Run(string source) => GeneratorHarness.Run(GeneratorHarness.Usings + "\n" + source);

    private static Diagnostic Single(GeneratorRun run, string id)
    {
        run.Ids().Should().Equal([id], string.Join("\n", run.GeneratorDiagnostics));
        var diagnostic = run.GeneratorDiagnostics[0];
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.Descriptor.Category.Should().Be("OpenAutoMapper.OData");
        diagnostic.Location.GetLineSpan().Path.Should().Be("Source0.cs");
        return diagnostic;
    }

    private static Microsoft.CodeAnalysis.Text.TextSpan Span(GeneratorRun run, string identifier)
    {
        var text = run.Input.SyntaxTrees[0].ToString();
        return new Microsoft.CodeAnalysis.Text.TextSpan(text.IndexOf(" " + identifier + " ", StringComparison.Ordinal) + 1, identifier.Length);
    }
}
