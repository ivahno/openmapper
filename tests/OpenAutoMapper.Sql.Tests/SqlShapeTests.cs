using System.Data;
using FluentAssertions;
using Xunit;

namespace OpenAutoMapper.Sql.Tests;

public sealed class SqlShapeTests
{
    [Fact]
    public void Ordinals_follow_the_names_whatever_the_order_and_case()
    {
        using var reader = Reader("Sku", "ItemId", "Name");

        var ordinals = SqlShape.ResolveOrdinals(reader, ["itemid", "NAME", "Sku"], "Items.Q");

        ordinals.Should().Equal(1, 2, 0);
    }

    [Theory]
    [InlineData("item_id", "ItemId", true)]
    [InlineData("ITEM_ID", "itemId", true)]
    [InlineData("_item__id_", "ItemId", true)]
    [InlineData("itemid", "ItemId", true)]
    [InlineData("item_ids", "ItemId", false)]
    [InlineData("item", "ItemId", false)]
    [InlineData("", "_", true)]
    public void Names_match_ignoring_case_and_underscores(string column, string member, bool match) =>
        SqlShape.NamesMatch(column, member).Should().Be(match);

    [Fact]
    public void Snake_case_columns_meet_members_in_place_or_out_of_order()
    {
        using var inPlace = Reader("item_id", "sku");
        using var reordered = Reader("sku", "added_on", "item_id");

        SqlShape.ResolveOrdinals(inPlace, ["ItemId", "Sku"], "Items.Q").Should().Equal(0, 1);
        SqlShape.ResolveOrdinals(reordered, ["ItemId", "AddedOn"], "Items.Q").Should().Equal(2, 1);
    }

    [Fact]
    public void Out_of_place_a_column_of_the_same_name_wins_and_two_snake_case_matches_are_ambiguous()
    {
        using var both = Reader("sku", "item_id", "itemid");
        using var ambiguous = Reader("sku", "item_id", "item__id");

        SqlShape.ResolveOrdinals(both, ["ItemId"], "Items.Q").Should().Equal(2);
        var resolve = () => SqlShape.ResolveOrdinals(ambiguous, ["ItemId"], "Items.Q");
        resolve.Should().Throw<ShapeMismatchException>();
    }

    [Fact]
    public void A_missing_column_names_the_query_and_the_column()
    {
        using var reader = Reader("ItemId");

        var resolve = () => SqlShape.ResolveOrdinals(reader, ["ItemId", "Sku"], "Items.Q");

        var error = resolve.Should().Throw<ShapeMismatchException>().Which;
        error.Message.Should().Contain("Items.Q").And.Contain("Sku");
        error.ExpectedColumnCount.Should().Be(2);
    }

    [Fact]
    public void Extra_columns_are_ignored()
    {
        using var reader = Reader("ItemId", "Sku", "Added");

        SqlShape.ResolveOrdinals(reader, ["Sku"], "Items.Q").Should().Equal(1);
    }

    [Fact]
    public void Verify_rejects_a_reordered_or_widened_result()
    {
        using var reordered = Reader("Sku", "ItemId");
        using var widened = Reader("ItemId", "Sku", "Name");

        ((System.Action)(() => SqlShape.Verify(reordered, ["ItemId", "Sku"], "Q"))).Should().Throw<ShapeMismatchException>();
        ((System.Action)(() => SqlShape.Verify(widened, ["ItemId", "Sku"], "Q"))).Should().Throw<ShapeMismatchException>();
    }

    private static readonly string[] _snakeColumns = ["item_id", "sku"];
    private static readonly string[] _pascalColumns = ["ItemId", "Sku"];

    [Fact]
    public void Array_fast_paths_match_IReadOnlyList_behavior()
    {
        using var inPlace = Reader("item_id", "sku");
        using var reordered = Reader("sku", "item_id");

        SqlShape.Verify(inPlace, _snakeColumns, "Q");
        SqlShape.ResolveOrdinals(inPlace, _pascalColumns, "Q").Should().Equal(0, 1);
        SqlShape.ResolveOrdinals(reordered, _pascalColumns, "Q").Should().Equal(1, 0);
        ((System.Action)(() => SqlShape.Verify(reordered, _snakeColumns, "Q"))).Should().Throw<ShapeMismatchException>();
    }

    private static DataTableReader Reader(params string[] columns)
    {
        var table = new DataTable();
        foreach (var column in columns)
        {
            table.Columns.Add(column, typeof(string));
        }

        return table.CreateDataReader();
    }
}
