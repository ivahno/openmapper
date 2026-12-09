using System.Globalization;
using System.Text;
using System.Xml;
using FluentAssertions;
using Microsoft.OData.Edm;
using Microsoft.OData.Edm.Csdl;
using Microsoft.OData.Edm.Validation;
using Shop.Catalog;
using Shop.ViewModels;
using Xunit;

namespace OpenAutoMapper.OData.Generator.Tests;

/// <summary>
/// Gate G5 (CSDL): a $metadata document built from the generated fragments, one schema per namespace with each enum
/// once, is read back by Microsoft.OData.Edm's CsdlReader and passes its validation.
/// </summary>
public sealed class CsdlTests
{
    private static readonly ODataEntityType[] _entities =
    [
        ODataEntityType.Of<OrderDto>(), ODataEntityType.Of<OrderLineDto>(), ODataEntityType.Of<ProductDto>(), ODataEntityType.Of<Kinds.AllKinds>(), ODataEntityType.Of<Supplier>(),
    ];

    [Fact]
    public void Microsoft_OData_Edm_reads_and_validates_the_generated_CSDL()
    {
        var csdl = Document(_entities);

        using var reader = XmlReader.Create(new StringReader(csdl));
        CsdlReader.TryParse(reader, out var model, out var parseErrors).Should().BeTrue(string.Join("\n", parseErrors ?? []) + "\n" + csdl);
        model.Validate(out var validationErrors).Should().BeTrue(string.Join("\n", validationErrors) + "\n" + csdl);

        var order = (IEdmEntityType)model.FindDeclaredType("Shop.ViewModels.OrderDto");
        order.Key().Select(k => k.Name).Should().Equal("Id");
        order.FindProperty("Total").Type.AsDecimal().Scale.Should().BeNull("Scale=\"variable\"");
        order.FindProperty("Status").Type.Definition.Should().BeSameAs(model.FindDeclaredType("Shop.ViewModels.OrderStatus"));
        order.FindProperty("note").Type.IsNullable.Should().BeTrue();
        order.FindProperty("Number").Type.IsNullable.Should().BeFalse();

        var lines = (IEdmNavigationProperty)order.FindProperty("Lines");
        lines.Type.IsCollection().Should().BeTrue();
        lines.ToEntityType().Should().BeSameAs(model.FindDeclaredType("Shop.ViewModels.OrderLineDto"));

        var line = (IEdmEntityType)model.FindDeclaredType("Shop.ViewModels.OrderLineDto");
        var item = (IEdmNavigationProperty)line.FindProperty("Item");
        item.ToEntityType().Should().BeSameAs(model.FindDeclaredType("Shop.Catalog.ProductDto"));
        item.Type.IsNullable.Should().BeFalse();
        item.DependentProperties().Select(p => p.Name).Should().Equal("ProductId");
        item.PrincipalProperties().Select(p => p.Name).Should().Equal("Id");
        ((IEdmNavigationProperty)line.FindProperty("Order")).Type.IsNullable.Should().BeFalse("its foreign key OrderId is an int");

        var flags = (IEdmEnumType)model.FindDeclaredType("Shop.ViewModels.LineOptions");
        flags.IsFlags.Should().BeTrue();
        flags.UnderlyingType.PrimitiveKind.Should().Be(EdmPrimitiveTypeKind.Byte);
        flags.Members.Select(m => (m.Name, m.Value.Value)).Should().Equal(("None", 0L), ("Gift", 1L), ("Fragile", 2L), ("Express", 4L));

        var kinds = (IEdmEntityType)model.FindDeclaredType("Shop.Catalog.AllKinds");
        kinds.DeclaredStructuralProperties().Select(p => p.Type.FullName()).Distinct().Should().BeEquivalentTo(
            "Edm.Guid", "Edm.Boolean", "Edm.Byte", "Edm.Int16", "Edm.Int32", "Edm.Int64", "Edm.Single", "Edm.Double", "Edm.Decimal",
            "Edm.String", "Edm.DateTimeOffset", "Edm.Date", "Edm.TimeOfDay");
    }

    [Fact]
    public void The_check_fails_on_a_navigation_to_an_unknown_type()
    {
        var csdl = Document(_entities).Replace("Collection(Shop.ViewModels.OrderLineDto)", "Collection(Shop.ViewModels.Missing)", StringComparison.Ordinal);

        using var reader = XmlReader.Create(new StringReader(csdl));
        var valid = CsdlReader.TryParse(reader, out var model, out _) && model.Validate(out _);

        valid.Should().BeFalse();
    }

    /// <summary>What $metadata will hold: a schema per namespace, each enum once, an entity set per entity type.</summary>
    private static string Document(ODataEntityType[] entities)
    {
        var enums = entities.SelectMany(e => e.Enums).DistinctBy(e => e.FullName).ToList();
        var namespaces = entities.Select(e => e.Namespace).Concat(enums.Select(Namespace)).Distinct().Order(StringComparer.Ordinal).ToList();
        var sb = new StringBuilder();
        sb.AppendLine("""<?xml version="1.0" encoding="utf-8"?>""");
        sb.AppendLine("""<edmx:Edmx Version="4.0" xmlns:edmx="http://docs.oasis-open.org/odata/ns/edmx">""");
        sb.AppendLine("<edmx:DataServices>");
        foreach (var ns in namespaces)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"""<Schema Namespace="{ns}" xmlns="http://docs.oasis-open.org/odata/ns/edm">""");
            foreach (var e in enums.Where(e => Namespace(e) == ns))
            {
                sb.AppendLine(e.Csdl);
            }

            foreach (var e in entities.Where(e => e.Namespace == ns))
            {
                sb.AppendLine(e.Csdl);
            }

            if (ns == namespaces[0])
            {
                sb.AppendLine("""<EntityContainer Name="Container">""");
                foreach (var e in entities)
                {
                    sb.AppendLine(CultureInfo.InvariantCulture, $"""<EntitySet Name="{e.Name}s" EntityType="{e.FullName}"/>""");
                }

                sb.AppendLine("</EntityContainer>");
            }

            sb.AppendLine("</Schema>");
        }

        sb.AppendLine("</edmx:DataServices>");
        sb.AppendLine("</edmx:Edmx>");
        return sb.ToString();
    }

    private static string Namespace(ODataEnumType e) => e.FullName[..^(e.Name.Length + 1)];
}
