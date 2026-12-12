using Microsoft.Data.SqlClient;
using Npgsql;
using NpgsqlTypes;
using Testcontainers.MsSql;
using Testcontainers.PostgreSql;
using Xunit;

namespace OpenAutoMapper.OData.Parity.Tests;

/// <summary>A fact on the SQL integration lane (OAM_SQL_INTEGRATION=1); skipped elsewhere with the reason.</summary>
public sealed class ParityFactAttribute : FactAttribute
{
    public const string EnvironmentVariable = "OAM_SQL_INTEGRATION";

    public ParityFactAttribute()
    {
        if (!IsEnabled)
        {
            Skip = $"The parity suite runs only with {EnvironmentVariable}=1, and Docker or {ParityFixture.SqlServerVariable} and {ParityFixture.PostgresVariable}.";
        }
    }

    public static bool IsEnabled => string.Equals(Environment.GetEnvironmentVariable(EnvironmentVariable), "1", StringComparison.Ordinal);
}

/// <summary>
/// One SQL Server and one PostgreSQL database with the parity rows (<see cref="ParityData"/>), from containers, or from
/// installed servers when <see cref="SqlServerVariable"/> and <see cref="PostgresVariable"/> hold connection strings (the
/// Windows lane): each run then creates its own databases and drops them at the end.
/// </summary>
public sealed class ParityFixture : IAsyncLifetime
{
    public const string SqlServerVariable = "OAM_SQLSERVER_CONNECTION";
    public const string PostgresVariable = "OAM_POSTGRES_CONNECTION";

    private MsSqlContainer? _mssql;
    private PostgreSqlContainer? _postgres;
    private string? _sqlServerMaster;
    private string? _postgresAdmin;
    private readonly string _database = "oam_parity_" + Guid.NewGuid().ToString("N")[..8];

    public string SqlServer { get; private set; } = "";

    public string Postgres { get; private set; } = "";

    /// <summary>The rows, relative to the UTC time the fixture started (two of them are hours before and after it).</summary>
    public IReadOnlyList<MsRow> Rows { get; } = ParityData.Rows(DateTime.UtcNow);

    public async Task InitializeAsync()
    {
        if (!ParityFactAttribute.IsEnabled)
        {
            return;
        }

        await Task.WhenAll(StartSqlServerAsync(), StartPostgresAsync()).ConfigureAwait(false);
    }

    private async Task StartSqlServerAsync()
    {
        SqlConnectionStringBuilder builder;
        if (Environment.GetEnvironmentVariable(SqlServerVariable) is { Length: > 0 } server)
        {
            builder = new SqlConnectionStringBuilder(server) { InitialCatalog = "master" };
            _sqlServerMaster = builder.ConnectionString;
            await using (var master = new SqlConnection(_sqlServerMaster))
            {
                await master.OpenAsync().ConfigureAwait(false);
                await SqlServerAsync(master, $"CREATE DATABASE [{_database}]").ConfigureAwait(false);
            }

            builder.InitialCatalog = _database;
        }
        else
        {
            _mssql = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-CU27-ubuntu-22.04").Build();
            await _mssql.StartAsync().ConfigureAwait(false);
            builder = new SqlConnectionStringBuilder(_mssql.GetConnectionString()) { TrustServerCertificate = true };
        }

        SqlServer = builder.ConnectionString;
        await using var connection = new SqlConnection(SqlServer);
        await connection.OpenAsync().ConfigureAwait(false);
        await SqlServerAsync(connection, """
            CREATE TABLE dbo.parity_rows (
                id int NOT NULL PRIMARY KEY,
                name nvarchar(50) NOT NULL,
                stamp datetime2(7) NOT NULL,
                maybe datetime2(7) NULL,
                created datetimeoffset(7) NOT NULL,
                day date NOT NULL,
                amount decimal(12, 2) NOT NULL,
                qty int NULL)
            """).ConfigureAwait(false);
        foreach (var r in Rows)
        {
            await using var insert = new SqlCommand("INSERT INTO dbo.parity_rows VALUES (@id, @name, @stamp, @maybe, @created, @day, @amount, @qty)", connection);
            insert.Parameters.Add(new SqlParameter("@id", r.Id));
            insert.Parameters.Add(new SqlParameter("@name", System.Data.SqlDbType.NVarChar, 50) { Value = r.Name });
            insert.Parameters.Add(new SqlParameter("@stamp", System.Data.SqlDbType.DateTime2) { Value = r.Stamp });
            insert.Parameters.Add(new SqlParameter("@maybe", System.Data.SqlDbType.DateTime2) { Value = (object?)r.Maybe ?? DBNull.Value });
            insert.Parameters.Add(new SqlParameter("@created", System.Data.SqlDbType.DateTimeOffset) { Value = r.Created });
            insert.Parameters.Add(new SqlParameter("@day", System.Data.SqlDbType.Date) { Value = r.Day.ToDateTime(TimeOnly.MinValue) });
            insert.Parameters.Add(new SqlParameter("@amount", System.Data.SqlDbType.Decimal) { Value = r.Amount, Precision = 12, Scale = 2 });
            insert.Parameters.Add(new SqlParameter("@qty", System.Data.SqlDbType.Int) { Value = (object?)r.Qty ?? DBNull.Value });
            await insert.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
    }

    private async Task StartPostgresAsync()
    {
        NpgsqlConnectionStringBuilder builder;
        if (Environment.GetEnvironmentVariable(PostgresVariable) is { Length: > 0 } server)
        {
            builder = new NpgsqlConnectionStringBuilder(server) { Database = "postgres" };
            _postgresAdmin = builder.ConnectionString;
            await using (var admin = new NpgsqlConnection(_postgresAdmin))
            {
                await admin.OpenAsync().ConfigureAwait(false);
                await PostgresAsync(admin, $"CREATE DATABASE \"{_database}\"").ConfigureAwait(false);
            }

            builder.Database = _database;
        }
        else
        {
            _postgres = new PostgreSqlBuilder("postgres:18").WithDatabase("oam").Build();
            await _postgres.StartAsync().ConfigureAwait(false);
            builder = new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString());
        }

        Postgres = builder.ConnectionString;
        await using var connection = new NpgsqlConnection(Postgres);
        await connection.OpenAsync().ConfigureAwait(false);
        await PostgresAsync(connection, """
            CREATE TABLE parity_rows (
                id integer NOT NULL PRIMARY KEY,
                name character varying(50) NOT NULL,
                stamp timestamp without time zone NOT NULL,
                maybe timestamp without time zone NULL,
                created timestamp with time zone NOT NULL,
                day date NOT NULL,
                amount numeric(12, 2) NOT NULL,
                qty integer NULL)
            """).ConfigureAwait(false);
        foreach (var r in Rows)
        {
            await using var insert = new NpgsqlCommand("INSERT INTO parity_rows VALUES ($1, $2, $3, $4, $5, $6, $7, $8)", connection);
            insert.Parameters.Add(new NpgsqlParameter { Value = r.Id });
            insert.Parameters.Add(new NpgsqlParameter { Value = r.Name });
            insert.Parameters.Add(new NpgsqlParameter { Value = r.Stamp, NpgsqlDbType = NpgsqlDbType.Timestamp });
            insert.Parameters.Add(new NpgsqlParameter { Value = (object?)r.Maybe ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Timestamp });
            insert.Parameters.Add(new NpgsqlParameter { Value = r.Created.ToUniversalTime(), NpgsqlDbType = NpgsqlDbType.TimestampTz });
            insert.Parameters.Add(new NpgsqlParameter { Value = r.Day, NpgsqlDbType = NpgsqlDbType.Date });
            insert.Parameters.Add(new NpgsqlParameter { Value = r.Amount, NpgsqlDbType = NpgsqlDbType.Numeric });
            insert.Parameters.Add(new NpgsqlParameter { Value = (object?)r.Qty ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Integer });
            await insert.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
    }

    public async Task DisposeAsync()
    {
        if (_mssql is not null)
        {
            await _mssql.DisposeAsync().ConfigureAwait(false);
        }
        else if (_sqlServerMaster is not null)
        {
            SqlConnection.ClearAllPools();
            await using var master = new SqlConnection(_sqlServerMaster);
            await master.OpenAsync().ConfigureAwait(false);
            await SqlServerAsync(master, $"ALTER DATABASE [{_database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_database}]").ConfigureAwait(false);
        }

        if (_postgres is not null)
        {
            await _postgres.DisposeAsync().ConfigureAwait(false);
        }
        else if (_postgresAdmin is not null)
        {
            NpgsqlConnection.ClearAllPools();
            await using var admin = new NpgsqlConnection(_postgresAdmin);
            await admin.OpenAsync().ConfigureAwait(false);
            await PostgresAsync(admin, $"DROP DATABASE \"{_database}\" WITH (FORCE)").ConfigureAwait(false);
        }
    }

    private static async Task SqlServerAsync(SqlConnection connection, string sql)
    {
        // nosemgrep: csharp-sqli -- the fixture's own DDL; the only interpolated value is its generated database name
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    private static async Task PostgresAsync(NpgsqlConnection connection, string sql)
    {
        // nosemgrep: csharp-sqli -- the fixture's own DDL; the only interpolated value is its generated database name
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
    }
}

[CollectionDefinition(Name)]
public sealed class ParityGroup : ICollectionFixture<ParityFixture>
{
    public const string Name = "Parity";
}
