// STAND-IN: replaced by generator output at integration.
// What the OData generator emits for [ODataEntity] on OrderDto: the member table, a select-mask JSON writer and reader
// (straight-line typed getters, no boxing) and the CSDL fragments.

using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using OpenAutoMapper.OData;
using OpenAutoMapper.Sql.Composition;

namespace OpenAutoMapper.Samples.OData;

partial record OrderDto : IODataEntity<OrderDto>
{
    private const string Ns = "OpenAutoMapper.Samples.OData";

    private static readonly ODataEnumType _orderStatus = new(Ns, "OrderStatus", ["New", "Paid", "Shipped", "Cancelled"], [0, 1, 2, 3], """
              <EnumType Name="OrderStatus" UnderlyingType="Edm.Int32">
                <Member Name="New" Value="0"/>
                <Member Name="Paid" Value="1"/>
                <Member Name="Shipped" Value="2"/>
                <Member Name="Cancelled" Value="3"/>
              </EnumType>

        """);

    private static readonly ODataMember[] _members =
    [
        new(0, "Id", "Id", ValueKind.Int32, nullable: false),
        new(1, "Number", "Number", ValueKind.String, nullable: false),
        new(2, "Total", "Total", ValueKind.Decimal, nullable: false),
        new(3, "Status", "Status", ValueKind.Int32, nullable: false, _orderStatus),
        new(4, "CreatedAt", "CreatedAt", ValueKind.DateTimeOffset, nullable: false),
        new(5, "CustomerName", "CustomerName", ValueKind.String, nullable: false),
        new(6, "CustomerCountry", "CustomerCountry", ValueKind.String, nullable: true),
        new(7, "Note", "Note", ValueKind.String, nullable: true),
    ];

    private const string Csdl = """
              <EntityType Name="OrderDto">
                <Key><PropertyRef Name="Id"/></Key>
                <Property Name="Id" Type="Edm.Int32" Nullable="false"/>
                <Property Name="Number" Type="Edm.String" Nullable="false"/>
                <Property Name="Total" Type="Edm.Decimal" Nullable="false" Scale="variable"/>
                <Property Name="Status" Type="OpenAutoMapper.Samples.OData.OrderStatus" Nullable="false"/>
                <Property Name="CreatedAt" Type="Edm.DateTimeOffset" Nullable="false"/>
                <Property Name="CustomerName" Type="Edm.String" Nullable="false"/>
                <Property Name="CustomerCountry" Type="Edm.String"/>
                <Property Name="Note" Type="Edm.String"/>
                <NavigationProperty Name="Lines" Type="Collection(OpenAutoMapper.Samples.OData.OrderLineDto)"/>
              </EntityType>

        """;

    public static ODataEntityType EntityType { get; } = new(
        Ns, "OrderDto", _members, [0],
        [new ODataNavigation("Lines", nameof(Lines), isCollection: true, static () => OrderLineDto.EntityType)],
        [_orderStatus], Csdl);

    private static readonly OrderDto _defaults = new();
    private static readonly JsonEncodedText _id = JsonEncodedText.Encode("Id");
    private static readonly JsonEncodedText _number = JsonEncodedText.Encode("Number");
    private static readonly JsonEncodedText _total = JsonEncodedText.Encode("Total");
    private static readonly JsonEncodedText _status = JsonEncodedText.Encode("Status");
    private static readonly JsonEncodedText _createdAt = JsonEncodedText.Encode("CreatedAt");
    private static readonly JsonEncodedText _customerName = JsonEncodedText.Encode("CustomerName");
    private static readonly JsonEncodedText _customerCountry = JsonEncodedText.Encode("CustomerCountry");
    private static readonly JsonEncodedText _note = JsonEncodedText.Encode("Note");

    public static void WriteSelected(Utf8JsonWriter writer, DbDataReader reader, ReadOnlySpan<int> ordinals)
    {
        var w = writer;
        var r = reader;
        var o = ordinals;
        int i;
        if ((i = o[0]) >= 0) w.WriteNumber(_id, r.GetInt32(i));
        if ((i = o[1]) >= 0) w.WriteString(_number, r.GetString(i));
        if ((i = o[2]) >= 0) w.WriteNumber(_total, r.GetDecimal(i));
        if ((i = o[3]) >= 0) WriteEnum(w, _status, r, i, _orderStatus);
        if ((i = o[4]) >= 0) w.WriteString(_createdAt, r.GetFieldValue<DateTimeOffset>(i));
        if ((i = o[5]) >= 0) w.WriteString(_customerName, r.GetString(i));
        if ((i = o[6]) >= 0) { if (r.IsDBNull(i)) w.WriteNull(_customerCountry); else w.WriteString(_customerCountry, r.GetString(i)); }
        if ((i = o[7]) >= 0) { if (r.IsDBNull(i)) w.WriteNull(_note); else w.WriteString(_note, r.GetString(i)); }
    }

    public static OrderDto Read(DbDataReader reader, ReadOnlySpan<int> ordinals)
    {
        var r = reader;
        var o = ordinals;
        int i;
        return new OrderDto
        {
            Id = (i = o[0]) >= 0 ? r.GetInt32(i) : _defaults.Id,
            Number = (i = o[1]) >= 0 ? r.GetString(i) : _defaults.Number,
            Total = (i = o[2]) >= 0 ? r.GetDecimal(i) : _defaults.Total,
            Status = (i = o[3]) >= 0 ? (OrderStatus)r.GetInt32(i) : _defaults.Status,
            CreatedAt = (i = o[4]) >= 0 ? r.GetFieldValue<DateTimeOffset>(i) : _defaults.CreatedAt,
            CustomerName = (i = o[5]) >= 0 ? r.GetString(i) : _defaults.CustomerName,
            CustomerCountry = (i = o[6]) >= 0 && !r.IsDBNull(i) ? r.GetString(i) : _defaults.CustomerCountry,
            Note = (i = o[7]) >= 0 && !r.IsDBNull(i) ? r.GetString(i) : _defaults.Note,
        };
    }

    // An enum is written by name, whether the column holds its names or its numbers.
    private static void WriteEnum(Utf8JsonWriter w, JsonEncodedText name, DbDataReader r, int i, ODataEnumType type)
    {
        if (r.GetFieldType(i) == typeof(string))
        {
            w.WriteString(name, r.GetString(i));
            return;
        }

        var value = r.GetInt32(i);
        w.WriteString(name, type.NameOf(value) ?? value.ToString(CultureInfo.InvariantCulture));
    }
}
