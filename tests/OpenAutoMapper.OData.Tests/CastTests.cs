using FluentAssertions;
using Xunit;

namespace OpenAutoMapper.OData.Tests;

/// <summary>
/// <c>cast(literal, Edm.Type)</c> in $filter (1.4.0 M2): folded at parse time into the literal the client could have
/// written, so the SQL and parameters are exactly those of the plain literal; other casts are 400s that name them.
/// </summary>
public sealed class CastTests
{
    private static readonly TimeZoneInfo _la = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");

    private static (string Sql, string Parameters) Sql(Sources src, string filter, TimeZoneInfo? zone = null, ODataLimits? limits = null)
    {
        var (sql, ps) = Composer.Sql(src.All(Composer.Query<TOrder>("$filter=" + filter + "&$select=Id", limits: limits, zone: zone)));
        return (sql, BaselineTests.Describe(ps));
    }

    [Theory]
    // Grid clients' date filters, as they write them.
    [InlineData("(Stamp ge cast(2026-12-11T00:00:00-08:00,Edm.DateTimeOffset)) and (Stamp lt cast(2026-12-12T00:00:00-08:00,Edm.DateTimeOffset))",
        "(Stamp ge 2026-12-11T00:00:00-08:00) and (Stamp lt 2026-12-12T00:00:00-08:00)")]
    [InlineData("not((Stamp ge cast(2026-12-11T00:00:00-08:00,Edm.DateTimeOffset)) and (Stamp lt cast(2026-12-12T00:00:00-08:00,Edm.DateTimeOffset)))",
        "not((Stamp ge 2026-12-11T00:00:00-08:00) and (Stamp lt 2026-12-12T00:00:00-08:00))")]
    [InlineData("Created lt cast(2026-12-11T00:00:00Z,Edm.DateTimeOffset)", "Created lt 2026-12-11T00:00:00Z")]
    [InlineData("cast(2026-12-11T00:00:00Z,Edm.DateTimeOffset) le Stamp", "Stamp ge 2026-12-11T00:00:00Z")]
    [InlineData("Stamp ge cast(2026-12-11T00:00:00Z, 'Edm.DateTimeOffset')", "Stamp ge 2026-12-11T00:00:00Z")]
    [InlineData("Stamp ge cast(cast(2026-12-11T00:00:00Z,Edm.DateTimeOffset),Edm.DateTimeOffset)", "Stamp ge 2026-12-11T00:00:00Z")]
    [InlineData("Stamp in (cast(2026-12-11T00:00:00Z,Edm.DateTimeOffset), 2026-12-12T00:00:00Z)", "Stamp in (2026-12-11T00:00:00Z, 2026-12-12T00:00:00Z)")]
    [InlineData("Stamp eq @d&@d=cast(2026-12-11T00:00:00Z,Edm.DateTimeOffset)", "Stamp eq @d&@d=2026-12-11T00:00:00Z")]
    [InlineData("Stamp eq cast(@d,Edm.DateTimeOffset)&@d=2026-12-11T00:00:00Z", "Stamp eq 2026-12-11T00:00:00Z")]
    // The other identity casts and the widening ones.
    [InlineData("Id eq cast(2,Edm.Int32) and Big eq cast(2,Edm.Int64) and Small eq cast(2,Edm.Byte)", "Id eq 2 and Big eq 2 and Small eq 2")]
    [InlineData("Total eq cast(2,Edm.Decimal) and Ratio eq cast(2,Edm.Double) and Score eq cast(2,Edm.Single)", "Total eq 2 and Ratio eq 2 and Score eq 2")]
    [InlineData("Ratio gt cast(2.5,Edm.Double) and Total lt cast(9.75,Edm.Decimal) and Ratio lt cast(1.25,Edm.Double)", "Ratio gt 2.5 and Total lt 9.75 and Ratio lt 1.25")]
    [InlineData("Name eq cast('O''Brien',Edm.String) and contains(Note,cast('x',Edm.String))", "Name eq 'O''Brien' and contains(Note,'x')")]
    [InlineData("Active eq cast(true,Edm.Boolean) and Uid eq cast(01234567-89ab-cdef-0123-456789abcdef,Edm.Guid)", "Active eq true and Uid eq 01234567-89ab-cdef-0123-456789abcdef")]
    [InlineData("Day eq cast(2026-12-11,Edm.Date) and At lt cast(12:30:00,Edm.TimeOfDay)", "Day eq 2026-12-11 and At lt 12:30:00")]
    [InlineData("Id add cast(1,Edm.Int32) eq 3", "Id add 1 eq 3")]
    [InlineData("Id eq cast(-(5),Edm.Int32) and Total gt cast(-(2.5),Edm.Decimal)", "Id eq -5 and Total gt -2.5")]
    [InlineData("Score eq cast(16777216,Edm.Single) and Big eq cast(33554432,Edm.Single)", "Score eq 16777216 and Big eq 33554432e0")]
    [InlineData("Ratio eq cast(1,Edm.Single) div 2 and Big eq cast(5,Edm.Single) div 2", "Ratio eq 1e0 div 2 and Big eq 5e0 div 2")]
    [InlineData("Big eq cast(-9223372036854775808,Edm.Single) or Big eq cast(4611686018427387904,Edm.Single)", "Big eq -9223372036854775808e0 or Big eq 4611686018427387904e0")]
    [InlineData("Id eq cast(-(-(5)),Edm.Int64)", "Id eq 5")]
    [InlineData("Score eq cast(cast(1,Edm.Single),Edm.Single)", "Score eq 1e0")]
    [InlineData("cast(null,Edm.Boolean)", "null")]
    [InlineData("year(cast(null,Edm.DateTimeOffset)) eq 2026", "null eq 2026")]
    [InlineData("cast(null,Edm.DateTimeOffset) eq null and Note eq cast(null,Edm.String)", "null eq null and Note eq null")]
    public void A_literal_cast_composes_as_the_plain_literal(string withCast, string plain)
    {
        foreach (var src in new[] { Sources.Postgres, Sources.SqlServer })
        {
            Sql(src, withCast).Should().Be(Sql(src, plain), withCast);
            Sql(src, withCast, _la).Should().Be(Sql(src, plain, _la), "with a time zone too");
        }
    }

    [Fact]
    public void Under_a_zone_the_cast_literal_is_the_zones_wall_clock_time()
    {
        Sql(Sources.SqlServer, "Stamp ge cast(2026-12-11T00:00:00-08:00,Edm.DateTimeOffset)", _la).Parameters
            .Should().Contain("@p1=2026-12-11T00:00:00:DateTime datetime2(7)");
    }

    [Theory]
    [InlineData("Stamp ge cast(2026-12-11,Edm.DateTimeOffset)", "cast(Edm.Date literal, Edm.DateTimeOffset) is not supported; write the value as an Edm.DateTimeOffset literal")]
    [InlineData("Stamp ge cast('2026-12-11T00:00:00Z',Edm.DateTimeOffset)", "cast(Edm.String literal, Edm.DateTimeOffset) is not supported")]
    [InlineData("Day eq cast(2026-12-11T00:00:00Z,Edm.Date)", "cast(Edm.DateTimeOffset literal, Edm.Date) is not supported")]
    [InlineData("Small eq cast(300,Edm.Byte)", "cast(Edm.Int64 literal, Edm.Byte) is not supported")]
    [InlineData("Id eq cast(3000000000,Edm.Int32)", "cast(Edm.Int64 literal, Edm.Int32) is not supported")]
    [InlineData("Id eq cast(2.5,Edm.Int32)", "cast(Edm.Decimal literal, Edm.Int32) is not supported")]
    [InlineData("Id eq cast('2',Edm.Int32)", "cast(Edm.String literal, Edm.Int32) is not supported")]
    [InlineData("Name eq cast(5,Edm.String)", "cast(Edm.Int64 literal, Edm.String) is not supported")]
    [InlineData("Id eq cast(true,Edm.Int32)", "cast(Edm.Boolean literal, Edm.Int32) is not supported")]
    [InlineData("Ratio eq cast(2.5e0,Edm.Decimal)", "cast(Edm.Double literal, Edm.Decimal) is not supported")]
    [InlineData("Status eq cast(Test.TStatus'Paid',Edm.Int32)", "cast(Test.TStatus literal, Edm.Int32) is not supported")]
    [InlineData("Stamp ge cast(2026-12-11T00:00:00Z,Edm.Duration)", "cast to 'Edm.Duration': not a type this service casts literals to")]
    [InlineData("Big eq cast(16777217,Edm.Single)", "cast(Edm.Int64 literal, Edm.Single) is not supported: 16777217 isn't exactly an Edm.Single")]
    [InlineData("Big eq cast(9223372036854775807,Edm.Single)", "9223372036854775807 isn't exactly an Edm.Single")]
    [InlineData("Score eq cast(0.1e0,Edm.Single)", "cast(Edm.Double literal, Edm.Single) is not supported")]
    [InlineData("cast(null,Edm.Int32)", "Expected a boolean expression, not a null Edm.Int32")]
    [InlineData("cast(null,Edm.String) and Id eq 1", "Expected a boolean expression, not a null Edm.String")]
    [InlineData("year(cast(null,Edm.String)) eq 2026", "year expects an Edm.DateTimeOffset or Edm.Date value, not Edm.String")]
    [InlineData("tolower(cast(null,Edm.Int32)) eq 'a'", "tolower expects a string, not a null Edm.Int32")]
    [InlineData("contains(cast(null,Edm.Int32),'a')", "contains expects a string, not a null Edm.Int32")]
    [InlineData("cast(null,Edm.String) eq 5", "Cannot compare Edm.Int64 with a null Edm.String")]
    [InlineData("contains(Name,cast(null,Edm.Int32))", "contains expects a string as its second argument")]
    [InlineData("Id add cast(null,Edm.String) eq 1", "'add' needs numeric operands, not a null Edm.String")]
    [InlineData("Flags has cast(null,Edm.String)", "'has' needs a literal of enum type Test.TTags")]
    [InlineData("Small eq cast(300,Edm.Byte) and Id eq 1", "300 isn't exactly an Edm.Byte (position 9)")]
    [InlineData("Name eq cast(null,Edm.Int32)", "Cannot compare Edm.String with a null Edm.Int32")]
    [InlineData("cast(null,Edm.String) eq cast(null,Edm.Int32)", "Cannot compare a null Edm.String with a null Edm.Int32")]
    [InlineData("Stamp ge cast(2026-12-11T00:00:00Z,edm.datetimeoffset)", "cast to the type 'edm.datetimeoffset' (only Edm primitive types)")]
    public void Other_literal_casts_are_400s_that_name_the_cast(string filter, string message)
    {
        var ex = Assert.Throws<ODataException>(() => Sql(Sources.SqlServer, filter));
        ex.Status.Should().Be(400);
        ex.Code.Should().BeOneOf("InvalidValue", "NotSupported", "TypeError");
        ex.Message.Should().Contain(message);
        ex.Target.Should().Be("$filter");
    }

    [Theory]
    [InlineData("cast(Stamp,Edm.DateTimeOffset) le 2026-12-11T00:00:00Z", "cast of a member or an expression to Edm.DateTimeOffset")]
    [InlineData("cast(tolower(Name),Edm.String) eq 'x'", "cast of a member or an expression to Edm.String")]
    [InlineData("cast(Edm.DateTimeOffset) eq null", "The qualified name 'Edm.DateTimeOffset'")]
    [InlineData("cast(2026-12-11T00:00:00Z) eq Stamp", "cast with one argument (a cast of $it)")]
    [InlineData("Stamp ge cast(2026-12-11T00:00:00Z,Test.TOrder)", "cast to the type 'Test.TOrder' (only Edm primitive types)")]
    public void Casts_of_members_expressions_and_it_and_to_structured_types_stay_unsupported(string filter, string message)
    {
        var ex = Assert.Throws<ODataException>(() => Sql(Sources.Postgres, filter));
        (ex.Status, ex.Code).Should().Be((400, "NotSupported"));
        ex.Message.Should().Contain(message);
    }

    [Theory]
    [InlineData("Stamp ge cast(2026-12-11T00:00:00Z Edm.DateTimeOffset)")]
    [InlineData("Stamp ge cast(2026-12-11T00:00:00Z,Edm.DateTimeOffset")]
    [InlineData("Stamp ge cast(2026-12-11T00:00:00Z,)")]
    [InlineData("Stamp ge cast()")]
    public void Malformed_casts_are_syntax_errors(string filter)
    {
        var ex = Assert.Throws<ODataException>(() => Sql(Sources.Postgres, filter));
        ex.Status.Should().Be(400);
        ex.Code.Should().BeOneOf("SyntaxError");
    }

    [Fact]
    public void A_cast_costs_what_any_one_argument_call_costs_and_nests_within_the_call_depth()
    {
        // The node budget: the call and its literal, as tolower('x').
        for (var limit = 2; limit <= 8; limit++)
        {
            var limits = new ODataLimits { MaxNodeCount = limit };
            bool Accepts(string f)
            {
                try
                {
                    Sql(Sources.Postgres, f, limits: limits);
                    return true;
                }
                catch (ODataException e) when (e.Code == "LimitExceeded")
                {
                    return false;
                }
            }

            Accepts("Name eq cast('x',Edm.String)").Should().Be(Accepts("Name eq tolower('x')"), $"MaxNodeCount {limit}");
        }

        var deep = "2026-12-11T00:00:00Z";
        for (var i = 0; i < 9; i++)
        {
            deep = "cast(" + deep + ",Edm.DateTimeOffset)";
        }

        var ex = Assert.Throws<ODataException>(() => Sql(Sources.Postgres, "Stamp ge " + deep));
        (ex.Code, ex.Message).Should().Match<(string Code, string Message)>(x => x.Code == "LimitExceeded" && x.Message.Contains("nested more than 8", StringComparison.Ordinal));
    }
}
