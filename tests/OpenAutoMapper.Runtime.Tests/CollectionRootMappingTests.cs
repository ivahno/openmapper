using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Xunit;

namespace OpenAutoMapper.Runtime.Tests;

public class Item
{
    public int Id { get; set; }
    public string? Name { get; set; }
}

public class ItemDto
{
    public int Id { get; set; }
    public string? Name { get; set; }
}

public class ItemProfile : Profile
{
    public ItemProfile() => CreateMap<Item, ItemDto>();
}

/// <summary>
/// Mapping a collection as the root object (AutoMapper's <c>mapper.Map&lt;List&lt;TDest&gt;&gt;(items)</c>)
/// when only the element map is configured.
/// </summary>
public class CollectionRootMappingTests
{
    private static readonly IMapper _mapper = new MapperConfiguration(cfg => cfg.AddProfile<ItemProfile>()).CreateMapper();

    private static List<Item> Items() => [new() { Id = 1, Name = "a" }, new() { Id = 2, Name = "b" }];

    [Fact]
    public void Map_to_List_maps_each_element()
    {
        var result = _mapper.Map<List<ItemDto>>(Items());

        result.Select(x => (x.Id, x.Name)).Should().Equal((1, "a"), (2, "b"));
    }

    [Fact]
    public void Map_to_array_maps_each_element()
    {
        var result = _mapper.Map<ItemDto[]>(Items().ToArray());

        result.Select(x => x.Id).Should().Equal(1, 2);
    }

    [Fact]
    public void Map_to_collection_interfaces_maps_each_element()
    {
        _mapper.Map<IEnumerable<ItemDto>>(Items()).Select(x => x.Id).Should().Equal(1, 2);
        _mapper.Map<IReadOnlyList<ItemDto>>(Items()).Select(x => x.Id).Should().Equal(1, 2);
        _mapper.Map<IList<ItemDto>>(Items()).Select(x => x.Id).Should().Equal(1, 2);
        _mapper.Map<ICollection<ItemDto>>(Items()).Select(x => x.Id).Should().Equal(1, 2);
        _mapper.Map<IReadOnlyCollection<ItemDto>>(Items()).Select(x => x.Id).Should().Equal(1, 2);
    }

    [Fact]
    public void Map_from_a_lazy_sequence_enumerates_it_once()
    {
        var enumerations = 0;
        IEnumerable<Item> Source()
        {
            enumerations++;
            yield return new Item { Id = 7 };
            yield return new Item { Id = 8 };
        }

        _mapper.Map<List<ItemDto>>(Source()).Select(x => x.Id).Should().Equal(7, 8);
        enumerations.Should().Be(1);
    }

    [Fact]
    public void Null_elements_map_to_null()
    {
        var result = _mapper.Map<List<ItemDto?>>(new List<Item?> { new() { Id = 1 }, null });

        result.Should().HaveCount(2);
        result[1].Should().BeNull();
    }

    [Fact]
    public void Empty_source_maps_to_empty_result()
    {
        _mapper.Map<List<ItemDto>>(new List<Item>()).Should().BeEmpty();
    }

    [Fact]
    public void Two_type_argument_overload_maps_collections()
    {
        var result = _mapper.Map<List<Item>, List<ItemDto>>(Items());

        result.Select(x => x.Id).Should().Equal(1, 2);
    }

    [Fact]
    public void Collection_of_an_unmapped_element_type_still_throws()
    {
        var act = () => _mapper.Map<List<Item>>(new List<ItemDto> { new() { Id = 1 } });

        act.Should().Throw<InvalidOperationException>();
    }
}

public class ItemSummary
{
    public int Id { get; set; }
}

public class ItemSummaryProfile : Profile
{
    public ItemSummaryProfile() => CreateMap<Item, ItemSummary>();
}

/// <summary>
/// One source type mapped to several destinations: the generated dispatch must compile
/// (each branch's pattern variable in its own scope) and pick the requested destination.
/// </summary>
public class OneSourceManyDestinationsTests
{
    private static readonly IMapper _mapper = new MapperConfiguration(cfg =>
    {
        cfg.AddProfile<ItemProfile>();
        cfg.AddProfile<ItemSummaryProfile>();
    }).CreateMapper();

    [Fact]
    public void Each_destination_is_dispatched()
    {
        var item = new Item { Id = 5, Name = "e" };

        _mapper.Map<ItemDto>(item).Name.Should().Be("e");
        _mapper.Map<ItemSummary>(item).Id.Should().Be(5);
        _mapper.Map<List<ItemSummary>>(new List<Item> { item }).Single().Id.Should().Be(5);
    }
}
