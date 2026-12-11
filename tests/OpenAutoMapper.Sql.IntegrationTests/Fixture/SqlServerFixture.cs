using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using Testcontainers.MsSql;
using Xunit;

namespace OpenAutoMapper.Sql.IntegrationTests.Fixture;

/// <summary>
/// One SQL Server container per test assembly with the synthetic schema applied and the database
/// marked as a fixture (extended property <c>oam.fixture = 1</c>); tools refuse to execute user SQL
/// against databases without that marker. With <see cref="ServerEnvironmentVariable"/> set, an installed
/// server is used instead of a container (the Windows lane, where Linux containers don't run).
/// </summary>
public sealed class SqlServerFixture : IAsyncLifetime
{
    // Pinned so results don't change under us; bump deliberately.
    public const string Image = "mcr.microsoft.com/mssql/server:2022-CU27-ubuntu-22.04";
    public const string DatabaseName = "OamFixture";

    /// <summary>
    /// A connection string to an installed SQL Server whose login may create and drop databases. Each run gets a
    /// database of its own (the target frameworks run in parallel against the one server), dropped at the end.
    /// </summary>
    public const string ServerEnvironmentVariable = "OAM_SQLSERVER_CONNECTION";

    private MsSqlContainer? _container;
    private string? _server;
    private string _database = DatabaseName;

    public string ConnectionString { get; private set; } = "";

    public async Task InitializeAsync()
    {
        if (!SqlFactAttribute.IsEnabled)
        {
            return;
        }

        SqlConnectionStringBuilder master;
        var server = Environment.GetEnvironmentVariable(ServerEnvironmentVariable);
        if (string.IsNullOrEmpty(server))
        {
            _container = new MsSqlBuilder(Image).Build();
            await _container.StartAsync().ConfigureAwait(false);
            master = new SqlConnectionStringBuilder(_container.GetConnectionString()) { TrustServerCertificate = true };
        }
        else
        {
            master = new SqlConnectionStringBuilder(server) { InitialCatalog = "master" };
            _server = master.ConnectionString;
            _database = DatabaseName + "_" + Guid.NewGuid().ToString("N")[..8];
        }

        await using (var connection = new SqlConnection(master.ConnectionString))
        {
            await connection.OpenAsync().ConfigureAwait(false);
            await ExecuteAsync(connection, $"CREATE DATABASE [{_database}];").ConfigureAwait(false);
        }

        master.InitialCatalog = _database;
        ConnectionString = master.ConnectionString;

        await using (var connection = new SqlConnection(ConnectionString))
        {
            await connection.OpenAsync().ConfigureAwait(false);
            foreach (var batch in LoadBatches())
            {
                await ExecuteAsync(connection, batch).ConfigureAwait(false);
            }

            await ExecuteAsync(connection, "EXEC sys.sp_addextendedproperty @name = N'oam.fixture', @value = N'1';").ConfigureAwait(false);
        }
    }

    public async Task DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync().ConfigureAwait(false);
        }
        else if (_server is not null)
        {
            SqlConnection.ClearAllPools();
            await using var connection = new SqlConnection(_server);
            await connection.OpenAsync().ConfigureAwait(false);
            await ExecuteAsync(connection, $"ALTER DATABASE [{_database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_database}];").ConfigureAwait(false);
        }
    }

    public async Task<SqlConnection> OpenAsync()
    {
        var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        return connection;
    }

    private static async Task ExecuteAsync(SqlConnection connection, string sql)
    {
        // nosemgrep: csharp-sqli -- runs the test schema script and the fixture's own bracket-quoted DDL; no input reaches it
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    private static string[] LoadBatches()
    {
        var assembly = typeof(SqlServerFixture).Assembly;
        var scripts = assembly.GetManifestResourceNames().Where(n => n.EndsWith(".sql", StringComparison.Ordinal)).OrderBy(n => n, StringComparer.Ordinal);
        return scripts
            .SelectMany(name =>
            {
                using var stream = assembly.GetManifestResourceStream(name)!;
                using var reader = new StreamReader(stream);
                return Regex.Split(reader.ReadToEnd(), @"^\s*GO\s*$", RegexOptions.Multiline | RegexOptions.IgnoreCase);
            })
            .Where(b => !string.IsNullOrWhiteSpace(b))
            .ToArray();
    }
}

[CollectionDefinition(Name)]
public sealed class SqlServerGroup : ICollectionFixture<SqlServerFixture>
{
    public const string Name = "SqlServer";
}
