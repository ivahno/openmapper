using System.ComponentModel.DataAnnotations;
using OpenAutoMapper.OData;

namespace OpenAutoMapper.Samples.OData;

// What a developer writes; the OData generator implements IODataEntity<CustomerDto> on it.
[ODataEntity]
public sealed partial record CustomerDto
{
    [Key] public int Id { get; init; }
    public string Name { get; init; } = "";
    public string? Country { get; init; }

    public List<OrderDto> Orders { get; init; } = [];
}
