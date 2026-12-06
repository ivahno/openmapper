// Scaffolded by oam sql scaffold. Edit freely; scaffolding again with --force overwrites this file.
namespace OpenAutoMapper.Samples.Sql.Data;

/// <summary>A row of view [dbo].[vw_ItemWithWarehouse].</summary>
/// <param name="WarehouseName">Column [Warehouse Name]: select it AS WarehouseName, as results map to members by name.</param>
/// <param name="RegionCode">Column [Region.Code]: select it AS RegionCode, as results map to members by name.</param>
public sealed record VwItemWithWarehouse(int ItemId, string Sku, string? Name, string WarehouseCode, string? WarehouseName, string RegionCode);
