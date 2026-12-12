using System.Collections.Generic;
using OpenAutoMapper.OData;
using OpenAutoMapper.Sql.SqlServer;

namespace OpenAutoMapper.Sql.IntegrationTests.Data;

/// <summary>A view model over dbo.Item (ADR 0004 D2): its shipments are a navigation, filled from a child source.</summary>
public sealed record ItemView
{
    public int ItemId { get; init; }

    public string Sku { get; init; } = "";

    public string? Name { get; init; }

    public decimal Price { get; init; }

    public bool IsActive { get; init; }

    public List<ShipmentView> Shipments { get; init; } = [];
}

[ODataEntity]
public sealed record ShipmentView(string ShipmentNo, int ItemId, int Quantity);

public enum QuantityLevel
{
    None = 0,
    Some = 1,
    Many = 100,
}

public sealed record StockView(int ItemId, string Sku, int Shipped);

public sealed record SkuView(int ItemId, string Sku, string? Name);

/// <summary>Base queries OData composes around (ADR 0004 D3), bound against the table metadata, never run by themselves.</summary>
public static partial class Sources
{
    // minPrice twice and a table-valued parameter.
    [Sql("SELECT i.ItemId, i.Sku, i.Name, i.Price, i.IsActive FROM dbo.Item AS i WHERE i.ItemId IN (SELECT Value FROM @ids) AND (i.Price >= @minPrice OR i.WarehouseCode = @warehouse) AND i.Price < @minPrice * 100;")]
    public static partial SqlSource<ItemView> Items(this SqlServerSession session, [SqlParam("dbo.IntList", IsTableType = true)] IEnumerable<int> ids, decimal minPrice, string warehouse);

    // A derived table with an enum parameter.
    [Sql("""
        SELECT i.ItemId, i.Sku, sh.Shipped
        FROM dbo.Item AS i
        JOIN (SELECT s.ItemId, SUM(s.Quantity) AS Shipped FROM dbo.Shipment AS s WHERE s.Quantity >= @level GROUP BY s.ItemId) AS sh ON sh.ItemId = i.ItemId
        WHERE i.WarehouseCode = @warehouse
        """)]
    public static partial SqlSource<StockView> Stock(this SqlServerSession session, QuantityLevel level, string warehouse);

    // 1.4.0 S6: the columns keep their store types through derived tables, and the base parameter is typed from one.
    [Sql("SELECT q.ItemId, q.Sku, q.Name FROM (SELECT r.ItemId, r.Sku, r.Name FROM (SELECT i.ItemId, i.Sku, i.Name FROM dbo.Item AS i) AS r) AS q WHERE q.Sku <> @excluded")]
    public static partial SqlSource<SkuView> DerivedSkus(this SqlServerSession session, string excluded);
}
