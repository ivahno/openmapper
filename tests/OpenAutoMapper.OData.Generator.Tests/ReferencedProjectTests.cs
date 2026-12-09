using FluentAssertions;
using Microsoft.CodeAnalysis;
using Xunit;

namespace OpenAutoMapper.OData.Generator.Tests;

/// <summary>
/// A view model in a referenced project (here an assembly compiled with the generator) is a navigation target, and its
/// static abstract members are reached through the constraint at run time (ADR 0004 D2: no registry).
/// </summary>
public sealed class ReferencedProjectTests
{
    private const string Library = GeneratorHarness.Usings + """

        namespace Lib;

        [ODataEntity]
        public sealed partial record CustomerDto
        {
            [Key] public string Code { get; init; } = "";
            public Tier Tier { get; init; }
            [JsonPropertyName("order")] public int? OrderId { get; init; }
        }

        public enum Tier { Basic, Gold }
        """;

    private const string App = GeneratorHarness.Usings + """

        using System.Buffers;
        using System.ComponentModel.DataAnnotations.Schema;
        using System.Text;
        using System.Text.Json;

        namespace App;

        [ODataEntity]
        public sealed partial class OrderDto
        {
            public int Id { get; set; }
            public Lib.Tier Tier { get; set; }
            public string CustomerCode { get; set; } = "";
            [ForeignKey(nameof(CustomerCode))] public Lib.CustomerDto Customer { get; set; } = null!;
            public Lib.CustomerDto[] Others { get; set; } = Array.Empty<Lib.CustomerDto>();
        }

        public static class Probe
        {
            public static string Run(System.Data.Common.DbDataReader row)
            {
                var order = ODataEntityType.Of<OrderDto>();
                var customer = order.FindNavigation("Customer")!;
                var others = order.FindNavigation("Others")!;
                return order.FullName + " -> " + customer.Target.FullName + " key " + customer.Target.Members[customer.Target.Key[0]].Name
                    + " on " + customer.ForeignKey + ", others on " + others.ForeignKey
                    + " " + Write<Lib.CustomerDto>(row);
            }

            private static string Write<T>(System.Data.Common.DbDataReader row) where T : IODataEntity<T>
            {
                var buffer = new ArrayBufferWriter<byte>();
                using (var writer = new Utf8JsonWriter(buffer))
                {
                    writer.WriteStartObject();
                    T.WriteSelected(writer, row, new[] { 0, 1, -1 });
                    writer.WriteEndObject();
                }

                return Encoding.UTF8.GetString(buffer.WrittenSpan);
            }
        }
        """;

    [Fact]
    public void A_view_model_in_a_referenced_assembly_is_a_navigation_target_and_works_at_run_time()
    {
        var library = GeneratorHarness.Run([Library], [], assemblyName: "Lib");
        library.GeneratorDiagnostics.Should().BeEmpty();
        var libraryImage = library.Emit();

        var app = GeneratorHarness.Run([App], [MetadataReference.CreateFromImage(libraryImage)]);

        app.GeneratorDiagnostics.Should().BeEmpty();
        app.CompilationErrors.Should().BeEmpty();
        var source = app.Source("OrderDto");
        source.Should().Contain("new(\"Customer\", \"Customer\", false, \"CustomerCode\", static () => global::OpenAutoMapper.OData.ODataEntityType.Of<global::Lib.CustomerDto>())");

        var assemblies = GeneratorHarness.Load(libraryImage, app.Emit());
        var csdl = Json.ODataMetadata.ComposeCsdl([
            ("Orders", GeneratorHarness.EntityTypeOf(assemblies[1].GetType("App.OrderDto")!)),
            ("Customers", GeneratorHarness.EntityTypeOf(assemblies[0].GetType("Lib.CustomerDto")!))]);
        csdl.Should().Contain("<NavigationProperty Name=\"Others\" Type=\"Collection(Lib.CustomerDto)\"/>")
            .And.Contain("<ReferentialConstraint Property=\"CustomerCode\" ReferencedProperty=\"Code\"/>")
            .And.Contain("<Property Name=\"Tier\" Type=\"Lib.Tier\" Nullable=\"false\"/>");
        var run = assemblies[1].GetType("App.Probe")!.GetMethod("Run")!;
        var result = (string)run.Invoke(null, [new Testing.FakeDataReader("C-1", 1)])!;

        result.Should().Be("""App.OrderDto -> Lib.CustomerDto key Code on CustomerCode, others on OrderId {"Code":"C-1","Tier":"Gold"}""");
    }
}
