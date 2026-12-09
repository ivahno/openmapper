using System.ComponentModel.DataAnnotations;
using OpenAutoMapper.OData;

namespace OpenAutoMapper.Samples.OData;

// What a developer writes (stand-in for the generated part: Generated/OrderLineDto.OData.g.cs).
[ODataEntity]
public sealed partial record OrderLineDto
{
    [Key] public int Id { get; init; }
    public int OrderId { get; init; }
    public string Product { get; init; } = "";
    public int Quantity { get; init; }
    public decimal UnitPrice { get; init; }
}
