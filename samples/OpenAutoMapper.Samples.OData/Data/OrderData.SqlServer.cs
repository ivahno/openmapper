using OpenAutoMapper.Sql;
using OpenAutoMapper.Sql.SqlServer;

namespace OpenAutoMapper.Samples.OData.Data;

// The same base queries over SQL Server (dbo. tables). The SQL Server generator parses them and checks them against the
// table metadata in SqlMetadata.SqlServer.cs (oam sql scaffold).
public static partial class OrderData
{
    [Sql("""
        SELECT o.id, o.number, o.total, o.status, o.tags, o.created_at, o.due_date, o.delivery_time, o.shipped_at,
               o.is_gift, o.weight, o.rating, o.external_id, o.channel, o.priority, o.customer_id,
               c.name AS customer_name, c.country AS customer_country, o.note
        FROM dbo.orders o JOIN dbo.customers c ON c.id = o.customer_id
        WHERE o.tenant_id = @tenantId
        """)]
    public static partial SqlSource<OrderDto> Orders(SqlServerSession session, int tenantId);

    [Sql("SELECT l.id, l.order_id, l.product, l.quantity, l.unit_price, l.product_id, l.discount, l.quantity * l.unit_price AS line_total FROM dbo.order_lines l WHERE l.tenant_id = @tenantId")]
    public static partial SqlSource<OrderLineDto> Lines(SqlServerSession session, int tenantId);
}
