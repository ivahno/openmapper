using Npgsql;
using OpenAutoMapper.Samples.OData.Data;
using OpenAutoMapper.Sql.Postgres;

namespace OpenAutoMapper.Samples.OData.Endpoints;

// What a developer writes: one session per request, and an entity set per view model over its base query. A navigation
// reads the entity set of its target type (an order's Lines read OrderLines), so the tenant filter is in every query.
public static partial class ODataService
{
    public static void AddPostgresSessions(this IServiceCollection services, string connectionString)
    {
        // Slim builder: the basic types need no Enable* call. The connection starts closed: OData opens it per request.
        services.AddSingleton(new NpgsqlSlimDataSourceBuilder(connectionString).Build());
        services.AddScoped(static sp => sp.GetRequiredService<NpgsqlDataSource>().CreateConnection());
        services.AddScoped(static sp => new PostgresSession(sp.GetRequiredService<NpgsqlConnection>(), commandTimeout: 30));
    }

    public static void MapPostgres(this IEndpointRouteBuilder app, Uri? serviceRoot)
    {
        var odata = app.MapODataService<PostgresSession>("/odata", serviceRoot: serviceRoot);
        odata.MapEntitySet("Orders", (s, user) => OrderData.Orders(s, user.TenantId()));
        odata.MapEntitySet("OrderLines", (s, user) => OrderData.Lines(s, user.TenantId()));
        odata.MapEntitySet("Customers", (s, user) => CustomerData.Customers(s, user.TenantId()));
        odata.MapEntitySet("Products", (s, _) => ProductData.Products(s));
        app.MapRows<PostgresSession>((s, user) => OrderData.Orders(s, user.TenantId()));
    }
}
