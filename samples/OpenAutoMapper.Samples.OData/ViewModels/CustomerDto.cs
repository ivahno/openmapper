using System.ComponentModel.DataAnnotations;
using OpenAutoMapper.OData;

namespace OpenAutoMapper.Samples.OData;

// What a developer writes (stand-in for the generated part: Generated/CustomerDto.OData.g.cs).
[ODataEntity]
public sealed partial record CustomerDto
{
    [Key] public int Id { get; init; }
    public string Name { get; init; } = "";
    public string? Country { get; init; }

    public List<OrderDto> Orders { get; init; } = [];
}
