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
