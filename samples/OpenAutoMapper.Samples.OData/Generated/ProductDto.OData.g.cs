// STAND-IN: replaced by generator output at integration.
// What the OData generator emits for [ODataEntity] on ProductDto: member table, select-mask writer, reader, CSDL.

using System.Data.Common;
using System.Text.Json;
using OpenAutoMapper.OData;
using OpenAutoMapper.Sql.Composition;

namespace OpenAutoMapper.Samples.OData;

partial record ProductDto : IODataEntity<ProductDto>
{
    private static readonly ODataMember[] _members =
    [
        new(0, "Id", "Id", ValueKind.Int64, nullable: false),
        new(1, "Name", "Name", ValueKind.String, nullable: false),
        new(2, "Category", "Category", ValueKind.String, nullable: true),
        new(3, "ListPrice", "ListPrice", ValueKind.Decimal, nullable: false),
    ];

    private const string Csdl = """
              <EntityType Name="ProductDto">
                <Key><PropertyRef Name="Id"/></Key>
                <Property Name="Id" Type="Edm.Int64" Nullable="false"/>
                <Property Name="Name" Type="Edm.String" Nullable="false"/>
                <Property Name="Category" Type="Edm.String"/>
                <Property Name="ListPrice" Type="Edm.Decimal" Nullable="false" Scale="variable"/>
              </EntityType>

        """;

    public static ODataEntityType EntityType { get; } = new("OpenAutoMapper.Samples.OData", "ProductDto", _members, [0], [], [], Csdl);

    private static readonly ProductDto _defaults = new();
    private static readonly JsonEncodedText[] _names = Array.ConvertAll(_members, m => m.JsonName);

    public static void WriteSelected(Utf8JsonWriter writer, DbDataReader reader, ReadOnlySpan<int> ordinals)
    {
        var w = writer;
        var r = reader;
        var o = ordinals;
        int i;
        if ((i = o[0]) >= 0) w.WriteNumber(_names[0], r.GetInt64(i));
        if ((i = o[1]) >= 0) w.WriteString(_names[1], r.GetString(i));
        if ((i = o[2]) >= 0) { if (r.IsDBNull(i)) w.WriteNull(_names[2]); else w.WriteString(_names[2], r.GetString(i)); }
        if ((i = o[3]) >= 0) w.WriteNumber(_names[3], r.GetDecimal(i));
    }

    public static ProductDto Read(DbDataReader reader, ReadOnlySpan<int> ordinals)
    {
        var r = reader;
        var o = ordinals;
        int i;
        return new ProductDto
        {
            Id = (i = o[0]) >= 0 ? r.GetInt64(i) : _defaults.Id,
            Name = (i = o[1]) >= 0 ? r.GetString(i) : _defaults.Name,
            Category = (i = o[2]) >= 0 && !r.IsDBNull(i) ? r.GetString(i) : _defaults.Category,
            ListPrice = (i = o[3]) >= 0 ? r.GetDecimal(i) : _defaults.ListPrice,
        };
    }
}
