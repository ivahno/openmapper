using FluentAssertions;
using VerifyXunit;
using Xunit;

namespace OpenAutoMapper.OData.Generator.Tests;

/// <summary>
/// Snapshots of the emitted code. Each run also checks that the code compiles at C# 11 (the lowest version with static
/// abstract interface members) without errors or warnings.
/// </summary>
public sealed class SnapshotTests
{
    private const string Shop = GeneratorHarness.Usings + """

        namespace Shop;

        [ODataEntity]
        public sealed partial record OrderDto
        {
            [Key] public int Id { get; init; }
            public string Number { get; init; } = "";
            public decimal Total { get; init; }
            public OrderStatus Status { get; init; }
            [JsonPropertyName("note")] public string? Note { get; init; }
            public List<OrderLineDto> Lines { get; init; } = new();
            [ODataIgnore] public object? Tag { get; init; }
        }

        [ODataEntity]
        public sealed partial class OrderLineDto
        {
            public int Id { get; set; }
            public int OrderId { get; set; }
            public string Product { get; set; } = "";
            public LineOptions Options { get; set; }
            public OrderDto? Order { get; set; }
            public string Display => Product + "!";
        }

        public enum OrderStatus { New, Paid, Shipped }

        [Flags]
        public enum LineOptions : byte { None = 0, Gift = 1, Fragile = 2 }
        """;

    [Fact]
    public Task Record_with_an_enum_a_collection_navigation_and_json_names() => Verify(Shop, "OrderDto");

    [Fact]
    public Task Class_with_a_single_navigation_back_a_flags_enum_and_a_computed_member() => Verify(Shop, "OrderLineDto");

    [Fact]
    public Task Positional_record_read_through_its_constructor() => Verify(GeneratorHarness.Usings + """

        namespace Catalog;

        [ODataEntity]
        public sealed partial record ProductDto(int Id, string Name, [property: JsonPropertyName("price")] decimal Price, DateOnly? Discontinued)
        {
            public string Unit { get; init; } = "pcs";
            [ODataIgnore] public string Internal { get; init; } = "";
        }
        """, "ProductDto");

    [Fact]
    public Task Nullable_kinds() => Verify(GeneratorHarness.Usings + """

        namespace Kinds;

        [ODataEntity]
        public sealed partial class NullableKinds
        {
            public long Id { get; set; }
            public bool? Boolean { get; set; }
            public byte? Byte { get; set; }
            public short? Int16 { get; set; }
            public int? Int32 { get; set; }
            public long? Int64 { get; set; }
            public float? Single { get; set; }
            public double? Double { get; set; }
            public decimal? Decimal { get; set; }
            public string? String { get; set; }
            public Guid? Guid { get; set; }
            public DateTimeOffset? DateTimeOffset { get; set; }
            public DateTime? DateTime { get; set; }
            public DateOnly? DateOnly { get; set; }
            public TimeOnly? TimeOnly { get; set; }
            public Mode? Mode { get; set; }
        }

        public enum Mode : long { Off = 0, On = 1L << 40 }
        """, "NullableKinds");

    [Fact]
    public Task Nested_in_partial_types_with_required_members() => Verify(GeneratorHarness.Usings + """

        namespace Outer;

        public static partial class Api
        {
            public partial record class V1
            {
                [ODataEntity]
                public sealed partial class Supplier
                {
                    [Key] public required string Code { get; init; }
                    public required string Name { get; init; }
                    public string? City { get; set; }
                    public required List<Supplier> Partners { get; init; }
                    public string? SupplierId { get; set; }
                }
            }
        }
        """, "Supplier");

    [Fact]
    public Task Entity_deriving_from_an_entity_implements_the_interface_for_itself() => Verify(GeneratorHarness.Usings + """

        [ODataEntity]
        public partial class Animal
        {
            public int Id { get; set; }
            public virtual string Name { get; set; } = "";
        }

        [ODataEntity]
        public sealed partial class Dog : Animal
        {
            public bool Barks { get; set; }
            public override string Name { get; set; } = "Rex";
        }
        """, "Dog");

    [Fact]
    public void A_parameterless_constructor_is_preferred_and_a_constructor_only_type_uses_its_constructor()
    {
        var run = GeneratorHarness.Run(GeneratorHarness.Usings + """

            [ODataEntity]
            public partial class Both
            {
                public Both() { }
                public Both(int id, string name) { Id = id; Name = name; }
                public int Id { get; set; }
                public string Name { get; set; } = "none";
            }

            [ODataEntity]
            public partial class GetterOnly
            {
                private GetterOnly() { }
                public GetterOnly(int id) { Id = id; }
                public int Id { get; }
                public string? Note { get; set; }
            }

            [ODataEntity]
            public partial class CtorOnly
            {
                public CtorOnly(string name, int ID) { Id = ID; Name = name; }
                public int Id { get; }
                public string Name { get; }
                public string? Note { get; set; }
            }
            """);

        run.CompilationErrors.Should().BeEmpty();
        run.GeneratedCodeWarnings.Should().BeEmpty();
        run.Source("Both").Should().Contain("return new global::Both\n").And.Contain("Name = (i = o[1]) >= 0 ? r.GetString(i) : __odata_defaults.Name,");
        run.Source("GetterOnly").Should().Contain("return new global::GetterOnly(\n            (i = o[0]) >= 0 ? r.GetInt32(i) : default!)");
        run.Source("CtorOnly").Should().Contain("""
                    return new global::CtorOnly(
                        (i = o[1]) >= 0 ? r.GetString(i) : default!,
                        (i = o[0]) >= 0 ? r.GetInt32(i) : default!)
                    {
                        Note = (i = o[2]) >= 0 ? (r.IsDBNull(i) ? null : r.GetString(i)) : default!,
                    };
            """);
    }

    [Fact]
    public void Keyword_named_members_and_types_are_escaped_in_code_but_not_in_names()
    {
        var run = GeneratorHarness.Run(GeneratorHarness.Usings + """

            namespace Shop;

            [ODataEntity]
            public partial class @event
            {
                [Key] public required int @class { get; init; }
                public string @default { get; set; } = "";
            }

            [ODataEntity]
            public partial record @struct(int Id, string @params);
            """);

        run.GeneratorDiagnostics.Should().BeEmpty();
        run.CompilationErrors.Should().BeEmpty();
        run.GeneratedCodeWarnings.Should().BeEmpty();
        run.Source("@event").Should().Contain("@class = (i = o[0]) >= 0 ? r.GetInt32(i) : __odata_defaults.@class,")
            .And.Contain("new(0, \"class\", \"class\", ").And.Contain("<EntityType Name=\"event\">");
    }

    [Theory]
    [InlineData("List<Line>")]
    [InlineData("IReadOnlyList<Line>")]
    [InlineData("IList<Line>")]
    [InlineData("ICollection<Line>")]
    [InlineData("IEnumerable<Line>")]
    [InlineData("Line[]")]
    public void Collections_of_an_entity_are_collection_navigations(string type)
    {
        var run = GeneratorHarness.Run(GeneratorHarness.Usings + $$"""

            namespace Shop;

            [ODataEntity] public partial class Order { public int Id { get; set; } public {{type}} Lines { get; set; } = null!; }
            [ODataEntity] public partial class Line { public int Id { get; set; } public long OrderId { get; set; } }
            """);

        run.GeneratorDiagnostics.Should().BeEmpty();
        run.CompilationErrors.Should().BeEmpty();
        run.Source("Order").Should().Contain("new(\"Lines\", \"Lines\", true, \"OrderId\", static () => global::OpenAutoMapper.OData.ODataEntityType.Of<global::Shop.Line>())")
            .And.Contain("<NavigationProperty Name=\"Lines\" Type=\"Collection(Shop.Line)\"/>");
    }

    [Fact]
    public void A_reference_type_in_a_nullable_oblivious_context_counts_as_nullable()
    {
        var run = GeneratorHarness.Run(GeneratorHarness.Usings + """

            #nullable disable
            [ODataEntity]
            public partial class Legacy
            {
                public int Id { get; set; }
                public string Name { get; set; }
                public int? ParentId { get; set; }
                public Legacy Parent { get; set; }
            }
            """);

        run.CompilationErrors.Should().BeEmpty();
        run.GeneratedCodeWarnings.Should().BeEmpty();
        var source = run.Source("Legacy");
        source.Should().Contain("new(1, \"Name\", \"Name\", global::OpenAutoMapper.Sql.Composition.ValueKind.String, true)")
            .And.Contain("<NavigationProperty Name=\"Parent\" Type=\"Default.Legacy\" Nullable=\"true\">")
            .And.Contain("<ReferentialConstraint Property=\"ParentId\" ReferencedProperty=\"Id\"/>")
            .And.Contain("if (r.IsDBNull(i)) w.WriteNull(__Name);");
    }

    private static Task Verify(string source, string typeName)
    {
        var run = GeneratorHarness.Run(source);

        var generated = run.Source(typeName);
        run.GeneratorDiagnostics.Should().BeEmpty();
        run.CompilationErrors.Should().BeEmpty(generated);
        run.GeneratedCodeWarnings.Should().BeEmpty(generated);
        return Verifier.Verify(generated, extension: "cs").UseDirectory("Snapshots");
    }
}
