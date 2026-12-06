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

    /// <summary>Creates a command bound to the connection, transaction and timeout.</summary>
    DbCommand CreateCommand(string sql);
}
