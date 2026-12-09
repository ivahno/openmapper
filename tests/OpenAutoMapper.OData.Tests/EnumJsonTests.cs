using System.Text;
using FluentAssertions;
using OpenAutoMapper.Sql;
using OpenAutoMapper.Sql.Composition;
using OpenAutoMapper.Sql.Postgres;
using Xunit;

namespace OpenAutoMapper.OData.Tests;

/// <summary>Not [Flags]: 3 is neither a member nor a combination of members.</summary>
public enum TBits
{
    A = 1,
    B = 2,
    C = 4,
}

[ODataEntity]
public sealed partial class TBitsRow
{
    public int Id { get; init; }

    public TBits Bits { get; init; }
}

/// <summary>Enum values are written by one implementation, whether a member is selected or grouped by.</summary>
public sealed class EnumJsonTests
{
    [Theory]
    [InlineData("$select=Id,Bits", """[{"Id":1,"Bits":"3"}]""")]
    [InlineData("$apply=groupby((Bits))", """[{"Bits":"3"}]""")]
    public async Task A_non_flags_value_that_is_no_member_is_written_as_its_number(string query, string expected)
    {
        // Until this change $select wrote "3" and $apply wrote "A,B", decomposing the value as if the enum were [Flags].
        var dialect = new CannedDialect(PostgresDialect.Instance, s => [s[0].Sql.Contains("GROUP BY", StringComparison.Ordinal)
            ? Table.Of(["g0"], [typeof(int)], [3])
            : Table.Of(["id", "bits"], [typeof(int), typeof(int)], [1, 3])]);
        var source = new SqlSource<TBitsRow>(new FakeSession(), dialect, new SqlSourceDescription(
            "Test.Data.Bits", new SqlTemplate(["SELECT b.id, b.bits FROM bits b"], []),
            [new SqlSourceColumn("Id", "id", "integer", false), new SqlSourceColumn("Bits", "bits", "integer", false)], 0), []);

        using var response = await Composer.Query<TBitsRow>(query).ApplyTo(source).ExecuteAsync(null, default);

        Encoding.UTF8.GetString(response.Body.Span).Should().EndWith("\"value\":" + expected + "}");
    }
}
