using Microsoft.Data.SqlClient;
using OpenAutoMapper.Sql.SqlServer;

namespace OpenAutoMapper.Samples.OData.Endpoints;

public static partial class Database
{
    public static IServiceCollection AddSqlServerSessions(this IServiceCollection services, string connectionString)
    {
        services.AddScoped(_ => new SqlConnection(connectionString));
        services.AddScoped(static sp => new SqlServerSession(sp.GetRequiredService<SqlConnection>(), commandTimeout: 30));
        return services;
    }
}
