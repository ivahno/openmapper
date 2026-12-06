// Scaffolded by oam sql scaffold. Edit freely; scaffolding again with --force overwrites this file.
namespace OpenAutoMapper.Samples.Sql.Data;

/// <summary>A row of table [dbo].[ItemAudit].</summary>
public sealed record ItemAudit(long AuditId, int ItemId, string Action, global::System.DateTime At);
