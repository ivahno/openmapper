// Scaffolded by oam sql scaffold. Edit freely; scaffolding again with --force overwrites this file.
namespace OpenAutoMapper.Samples.Postgres.Data;

/// <summary>A row of table shop.note.</summary>
public sealed record Note(global::System.Guid NoteId, long ItemId, string Body, global::System.DateTimeOffset CreatedAt);
