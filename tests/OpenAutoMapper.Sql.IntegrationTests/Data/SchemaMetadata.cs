// Table metadata for Schema/001-synthetic.sql, as `oam sql scaffold --metadata-only` will write it (OM5).
// Written by hand; CliTests checks that scaffolding the fixture writes exactly these lines, and the schema
// check (OM4b) compares it with the database.
using OpenAutoMapper.Sql;

[assembly: SqlMetadata]
[assembly: SqlDefaultSchema("dbo")]

[assembly: SqlTable("dbo", "Warehouse")]
[assembly: SqlColumn("dbo", "Warehouse", "WarehouseCode", "varchar(10)", IsKey = true)]
[assembly: SqlColumn("dbo", "Warehouse", "Display Name", "nvarchar(100)", IsNullable = true)]
[assembly: SqlColumn("dbo", "Warehouse", "Region.Code", "char(3)")]

[assembly: SqlTable("dbo", "Item")]
[assembly: SqlColumn("dbo", "Item", "ItemId", "int", IsKey = true, IsIdentity = true)]
[assembly: SqlColumn("dbo", "Item", "Sku", "varchar(20)")]
[assembly: SqlColumn("dbo", "Item", "Name", "nvarchar(200)", IsNullable = true)]
[assembly: SqlColumn("dbo", "Item", "Description", "varchar(500)", IsNullable = true)]
[assembly: SqlColumn("dbo", "Item", "WarehouseCode", "varchar(10)")]
[assembly: SqlColumn("dbo", "Item", "Price", "decimal(12,2)")]
[assembly: SqlColumn("dbo", "Item", "Weight", "decimal(9,3)", IsNullable = true)]
[assembly: SqlColumn("dbo", "Item", "CreatedAt", "datetime2(7)")]
[assembly: SqlColumn("dbo", "Item", "UpdatedAt", "datetime", IsNullable = true)]
[assembly: SqlColumn("dbo", "Item", "ShippedOn", "date", IsNullable = true)]
[assembly: SqlColumn("dbo", "Item", "LastCheck", "smalldatetime", IsNullable = true)]
[assembly: SqlColumn("dbo", "Item", "SyncedAt", "datetimeoffset(7)", IsNullable = true)]
[assembly: SqlColumn("dbo", "Item", "IsActive", "bit")]
[assembly: SqlColumn("dbo", "Item", "ExternalId", "uniqueidentifier", IsNullable = true)]
[assembly: SqlColumn("dbo", "Item", "RV", "rowversion", IsRowVersion = true)]

[assembly: SqlTable("dbo", "ItemAudit")]
[assembly: SqlColumn("dbo", "ItemAudit", "AuditId", "bigint", IsKey = true, IsIdentity = true)]
[assembly: SqlColumn("dbo", "ItemAudit", "ItemId", "int")]
[assembly: SqlColumn("dbo", "ItemAudit", "Action", "varchar(10)")]
[assembly: SqlColumn("dbo", "ItemAudit", "At", "datetime2(3)")]

[assembly: SqlTable("dbo", "Shipment")]
[assembly: SqlColumn("dbo", "Shipment", "ShipmentNo", "varchar(16)", IsKey = true)]
[assembly: SqlColumn("dbo", "Shipment", "ItemId", "int")]
[assembly: SqlColumn("dbo", "Shipment", "Quantity", "int")]
[assembly: SqlColumn("dbo", "Shipment", "RV", "rowversion", IsRowVersion = true)]
[assembly: SqlColumn("dbo", "Shipment", "QuantityTwice", "int", IsNullable = true, IsComputed = true)]

[assembly: SqlTable("dbo", "Label")]
[assembly: SqlColumn("dbo", "Label", "LabelId", "int", IsKey = true, IsIdentity = true)]
[assembly: SqlColumn("dbo", "Label", "Text", "varchar(40)")]

[assembly: SqlTable("dbo", "Place")]
[assembly: SqlColumn("dbo", "Place", "PlaceId", "int", IsKey = true)]
[assembly: SqlColumn("dbo", "Place", "Location", "geography", IsNullable = true)]
[assembly: SqlColumn("dbo", "Place", "Node", "hierarchyid", IsNullable = true)]

[assembly: SqlTable("dbo", "vw_ItemWithWarehouse", IsView = true)]
[assembly: SqlColumn("dbo", "vw_ItemWithWarehouse", "ItemId", "int")]
[assembly: SqlColumn("dbo", "vw_ItemWithWarehouse", "Sku", "varchar(20)")]
[assembly: SqlColumn("dbo", "vw_ItemWithWarehouse", "Name", "nvarchar(200)", IsNullable = true)]
[assembly: SqlColumn("dbo", "vw_ItemWithWarehouse", "WarehouseCode", "varchar(10)")]
[assembly: SqlColumn("dbo", "vw_ItemWithWarehouse", "Warehouse Name", "nvarchar(100)", IsNullable = true)]
[assembly: SqlColumn("dbo", "vw_ItemWithWarehouse", "Region.Code", "char(3)")]
