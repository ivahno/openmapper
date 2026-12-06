// Scaffolded by oam sql scaffold. Edit freely; scaffolding again with --force overwrites this file.
namespace OpenAutoMapper.Samples.Sql.Data;

/// <summary>A row of table [dbo].[Item].</summary>
public sealed record Item(int ItemId, string Sku, string? Name, string? Description, string WarehouseCode, decimal Price, decimal? Weight, global::System.DateTime CreatedAt, global::System.DateTime? UpdatedAt, global::System.DateOnly? ShippedOn, global::System.DateTime? LastCheck, global::System.DateTimeOffset? SyncedAt, bool IsActive, global::System.Guid? ExternalId, byte[] RV);
