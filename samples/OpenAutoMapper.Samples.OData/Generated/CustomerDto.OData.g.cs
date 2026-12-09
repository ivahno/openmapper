// STAND-IN: replaced by generator output at integration.
// What the OData generator emits for [ODataEntity] on CustomerDto: member table, select-mask writer, reader, CSDL.

using System.Data.Common;
using System.Text.Json;
using OpenAutoMapper.OData;
using OpenAutoMapper.Sql.Composition;

namespace OpenAutoMapper.Samples.OData;

partial record CustomerDto : IODataEntity<CustomerDto>
{
    private static readonly ODataMember[] _members =
    [
        new(0, "Id", "Id", ValueKind.Int32, nullable: false),
        new(1, "Name", "Name", ValueKind.String, nullable: false),
        new(2, "Country", "Country", ValueKind.String, nullable: true),
    ];

    private const string Csdl = """
              <EntityType Name="CustomerDto">
                <Key><PropertyRef Name="Id"/></Key>
                <Property Name="Id" Type="Edm.Int32" Nullable="false"/>
                <Property Name="Name" Type="Edm.String" Nullable="false"/>
                <Property Name="Country" Type="Edm.String"/>
                <NavigationProperty Name="Orders" Type="Collection(OpenAutoMapper.Samples.OData.OrderDto)"/>
              </EntityType>

        """;

    public static ODataEntityType EntityType { get; } = new(
        "OpenAutoMapper.Samples.OData", "CustomerDto", _members, [0],
        [new ODataNavigation("Orders", nameof(Orders), isCollection: true, static () => OrderDto.EntityType)],
        [], Csdl);

    private static readonly CustomerDto _defaults = new();
    private static readonly JsonEncodedText[] _names = Array.ConvertAll(_members, m => m.JsonName);

    public static void WriteSelected(Utf8JsonWriter writer, DbDataReader reader, ReadOnlySpan<int> ordinals)
    {
        var w = writer;
        var r = reader;
        var o = ordinals;
        int i;
        if ((i = o[0]) >= 0) w.WriteNumber(_names[0], r.GetInt32(i));
        if ((i = o[1]) >= 0) w.WriteString(_names[1], r.GetString(i));
        if ((i = o[2]) >= 0) { if (r.IsDBNull(i)) w.WriteNull(_names[2]); else w.WriteString(_names[2], r.GetString(i)); }
    }

    public static CustomerDto Read(DbDataReader reader, ReadOnlySpan<int> ordinals)
    {
        var r = reader;
        var o = ordinals;
        int i;
        return new CustomerDto
        {
            Id = (i = o[0]) >= 0 ? r.GetInt32(i) : _defaults.Id,
            Name = (i = o[1]) >= 0 ? r.GetString(i) : _defaults.Name,
            Country = (i = o[2]) >= 0 && !r.IsDBNull(i) ? r.GetString(i) : _defaults.Country,
        };
    }
}
