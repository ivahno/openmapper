using Microsoft.Data.SqlClient;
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

    public static void MapSqlServer(this IEndpointRouteBuilder app, Uri? serviceRoot)
    {
        var odata = app.MapODataService<SqlServerSession>("/odata", serviceRoot: serviceRoot);
        odata.MapEntitySet("Orders", (s, user) => OrderData.Orders(s, user.TenantId()));
        odata.MapEntitySet("OrderLines", (s, user) => OrderData.Lines(s, user.TenantId()));
        odata.MapEntitySet("Customers", (s, user) => CustomerData.Customers(s, user.TenantId()));
        odata.MapEntitySet("Products", (s, _) => ProductData.Products(s));
        app.MapRows<SqlServerSession>((s, user) => OrderData.Orders(s, user.TenantId()));
    }
}
