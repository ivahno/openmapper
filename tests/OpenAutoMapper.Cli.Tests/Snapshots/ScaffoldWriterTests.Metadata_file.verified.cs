// Scaffolded by oam sql scaffold. Edit freely; scaffolding again with --force overwrites this file.
// Table metadata for build-time SQL checks. When the schema changes: oam sql scaffold --metadata-only --force
using OpenAutoMapper.Sql;

[assembly: SqlMetadata]
[assembly: SqlDefaultSchema("dbo")]

[assembly: SqlTable("sales", "Order")]
[assembly: SqlColumn("sales", "Order", "OrderId", "int", IsKey = true, IsIdentity = true)]
[assembly: SqlColumn("sales", "Order", "Display Name", "nvarchar(50)", IsNullable = true)]
[assembly: SqlColumn("sales", "Order", "Region.Code", "char(3)")]
[assembly: SqlColumn("sales", "Order", "Region Code", "varchar(5)")]
[assembly: SqlColumn("sales", "Order", "Order", "varchar(20)")]
[assembly: SqlColumn("sales", "Order", "2ndLine", "varchar(10)", IsNullable = true)]
[assembly: SqlColumn("sales", "Order", "class", "bit")]
[assembly: SqlColumn("sales", "Order", "Payload", "sql_variant", IsNullable = true)]
[assembly: SqlColumn("sales", "Order", "RV", "rowversion", IsRowVersion = true)]
[assembly: SqlColumn("sales", "Order", "Total", "decimal(12,2)", IsNullable = true, IsComputed = true)]
[assembly: SqlColumn("sales", "Order", "ShippedOn", "date", IsNullable = true)]
[assembly: SqlColumn("sales", "Order", "At", "datetime2(7)")]
[assembly: SqlColumn("sales", "Order", "Bytes", "varbinary(max)", IsNullable = true)]
[assembly: SqlColumn("sales", "Order", "Say \"hi\"", "nvarchar(10)", IsNullable = true)]

[assembly: SqlTable("dbo", "vw_Orders", IsView = true)]
[assembly: SqlColumn("dbo", "vw_Orders", "OrderId", "int")]
