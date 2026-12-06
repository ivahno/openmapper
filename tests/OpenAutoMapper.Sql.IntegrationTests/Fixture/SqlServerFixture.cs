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
/// against databases without that marker.
/// </summary>
public sealed class SqlServerFixture : IAsyncLifetime
{
    // Pinned so results don't change under us; bump deliberately.
    public const string Image = "mcr.microsoft.com/mssql/server:2022-CU27-ubuntu-22.04";
    public const string DatabaseName = "OamFixture";

    private MsSqlContainer? _container;

    public string ConnectionString { get; private set; } = "";

    public async Task InitializeAsync()
    {
        if (!SqlFactAttribute.IsEnabled)
        {
            return;
        }

        _container = new MsSqlBuilder(Image).Build();
        await _container.StartAsync().ConfigureAwait(false);

        var master = new SqlConnectionStringBuilder(_container.GetConnectionString()) { TrustServerCertificate = true };
        await using (var connection = new SqlConnection(master.ConnectionString))
        {
            await connection.OpenAsync().ConfigureAwait(false);
            await ExecuteAsync(connection, $"CREATE DATABASE [{DatabaseName}];").ConfigureAwait(false);
        }

        master.InitialCatalog = DatabaseName;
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
    }

    public async Task<SqlConnection> OpenAsync()
    {
        var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        return connection;
    }

    private static async Task ExecuteAsync(SqlConnection connection, string sql)
    {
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
