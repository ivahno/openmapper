// Scaffolded by oam sql scaffold. Edit freely; scaffolding again with --force overwrites this file.
namespace OpenAutoMapper.Samples.Postgres.Data;

/// <summary>A row of table shop.item.</summary>
public sealed record Item(long ItemId, string Sku, string? Name, decimal Price, string[] Tags, string? Attrs, short Grade, global::System.DateTimeOffset CreatedAt, global::System.DateOnly? ShippedOn, global::System.Guid? ExternalId, byte[]? Photo);
