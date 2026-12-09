using OpenAutoMapper.OData;
using OpenAutoMapper.Samples.OData.Data;
using OpenAutoMapper.Sql.Postgres;

namespace OpenAutoMapper.Samples.OData.Endpoints;

// What a developer writes (PLAN-odata.md §4): per entity set, the request composed around a base query; the child
// source of each navigation declared with its keys (used only when $expand or any/all names it).
public static partial class ODataEndpoints
{
    public static void MapPostgres(ODataServiceBuilder odata)
    {
        odata.MapEntitySet<OrderDto, PostgresSession>("Orders", (q, s, user) =>
        {
            var tenant = user.TenantId();
            return q.ApplyTo(OrderData.Orders(s, tenant))
                    .Expand(o => o.Lines, OrderData.Lines(s, tenant), o => o.Id, l => l.OrderId);
        });
        odata.MapEntitySet<OrderLineDto, PostgresSession>("OrderLines", (q, s, user) => q.ApplyTo(OrderData.Lines(s, user.TenantId())));
    }
}
