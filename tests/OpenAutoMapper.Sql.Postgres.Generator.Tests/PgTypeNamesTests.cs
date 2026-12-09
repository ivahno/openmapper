using System;
using FluentAssertions;
using OpenAutoMapper.Sql.Generators;
using Xunit;

namespace OpenAutoMapper.Sql.Postgres.Generator.Tests;

/// <summary>The one PostgreSQL type table of the build's checks and the schema checks (both compile PgTypeNames).</summary>
public sealed class PgTypeNamesTests
{
    [Theory]
    [InlineData("numeric(12,2)", "Decimal", true)]
    [InlineData("character varying(20)", "String", true)]
    [InlineData("integer", "Int64", true)]
    [InlineData("bigint", "Int32", false)]
    [InlineData("smallint", "Byte", true)] // the only PostgreSQL column a byte member can read (checked)
    [InlineData("integer", "Byte", false)]
    [InlineData("timestamp with time zone", "DateTimeOffset", true)]
    [InlineData("xid", "UInt32", true)]
    [InlineData("shop.status", "Int32", true)] // unknown to the rules: Npgsql decides
    [InlineData("integer[]", "Array", true)]
    [InlineData("integer[]", "Int32", false)]
    [InlineData("shop.status[]", "String", true)]
    public void Fits(string type, string kind, bool fits) => PgTypeNames.Fits(type, kind).Should().Be(fits);

    [Fact]
    public void An_array_fits_by_its_element_when_the_element_kind_is_given()
    {
        PgTypeNames.Fits("text[]", "Array", "String").Should().BeTrue();
        PgTypeNames.Fits("text[]", "Array", "Int32").Should().BeFalse();
        PgTypeNames.Fits("numeric(10,2)[]", "Array", "Decimal").Should().BeTrue();
    }

    [Theory]
    [InlineData("integer", true)]
    [InlineData("character varying(20)", true)]
    [InlineData("integer[]", true)]
    [InlineData("point", false)]
    [InlineData("shop.status[]", false)]
    public void Known(string type, bool known) => PgTypeNames.Known(type).Should().Be(known);

    [Fact]
    public void Every_type_a_parameter_is_sent_as_is_known_and_fits_its_kind()
    {
        foreach (var kind in Enum.GetValues<ClrKind>())
        {
            if (PgTypes.Scalar(kind) is { } scalar)
            {
                PgTypeNames.Known(scalar.Name).Should().BeTrue(scalar.Name);

                // byte is sent as smallint (PostgreSQL has no one-byte integer), and read back from it with a checked
                // narrowing, as an enum over byte is.
                PgTypeNames.Fits(scalar.Name, kind.ToString()).Should().BeTrue($"{scalar.Name} for {kind}");
            }
        }
    }
}
