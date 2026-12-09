using Npgsql;
using OpenAutoMapper.Sql.Postgres;

namespace OpenAutoMapper.Samples.OData.Endpoints;

// What a developer writes: one session per request. The connection is created closed; the OData executor opens it on
// first use and the request scope disposes it.
public static partial class Database
{
    public static IServiceCollection AddPostgresSessions(this IServiceCollection services, string connectionString)
    {
        // Slim builder: the basic types need no Enable* call (and it trims smaller).
        services.AddSingleton(new NpgsqlSlimDataSourceBuilder(connectionString).Build());
        services.AddScoped(static sp => sp.GetRequiredService<NpgsqlDataSource>().CreateConnection());
        services.AddScoped(static sp => new PostgresSession(sp.GetRequiredService<NpgsqlConnection>(), commandTimeout: 30));
        return services;
    }
}
