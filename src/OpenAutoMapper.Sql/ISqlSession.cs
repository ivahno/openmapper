#nullable enable

using System.Data.Common;

namespace OpenAutoMapper.Sql;

/// <summary>
/// What generated [Sql] methods run against: an open connection and, optionally, the transaction
/// the commands enlist in. Providers implement it (e.g. OpenAutoMapper.Sql.SqlServer's
/// <c>SqlServerSession</c>). Retries are the caller's job: wrap the whole unit of work (open, begin,
/// commands, commit), never a single command inside an open transaction.
/// </summary>
public interface ISqlSession
{
    DbConnection Connection { get; }

    DbTransaction? Transaction { get; }

    /// <summary>Command timeout in seconds applied to every command; null keeps the driver's default.</summary>
    int? CommandTimeout { get; }

    /// <summary>
    /// Whether generated readers with compile-time ordinals verify column count and names on every execution (default true).
    /// Set to false when CI schema checks (<c>oam sql prepare --check</c> / <c>oam sql verify</c>) already guard against drift
    /// and you want to avoid per-call <see cref="DbDataReader.GetName"/> checks on hot paths. Readers that resolve columns by
    /// name at runtime (undescribed PostgreSQL queries and <c>[SqlReader]</c>) always resolve ordinals regardless of this setting.
    /// </summary>
    bool VerifyShape => true;

    /// <summary>Creates a command bound to the connection, transaction and timeout.</summary>
    DbCommand CreateCommand(string sql);
}
