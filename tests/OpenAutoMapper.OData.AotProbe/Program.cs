using System.Buffers;
using System.ComponentModel.DataAnnotations;
using System.Text;
using System.Text.Json;
using OpenAutoMapper.OData;
using OpenAutoMapper.OData.Testing;

namespace OpenAutoMapper.OData.AotProbe;

[ODataEntity]
public sealed partial record OrderDto
{
    [Key] public int Id { get; init; }

    public string Number { get; init; } = "";

    public decimal Total { get; init; }

    public Status Status { get; init; }

    public string? Note { get; init; }

    public List<LineDto> Lines { get; init; } = [];
}

[ODataEntity]
public sealed partial record LineDto(int Id, int OrderId, DateOnly ShipOn, TimeOnly? ShipAt, Status Status)
{
    public OrderDto? Order { get; init; }
}

public enum Status
{
    New,
    Paid,
    Shipped,
}

public static class Program
{
    public static async Task Main()
    {
        // Every member; then $select=Id,Status with the enum read as a smallint.
        Console.WriteLine(Write<OrderDto>(new FakeDataReader(1, "A-1", 10.50m, 1, null), 0, 1, 2, 3, 4));
        Console.WriteLine(Write<OrderDto>(new FakeDataReader(2, (short)2), 0, -1, -1, 1, -1));
        Console.WriteLine(Write<LineDto>(new FakeDataReader(7, 1, new DateOnly(2026, 12, 8), new TimeOnly(9, 30, 5, 500), 2), 0, 1, 2, 3, 4));
        Console.WriteLine(Write<LineDto>(new FakeDataReader(8, null), 0, -1, -1, 1, -1));

        Console.WriteLine(Describe<OrderDto>());
        Console.WriteLine(Describe<LineDto>());

        await QueryProbe.RunAsync();
    }

    private static string Write<T>(FakeDataReader row, params int[] ordinals)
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

    private static string Describe<T>()
        where T : IODataEntity<T>
    {
        var type = T.EntityType;
        var key = string.Join(",", type.Key.Select(k => type.Members[k].Name));
        var members = string.Join(" ", type.Members.Select(m => m.Name + ":" + m.EdmType + (m.Nullable ? "?" : "")));
        var navigations = string.Join(" ", type.Navigations.Select(n => n.Name + "->" + (n.IsCollection ? "*" : "") + n.Target.FullName + " on " + n.ForeignKey));
        return $"{type.FullName} key={key} {members} {navigations}";
    }
}
