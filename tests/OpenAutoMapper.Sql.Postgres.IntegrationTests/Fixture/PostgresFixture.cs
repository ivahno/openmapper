using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace OpenAutoMapper.Sql.Postgres.IntegrationTests.Fixture;

/// <summary>A fact on the SQL integration lane (OAM_SQL_INTEGRATION=1, Docker); skipped elsewhere with the reason.</summary>
public sealed class PgFactAttribute : FactAttribute
{
    public const string EnvironmentVariable = "OAM_SQL_INTEGRATION";

    public PgFactAttribute()
    {
        if (!IsEnabled)
        {
            Skip = $"PostgreSQL integration tests run only with {EnvironmentVariable}=1 and Docker (the Linux CI lane).";
        }
    }

    public static bool IsEnabled => string.Equals(Environment.GetEnvironmentVariable(EnvironmentVariable), "1", StringComparison.Ordinal);
}

/// <summary>One PostgreSQL container per test assembly, with the synthetic schema and rows applied.</summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    // Pinned so results don't change under us; bump deliberately.
    public const string Image = "postgres:18";

    private PostgreSqlContainer? _container;

    public string ConnectionString { get; private set; } = "";

    public NpgsqlDataSource DataSource { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        if (!PgFactAttribute.IsEnabled)
        {
            return;
        }

        _container = new PostgreSqlBuilder(Image).WithDatabase("oam").Build();
        await _container.StartAsync().ConfigureAwait(false);
        ConnectionString = _container.GetConnectionString();
        DataSource = NpgsqlDataSource.Create(ConnectionString);
        await using var connection = await DataSource.OpenConnectionAsync().ConfigureAwait(false);
        var assembly = typeof(PostgresFixture).Assembly;
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.EndsWith(".sql", StringComparison.Ordinal)).Order(StringComparer.Ordinal))
        {
            using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
            await using var command = new NpgsqlCommand(await reader.ReadToEndAsync().ConfigureAwait(false), connection);
            await command.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
    }

    public async Task DisposeAsync()
    {
        if (DataSource is not null)
        {
            await DataSource.DisposeAsync().ConfigureAwait(false);
        }

        if (_container is not null)
        {
            await _container.DisposeAsync().ConfigureAwait(false);
        }
    }
}

[CollectionDefinition(Name)]
public sealed class PostgresGroup : ICollectionFixture<PostgresFixture>
{
    public const string Name = "PostgreSQL";
}
