// STAND-IN: replaced by generator output at integration.
// What the OData generator emits for [ODataEntity] on OrderLineDto: member table, select-mask writer, reader, CSDL.

using System.Data.Common;
using System.Text.Json;
using OpenAutoMapper.OData;
using OpenAutoMapper.Sql.Composition;

namespace OpenAutoMapper.Samples.OData;

partial record OrderLineDto : IODataEntity<OrderLineDto>
{
    private static readonly ODataMember[] _members =
    [
        new(0, "Id", "Id", ValueKind.Int32, nullable: false),
        new(1, "OrderId", "OrderId", ValueKind.Int32, nullable: false),
        new(2, "Product", "Product", ValueKind.String, nullable: false),
        new(3, "Quantity", "Quantity", ValueKind.Int32, nullable: false),
        new(4, "UnitPrice", "UnitPrice", ValueKind.Decimal, nullable: false),
    ];

    private const string Csdl = """
              <EntityType Name="OrderLineDto">
                <Key><PropertyRef Name="Id"/></Key>
                <Property Name="Id" Type="Edm.Int32" Nullable="false"/>
                <Property Name="OrderId" Type="Edm.Int32" Nullable="false"/>
                <Property Name="Product" Type="Edm.String" Nullable="false"/>
                <Property Name="Quantity" Type="Edm.Int32" Nullable="false"/>
                <Property Name="UnitPrice" Type="Edm.Decimal" Nullable="false" Scale="variable"/>
              </EntityType>

        """;

    public static ODataEntityType EntityType { get; } = new("OpenAutoMapper.Samples.OData", "OrderLineDto", _members, [0], [], [], Csdl);

    private static readonly OrderLineDto _defaults = new();
    private static readonly JsonEncodedText _id = JsonEncodedText.Encode("Id");
    private static readonly JsonEncodedText _orderId = JsonEncodedText.Encode("OrderId");
    private static readonly JsonEncodedText _product = JsonEncodedText.Encode("Product");
    private static readonly JsonEncodedText _quantity = JsonEncodedText.Encode("Quantity");
    private static readonly JsonEncodedText _unitPrice = JsonEncodedText.Encode("UnitPrice");

    public static void WriteSelected(Utf8JsonWriter writer, DbDataReader reader, ReadOnlySpan<int> ordinals)
    {
        var w = writer;
        var r = reader;
        var o = ordinals;
        int i;
        if ((i = o[0]) >= 0) w.WriteNumber(_id, r.GetInt32(i));
        if ((i = o[1]) >= 0) w.WriteNumber(_orderId, r.GetInt32(i));
        if ((i = o[2]) >= 0) w.WriteString(_product, r.GetString(i));
        if ((i = o[3]) >= 0) w.WriteNumber(_quantity, r.GetInt32(i));
        if ((i = o[4]) >= 0) w.WriteNumber(_unitPrice, r.GetDecimal(i));
    }

    public static OrderLineDto Read(DbDataReader reader, ReadOnlySpan<int> ordinals)
    {
        var r = reader;
        var o = ordinals;
        int i;
        return new OrderLineDto
        {
            Id = (i = o[0]) >= 0 ? r.GetInt32(i) : _defaults.Id,
            OrderId = (i = o[1]) >= 0 ? r.GetInt32(i) : _defaults.OrderId,
            Product = (i = o[2]) >= 0 ? r.GetString(i) : _defaults.Product,
            Quantity = (i = o[3]) >= 0 ? r.GetInt32(i) : _defaults.Quantity,
            UnitPrice = (i = o[4]) >= 0 ? r.GetDecimal(i) : _defaults.UnitPrice,
        };
    }
}
