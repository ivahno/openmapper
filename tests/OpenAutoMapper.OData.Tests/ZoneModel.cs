using OpenAutoMapper.OData;

namespace Test;

// A view model with a single-valued navigation to a type with DateTime members (TimeZoneTests: the single-valued
// expansion writes them in the zone). Not mapped by the baseline's services.

[ODataEntity]
public sealed partial class TShipment
{
    public int Id { get; init; }

    public int OrderId { get; init; }

    public DateTime At { get; init; }

    public TOrder? Order { get; init; }
}
