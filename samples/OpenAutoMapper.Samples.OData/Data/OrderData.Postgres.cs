using OpenAutoMapper.Sql;
using OpenAutoMapper.Sql.Postgres;

namespace OpenAutoMapper.Samples.OData.Data;

// What a developer writes (ADR 0004 D3): the base query of each entity set, with its mandatory filter (the tenant) as an
// ordinary parameter. The PostgreSQL generator checks the columns against SqlDescriptions.cs (oam sql prepare) and writes
// the methods; OData composes $filter, $orderby, paging and $expand around them.
public static partial class OrderData
{
    [Sql("""
        SELECT o.id, o.number, o.total, o.status, o.tags, o.created_at, o.due_date, o.delivery_time, o.shipped_at,
               o.is_gift, o.weight, o.rating, o.external_id, o.channel, o.priority, o.customer_id,
               c.name AS customer_name, c.country AS customer_country, o.note
        FROM orders o JOIN customers c ON c.id = o.customer_id
        WHERE o.tenant_id = @tenantId
        """)]
    public static partial SqlSource<OrderDto> Orders(PostgresSession session, int tenantId);

    [Sql("SELECT l.id, l.order_id, l.product, l.quantity, l.unit_price, l.product_id, l.discount, l.quantity * l.unit_price AS line_total FROM order_lines l WHERE l.tenant_id = @tenantId")]
    public static partial SqlSource<OrderLineDto> Lines(PostgresSession session, int tenantId);
}
