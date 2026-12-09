using System.ComponentModel.DataAnnotations;
using OpenAutoMapper.OData;

namespace OpenAutoMapper.Samples.OData;

// What a developer writes (stand-in for the generated part: Generated/ProductDto.OData.g.cs).
[ODataEntity]
public sealed partial record ProductDto
{
    [Key] public long Id { get; init; }
    public string Name { get; init; } = "";
    public string? Category { get; init; }
    public decimal ListPrice { get; init; }
}
