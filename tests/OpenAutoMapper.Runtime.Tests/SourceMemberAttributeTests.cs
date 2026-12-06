using FluentAssertions;
using Xunit;

namespace OpenAutoMapper.Runtime.Tests;

public class Person
{
    public string FullName { get; set; } = "";
    public Team Team { get; set; } = new();
}

public class Team
{
    public string Title { get; set; } = "";
}

// AutoMapper-style annotation: the destination names its source member.
public class PersonDto
{
    [SourceMember(nameof(Person.FullName))]
    public string Name { get; set; } = "";

    [SourceMember("Team.Title")]
    public string TeamTitle { get; set; } = "";
}

[AutoMap(typeof(Person))]
public class PersonCard
{
    [SourceMember(nameof(Person.FullName))]
    public string Label { get; set; } = "";
}

public class PersonProfile : Profile
{
    public PersonProfile() => CreateMap<Person, PersonDto>();
}

public class SourceMemberAttributeTests
{
    private static readonly IMapper _mapper = new MapperConfiguration(cfg => cfg.AddProfile<PersonProfile>()).CreateMapper();

    private static Person Ada() => new() { FullName = "Ada Lovelace", Team = new Team { Title = "Analytical Engine" } };

    [Fact]
    public void SourceMember_maps_from_the_named_source_member()
    {
        _mapper.Map<PersonDto>(Ada()).Name.Should().Be("Ada Lovelace");
    }

    [Fact]
    public void SourceMember_follows_a_navigation_path()
    {
        _mapper.Map<PersonDto>(Ada()).TeamTitle.Should().Be("Analytical Engine");
    }

    [Fact]
    public void SourceMember_works_on_AutoMap_annotated_types()
    {
        _mapper.Map<PersonCard>(Ada()).Label.Should().Be("Ada Lovelace");
    }
}
