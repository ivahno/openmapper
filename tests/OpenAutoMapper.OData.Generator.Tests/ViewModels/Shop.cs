using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using OpenAutoMapper.OData;

namespace Shop.ViewModels;

/// <summary>The P4 prototype's view model: an init-only record with an enum and a collection navigation.</summary>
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

    [JsonPropertyName("note")]
    public string? Note { get; init; }

    public List<OrderLineDto> Lines { get; init; } = [];

    [ODataIgnore]
    public string Secret { get; init; } = "unset";
}

/// <summary>A settable class pointing back at its order (single-valued) and at a product in another namespace.</summary>
[ODataEntity]
public sealed partial class OrderLineDto
{
    public int Id { get; set; }

    public int OrderId { get; set; }

    public string Product { get; set; } = "";

    public short Quantity { get; set; }

    public decimal UnitPrice { get; set; }

    public LineOptions Flags { get; set; }

    public OrderDto? Order { get; set; }

    public Catalog.ProductDto Item { get; set; } = null!;

    /// <summary>Computed: written from a column, never set by Read.</summary>
    public string Display => Product + " x" + Quantity;
}

public enum OrderStatus
{
    New,
    Paid,
    Shipped,
    Cancelled,
}

[Flags]
public enum LineOptions : byte
{
    None = 0,
    Gift = 1,
    Fragile = 2,
    Express = 4,
}
