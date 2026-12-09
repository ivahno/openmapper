using System.Xml;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging;
using Microsoft.OData.Edm;
using Microsoft.OData.Edm.Csdl;
using Microsoft.OData.Edm.Validation;
using OpenAutoMapper.OData.Json;
using OpenAutoMapper.Samples.OData;
using OpenAutoMapper.Sql.Composition;
using OpenAutoMapper.Sql.Postgres;
using Xunit;

namespace OpenAutoMapper.OData.Tests;

/// <summary>
/// Gate G5 ($metadata): the native sample's view models (samples/OpenAutoMapper.Samples.OData/ViewModels, linked into
/// this project and implemented by the real OData generator), mapped under the sample's entity set names, served by
/// MapODataService on TestServer. Microsoft.OData.Edm's CsdlReader reads the document and its validation finds no error.
/// </summary>
public sealed class SampleMetadataTests
{
    [Fact]
    public async Task Microsoft_OData_Edm_reads_and_validates_the_samples_metadata()
    {
        var csdl = await MetadataAsync();

        using var reader = XmlReader.Create(new StringReader(csdl));
        CsdlReader.TryParse(reader, out var model, out var parseErrors).Should().BeTrue(string.Join("\n", parseErrors ?? []) + "\n" + csdl);
        model.Validate(out var validationErrors).Should().BeTrue(string.Join("\n", validationErrors) + "\n" + csdl);

        const string ns = "OpenAutoMapper.Samples.OData";
        var container = model.EntityContainer;
        container.Name.Should().Be("Container");
        container.EntitySets().Select(s => (s.Name, s.EntityType.FullName())).Should().Equal(
            ("Orders", ns + ".OrderDto"), ("OrderLines", ns + ".OrderLineDto"), ("Customers", ns + ".CustomerDto"), ("Products", ns + ".ProductDto"));

        // Every navigation leads to the entity set of its type.
        var orders = container.FindEntitySet("Orders");
        var order = (IEdmEntityType)model.FindDeclaredType(ns + ".OrderDto");
        Target(orders, order, "Customer").Should().Be("Customers");
        Target(orders, order, "Lines").Should().Be("OrderLines");
        Target(container.FindEntitySet("OrderLines"), (IEdmEntityType)model.FindDeclaredType(ns + ".OrderLineDto"), "ProductDetails").Should().Be("Products");
        Target(container.FindEntitySet("Customers"), (IEdmEntityType)model.FindDeclaredType(ns + ".CustomerDto"), "Orders").Should().Be("Orders");

        order.Key().Select(k => k.Name).Should().Equal("Id");
        ((IEdmNavigationProperty)order.FindProperty("Lines")).Type.IsCollection().Should().BeTrue();
        var customer = (IEdmNavigationProperty)order.FindProperty("Customer");
        customer.Type.IsNullable.Should().BeFalse("its foreign key CustomerId is an int");
        (customer.DependentProperties().Single().Name, customer.PrincipalProperties().Single().Name).Should().Be(("CustomerId", "Id"));
        var line = (IEdmEntityType)model.FindDeclaredType(ns + ".OrderLineDto");
        ((IEdmNavigationProperty)line.FindProperty("ProductDetails")).DependentProperties().Single().Name.Should().Be("ProductId", "[ForeignKey] names it");
        order.FindProperty("Total").Type.AsDecimal().Scale.Should().BeNull("Scale=\"variable\"");
        order.FindProperty("Channel").Type.FullName().Should().Be("Edm.Byte");
        order.FindProperty("DueDate").Type.FullName().Should().Be("Edm.Date");
        order.FindProperty("DeliveryTime").Type.Should().Match<IEdmTypeReference>(t => t.FullName() == "Edm.TimeOfDay" && t.IsNullable);
        order.FindProperty("ShippedAt").Type.Should().Match<IEdmTypeReference>(t => t.FullName() == "Edm.DateTimeOffset" && t.IsNullable);
        order.FindProperty("CustomerName").Type.IsNullable.Should().BeFalse();
        order.FindProperty("Note").Type.IsNullable.Should().BeTrue();

        var status = (IEdmEnumType)model.FindDeclaredType(ns + ".OrderStatus");
        status.IsFlags.Should().BeFalse();
        status.UnderlyingType.PrimitiveKind.Should().Be(EdmPrimitiveTypeKind.Int32);
        order.FindProperty("Status").Type.Definition.Should().BeSameAs(status);
        var tags = (IEdmEnumType)model.FindDeclaredType(ns + ".OrderTags");
        tags.IsFlags.Should().BeTrue();
        tags.UnderlyingType.PrimitiveKind.Should().Be(EdmPrimitiveTypeKind.Int16);
        tags.Members.Select(m => (m.Name, m.Value.Value)).Should().Equal(("None", 0L), ("Gift", 1L), ("Express", 2L), ("Fragile", 4L), ("International", 8L));
    }

    [Fact]
    public async Task Each_type_of_the_samples_metadata_starts_on_its_own_line_inside_the_schema()
    {
        var csdl = await MetadataAsync();

        csdl.Should().NotContain("><EntityType").And.NotContain("><EnumType").And.NotContain(">      <EntityContainer");
        csdl.Should().Contain("\n      <EntityType Name=\"OrderDto\">\n        <Key><PropertyRef Name=\"Id\"/></Key>\n        <Property Name=\"Id\" Type=\"Edm.Int32\" Nullable=\"false\"/>\n");
        csdl.Should().Contain("\n      <EnumType Name=\"OrderTags\" UnderlyingType=\"Edm.Int16\" IsFlags=\"true\">\n        <Member Name=\"None\" Value=\"0\"/>\n");
        csdl.Should().Contain("\n      </EntityType>\n      <EntityContainer Name=\"Container\">\n");
    }

    [Fact]
    public void A_fragment_indented_already_keeps_its_nesting()
    {
        var type = new ODataEntityType("N", "T", [new(0, "Id", "Id", ValueKind.Int32, nullable: false)], [0], [], [],
            "    <EntityType Name=\"T\">\r\n      <Key><PropertyRef Name=\"Id\"/></Key>\r\n    </EntityType>\r\n\r\n");

        ODataMetadata.ComposeCsdl([("Ts", type)]).Should().Contain(
            "\n      <EntityType Name=\"T\">\n        <Key><PropertyRef Name=\"Id\"/></Key>\n      </EntityType>\n      <EntityContainer Name=\"Container\">\n");
    }

    /// <summary>The sample's entity sets (Endpoints/ODataEndpoints.cs); no request reaches a handler here.</summary>
    private static async Task<string> MetadataAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        await using var app = builder.Build();
        var odata = app.MapODataService("/odata");
        odata.MapEntitySet<OrderDto, PostgresSession>("Orders", NotCalled<OrderDto>);
        odata.MapEntitySet<OrderLineDto, PostgresSession>("OrderLines", NotCalled<OrderLineDto>);
        odata.MapEntitySet<CustomerDto, PostgresSession>("Customers", NotCalled<CustomerDto>);
        odata.MapEntitySet<ProductDto, PostgresSession>("Products", NotCalled<ProductDto>);
        await app.StartAsync();
        using var client = app.GetTestClient();
        using var response = await client.GetAsync(new Uri("/odata/$metadata", UriKind.Relative));
        response.EnsureSuccessStatusCode();
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/xml");
        var csdl = await response.Content.ReadAsStringAsync();
        await app.StopAsync();
        return csdl;
    }

    private static ODataSqlQuery<T> NotCalled<T>(ODataQuery<T> query, PostgresSession session, System.Security.Claims.ClaimsPrincipal user)
        where T : IODataEntity<T> =>
        throw new InvalidOperationException("$metadata runs no query.");

    private static string Target(IEdmEntitySet set, IEdmEntityType type, string navigation) =>
        set.FindNavigationTarget((IEdmNavigationProperty)type.FindProperty(navigation)).Name;
}
