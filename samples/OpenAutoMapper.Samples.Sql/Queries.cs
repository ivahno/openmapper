using System.Data.Common;
using OpenAutoMapper.Samples.Sql.Data;
using OpenAutoMapper.Sql;

namespace OpenAutoMapper.Samples.Sql;

public sealed record IdSku(int ItemId, string Sku);

/// <summary>[Sql] methods over the scaffolded row types; the generator writes their bodies at build time.</summary>
public static partial class Queries
{
    [Sql("SELECT ItemId, Sku, Name, Description, WarehouseCode, Price, Weight, CreatedAt, UpdatedAt, ShippedOn, LastCheck, SyncedAt, IsActive, ExternalId, RV FROM dbo.Item ORDER BY ItemId;")]
    public static partial Task<IReadOnlyList<Item>> ItemsAsync(this ISqlSession session, CancellationToken cancellationToken);

    [Sql("SELECT WarehouseCode, [Display Name] AS DisplayName, [Region.Code] AS RegionCode FROM dbo.Warehouse ORDER BY WarehouseCode;")]
    public static partial Task<IReadOnlyList<Warehouse>> WarehousesAsync(this ISqlSession session, CancellationToken cancellationToken);

    [Sql("SELECT COUNT(*) FROM dbo.Item WHERE IsActive = @active;")]
    public static partial Task<int> CountItemsAsync(this ISqlSession session, bool active, CancellationToken cancellationToken);

    [Sql("SELECT i.ItemId, i.Sku FROM dbo.Item AS i JOIN @ids AS x ON x.Value = i.ItemId ORDER BY i.ItemId;")]
    public static partial Task<IReadOnlyList<IdSku>> ItemsInAsync(this ISqlSession session, [SqlParam("dbo.IntList", IsTableType = true)] IEnumerable<int> ids, CancellationToken cancellationToken);

    // A procedure with a temp table: its result type came from `oam sql proc-template --run-on-fixture`.
    [Sql("EXEC dbo.ItemTotalsWithTemp;")]
    public static partial Task<IReadOnlyList<ItemTotalsWithTempResult>> ItemTotalsAsync(this ISqlSession session, CancellationToken cancellationToken);

    [Sql("SELECT RV FROM dbo.Shipment WHERE ShipmentNo = @no;")]
    public static partial Task<byte[]?> ShipmentVersionAsync(this ISqlSession session, string no, CancellationToken cancellationToken);

    [Sql("UPDATE dbo.Shipment SET Quantity = @quantity OUTPUT INSERTED.RV WHERE ShipmentNo = @no AND RV = @rv;")]
    public static partial Task<byte[]?> SetQuantityAsync(this ISqlSession session, string no, int quantity, byte[] rv, CancellationToken cancellationToken);

    [Sql("SELECT RV FROM dbo.Item WHERE ItemId = @id;")]
    public static partial Task<byte[]?> ItemVersionAsync(this ISqlSession session, int id, CancellationToken cancellationToken);

    // dbo.Item has a trigger: the OUTPUT is routed through a table variable by the generator.
    [Sql("UPDATE dbo.Item SET Price = @price OUTPUT INSERTED.RV WHERE ItemId = @id AND RV = @rv;")]
    public static partial Task<byte[]?> SetPriceAsync(this ISqlSession session, decimal price, int id, byte[] rv, CancellationToken cancellationToken);

    [Sql("SELECT COUNT(*) FROM dbo.ItemAudit WHERE ItemId = @id;")]
    public static partial Task<int> AuditCountAsync(this ISqlSession session, int id, CancellationToken cancellationToken);

    [Sql("UPDATE dbo.Label SET Text = Text OUTPUT INSERTED.Text WHERE LabelId = @id;")]
    public static partial Task<string?> TouchLabelAsync(this ISqlSession session, int id, CancellationToken cancellationToken);

    [Sql("IF EXISTS (SELECT 1 FROM dbo.Shipment WHERE ShipmentNo = @no) UPDATE dbo.Shipment SET Quantity = @quantity WHERE ShipmentNo = @no; ELSE INSERT INTO dbo.Shipment (ShipmentNo, ItemId, Quantity) VALUES (@no, @itemId, @quantity);")]
    public static partial Task<int> UpsertShipmentAsync(this ISqlSession session, string no, int itemId, int quantity, CancellationToken cancellationToken);

    [Sql("INSERT INTO dbo.Item (Sku, WarehouseCode, Price, CreatedAt, IsActive) OUTPUT INSERTED.ItemId VALUES (@sku, @warehouseCode, @price, @createdAt, @isActive);")]
    public static partial Task<int> AddItemAsync(this ISqlSession session, string sku, string warehouseCode, decimal price, DateTime createdAt, bool isActive, CancellationToken cancellationToken);

    [Sql("SELECT CreatedAt FROM dbo.Item WHERE ItemId = @id;")]
    public static partial Task<DateTime> CreatedAtAsync(this ISqlSession session, int id, CancellationToken cancellationToken);

    // SQL built at runtime: the generator writes only the mapping, checked by name when it runs.
    [SqlReader]
    public static partial Task<IReadOnlyList<IdSku>> ReadIdSkusAsync(DbCommand command, CancellationToken cancellationToken);
}
