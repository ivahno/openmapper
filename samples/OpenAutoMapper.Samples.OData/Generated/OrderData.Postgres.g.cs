// STAND-IN: replaced by generator output at integration.
// What the PostgreSQL generator emits for the developer's [Sql] declarations; at integration they replace the methods
// below (in a Data/*.Postgres.cs file) and the generator writes the bodies, e.g.
//
//     [Sql("""
//         SELECT o.id, o.number, o.total, o.status, o.tags, o.created_at, o.due_date, o.delivery_time, o.shipped_at,
//                o.is_gift, o.weight, o.rating, o.external_id, o.channel, o.customer_id,
//                c.name AS customer_name, c.country AS customer_country, o.note
//         FROM orders o JOIN customers c ON c.id = o.customer_id
//         WHERE o.tenant_id = @tenantId
//         """)]
//     public static partial SqlSource<OrderDto> Orders(PostgresSession session, int tenantId);
//
// Each column is bound to a member with PostgreSQL's type name (format_type, no modifiers) and nullability, as
// `oam sql prepare` describes it; base parameters are unnamed NpgsqlParameter<T>.

using Npgsql;
using OpenAutoMapper.Sql;
using OpenAutoMapper.Sql.Composition;
using OpenAutoMapper.Sql.Postgres;

namespace OpenAutoMapper.Samples.OData.Data;

public static partial class OrderData
{
    private static readonly SqlSourceDescription _pgOrders = new(
        "OpenAutoMapper.Samples.OData.Data.OrderData.Orders",
        new SqlTemplate(
            ["""
            SELECT o.id, o.number, o.total, o.status, o.tags, o.created_at, o.due_date, o.delivery_time, o.shipped_at,
                   o.is_gift, o.weight, o.rating, o.external_id, o.channel, o.customer_id,
                   c.name AS customer_name, c.country AS customer_country, o.note
            FROM orders o
            JOIN customers c ON c.id = o.customer_id
            WHERE o.tenant_id = 
            """, ""],
            [0]),
        [
            new SqlColumn("Id", "id", "integer", false),
            new SqlColumn("Number", "number", "character varying", false),
            new SqlColumn("Total", "total", "numeric", false),
            new SqlColumn("Status", "status", "integer", false),
            new SqlColumn("Tags", "tags", "smallint", false),
            new SqlColumn("CreatedAt", "created_at", "timestamp with time zone", false),
            new SqlColumn("DueDate", "due_date", "date", false),
            new SqlColumn("DeliveryTime", "delivery_time", "time without time zone", true),
            new SqlColumn("ShippedAt", "shipped_at", "timestamp without time zone", true),
            new SqlColumn("IsGift", "is_gift", "boolean", true),
            new SqlColumn("Weight", "weight", "double precision", true),
            new SqlColumn("Rating", "rating", "real", true),
            new SqlColumn("ExternalId", "external_id", "uuid", false),
            new SqlColumn("Channel", "channel", "smallint", false),
            new SqlColumn("CustomerId", "customer_id", "integer", false),
            new SqlColumn("CustomerName", "customer_name", "character varying", false),
            new SqlColumn("CustomerCountry", "customer_country", "character varying", true),
            new SqlColumn("Note", "note", "character varying", true),
        ],
        parameterCount: 1);

    private static readonly SqlSourceDescription _pgLines = new(
        "OpenAutoMapper.Samples.OData.Data.OrderData.Lines",
        new SqlTemplate(["SELECT l.id, l.order_id, l.product, l.quantity, l.unit_price, l.product_id, l.discount FROM order_lines l WHERE l.tenant_id = ", ""], [0]),
        [
            new SqlColumn("Id", "id", "integer", false),
            new SqlColumn("OrderId", "order_id", "integer", false),
            new SqlColumn("Product", "product", "character varying", false),
            new SqlColumn("Quantity", "quantity", "integer", false),
            new SqlColumn("UnitPrice", "unit_price", "numeric", false),
            new SqlColumn("ProductId", "product_id", "bigint", false),
            new SqlColumn("Discount", "discount", "smallint", false),
        ],
        parameterCount: 1);

    public static SqlSource<OrderDto> Orders(PostgresSession session, int tenantId) =>
        new(session, PostgresDialect.Instance, _pgOrders, [new SqlParam("tenantId", () => new NpgsqlParameter<int> { TypedValue = tenantId })]);

    public static SqlSource<OrderLineDto> Lines(PostgresSession session, int tenantId) =>
        new(session, PostgresDialect.Instance, _pgLines, [new SqlParam("tenantId", () => new NpgsqlParameter<int> { TypedValue = tenantId })]);
}
