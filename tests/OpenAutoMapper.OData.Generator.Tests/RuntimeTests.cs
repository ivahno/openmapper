using System.Buffers;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using OpenAutoMapper.OData.Testing;
using OpenAutoMapper.Sql.Composition;
using Shop.Catalog;
using Shop.ViewModels;
using Xunit;

namespace OpenAutoMapper.OData.Generator.Tests;

/// <summary>
/// The code the generator wrote for ViewModels/*.cs in this project's own build, called through the IODataEntity
/// constraint as the runtime calls it.
/// </summary>
public sealed class RuntimeTests
{
    private static readonly Guid _key = new("3f2504e0-4f89-11d3-9a0c-0305e82c3301");

    private static readonly object?[] _allKindsRow =
    [
        _key, true, (byte)200, (short)-12, 123456, 9007199254740993L, 1.5f, 0.1, 12.50m, "text", _key,
        new DateTimeOffset(2026, 12, 8, 10, 30, 0, TimeSpan.FromHours(2)), new DateTime(2026, 12, 8, 10, 30, 0), new DateOnly(2026, 12, 8), new TimeOnly(10, 30, 15, 250),
        false, (byte)1, (short)2, 3, 4L, float.NaN, double.PositiveInfinity, -0.5m, null, null, null, new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), null, new TimeOnly(7, 0),
    ];

    [Fact]
    public void Every_kind_is_written_as_OData_JSON_expects()
    {
        var expected = """
            {"Key":"3f2504e0-4f89-11d3-9a0c-0305e82c3301","Boolean":true,"Byte":200,"Int16":-12,"Int32":123456,"Int64":9007199254740993,
            "Single":1.5,"Double":0.1,"Decimal":12.50,"String":"text","Guid":"3f2504e0-4f89-11d3-9a0c-0305e82c3301",
            "DateTimeOffset":"2026-12-08T10:30:00+02:00","DateTime":"2026-12-08T10:30:00+00:00","DateOnly":"2026-12-08","TimeOnly":"10:30:15.25",
            "NBoolean":false,"NByte":1,"NInt16":2,"NInt32":3,"NInt64":4,"NSingle":"NaN","NDouble":"INF","NDecimal":-0.5,"NString":null,"NGuid":null,
            "NDateTimeOffset":null,"NDateTime":"2026-01-02T03:04:05+00:00","NDateOnly":null,"NTimeOnly":"07:00:00"}
            """;

        Write<Kinds.AllKinds>(new FakeDataReader(_allKindsRow), All<Kinds.AllKinds>()).Should().Be(expected.ReplaceLineEndings(""));
    }

    [Fact]
    public void Only_selected_members_are_written_in_declaration_order()
    {
        var row = new FakeDataReader("A-1", 7);
        var ordinals = Unselected<OrderDto>();
        ordinals[0] = 1;
        ordinals[1] = 0;

        Write<OrderDto>(row, ordinals).Should().Be("""{"Id":7,"Number":"A-1"}""");
    }

    [Fact]
    public void Json_names_come_from_JsonPropertyName_and_nulls_are_written()
    {
        var ordinals = Unselected<OrderDto>();
        ordinals[ODataEntityType.Of<OrderDto>().FindMember("note")!.Index] = 0;
        ordinals[ODataEntityType.Of<OrderDto>().FindMember("CustomerCountry")!.Index] = 1;

        Write<OrderDto>(new FakeDataReader(null, "NL"), ordinals).Should().Be("""{"CustomerCountry":"NL","note":null}""");
    }

    [Theory]
    [InlineData(1, "\"Paid\"")]
    [InlineData((short)3, "\"Cancelled\"")]
    [InlineData(9, "\"9\"")]
    public void Enums_are_written_by_name_whatever_integer_type_the_column_has(object column, string expected)
    {
        var ordinals = Unselected<OrderDto>();
        ordinals[ODataEntityType.Of<OrderDto>().FindMember("Status")!.Index] = 0;

        Write<OrderDto>(new FakeDataReader(column), ordinals).Should().Be("{\"Status\":" + expected + "}");
    }

    [Theory]
    [InlineData((byte)5, "Gift,Express")]
    [InlineData((byte)0, "None")]
    [InlineData((byte)9, "9")]
    [InlineData((byte)3, "Gift,Fragile")]
    public void Flags_values_are_written_as_member_names_joined_by_commas(object column, string expected)
    {
        var ordinals = Unselected<OrderLineDto>();
        ordinals[ODataEntityType.Of<OrderLineDto>().FindMember("Flags")!.Index] = 0;

        Write<OrderLineDto>(new FakeDataReader(column), ordinals).Should().Be("{\"Flags\":\"" + expected + "\"}");
    }

    [Fact]
    public void Read_sets_every_member_of_every_kind()
    {
        var all = Read<Kinds.AllKinds>(new FakeDataReader(_allKindsRow), All<Kinds.AllKinds>());

        all.Should().BeEquivalentTo(new Kinds.AllKinds
        {
            Key = _key,
            Boolean = true,
            Byte = 200,
            Int16 = -12,
            Int32 = 123456,
            Int64 = 9007199254740993L,
            Single = 1.5f,
            Double = 0.1,
            Decimal = 12.50m,
            String = "text",
            Guid = _key,
            DateTimeOffset = new DateTimeOffset(2026, 12, 8, 10, 30, 0, TimeSpan.FromHours(2)),
            DateTime = new DateTime(2026, 12, 8, 10, 30, 0),
            DateOnly = new DateOnly(2026, 12, 8),
            TimeOnly = new TimeOnly(10, 30, 15, 250),
            NBoolean = false,
            NByte = 1,
            NInt16 = 2,
            NInt32 = 3,
            NInt64 = 4,
            NSingle = float.NaN,
            NDouble = double.PositiveInfinity,
            NDecimal = -0.5m,
            NDateTime = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc),
            NTimeOnly = new TimeOnly(7, 0),
        });
    }

    [Fact]
    public void Read_leaves_unselected_members_and_navigations_as_the_type_initializes_them()
    {
        var ordinals = Unselected<OrderDto>();
        ordinals[ODataEntityType.Of<OrderDto>().FindMember("Id")!.Index] = 0;
        ordinals[ODataEntityType.Of<OrderDto>().FindMember("Status")!.Index] = 1;

        var order = Read<OrderDto>(new FakeDataReader(42, 2), ordinals);

        (order.Id, order.Status, order.Total, order.CustomerCountry).Should().Be((42, OrderStatus.Shipped, 0m, (string?)null));
        order.Number.Should().BeEmpty();
        order.Secret.Should().Be("unset");
        order.Lines.Should().BeEmpty().And.NotBeSameAs(Read<OrderDto>(new FakeDataReader(), Unselected<OrderDto>()).Lines);
    }

    [Fact]
    public void Read_builds_a_positional_record_through_its_constructor()
    {
        var product = Read<ProductDto>(new FakeDataReader(5, "Pen", 1.25m, 2, "box", 7), All<ProductDto>());

        product.Should().BeEquivalentTo(new ProductDto(5, "Pen", 1.25m, OrderStatus.Shipped) { Unit = "box", SupplierId = 7 });
        Read<ProductDto>(new FakeDataReader(5, null), [0, -1, -1, 1, -1, -1]).LastStatus.Should().BeNull();
    }

    [Fact]
    public void Read_sets_required_members_and_leaves_computed_ones_alone()
    {
        var supplier = Read<Supplier>(new FakeDataReader(3, "Acme", null, "k"), All<Supplier>());

        supplier.Should().BeEquivalentTo(new Supplier { Id = 3, Name = "Acme", LowerName = null, Kept = "k", Products = null! });

        var line = Read<OrderLineDto>(new FakeDataReader(1, 2, "Pen", (short)3, 1.5m, (byte)1, 9, "ignored"), All<OrderLineDto>());
        line.Display.Should().Be("Pen x3");
        line.Flags.Should().Be(LineOptions.Gift);
    }

    [Fact]
    public void The_member_table_follows_the_view_model()
    {
        var order = ODataEntityType.Of<OrderDto>();

        order.FullName.Should().Be("Shop.ViewModels.OrderDto");
        order.Members.Select(m => (m.Index, m.Name, m.ClrName, m.Kind, m.Nullable)).Should().Equal(
            (0, "Id", "Id", ValueKind.Int32, false),
            (1, "Number", "Number", ValueKind.String, false),
            (2, "Total", "Total", ValueKind.Decimal, false),
            (3, "Status", "Status", ValueKind.Int32, false),
            (4, "CreatedAt", "CreatedAt", ValueKind.DateTimeOffset, false),
            (5, "CustomerName", "CustomerName", ValueKind.String, false),
            (6, "CustomerCountry", "CustomerCountry", ValueKind.String, true),
            (7, "note", "Note", ValueKind.String, true));
        order.Key.Should().Equal(0);
        order.Members[3].Enum!.FullName.Should().Be("Shop.ViewModels.OrderStatus");
        order.Members[3].EdmType.Should().Be("Shop.ViewModels.OrderStatus");
        order.Enums.Should().ContainSingle().Which.Values.Should().Equal(0, 1, 2, 3);
        ODataEntityType.Of<Kinds.AllKinds>().Key.Should().Equal(0);
        ODataEntityType.Of<Kinds.AllKinds>().Members[0].Kind.Should().Be(ValueKind.Guid);
    }

    [Fact]
    public void Navigations_point_both_ways_across_namespaces()
    {
        var lines = ODataEntityType.Of<OrderDto>().FindNavigation("Lines")!;
        lines.IsCollection.Should().BeTrue();
        lines.Target.Should().BeSameAs(ODataEntityType.Of<OrderLineDto>());

        var order = ODataEntityType.Of<OrderLineDto>().FindNavigation("Order")!;
        order.IsCollection.Should().BeFalse();
        order.Target.Should().BeSameAs(ODataEntityType.Of<OrderDto>());
        ODataEntityType.Of<OrderLineDto>().FindNavigation("Item")!.Target.Should().BeSameAs(ODataEntityType.Of<ProductDto>());
        ODataEntityType.Of<ProductDto>().FindNavigation("Lines")!.Target.Should().BeSameAs(ODataEntityType.Of<OrderLineDto>());
        ODataEntityType.Of<OrderDto>().FindMember("Lines").Should().BeNull();
        lines.ForeignKey.Should().Be("OrderId", "a collection's foreign key is on its target, by convention OrderDto -> OrderId");
        order.ForeignKey.Should().Be("OrderId", "a single-valued navigation X joins on XId, by convention");
        ODataEntityType.Of<OrderLineDto>().FindNavigation("Item")!.ForeignKey.Should().Be("ProductId", "[ForeignKey] names it");
        ODataEntityType.Of<OrderDto>().FindMember("Secret").Should().BeNull();
    }

    [Fact]
    public void FindMember_matches_exactly_else_case_insensitively_when_unambiguous()
    {
        ODataEntityType.Of<OrderDto>().FindMember("customername")!.Name.Should().Be("CustomerName");
        ODataEntityType.Of<OrderDto>().FindNavigation("LINES")!.Name.Should().Be("Lines");
        ODataEntityType.Of<Supplier>().FindMember("Name")!.ClrName.Should().Be("Name");
        ODataEntityType.Of<Supplier>().FindMember("name")!.ClrName.Should().Be("LowerName");
        ODataEntityType.Of<Supplier>().FindMember("NAME").Should().BeNull();
        ODataEntityType.Of<Supplier>().FindMember("Ignored").Should().BeNull();
        ODataEntityType.Of<Supplier>().FindMember("Kept").Should().NotBeNull();
    }

    private static int[] All<T>()
        where T : IODataEntity<T> => Enumerable.Range(0, T.EntityType.Members.Length).ToArray();

    private static int[] Unselected<T>()
        where T : IODataEntity<T> => Enumerable.Repeat(-1, T.EntityType.Members.Length).ToArray();

    private static T Read<T>(FakeDataReader row, int[] ordinals)
        where T : IODataEntity<T> => T.Read(row, ordinals);

    private static string Write<T>(FakeDataReader row, int[] ordinals)
        where T : IODataEntity<T>
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            T.WriteSelected(writer, row, ordinals);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
