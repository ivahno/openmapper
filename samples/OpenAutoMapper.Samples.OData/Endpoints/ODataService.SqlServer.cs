using Microsoft.Data.SqlClient;
using OpenAutoMapper.OData;
using OpenAutoMapper.Samples.OData.Data;
using OpenAutoMapper.Sql.SqlServer;

namespace OpenAutoMapper.Samples.OData.Endpoints;

// The same service over SQL Server: only the session type differs (left out of the PostgreSQL-only build).
public static partial class ODataService
{
    public static void AddSqlServerSessions(this IServiceCollection services, string connectionString)
    {
        services.AddScoped(_ => new SqlConnection(connectionString));
        services.AddScoped(static sp => new SqlServerSession(sp.GetRequiredService<SqlConnection>(), commandTimeout: 30));
    }

    public static ODataServiceBuilder<SqlServerSession> MapSqlServer(this IEndpointRouteBuilder app, Uri? serviceRoot)
    {
        return app.MapODataService<SqlServerSession>("/odata", odata => odata
            .MapEntitySet("Orders", (s, user) => OrderData.Orders(s, user.TenantId()))
            .MapEntitySet("OrderLines", (s, user) => OrderData.Lines(s, user.TenantId()))
            .MapEntitySet("Customers", (s, user) => CustomerData.Customers(s, user.TenantId()))
            .MapEntitySet("Products", s => ProductData.Products(s)), serviceRoot: serviceRoot);
    }
}
