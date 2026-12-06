using FluentAssertions;
using Xunit;

namespace OpenAutoMapper.Runtime.Tests;

public class Shipment
{
    public string Reference { get; set; } = "";

    // Nullable source members mapped to non-nullable destination members: copied as is (AutoMapper does the
    // same), without nullable warnings in the generated code (the build treats warnings as errors).
    public string? Note { get; set; }

    public DateTime Created { get; set; }

    public Carrier? Carrier { get; set; }

    public Route? Route { get; set; }
}

public class Carrier
{
    public string Name { get; set; } = "";

    public int Rank { get; set; }

    public DateTime? LastSeen { get; set; }
}

public class Route
{
    public Carrier? Carrier { get; set; }
}

public class ShipmentRow
{
    public string Reference { get; set; } = "";

    public string Note { get; set; } = "";

    // Flattening through a reference navigation and through a struct (DateTime.Year).
    public string CarrierName { get; set; } = "";

    public int CreatedYear { get; set; }

    [SourceMember("Carrier.Rank")]
    public int Rank { get; set; }

    [MapFrom("Carrier.LastSeen")]
    public DateTime? LastSeen { get; set; }

    [SourceMember("Route.Carrier.Name")]
    public string? RouteCarrierName { get; set; }

    public string? FluentCarrierName { get; set; }
}

public class ShipmentProfile : Profile
{
    public ShipmentProfile() =>
        CreateMap<Shipment, ShipmentRow>()
            .ForMember(d => d.FluentCarrierName, o => o.MapFrom(s => s.Carrier!.Name));
}

[AutoMap(typeof(Shipment))]
public class ShipmentCard
{
    [SourceMember("Carrier.Name")]
    public string? Carrier { get; set; }

    [SourceMember("Carrier.Rank")]
    public int Rank { get; set; }
}

public class NullNavigationTests
{
    private static readonly IMapper _mapper = new MapperConfiguration(cfg => cfg.AddProfile<ShipmentProfile>()).CreateMapper();

    private static Shipment Full() => new()
    {
        Reference = "S-1",
        Note = "fragile",
        Created = new DateTime(2026, 5, 4),
        Carrier = new Carrier { Name = "North", Rank = 3, LastSeen = new DateTime(2026, 5, 5) },
        Route = new Route { Carrier = new Carrier { Name = "South" } },
    };

    [Fact]
    public void Paths_with_values_are_followed()
    {
        var row = _mapper.Map<ShipmentRow>(Full());

        row.CarrierName.Should().Be("North");
        row.CreatedYear.Should().Be(2026);
        row.Rank.Should().Be(3);
        row.LastSeen.Should().Be(new DateTime(2026, 5, 5));
        row.RouteCarrierName.Should().Be("South");
        row.FluentCarrierName.Should().Be("North");
        row.Note.Should().Be("fragile");
    }

    [Fact]
    public void A_null_navigation_gives_the_default_instead_of_throwing()
    {
        var source = new Shipment { Reference = "S-2", Created = new DateTime(2025, 1, 1) };

        var row = _mapper.Map<ShipmentRow>(source);

        row.Reference.Should().Be("S-2");
        row.CarrierName.Should().BeNull();
        row.Rank.Should().Be(0);
        row.LastSeen.Should().BeNull();
        row.RouteCarrierName.Should().BeNull();
        row.FluentCarrierName.Should().BeNull();
        row.CreatedYear.Should().Be(2025);
        row.Note.Should().BeNull();
    }

    [Fact]
    public void A_null_in_the_middle_of_a_path_gives_the_default()
    {
        var source = new Shipment { Route = new Route { Carrier = null } };

        _mapper.Map<ShipmentRow>(source).RouteCarrierName.Should().BeNull();
    }

    [Fact]
    public void Mapping_into_an_existing_destination_handles_a_null_navigation()
    {
        var row = new ShipmentRow { CarrierName = "stale", Rank = 9, RouteCarrierName = "stale" };

        _mapper.Map(new Shipment { Reference = "S-3" }, row);

        row.Reference.Should().Be("S-3");
        row.CarrierName.Should().BeNull();
        row.Rank.Should().Be(0);
        row.RouteCarrierName.Should().BeNull();
    }

    [Fact]
    public void The_generated_extension_method_handles_a_null_navigation()
    {
        var card = new Shipment { Reference = "S-4" }.MapToShipmentCard();

        card.Carrier.Should().BeNull();
        card.Rank.Should().Be(0);
    }

    [Fact]
    public void AutoMap_types_handle_a_null_navigation_through_IMapper()
    {
        _mapper.Map<ShipmentCard>(new Shipment()).Carrier.Should().BeNull();
    }
}

public class Order
{
    public int Id { get; set; }

    public Customer Customer { get; set; } = null!;

    public Address? Address { get; set; }
}

public class Customer
{
    public string CustomerName { get; set; } = "";
}

public class Address
{
    public string City { get; set; } = "";
}

public class OrderSummary
{
    public int Id { get; set; }

    public string? CustomerName { get; set; }

    public string? City { get; set; }
}

public class OrderProfile : Profile
{
    public OrderProfile() =>
        CreateMap<Order, OrderSummary>().IncludeMembers(s => s.Customer, s => s.Address!);
}

public class IncludeMembersNullTests
{
    private static readonly IMapper _mapper = new MapperConfiguration(cfg => cfg.AddProfile<OrderProfile>()).CreateMapper();

    [Fact]
    public void Included_members_are_read_from_the_children()
    {
        var summary = _mapper.Map<OrderSummary>(new Order { Id = 1, Customer = new Customer { CustomerName = "Ada" }, Address = new Address { City = "London" } });

        summary.CustomerName.Should().Be("Ada");
        summary.City.Should().Be("London");
    }

    [Fact]
    public void A_null_child_annotated_or_not_leaves_its_members_default()
    {
        var summary = _mapper.Map<OrderSummary>(new Order { Id = 2, Customer = null!, Address = null });

        summary.Id.Should().Be(2);
        summary.CustomerName.Should().BeNull();
        summary.City.Should().BeNull();
    }
}
