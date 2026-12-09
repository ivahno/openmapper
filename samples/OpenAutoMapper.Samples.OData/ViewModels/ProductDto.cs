using System.ComponentModel.DataAnnotations;
using OpenAutoMapper.OData;

namespace OpenAutoMapper.Samples.OData;

// What a developer writes; the OData generator implements IODataEntity<ProductDto> on it.
[ODataEntity]
public sealed partial record ProductDto
{
    [Key] public long Id { get; init; }
    public string Name { get; init; } = "";
    public string? Category { get; init; }
    public decimal ListPrice { get; init; }
}
