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

/// <summary>Base queries OData composes around (ADR 0004 D3), bound against the table metadata, never run by themselves.</summary>
public static partial class Sources
{
    // minPrice twice and a table-valued parameter.
    [Sql("SELECT i.ItemId, i.Sku, i.Name, i.Price, i.IsActive FROM dbo.Item AS i WHERE i.ItemId IN (SELECT Value FROM @ids) AND (i.Price >= @minPrice OR i.WarehouseCode = @warehouse) AND i.Price < @minPrice * 100;")]
    public static partial SqlSource<ItemView> Items(this SqlServerSession session, [SqlParam("dbo.IntList", IsTableType = true)] IEnumerable<int> ids, decimal minPrice, string warehouse);

    // A WITH is hoisted before the composed SELECT; an enum parameter.
    [Sql("""
        WITH shipped AS (SELECT s.ItemId, SUM(s.Quantity) AS Shipped FROM dbo.Shipment AS s WHERE s.Quantity >= @level GROUP BY s.ItemId)
        SELECT i.ItemId, i.Sku, sh.Shipped FROM dbo.Item AS i JOIN shipped AS sh ON sh.ItemId = i.ItemId WHERE i.WarehouseCode = @warehouse
        """)]
    public static partial SqlSource<StockView> Stock(this SqlServerSession session, QuantityLevel level, string warehouse);

    // A CTE named like the table dbo.Item (K3 I2): the generator renames it, so in a statement that composes this base
    // with another, the other base's unqualified Item is still the table.
    [Sql("WITH Item AS (SELECT i.ItemId, i.Sku, i.Name, i.Price, i.IsActive FROM dbo.Item AS i WHERE i.IsActive = 0) SELECT x.ItemId, x.Sku, x.Name, x.Price, x.IsActive FROM Item AS x")]
    public static partial SqlSource<ItemView> InactiveItems(this SqlServerSession session);

    // Security review round 3, F1: SQL Server ignores the trailing space of [Item ], so the query's Item is the CTE; it is
    // renamed with the CTE, or the composed query would read the table without the CTE's filter.
    [Sql("WITH [Item ] AS (SELECT i.ItemId, i.Sku, i.Name, i.Price, i.IsActive FROM dbo.Item AS i WHERE i.IsActive = 0) SELECT x.ItemId, x.Sku, x.Name, x.Price, x.IsActive FROM Item AS x")]
    public static partial SqlSource<ItemView> InactiveItemsSpaced(this SqlServerSession session);

    // F2: a CTE doesn't see the CTEs after it, so the table inside 'active' stays dbo.Item; the query's Item is the CTE.
    // In a base with a WITH, a table needs its schema (OMSQL026: SQL Server might bind an unqualified name to a CTE).
    [Sql("WITH active AS (SELECT i.ItemId, i.Sku, i.Name, i.Price, i.IsActive FROM dbo.Item AS i WHERE i.IsActive = 1), Item AS (SELECT a.ItemId, a.Sku, a.Name, a.Price, a.IsActive FROM active AS a) SELECT x.ItemId, x.Sku, x.Name, x.Price, x.IsActive FROM Item AS x")]
    public static partial SqlSource<ItemView> ActiveItemsForward(this SqlServerSession session);
}
