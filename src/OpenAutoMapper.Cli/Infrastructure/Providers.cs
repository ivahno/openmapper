using System.Data.Common;
using OpenAutoMapper.Sql;
using OpenAutoMapper.Sql.Postgres;
using OpenAutoMapper.Sql.Schema;
using OpenAutoMapper.Sql.SqlServer;

namespace OpenAutoMapper.Cli.Infrastructure;

internal enum SqlProvider
{
    SqlServer,
    Postgres,
}

internal static class Providers
{
    /// <summary>"sqlserver" or "postgres" (--provider), or null.</summary>
    public static SqlProvider? Parse(string? value) =>
        value switch
        {
            null => null,
            "sqlserver" => SqlProvider.SqlServer,
            "postgres" => SqlProvider.Postgres,
            _ => throw new CliException($"Unknown provider '{value}'; use sqlserver or postgres."),
        };

    /// <summary>The provider of a connection string: PostgreSQL when it names a Host (Npgsql's key), else SQL Server.</summary>
    public static SqlProvider Detect(string connectionString)
    {
        try
        {
            var builder = new DbConnectionStringBuilder { ConnectionString = connectionString };
            return builder.ContainsKey("Host") ? SqlProvider.Postgres : SqlProvider.SqlServer;
        }
        catch (ArgumentException)
        {
            return SqlProvider.SqlServer;
        }
    }

    /// <summary>The provider whose generator registered the queries; null when there are none; an error when mixed.</summary>
    public static SqlProvider? Of(IReadOnlyList<RegisteredQuery> queries)
    {
        var providers = queries.Select(q => q.Provider).Distinct(StringComparer.Ordinal).ToList();
        return providers.Count switch
        {
            0 => null,
            1 => providers[0] == "postgres" ? SqlProvider.Postgres : SqlProvider.SqlServer,
            _ => throw new CliException("The assembly and its references register both SQL Server and PostgreSQL queries; check them one provider at a time with --provider."),
        };
    }

    public static string Name(SqlProvider provider) => provider == SqlProvider.Postgres ? "PostgreSQL" : "SQL Server";
}

/// <summary>A session the command uses, and what to dispose afterwards (nothing when a test lends its own).</summary>
internal sealed class OpenedSession(ISqlSession session, IAsyncDisposable? owner) : IAsyncDisposable
{
    public ISqlSession Session { get; } = session;

    public SqlProvider Provider => Session is PostgresSession ? SqlProvider.Postgres : SqlProvider.SqlServer;

    /// <summary>The SQL Server session, for commands only SQL Server has.</summary>
    public SqlServerSession SqlServer => Session as SqlServerSession ?? throw new CliException("This needs a SQL Server connection.");

    public ISqlSchemaDescriber Describer() =>
        Session switch
        {
            SqlServerSession sqlServer => new SqlServerSchemaDescriber(sqlServer),
            PostgresSession postgres => new PostgresSchemaDescriber(postgres),
            _ => throw new CliException("Unsupported session type."),
        };

    public ValueTask DisposeAsync() => owner?.DisposeAsync() ?? ValueTask.CompletedTask;
}
