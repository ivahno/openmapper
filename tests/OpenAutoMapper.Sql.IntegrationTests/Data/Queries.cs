using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using OpenAutoMapper.Sql.SqlServer;

// 1.4.0 S3: navigation-shaped members of [Sql] result types bind to no column (ItemEntity).
[assembly: OpenAutoMapper.Sql.SqlNavigations(OpenAutoMapper.Sql.SqlNavigationHandling.Ignore)]

namespace OpenAutoMapper.Sql.IntegrationTests.Data;

/// <summary>dbo.Item as EF Core scaffolds it: virtual navigations, collections initialized.</summary>
public partial class ItemEntity
{
    public int ItemId { get; set; }
    public string Sku { get; set; } = null!;
    public string? Name { get; set; }
    public decimal Price { get; set; }
    public virtual WarehouseEntity WarehouseCodeNavigation { get; set; } = null!;
    public virtual ICollection<ShipmentEntity> Shipments { get; set; } = new List<ShipmentEntity>();
}

public partial class WarehouseEntity
{
    public string WarehouseCode { get; set; } = null!;
    public virtual ICollection<ItemEntity> Items { get; set; } = new List<ItemEntity>();
}

public partial class ShipmentEntity
{
    public string ShipmentNo { get; set; } = null!;
    public int ItemId { get; set; }
    public virtual ItemEntity Item { get; set; } = null!;
}

public sealed class ItemRow
{
    public int ItemId { get; set; }
    public string Sku { get; set; } = "";
    public string? Name { get; set; }
    public decimal Price { get; set; }
    public decimal? Weight { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateOnly? ShippedOn { get; set; }
    public DateTimeOffset? SyncedAt { get; set; }
    public bool IsActive { get; set; }
    public Guid? ExternalId { get; set; }
    public byte[] RV { get; set; } = [];
}

public sealed record ItemInWarehouse(int ItemId, string Sku, string? WarehouseName);

public sealed record ItemPlace(string Sku, string? WarehouseName, string RegionCode);

public sealed record IdSku(int ItemId, string Sku);

public sealed record PricedItem(int ItemId, decimal Price, string? Description);

public sealed record SkuTotal(string Sku, decimal Total);

public sealed record DoubledShipment(string ShipmentNo, int Doubled);

/// <summary>A row sent in a list as JSON (1.4.0 S5).</summary>
public sealed record NewShipment(string ShipmentNo, int ItemId, int Quantity);

public sealed record NewItem(string Sku, string? Name, string WarehouseCode, decimal Price, DateTime CreatedAt, DateTime? UpdatedAt, DateOnly? ShippedOn, Guid? ExternalId);

public sealed class MergeResult
{
    public string MergeAction { get; set; } = "";
    public string ShipmentNo { get; set; } = "";
}

/// <summary>[Sql] methods whose bodies the merged SQL Server generator writes.</summary>
public static partial class Queries
{
    [Sql("SELECT ItemId, Sku, Name, Price, Weight, CreatedAt, ShippedOn, SyncedAt, IsActive, ExternalId, RV FROM dbo.Item WHERE Sku = @sku;")]
    public static partial Task<ItemRow?> ItemBySkuAsync(this ISqlSession session, string sku, CancellationToken cancellationToken);

    [Sql("SELECT i.ItemId, i.Sku, w.[Display Name] AS WarehouseName FROM dbo.Item AS i LEFT JOIN dbo.Warehouse AS w ON w.WarehouseCode = i.WarehouseCode ORDER BY i.ItemId OFFSET @skip ROWS FETCH NEXT @take ROWS ONLY;")]
    public static partial Task<IReadOnlyList<ItemInWarehouse>> ItemPageAsync(this ISqlSession session, int skip, int take, CancellationToken cancellationToken);

    [Sql("SELECT Sku, [Warehouse Name] AS WarehouseName, [Region.Code] AS RegionCode FROM dbo.vw_ItemWithWarehouse WHERE Sku = @sku;")]
    public static partial Task<ItemPlace?> ItemPlaceAsync(this ISqlSession session, string sku, CancellationToken cancellationToken);

    [Sql("SELECT COUNT(*) FROM dbo.Item WHERE IsActive = @active;")]
    public static partial Task<int> CountItemsAsync(this ISqlSession session, bool active, CancellationToken cancellationToken);

    [Sql("SELECT ShippedOn FROM dbo.Item WHERE ItemId = @id;")]
    public static partial Task<DateOnly?> ShippedOnAsync(this ISqlSession session, int id, CancellationToken cancellationToken);

    [Sql("SELECT Sku FROM dbo.Item WHERE CreatedAt >= @since ORDER BY Sku;")]
    public static partial Task<IReadOnlyList<string>> SkusSinceAsync(this ISqlSession session, DateTime since, CancellationToken cancellationToken);

    [Sql("SET NOCOUNT ON; UPDATE dbo.Warehouse SET [Display Name] = [Display Name] WHERE WarehouseCode LIKE @prefix;")]
    public static partial Task<int> TouchWarehousesAsync(this ISqlSession session, string prefix, CancellationToken cancellationToken);

    [Sql("UPDATE dbo.Shipment SET Quantity = @quantity OUTPUT INSERTED.RV WHERE ShipmentNo = @no AND RV = @rv;")]
    public static partial Task<byte[]?> SetQuantityAsync(this ISqlSession session, string no, int quantity, byte[] rv, CancellationToken cancellationToken);

    [Sql("SELECT RV FROM dbo.Shipment WHERE ShipmentNo = @no;")]
    public static partial Task<byte[]?> ShipmentVersionAsync(this ISqlSession session, string no, CancellationToken cancellationToken);

    [Sql("EXEC dbo.ItemsByIds @ids;")]
    public static partial Task<IReadOnlyList<IdSku>> ItemsByIdsAsync(this ISqlSession session, [SqlParam("dbo.IntList", IsTableType = true)] IEnumerable<int> ids, CancellationToken cancellationToken);

    [Sql("IF EXISTS (SELECT 1 FROM dbo.Shipment WHERE ShipmentNo = @no) UPDATE dbo.Shipment SET Quantity = @quantity WHERE ShipmentNo = @no; ELSE INSERT INTO dbo.Shipment (ShipmentNo, ItemId, Quantity) VALUES (@no, @itemId, @quantity);")]
    public static partial Task<int> UpsertShipmentAsync(this ISqlSession session, string no, int itemId, int quantity, CancellationToken cancellationToken);

    [Sql("MERGE dbo.Shipment AS t USING (SELECT @no AS ShipmentNo) AS src ON t.ShipmentNo = src.ShipmentNo WHEN MATCHED THEN UPDATE SET Quantity = @quantity WHEN NOT MATCHED THEN INSERT (ShipmentNo, ItemId, Quantity) VALUES (@no, @itemId, @quantity) OUTPUT $action AS MergeAction, INSERTED.ShipmentNo;")]
    public static partial Task<MergeResult?> MergeShipmentAsync(this ISqlSession session, string no, int itemId, int quantity, CancellationToken cancellationToken);

    [Sql("SELECT Sku FROM dbo.vw_ItemWithWarehouse WHERE [Region.Code] LIKE @pattern ORDER BY Sku;")]
    public static partial Task<IReadOnlyList<string>> SkusInRegionAsync(this ISqlSession session, string pattern, CancellationToken cancellationToken);

    [Sql("SELECT i.ItemId, i.Sku FROM dbo.Item AS i JOIN @ids AS x ON x.Value = i.ItemId ORDER BY i.ItemId;")]
    public static partial Task<IReadOnlyList<IdSku>> ItemsInAsync(this ISqlSession session, [SqlParam("dbo.IntList", IsTableType = true)] IEnumerable<int> ids, CancellationToken cancellationToken);

    [Sql("SELECT Sku FROM dbo.Item WHERE ShippedOn = @shipped AND SyncedAt = @synced AND ExternalId = @external AND CAST(LastCheck AS time(0)) = @checkedAt;")]
    public static partial Task<string?> SkuByTimesAsync(this ISqlSession session, DateOnly shipped, DateTimeOffset synced, Guid external, [SqlParam("time(0)")] TimeOnly checkedAt, CancellationToken cancellationToken);

    [Sql("SELECT RV FROM dbo.Item WHERE ItemId = @id;")]
    public static partial Task<byte[]?> ItemVersionAsync(this ISqlSession session, int id, CancellationToken cancellationToken);

    // dbo.Item has an enabled trigger: a plain OUTPUT clause fails there (error 334); the generator
    // routes OUTPUT through a table variable.
    [Sql("UPDATE dbo.Item SET Price = @price OUTPUT INSERTED.RV WHERE ItemId = @id AND RV = @rv;")]
    public static partial Task<byte[]?> SetPriceAsync(this ISqlSession session, decimal price, int id, byte[] rv, CancellationToken cancellationToken);

    [Sql("SELECT COUNT(*) FROM dbo.ItemAudit WHERE ItemId = @id;")]
    public static partial Task<int> AuditCountAsync(this ISqlSession session, int id, CancellationToken cancellationToken);

    [Sql("UPDATE dbo.Label SET Text = Text OUTPUT INSERTED.Text WHERE LabelId = @id;")]
    public static partial Task<string?> TouchLabelAsync(this ISqlSession session, int id, CancellationToken cancellationToken);

    [Sql("INSERT INTO dbo.Label (Text) OUTPUT INSERTED.LabelId VALUES (@text);")]
    public static partial Task<int> AddLabelAsync(this ISqlSession session, string text, CancellationToken cancellationToken);

    [Sql("SELECT ItemId, Price, Description FROM dbo.Item WHERE Description = @description;")]
    public static partial Task<IReadOnlyList<PricedItem>> ItemsByDescriptionAsync(this ISqlSession session, string? description, CancellationToken cancellationToken);

    // The parameter is used twice: SQL Server can't infer its type, so only the metadata check covers it.
    [Sql("SELECT ItemId, Price, Description FROM dbo.Item WHERE (@description IS NULL OR Description = @description);")]
    public static partial Task<IReadOnlyList<PricedItem>> ItemsByOptionalDescriptionAsync(this ISqlSession session, string? description, CancellationToken cancellationToken);

    // A CAST has a known type but not a known nullability.
    [Sql("SELECT ShipmentNo, CAST(Quantity * 2 AS int) AS Doubled FROM dbo.Shipment;")]
    public static partial Task<IReadOnlyList<DoubledShipment>> DoubledShipmentsAsync(this ISqlSession session, CancellationToken cancellationToken);

    // A list of scalars from a procedure: read by position.
    [Sql("EXEC dbo.ItemsByIds @ids;")]
    public static partial Task<IReadOnlyList<int>> ItemIdsByIdsAsync(this ISqlSession session, [SqlParam("dbo.IntList", IsTableType = true)] IEnumerable<int> ids, CancellationToken cancellationToken);

    // Uses a temp table: SQL Server can't describe it without running it.
    [Sql("EXEC dbo.ItemTotalsWithTemp;")]
    public static partial Task<IReadOnlyList<SkuTotal>> ItemTotalsAsync(this ISqlSession session, CancellationToken cancellationToken);

    [SqlReader]
    public static partial Task<IReadOnlyList<IdSku>> ReadIdSkusAsync(System.Data.Common.DbCommand command, CancellationToken cancellationToken);

    [Sql("SELECT ItemId, Sku, Name, Price FROM dbo.Item WHERE Sku = @sku;")]
    public static partial Task<ItemEntity?> ItemEntityBySkuAsync(this SqlServerSession session, string sku, CancellationToken cancellationToken);

    [Sql("SELECT ShipmentNo, ItemId FROM dbo.Shipment ORDER BY ShipmentNo;")]
    public static partial Task<IReadOnlyList<ShipmentEntity>> ShipmentEntitiesAsync(this SqlServerSession session, CancellationToken cancellationToken);

    [Sql("SELECT i.ItemId, i.Sku FROM dbo.Item AS i WHERE i.Sku IN (SELECT value FROM OPENJSON(@skus) WITH (value varchar(8000) '$')) ORDER BY i.ItemId;")]
    public static partial Task<IReadOnlyList<IdSku>> ItemsBySkusAsync(this SqlServerSession session, IReadOnlyList<string> skus, CancellationToken cancellationToken);

    [Sql("INSERT INTO dbo.Shipment (ShipmentNo, ItemId, Quantity) SELECT j.ShipmentNo, j.ItemId, j.Quantity FROM OPENJSON(@rows) WITH (ShipmentNo varchar(8000) '$.ShipmentNo', ItemId int '$.ItemId', Quantity int '$.Quantity') AS j;")]
    public static partial Task<int> AddShipmentsAsync(this SqlServerSession session, IReadOnlyList<NewShipment> rows, CancellationToken cancellationToken);

    [Sql("INSERT INTO dbo.Item (Sku, Name, WarehouseCode, Price, CreatedAt, UpdatedAt, ShippedOn, ExternalId, IsActive) SELECT j.Sku, j.Name, j.WarehouseCode, j.Price, j.CreatedAt, j.UpdatedAt, j.ShippedOn, j.ExternalId, 1 FROM OPENJSON(@rows) WITH (Sku varchar(8000) '$.Sku', Name nvarchar(4000) '$.Name', WarehouseCode varchar(8000) '$.WarehouseCode', Price decimal(12, 2) '$.Price', CreatedAt datetime2(7) '$.CreatedAt', UpdatedAt datetime '$.UpdatedAt', ShippedOn date '$.ShippedOn', ExternalId uniqueidentifier '$.ExternalId') AS j;")]
    public static partial Task<int> AddItemsAsync(this SqlServerSession session, IReadOnlyList<NewItem> rows, CancellationToken cancellationToken);

    [Sql("INSERT INTO dbo.Item (Sku, WarehouseCode, Price, CreatedAt, IsActive) VALUES (@sku, @warehouseCode, @price, @createdAt, @isActive);")]
    public static partial Task AddItemAsync(this SqlServerSession session, string sku, string warehouseCode, decimal price, DateTime createdAt, bool isActive, CancellationToken cancellationToken);
}
