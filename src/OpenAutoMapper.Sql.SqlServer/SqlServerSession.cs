#nullable enable

using System;
using System.Data.Common;
using Microsoft.Data.SqlClient;

namespace OpenAutoMapper.Sql.SqlServer;

/// <summary>An <see cref="ISqlSession"/> over Microsoft.Data.SqlClient.</summary>
public sealed class SqlServerSession : ISqlSession
{
    public SqlServerSession(SqlConnection connection, SqlTransaction? transaction = null, int? commandTimeout = null)
    {
        Connection = connection ?? throw new ArgumentNullException(nameof(connection));
        Transaction = transaction;
        CommandTimeout = commandTimeout;
        GlobalizationGuard.EnsureSupported();
    }

    public SqlConnection Connection { get; }

    public SqlTransaction? Transaction { get; }

    public int? CommandTimeout { get; }

    /// <inheritdoc />
    public bool VerifyShape { get; init; } = true;

    /// <summary>Creates a <see cref="SqlServerSession"/> from a <see cref="DbConnection"/> (validating that it is a <see cref="SqlConnection"/>).</summary>
    public static SqlServerSession From(DbConnection connection, DbTransaction? transaction = null, int? commandTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (connection is not SqlConnection sqlConnection)
        {
            throw new ArgumentException($"Expected a SqlConnection, got {connection.GetType().Name}.", nameof(connection));
        }

        if (transaction is not null and not SqlTransaction)
        {
            throw new ArgumentException($"Expected a SqlTransaction, got {transaction.GetType().Name}.", nameof(transaction));
        }

        return new SqlServerSession(sqlConnection, (SqlTransaction?)transaction, commandTimeout);
    }

    DbConnection ISqlSession.Connection => Connection;

    DbTransaction? ISqlSession.Transaction => Transaction;

    public SqlCommand CreateCommand(string sql)
    {
        var command = Connection.CreateCommand();
        // nosemgrep: csharp-sqli -- the session's command factory takes SQL text by design, like DbCommand.CommandText; generated code passes constant text and values as parameters (docs/sql.md)
        command.CommandText = sql;
        command.Transaction = Transaction;
        if (CommandTimeout is { } timeout)
        {
            command.CommandTimeout = timeout;
        }

        return command;
    }

    DbCommand ISqlSession.CreateCommand(string sql) => CreateCommand(sql);
}

/// <summary>Convenience helpers for creating <see cref="SqlServerSession"/> instances.</summary>
public static class SqlServerSessionExtensions
{
    /// <summary>Wraps a <see cref="DbConnection"/> in a <see cref="SqlServerSession"/> (validating that it is a <see cref="SqlConnection"/>).</summary>
    public static SqlServerSession AsSqlServerSession(this DbConnection connection, DbTransaction? transaction = null, int? commandTimeout = null) =>
        SqlServerSession.From(connection, transaction, commandTimeout);
}

/// <summary>
/// Microsoft.Data.SqlClient doesn't support invariant globalization (ADR 0001, F1), which the Native
/// AOT templates turn on. Fail early with the fix instead of SqlClient's generic error at Open().
/// </summary>
internal static class GlobalizationGuard
{
    internal const string Message =
        "Microsoft.Data.SqlClient does not support globalization-invariant mode, which Native AOT templates enable by default. " +
        "Set <InvariantGlobalization>false</InvariantGlobalization> in the project (and ship ICU on Linux).";

    // Globalization invariant mode is fixed at process startup; cache once to avoid repeated AppContext/env lookups.
    private static readonly bool _isInvariant = IsInvariant();

    public static void EnsureSupported()
    {
        if (_isInvariant)
        {
            throw new InvalidOperationException(Message);
        }
    }

    // The runtimeconfig switch (what <InvariantGlobalization> writes, also in Native AOT) or the
    // environment variable that overrides it.
    internal static bool IsInvariant() =>
        IsInvariant(
            AppContext.TryGetSwitch("System.Globalization.Invariant", out var invariant) ? invariant : null,
            Environment.GetEnvironmentVariable("DOTNET_SYSTEM_GLOBALIZATION_INVARIANT"));

    internal static bool IsInvariant(bool? appContextSwitch, string? environmentValue)
    {
        if (environmentValue is not null)
        {
            return string.Equals(environmentValue, "1", StringComparison.Ordinal)
                || string.Equals(environmentValue, "true", StringComparison.OrdinalIgnoreCase);
        }

        return appContextSwitch == true;
    }
}
