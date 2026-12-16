#nullable enable

using System;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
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

    /// <inheritdoc />
    public bool VerifyShape { get; init; } = true;

    /// <summary>Creates a <see cref="PostgresSession"/> from a <see cref="DbConnection"/> (validating that it is an <see cref="NpgsqlConnection"/>).</summary>
    public static PostgresSession From(DbConnection connection, DbTransaction? transaction = null, int? commandTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (connection is not NpgsqlConnection npgsql)
        {
            throw new ArgumentException($"Expected an NpgsqlConnection, got {connection.GetType().Name}.", nameof(connection));
        }

        if (transaction is not null and not NpgsqlTransaction)
        {
            throw new ArgumentException($"Expected an NpgsqlTransaction, got {transaction.GetType().Name}.", nameof(transaction));
        }

        return new PostgresSession(npgsql, (NpgsqlTransaction?)transaction, commandTimeout);
    }

    DbConnection ISqlSession.Connection => Connection;

    DbTransaction? ISqlSession.Transaction => Transaction;

    /// <summary>
    /// Creates an <see cref="NpgsqlCommand"/> bound to the connection, transaction and timeout. It comes from the
    /// connection, which recycles a disposed command (generated methods dispose theirs), so a call allocates less.
    /// </summary>
    public DbCommand CreateCommand(string sql)
    {
        var command = Connection.CreateCommand();
        // nosemgrep: csharp-sqli -- the session's command factory takes SQL text by design, like DbCommand.CommandText; generated code passes constant text and values as parameters (docs/sql.md)
        command.CommandText = sql;
        command.Transaction = Transaction;
        command.CommandTimeout = CommandTimeout ?? Connection.CommandTimeout;
        return command;
    }
}

/// <summary>Convenience helpers for creating and scoping <see cref="PostgresSession"/> instances.</summary>
public static class PostgresSessionExtensions
{
    /// <summary>Wraps an open <see cref="NpgsqlConnection"/> in a <see cref="PostgresSession"/>.</summary>
    public static PostgresSession AsSession(this NpgsqlConnection connection, NpgsqlTransaction? transaction = null, int? commandTimeout = null) =>
        new(connection, transaction, commandTimeout);

    /// <summary>Wraps a <see cref="DbConnection"/> in a <see cref="PostgresSession"/> (validating that it is an <see cref="NpgsqlConnection"/>).</summary>
    public static PostgresSession AsPostgresSession(this DbConnection connection, DbTransaction? transaction = null, int? commandTimeout = null) =>
        PostgresSession.From(connection, transaction, commandTimeout);

    /// <summary>Opens a connection from <paramref name="dataSource"/>, runs <paramref name="work"/> with a <see cref="PostgresSession"/>, and disposes the connection.</summary>
    public static Task<T> WithSessionAsync<T>(this NpgsqlDataSource dataSource, Func<PostgresSession, CancellationToken, Task<T>> work, CancellationToken cancellationToken = default) =>
        WithSessionAsync(dataSource, work, commandTimeout: null, cancellationToken);

    /// <summary>Opens a connection from <paramref name="dataSource"/>, runs <paramref name="work"/> with a <see cref="PostgresSession"/> using <paramref name="commandTimeout"/>, and disposes the connection.</summary>
    public static async Task<T> WithSessionAsync<T>(this NpgsqlDataSource dataSource, Func<PostgresSession, CancellationToken, Task<T>> work, int? commandTimeout, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        ArgumentNullException.ThrowIfNull(work);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await work(new PostgresSession(connection, commandTimeout: commandTimeout), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Opens a connection from <paramref name="dataSource"/>, runs <paramref name="work"/> with a <see cref="PostgresSession"/>, and disposes the connection.</summary>
    public static Task WithSessionAsync(this NpgsqlDataSource dataSource, Func<PostgresSession, CancellationToken, Task> work, CancellationToken cancellationToken = default) =>
        WithSessionAsync(dataSource, work, commandTimeout: null, cancellationToken);

    /// <summary>Opens a connection from <paramref name="dataSource"/>, runs <paramref name="work"/> with a <see cref="PostgresSession"/> using <paramref name="commandTimeout"/>, and disposes the connection.</summary>
    public static async Task WithSessionAsync(this NpgsqlDataSource dataSource, Func<PostgresSession, CancellationToken, Task> work, int? commandTimeout, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        ArgumentNullException.ThrowIfNull(work);
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await work(new PostgresSession(connection, commandTimeout: commandTimeout), cancellationToken).ConfigureAwait(false);
    }
}
