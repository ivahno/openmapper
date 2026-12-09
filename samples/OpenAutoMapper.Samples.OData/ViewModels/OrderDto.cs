using OpenAutoMapper.OData;

namespace OpenAutoMapper.Samples.OData;

// What a developer writes: the view model is the OData contract (ADR 0004 D2). The OData generator implements
// IODataEntity<OrderDto> on this partial record: the member table and the select-mask JSON writer.
[ODataEntity]
public sealed partial record OrderDto
{
    public int Id { get; init; }
    public string Number { get; init; } = "";
    public decimal Total { get; init; }
    public OrderStatus Status { get; init; }
    public OrderTags Tags { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateOnly DueDate { get; init; }
    public TimeOnly? DeliveryTime { get; init; }
    public DateTime? ShippedAt { get; init; }
    public bool? IsGift { get; init; }
    public double? Weight { get; init; }
    public float? Rating { get; init; }
    public Guid ExternalId { get; init; }
    public byte Channel { get; init; }
    public OrderPriority Priority { get; init; }
    public int CustomerId { get; init; }
    public string CustomerName { get; init; } = "";
    public string? CustomerCountry { get; init; }
    public string? Note { get; init; }

    // Navigations (CustomerDto and OrderLineDto are [ODataEntity]s): absent from the payload unless expanded. Their
    // foreign keys follow the convention: Customer joins on CustomerId here, Lines on OrderLineDto.OrderId.
    public CustomerDto? Customer { get; init; }
    public List<OrderLineDto> Lines { get; init; } = [];
}
