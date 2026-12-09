using System.ComponentModel.DataAnnotations;
using OpenAutoMapper.OData;

namespace OpenAutoMapper.Samples.OData;

// What a developer writes: the view model is the OData contract (ADR 0004 D2). The OData generator implements
// IODataEntity<OrderDto> on this partial record (stand-in: Generated/OrderDto.OData.g.cs).
[ODataEntity]
public sealed partial record OrderDto
{
    [Key] public int Id { get; init; }
    public string Number { get; init; } = "";
    public decimal Total { get; init; }
    public OrderStatus Status { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public string CustomerName { get; init; } = "";
    public string? CustomerCountry { get; init; }
    public string? Note { get; init; }

    // Navigation (OrderLineDto is an [ODataEntity]): absent from the payload unless $expand=Lines.
    public List<OrderLineDto> Lines { get; init; } = [];
}
