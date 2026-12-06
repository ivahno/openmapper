// Scaffolded by oam sql scaffold. Edit freely; scaffolding again with --force overwrites this file.
namespace OpenAutoMapper.Samples.Sql.Data;

/// <summary>A row of table [dbo].[Warehouse].</summary>
/// <param name="DisplayName">Column [Display Name]: select it AS DisplayName, as results map to members by name.</param>
/// <param name="RegionCode">Column [Region.Code]: select it AS RegionCode, as results map to members by name.</param>
public sealed record Warehouse(string WarehouseCode, string? DisplayName, string RegionCode);
