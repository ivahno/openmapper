using OpenAutoMapper.OData;
using OpenAutoMapper.Samples.OData.Data;
using OpenAutoMapper.Sql.SqlServer;

namespace OpenAutoMapper.Samples.OData.Endpoints;

// The same entity sets over SQL Server (only the session type differs).
public static partial class ODataEndpoints
{
    public static void MapSqlServer(ODataServiceBuilder odata)
    {
        odata.MapEntitySet<OrderDto, SqlServerSession>("Orders", (q, s, user) =>
        {
            var tenant = user.TenantId();
            return q.ApplyTo(OrderData.Orders(s, tenant))
                    .Expand(o => o.Lines, OrderData.Lines(s, tenant), o => o.Id, l => l.OrderId);
        });
        odata.MapEntitySet<OrderLineDto, SqlServerSession>("OrderLines", (q, s, user) => q.ApplyTo(OrderData.Lines(s, user.TenantId())));
    }
}
