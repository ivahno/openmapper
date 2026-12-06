-- Synthetic schema for OpenAutoMapper.Sql integration tests.
-- It reproduces the hard cases the SQL mapping must handle; it contains no real-world data.
--   * wide tables of varchar columns with indexed varchar keys
--   * column names containing spaces and dots
--   * rowversion columns; a table with an enabled trigger
--   * a view over a join with an aliased, spaced column name
--   * stored procedures with a temp table, with branches returning different shapes, and with a TVP
--   * datetime, datetime2(n), smalldatetime, date, datetimeoffset, decimal(p,s), bit, uniqueidentifier
--   * nullable columns; identity keys and app-assigned keys

CREATE TABLE dbo.Warehouse
(
    WarehouseCode  varchar(10)   NOT NULL CONSTRAINT PK_Warehouse PRIMARY KEY,
    [Display Name] nvarchar(100) NULL,
    [Region.Code]  char(3)       NOT NULL
);
GO

CREATE TABLE dbo.Item
(
    ItemId        int              IDENTITY(1, 1) NOT NULL CONSTRAINT PK_Item PRIMARY KEY,
    Sku           varchar(20)      NOT NULL,
    Name          nvarchar(200)    NULL,
    Description   varchar(500)     NULL,
    WarehouseCode varchar(10)      NOT NULL CONSTRAINT FK_Item_Warehouse REFERENCES dbo.Warehouse (WarehouseCode),
    Price         decimal(12, 2)   NOT NULL,
    Weight        decimal(9, 3)    NULL,
    CreatedAt     datetime2(7)     NOT NULL,
    UpdatedAt     datetime         NULL,
    ShippedOn     date             NULL,
    LastCheck     smalldatetime    NULL,
    SyncedAt      datetimeoffset(7) NULL,
    IsActive      bit              NOT NULL,
    ExternalId    uniqueidentifier NULL,
    RV            rowversion       NOT NULL
);
GO

CREATE UNIQUE INDEX IX_Item_Sku ON dbo.Item (Sku);
GO

CREATE TABLE dbo.ItemAudit
(
    AuditId bigint       IDENTITY(1, 1) NOT NULL CONSTRAINT PK_ItemAudit PRIMARY KEY,
    ItemId  int          NOT NULL,
    Action  varchar(10)  NOT NULL,
    At      datetime2(3) NOT NULL CONSTRAINT DF_ItemAudit_At DEFAULT (SYSUTCDATETIME())
);
GO

-- App-assigned key, rowversion.
CREATE TABLE dbo.Shipment
(
    ShipmentNo varchar(16) NOT NULL CONSTRAINT PK_Shipment PRIMARY KEY,
    ItemId     int         NOT NULL CONSTRAINT FK_Shipment_Item REFERENCES dbo.Item (ItemId),
    Quantity      int         NOT NULL,
    RV            rowversion  NOT NULL,
    QuantityTwice AS (Quantity * 2)
);
GO

-- Enabled trigger: OUTPUT without INTO fails on this table.
CREATE TRIGGER dbo.TR_Item_Audit ON dbo.Item AFTER UPDATE AS
BEGIN
    SET NOCOUNT ON;
    INSERT dbo.ItemAudit (ItemId, Action) SELECT ItemId, 'update' FROM inserted;
END;
GO

CREATE VIEW dbo.vw_ItemWithWarehouse AS
SELECT i.ItemId, i.Sku, i.Name, w.WarehouseCode, w.[Display Name] AS [Warehouse Name], w.[Region.Code]
FROM dbo.Item AS i
JOIN dbo.Warehouse AS w ON w.WarehouseCode = i.WarehouseCode;
GO

CREATE TYPE dbo.IntList AS TABLE (Value int NOT NULL PRIMARY KEY);
GO

-- A varchar column whose collation is not the database default (code page 1251), identity key.
CREATE TABLE dbo.Label
(
    LabelId int         IDENTITY(1, 1) NOT NULL CONSTRAINT PK_Label PRIMARY KEY,
    Text    varchar(40) COLLATE Cyrillic_General_CI_AS NOT NULL
);
GO

-- CLR types, which have no system type name and no C# mapping.
CREATE TABLE dbo.Place
(
    PlaceId  int         NOT NULL CONSTRAINT PK_Place PRIMARY KEY,
    Location geography   NULL,
    Node     hierarchyid NULL
);
GO

CREATE PROCEDURE dbo.ItemsByIds @ids dbo.IntList READONLY AS
SELECT i.ItemId, i.Sku FROM dbo.Item AS i JOIN @ids AS x ON x.Value = i.ItemId;
GO

-- Not describable by sp_describe_first_result_set (temp table).
CREATE PROCEDURE dbo.ItemTotalsWithTemp AS
BEGIN
    SET NOCOUNT ON;
    CREATE TABLE #t (Sku varchar(20) NOT NULL, Total decimal(12, 2) NOT NULL);
    INSERT #t (Sku, Total) SELECT Sku, Price FROM dbo.Item;
    SELECT Sku, Total FROM #t;
END;
GO

-- Branches returning different shapes.
CREATE PROCEDURE dbo.ItemShapeByFlag @detailed bit AS
IF @detailed = 1
    SELECT ItemId, Sku, Name FROM dbo.Item;
ELSE
    SELECT ItemId FROM dbo.Item;
GO

INSERT dbo.Warehouse (WarehouseCode, [Display Name], [Region.Code]) VALUES
    ('WH-NORTH', N'North hub', 'NOR'),
    ('WH-SOUTH', N'Süd – Lager', 'SOU');
GO

INSERT dbo.Item (Sku, Name, Description, WarehouseCode, Price, Weight, CreatedAt, UpdatedAt, ShippedOn, LastCheck, SyncedAt, IsActive, ExternalId) VALUES
    ('SKU-0001', N'Kettle', 'Stainless steel', 'WH-NORTH', 24.50, 1.250, '2026-01-02T03:04:05.1234567', '2026-01-02T03:04:05.123', '2026-01-03', '2026-01-02T03:04:00', '2026-01-02T03:04:05.1234567+01:00', 1, 'a3f1c8de-0000-4000-8000-000000000001'),
    ('SKU-0002', NULL, NULL, 'WH-SOUTH', 3.99, NULL, '2026-02-03T04:05:06.0000000', NULL, NULL, NULL, NULL, 0, NULL);
GO

INSERT dbo.Shipment (ShipmentNo, ItemId, Quantity) VALUES ('SHP-2026-000001', 1, 3);
GO

INSERT dbo.Label (Text) VALUES (N'Привет');
GO
