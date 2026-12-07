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
    /// <summary>"sqlserver" or "postgres" (--provider, and a registered query's Provider), or null.</summary>
    public static SqlProvider? Parse(string? value) =>
        value switch
        {
            null => null,
            "sqlserver" => SqlProvider.SqlServer,
            "postgres" => SqlProvider.Postgres,
            _ => throw new CliException($"Unknown provider '{value}'; use sqlserver or postgres."),
        };

    /// <summary>The provider of a connection string: PostgreSQL when it is a postgres/postgresql URI or names a Host or Username (Npgsql's keys), else SQL Server.</summary>
    public static SqlProvider Detect(string connectionString)
    {
        var trimmed = connectionString.TrimStart();
        if (trimmed.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase))
        {
            return SqlProvider.Postgres;
        }

        try
        {
            var builder = new DbConnectionStringBuilder { ConnectionString = connectionString };
            return builder.ContainsKey("Host") || builder.ContainsKey("Username") ? SqlProvider.Postgres : SqlProvider.SqlServer;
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
            1 => Parse(providers[0]),
            _ => throw new CliException("The assembly and its references register both SQL Server and PostgreSQL queries; verify the projects that declare them one at a time (--project), each against its own database."),
        };
    }

    public static bool IsPostgres(RegisteredQuery query) => Parse(query.Provider) == SqlProvider.Postgres;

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
