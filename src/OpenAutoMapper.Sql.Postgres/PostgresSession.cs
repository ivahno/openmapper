#nullable enable

using System;
using System.Data.Common;
using Npgsql;

namespace OpenAutoMapper.Sql.Postgres;

/// <summary>
/// An <see cref="ISqlSession"/> over an open <see cref="NpgsqlConnection"/>: every command of a generated [Sql]
/// method is bound to it, to the transaction (if any) and to the timeout. The caller owns the connection (open it
/// from an <see cref="NpgsqlDataSource"/>, dispose it). Retry with <see cref="NpgsqlException.IsTransient"/>,
/// around the whole unit of work.
/// </summary>
public sealed class PostgresSession : ISqlSession
{
    public PostgresSession(NpgsqlConnection connection, NpgsqlTransaction? transaction = null, int? commandTimeout = null)
    {
        Connection = connection ?? throw new ArgumentNullException(nameof(connection));
        Transaction = transaction;
        CommandTimeout = commandTimeout;
    }

    /// <summary>The connection every command runs on.</summary>
    public NpgsqlConnection Connection { get; }

    /// <summary>The transaction commands enlist in, or null.</summary>
    public NpgsqlTransaction? Transaction { get; }

    /// <inheritdoc />
    public int? CommandTimeout { get; }

    DbConnection ISqlSession.Connection => Connection;

    DbTransaction? ISqlSession.Transaction => Transaction;

    /// <summary>Creates an <see cref="NpgsqlCommand"/> bound to the connection, transaction and timeout.</summary>
    public DbCommand CreateCommand(string sql)
    {
        var command = new NpgsqlCommand(sql, Connection, Transaction);
        if (CommandTimeout is { } timeout)
        {
            command.CommandTimeout = timeout;
        }

        return command;
    }
}
