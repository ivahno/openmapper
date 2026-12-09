using System.ComponentModel.DataAnnotations.Schema;
using OpenAutoMapper.OData;

namespace OpenAutoMapper.Samples.OData;

// What a developer writes; the OData generator implements IODataEntity<OrderLineDto> on it.
[ODataEntity]
public sealed partial record OrderLineDto
{
    public int Id { get; init; }
    public int OrderId { get; init; }
    public string Product { get; init; } = "";
    public int Quantity { get; init; }
    public decimal UnitPrice { get; init; }
    public long ProductId { get; init; }
    public byte Discount { get; init; }

    // Computed: the base query returns it too (quantity * unit_price AS line_total), as it does every OData member, so
    // the database filters and sorts on it.
    public decimal LineTotal => Quantity * UnitPrice;

    [ForeignKey(nameof(ProductId))]   // not ProductDetailsId, the name the convention would look for
    public ProductDto? ProductDetails { get; init; }
}
