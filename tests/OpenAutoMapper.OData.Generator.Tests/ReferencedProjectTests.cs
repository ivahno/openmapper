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
        }

        public enum Tier { Basic, Gold }
        """;

    private const string App = GeneratorHarness.Usings + """

        using System.Buffers;
        using System.Text;
        using System.Text.Json;

        namespace App;

        [ODataEntity]
        public sealed partial class OrderDto
        {
            public int Id { get; set; }
            public Lib.Tier Tier { get; set; }
            public Lib.CustomerDto Customer { get; set; } = null!;
            public Lib.CustomerDto[] Others { get; set; } = Array.Empty<Lib.CustomerDto>();
        }

        public static class Probe
        {
            public static string Run(System.Data.Common.DbDataReader row)
            {
                var order = OrderDto.EntityType;
                var customer = order.FindNavigation("Customer")!.Target;
                return order.FullName + " -> " + customer.FullName + " key " + customer.Members[customer.Key[0]].Name
                    + " " + Write<Lib.CustomerDto>(row) + " " + Lib.CustomerDto.Read(row, new[] { 0, 1 }).Tier;
            }

            private static string Write<T>(System.Data.Common.DbDataReader row) where T : IODataEntity<T>
            {
                var buffer = new ArrayBufferWriter<byte>();
                using (var writer = new Utf8JsonWriter(buffer))
                {
                    writer.WriteStartObject();
                    T.WriteSelected(writer, row, new[] { 0, 1 });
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
        source.Should().Contain("new(\"Customer\", \"Customer\", false, static () => global::Lib.CustomerDto.EntityType)")
            .And.Contain("<NavigationProperty Name=\"Others\" Type=\"Collection(Lib.CustomerDto)\"/>")
            .And.Contain("<Property Name=\"Tier\" Type=\"Lib.Tier\" Nullable=\"false\"/>");

        var assemblies = GeneratorHarness.Load(libraryImage, app.Emit());
        var run = assemblies[1].GetType("App.Probe")!.GetMethod("Run")!;
        var result = (string)run.Invoke(null, [new Testing.FakeDataReader("C-1", 1)])!;

        result.Should().Be("""App.OrderDto -> Lib.CustomerDto key Code {"Code":"C-1","Tier":"Gold"} Gold""");
    }
}
