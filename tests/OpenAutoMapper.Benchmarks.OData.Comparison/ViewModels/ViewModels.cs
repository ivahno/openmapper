using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;

namespace OpenAutoMapper.Benchmarks.OData.Comparison;

// The sample's view models (samples/OpenAutoMapper.Samples.OData/ViewModels), member for member: the OData contract of
// both services. Here they are plain records; Microsoft.OData.ModelBuilder reads them by reflection.

public sealed record OrderDto
{
    [Key] public int Id { get; init; }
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

    public CustomerDto? Customer { get; init; }
    [SuppressMessage("Usage", "CA2227:Collection properties should be read only", Justification = "Set by the projection.")]
    public List<OrderLineDto> Lines { get; init; } = [];
}

public sealed record OrderLineDto
{
    [Key] public int Id { get; init; }
    public int OrderId { get; init; }
    public string Product { get; init; } = "";
    public int Quantity { get; init; }
    public decimal UnitPrice { get; init; }
    public long ProductId { get; init; }
    public byte Discount { get; init; }

    public ProductDto? ProductDetails { get; init; }
}

public sealed record CustomerDto
{
    [Key] public int Id { get; init; }
    public string Name { get; init; } = "";
    public string? Country { get; init; }

    [SuppressMessage("Usage", "CA2227:Collection properties should be read only", Justification = "Set by the projection.")]
    public List<OrderDto> Orders { get; init; } = [];
}

public sealed record ProductDto
{
    [Key] public long Id { get; init; }
    public string Name { get; init; } = "";
    public string? Category { get; init; }
    public decimal ListPrice { get; init; }
}

public enum OrderStatus
{
    New,
    Paid,
    Shipped,
    Cancelled,
}

public enum OrderPriority
{
    Low,
    Normal,
    High,
    Urgent,
    Escalated = 40000,
}

[Flags]
[SuppressMessage("Design", "CA1028:Enum storage should be Int32", Justification = "Stored as smallint.")]
public enum OrderTags : short
{
    None = 0,
    Gift = 1,
    Express = 2,
    Fragile = 4,
    International = 8,
}
