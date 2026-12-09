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

    private static readonly ODataEnumType _orderTags = new(Ns, "OrderTags", ["None", "Gift", "Express", "Fragile", "International"], [0, 1, 2, 4, 8], """
              <EnumType Name="OrderTags" UnderlyingType="Edm.Int16" IsFlags="true">
                <Member Name="None" Value="0"/>
                <Member Name="Gift" Value="1"/>
                <Member Name="Express" Value="2"/>
                <Member Name="Fragile" Value="4"/>
                <Member Name="International" Value="8"/>
              </EnumType>

        """);

    private static readonly ODataMember[] _members =
    [
        new(0, "Id", "Id", ValueKind.Int32, nullable: false),
        new(1, "Number", "Number", ValueKind.String, nullable: false),
        new(2, "Total", "Total", ValueKind.Decimal, nullable: false),
        new(3, "Status", "Status", ValueKind.Int32, nullable: false, _orderStatus),
        new(4, "Tags", "Tags", ValueKind.Int16, nullable: false, _orderTags),
        new(5, "CreatedAt", "CreatedAt", ValueKind.DateTimeOffset, nullable: false),
        new(6, "DueDate", "DueDate", ValueKind.DateOnly, nullable: false),
        new(7, "DeliveryTime", "DeliveryTime", ValueKind.TimeOnly, nullable: true),
        new(8, "ShippedAt", "ShippedAt", ValueKind.DateTime, nullable: true),
        new(9, "IsGift", "IsGift", ValueKind.Boolean, nullable: true),
        new(10, "Weight", "Weight", ValueKind.Double, nullable: true),
        new(11, "Rating", "Rating", ValueKind.Single, nullable: true),
        new(12, "ExternalId", "ExternalId", ValueKind.Guid, nullable: false),
        new(13, "Channel", "Channel", ValueKind.Byte, nullable: false),
        new(14, "CustomerId", "CustomerId", ValueKind.Int32, nullable: false),
        new(15, "CustomerName", "CustomerName", ValueKind.String, nullable: false),
        new(16, "CustomerCountry", "CustomerCountry", ValueKind.String, nullable: true),
        new(17, "Note", "Note", ValueKind.String, nullable: true),
    ];

    private const string Csdl = """
              <EntityType Name="OrderDto">
                <Key><PropertyRef Name="Id"/></Key>
                <Property Name="Id" Type="Edm.Int32" Nullable="false"/>
                <Property Name="Number" Type="Edm.String" Nullable="false"/>
                <Property Name="Total" Type="Edm.Decimal" Nullable="false" Scale="variable"/>
                <Property Name="Status" Type="OpenAutoMapper.Samples.OData.OrderStatus" Nullable="false"/>
                <Property Name="Tags" Type="OpenAutoMapper.Samples.OData.OrderTags" Nullable="false"/>
                <Property Name="CreatedAt" Type="Edm.DateTimeOffset" Nullable="false"/>
                <Property Name="DueDate" Type="Edm.Date" Nullable="false"/>
                <Property Name="DeliveryTime" Type="Edm.TimeOfDay"/>
                <Property Name="ShippedAt" Type="Edm.DateTimeOffset"/>
                <Property Name="IsGift" Type="Edm.Boolean"/>
                <Property Name="Weight" Type="Edm.Double"/>
                <Property Name="Rating" Type="Edm.Single"/>
                <Property Name="ExternalId" Type="Edm.Guid" Nullable="false"/>
                <Property Name="Channel" Type="Edm.Byte" Nullable="false"/>
                <Property Name="CustomerId" Type="Edm.Int32" Nullable="false"/>
                <Property Name="CustomerName" Type="Edm.String" Nullable="false"/>
                <Property Name="CustomerCountry" Type="Edm.String"/>
                <Property Name="Note" Type="Edm.String"/>
                <NavigationProperty Name="Customer" Type="OpenAutoMapper.Samples.OData.CustomerDto"/>
                <NavigationProperty Name="Lines" Type="Collection(OpenAutoMapper.Samples.OData.OrderLineDto)"/>
              </EntityType>

        """;

    public static ODataEntityType EntityType { get; } = new(
        Ns, "OrderDto", _members, [0],
        [
            new ODataNavigation("Customer", nameof(Customer), isCollection: false, static () => CustomerDto.EntityType),
            new ODataNavigation("Lines", nameof(Lines), isCollection: true, static () => OrderLineDto.EntityType),
        ],
        [_orderStatus, _orderTags], Csdl);

    private static readonly OrderDto _defaults = new();
    private static readonly JsonEncodedText[] _names = Array.ConvertAll(_members, m => m.JsonName);

    public static void WriteSelected(Utf8JsonWriter writer, DbDataReader reader, ReadOnlySpan<int> ordinals)
    {
        var w = writer;
        var r = reader;
        var o = ordinals;
        var n = _names;
        int i;
        if ((i = o[0]) >= 0) w.WriteNumber(n[0], r.GetInt32(i));
        if ((i = o[1]) >= 0) w.WriteString(n[1], r.GetString(i));
        if ((i = o[2]) >= 0) w.WriteNumber(n[2], r.GetDecimal(i));
        if ((i = o[3]) >= 0) WriteEnum(w, n[3], r, i, _orderStatus);
        if ((i = o[4]) >= 0) WriteEnum(w, n[4], r, i, _orderTags);
        if ((i = o[5]) >= 0) w.WriteString(n[5], r.GetFieldValue<DateTimeOffset>(i));
        if ((i = o[6]) >= 0) w.WriteString(n[6], r.GetFieldValue<DateOnly>(i).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        if ((i = o[7]) >= 0) { if (r.IsDBNull(i)) w.WriteNull(n[7]); else w.WriteString(n[7], r.GetFieldValue<TimeOnly>(i).ToString("HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture)); }
        if ((i = o[8]) >= 0) { if (r.IsDBNull(i)) w.WriteNull(n[8]); else w.WriteString(n[8], new DateTimeOffset(DateTime.SpecifyKind(r.GetDateTime(i), DateTimeKind.Unspecified), TimeSpan.Zero)); }
        if ((i = o[9]) >= 0) { if (r.IsDBNull(i)) w.WriteNull(n[9]); else w.WriteBoolean(n[9], r.GetBoolean(i)); }
        if ((i = o[10]) >= 0) { if (r.IsDBNull(i)) w.WriteNull(n[10]); else w.WriteNumber(n[10], r.GetDouble(i)); }
        if ((i = o[11]) >= 0) { if (r.IsDBNull(i)) w.WriteNull(n[11]); else w.WriteNumber(n[11], r.GetFloat(i)); }
        if ((i = o[12]) >= 0) w.WriteString(n[12], r.GetGuid(i));
        if ((i = o[13]) >= 0) w.WriteNumber(n[13], r.GetByte(i));
        if ((i = o[14]) >= 0) w.WriteNumber(n[14], r.GetInt32(i));
        if ((i = o[15]) >= 0) w.WriteString(n[15], r.GetString(i));
        if ((i = o[16]) >= 0) { if (r.IsDBNull(i)) w.WriteNull(n[16]); else w.WriteString(n[16], r.GetString(i)); }
        if ((i = o[17]) >= 0) { if (r.IsDBNull(i)) w.WriteNull(n[17]); else w.WriteString(n[17], r.GetString(i)); }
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
            Tags = (i = o[4]) >= 0 ? (OrderTags)r.GetInt16(i) : _defaults.Tags,
            CreatedAt = (i = o[5]) >= 0 ? r.GetFieldValue<DateTimeOffset>(i) : _defaults.CreatedAt,
            DueDate = (i = o[6]) >= 0 ? r.GetFieldValue<DateOnly>(i) : _defaults.DueDate,
            DeliveryTime = (i = o[7]) >= 0 && !r.IsDBNull(i) ? r.GetFieldValue<TimeOnly>(i) : _defaults.DeliveryTime,
            ShippedAt = (i = o[8]) >= 0 && !r.IsDBNull(i) ? r.GetDateTime(i) : _defaults.ShippedAt,
            IsGift = (i = o[9]) >= 0 && !r.IsDBNull(i) ? r.GetBoolean(i) : _defaults.IsGift,
            Weight = (i = o[10]) >= 0 && !r.IsDBNull(i) ? r.GetDouble(i) : _defaults.Weight,
            Rating = (i = o[11]) >= 0 && !r.IsDBNull(i) ? r.GetFloat(i) : _defaults.Rating,
            ExternalId = (i = o[12]) >= 0 ? r.GetGuid(i) : _defaults.ExternalId,
            Channel = (i = o[13]) >= 0 ? r.GetByte(i) : _defaults.Channel,
            CustomerId = (i = o[14]) >= 0 ? r.GetInt32(i) : _defaults.CustomerId,
            CustomerName = (i = o[15]) >= 0 ? r.GetString(i) : _defaults.CustomerName,
            CustomerCountry = (i = o[16]) >= 0 && !r.IsDBNull(i) ? r.GetString(i) : _defaults.CustomerCountry,
            Note = (i = o[17]) >= 0 && !r.IsDBNull(i) ? r.GetString(i) : _defaults.Note,
        };
    }

    // An enum is written by name (flags as "A,B"), whether the column holds its names or its numbers.
    private static void WriteEnum(Utf8JsonWriter w, JsonEncodedText name, DbDataReader r, int i, ODataEnumType type)
    {
        if (r.GetFieldType(i) == typeof(string))
        {
            w.WriteString(name, r.GetString(i));
            return;
        }

        var value = Convert.ToInt64(r.GetValue(i), CultureInfo.InvariantCulture);
        if (type.NameOf(value) is { } single)
        {
            w.WriteString(name, single);
            return;
        }

        var parts = new List<string>();
        for (var k = 0; k < type.Values.Length; k++)
        {
            if (type.Values[k] != 0 && (value & type.Values[k]) == type.Values[k])
            {
                parts.Add(type.Names[k]);
            }
        }

        w.WriteString(name, parts.Count > 0 ? string.Join(',', parts) : value.ToString(CultureInfo.InvariantCulture));
    }
}
