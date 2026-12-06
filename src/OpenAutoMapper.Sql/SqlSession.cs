#nullable enable

using System;
using Microsoft.Data.SqlClient;

namespace OpenAutoMapper.Sql;

/// <summary>
/// What generated [Sql] methods run against: an open connection and, optionally, the transaction
/// the commands enlist in. Retries are the caller's job (wrap the whole unit of work, e.g. with
/// Polly and <see cref="SqlTransientErrors.IsTransient"/>), never a single command inside a transaction.
/// </summary>
public interface ISqlSession
{
    SqlConnection Connection { get; }

    SqlTransaction? Transaction { get; }

    /// <summary>Command timeout in seconds applied to every command; null keeps SqlClient's default.</summary>
    int? CommandTimeout { get; }

    /// <summary>Creates a command bound to the connection and transaction.</summary>
    SqlCommand CreateCommand(string sql);
}

/// <inheritdoc cref="ISqlSession" />
public sealed class SqlSession : ISqlSession
{
    public SqlSession(SqlConnection connection, SqlTransaction? transaction = null, int? commandTimeout = null)
    {
        Connection = connection ?? throw new ArgumentNullException(nameof(connection));
        Transaction = transaction;
        CommandTimeout = commandTimeout;
        GlobalizationGuard.EnsureSupported();
    }

    public SqlConnection Connection { get; }

    public SqlTransaction? Transaction { get; }

    public int? CommandTimeout { get; }

    public SqlCommand CreateCommand(string sql)
    {
        var command = Connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = Transaction;
        if (CommandTimeout is { } timeout)
        {
            command.CommandTimeout = timeout;
        }

        return command;
    }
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

    public static void EnsureSupported()
    {
        if (IsInvariant())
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
