using System.Globalization;
using FluentAssertions;
using Microsoft.CodeAnalysis;
using Xunit;

namespace OpenAutoMapper.OData.Generator.Tests;

/// <summary>
/// One test per OMODATA diagnostic: an error at the type or member. A type with errors in its members gets an
/// implementation that throws (so the error is the build's only one); one with errors in its declaration gets none.
/// </summary>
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
            [ODataEntity] public partial class Order { public int Id { get; set; } [JsonPropertyName("Line")] public int Count { get; set; } public int LineId { get; set; } public Line? Line { get; set; } }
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
    public void A_view_model_is_never_constructed_so_its_constructors_do_not_matter()
    {
        // OMODATA007 (no constructor a generated reader could call) is retired with the reader: OData writes rows as JSON.
        var run = Run("[ODataEntity] public partial class Order { public Order(int id, string tenant) { Id = id; } public int Id { get; } }");

        run.GeneratorDiagnostics.Should().BeEmpty();
        run.CompilationErrors.Should().BeEmpty();
    }

    [Fact]
    public void OMODATA008_an_OData_name_that_is_not_an_identifier()
    {
        var run = Run("""[ODataEntity] public partial class Order { public int Id { get; set; } [JsonPropertyName("first-name")] public string FirstName { get; set; } = ""; }""");

        Single(run, "OMODATA008").GetMessage(CultureInfo.InvariantCulture).Should().Contain("The OData name 'first-name' of 'Order' is not an OData identifier");
    }

    [Theory]
    [InlineData("public Customer? Customer { get; set; }", "'Order' has no OData member 'CustomerId' to hold the key of 'Customer'")]
    [InlineData("[ForeignKey(\"BuyerId\")] public Customer? Customer { get; set; }", "'Order' has no OData member 'BuyerId' to hold the key of 'Customer'")]
    [InlineData("[ODataIgnore] public int CustomerId { get; set; } public Customer? Customer { get; set; }", "'Order' has no OData member 'CustomerId' to hold the key of 'Customer'")]
    [InlineData("public string CustomerId { get; set; } = \"\"; public Customer? Customer { get; set; }", "'Order.CustomerId' is string and the key 'Customer.Id' is int; both must be integers, both strings or both Guids")]
    [InlineData("public Status CustomerId { get; set; } public Customer? Customer { get; set; }", "'Order.CustomerId' is Status and the key 'Customer.Id' is int; both must be integers, both strings or both Guids")]
    [InlineData("public List<Line> Lines { get; set; } = new();", "'Line' has no OData member 'OrderId' to hold the key of 'Order'")]
    [InlineData("public int PairId { get; set; } public Pair? Pair { get; set; }", "'Pair' has a composite key, and a navigation joins on a key of one member")]
    public void OMODATA009_a_navigation_without_a_usable_foreign_key(string members, string problem)
    {
        var run = Run($$"""
            using System.ComponentModel.DataAnnotations.Schema;
            [ODataEntity] public partial class Order { public int Id { get; set; } {{members}} }
            [ODataEntity] public partial class Customer { public int Id { get; set; } }
            [ODataEntity] public partial class Line { public int Id { get; set; } public int OrderNumber { get; set; } }
            [ODataEntity] public partial class Pair { [Key] public int A { get; set; } [Key] public int B { get; set; } public int OrderId { get; set; } }
            public enum Status { Open }
            """);

        var diagnostic = Single(run, "OMODATA009");
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Be(
            $"Navigation 'Order.{run.Input.SyntaxTrees[0].ToString().Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length)}' has no usable foreign key: {problem}. "
            + "Name it with [ForeignKey] (System.ComponentModel.DataAnnotations.Schema) on the navigation, or mark the navigation [ODataIgnore]");
        run.Source("Order").Should().Contain("has OData build errors").And.NotContain("__odata_members", "only a throwing implementation");
        run.CompilationErrors.Should().BeEmpty();
    }

    [Theory]
    [InlineData("public int CustomerId { get; set; } public Customer? Customer { get; set; }")]
    [InlineData("public long? Buyer { get; set; } [ForeignKey(nameof(Buyer))] public Customer? Customer { get; set; }")]
    [InlineData("public List<Line> Lines { get; set; } = new();")]
    [InlineData("[ForeignKey(nameof(Line.OrderNumber))] public List<Line> Numbered { get; set; } = new();")]
    [InlineData("[ODataIgnore] public Customer? Customer { get; set; }")]
    public void A_foreign_key_by_convention_or_ForeignKey_or_an_ignored_navigation_needs_no_diagnostic(string members)
    {
        // Line.OrderId matches OrderDto by convention: the Dto suffix is dropped.
        var run = Run($$"""
            using System.ComponentModel.DataAnnotations.Schema;
            [ODataEntity] public partial class OrderDto { public int Id { get; set; } {{members.Replace("public Customer", "public CustomerDto", StringComparison.Ordinal)}} }
            [ODataEntity] public partial class CustomerDto { public int Id { get; set; } }
            [ODataEntity] public partial class Line { public int Id { get; set; } public short OrderId { get; set; } public int OrderNumber { get; set; } }
            """);

        run.GeneratorDiagnostics.Should().BeEmpty();
        run.CompilationErrors.Should().BeEmpty();
    }

    [Fact]
    public void A_type_with_errors_does_not_stop_the_others()
    {
        var run = Run("""
            [ODataEntity] public partial class Good { public int Id { get; set; } }
            [ODataEntity] public partial class Bad { public int Number { get; set; } }
            """);

        run.Ids().Should().Equal("OMODATA003");
        run.Source("Good").Should().Contain("__odata_members");
        run.Source("Bad").Should().Contain("throw new global::System.InvalidOperationException(\"Bad has OData build errors (OMODATA diagnostics).\")")
            .And.NotContain("__odata_members");
    }

    [Fact]
    public void A_type_with_errors_in_its_members_still_implements_the_interface_so_its_error_is_the_only_one()
    {
        // K5 #7: each OMODATA003, 004, 005, 008 or 009 brought two CS0311 errors besides it: in the generated code of a type
        // that navigates to it, and in the application's MapEntitySet<T> over it.
        var run = Run("""
            [ODataEntity] public partial class Order { public int Id { get; set; } public List<Line> Lines { get; set; } = new(); }
            [ODataEntity] public partial class Line { public int Number { get; set; } public int OrderId { get; set; } }
            public static class App { public static ODataEntityType Lines() => ODataEntityType.Of<Line>(); }
            """);

        run.Ids().Should().Equal("OMODATA003");
        run.CompilationErrors.Should().BeEmpty();
        run.GeneratedCodeWarnings.Should().BeEmpty();
    }

    [Fact]
    public void OMODATA010_two_types_with_one_OData_name()
    {
        // K3 L2: nested view models in one namespace both had the OData name Shop.Item; the service matched them by name.
        var run = Run("""
            namespace Shop
            {
                public static partial class Admin { [ODataEntity] public sealed partial class Item { public int Id { get; set; } } }
                public static partial class Pub { [ODataEntity] public sealed partial class Item { public int Id { get; set; } } }
            }
            """);

        run.GeneratorDiagnostics.Where(d => d.Id == "OMODATA010").Select(d => d.GetMessage(CultureInfo.InvariantCulture)).Should().BeEquivalentTo(
            "'Shop.Admin.Item' and 'Shop.Pub.Item' have the same OData name 'Shop.Item'; $metadata and navigations need one type per name. Rename one, or move it to another namespace (a nested type's OData name is its own name in the namespace).",
            "'Shop.Pub.Item' and 'Shop.Admin.Item' have the same OData name 'Shop.Item'; $metadata and navigations need one type per name. Rename one, or move it to another namespace (a nested type's OData name is its own name in the namespace).");
        var text = run.Input.SyntaxTrees[0].ToString();
        run.GeneratorDiagnostics.Select(d => d.Location.SourceSpan).Distinct().Should().HaveCount(2).And.OnlyContain(span => text.Substring(span.Start, span.Length) == "Item");
    }

    [Fact]
    public void OMODATA010_an_enum_type_with_the_name_of_another_type()
    {
        var run = Run("""
            namespace Shop
            {
                public static class Admin { public enum Kind { A } }
                public static class Pub { public enum Kind { B, C } }
                [ODataEntity] public sealed partial class Order { public int Id { get; set; } public Admin.Kind Kind { get; set; } }
                [ODataEntity] public sealed partial class Line { public int Id { get; set; } public Pub.Kind Kind { get; set; } }
                [ODataEntity] public sealed partial class Note { public int Id { get; set; } public Admin.Kind Kind { get; set; } }
            }
            """);

        run.GeneratorDiagnostics.Select(d => d.GetMessage(CultureInfo.InvariantCulture)).Should().BeEquivalentTo(
            "'Shop.Admin.Kind' and 'Shop.Pub.Kind' have the same OData name 'Shop.Kind'; $metadata and navigations need one type per name. Rename one, or move it to another namespace (a nested type's OData name is its own name in the namespace).",
            "'Shop.Pub.Kind' and 'Shop.Admin.Kind' have the same OData name 'Shop.Kind'; $metadata and navigations need one type per name. Rename one, or move it to another namespace (a nested type's OData name is its own name in the namespace).",
            "'Shop.Admin.Kind' and 'Shop.Pub.Kind' have the same OData name 'Shop.Kind'; $metadata and navigations need one type per name. Rename one, or move it to another namespace (a nested type's OData name is its own name in the namespace).");
    }

    [Fact]
    public void One_enum_used_by_two_types_has_one_name()
    {
        var run = Run("""
            namespace Shop
            {
                public enum Kind { A }
                [ODataEntity] public sealed partial class Order { public int Id { get; set; } public Kind Kind { get; set; } }
                [ODataEntity] public sealed partial class Line { public int Id { get; set; } public Kind? Kind { get; set; } }
            }
            """);

        run.GeneratorDiagnostics.Should().BeEmpty();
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
