using OpenAutoMapper.OData;
using OpenAutoMapper.Samples.OData.Data;
using OpenAutoMapper.Sql.SqlServer;

namespace OpenAutoMapper.Samples.OData.Endpoints;

public static partial class RowsEndpoints
{
    private static partial Task<List<OrderDto>> ReadSqlServerAsync(HttpContext ctx, ODataQuery<OrderDto> q) =>
        q.ApplyTo(OrderData.Orders(ctx.RequestServices.GetRequiredService<SqlServerSession>(), ctx.User.TenantId())).ToListAsync(ctx.RequestAborted);
}
