// STAND-IN: replaced by generator output at integration.
// What the PostgreSQL generator emits for these [Sql] declarations (at integration they replace the methods below in a
// developer-written Data/OrderData.Postgres.cs; the generator writes the bodies):
//
//     [Sql("""
//         SELECT o.id, o.number, o.total, o.status, o.created_at,
//                c.name AS customer_name, c.country AS customer_country, o.note
//         FROM orders o
//         JOIN customers c ON c.id = o.customer_id
//         WHERE o.tenant_id = @tenantId
//         """)]
//     public static partial SqlSource<OrderDto> Orders(PostgresSession session, int tenantId);
//
//     [Sql("SELECT l.id, l.order_id, l.product, l.quantity, l.unit_price FROM order_lines l WHERE l.tenant_id = @tenantId")]
//     public static partial SqlSource<OrderLineDto> Lines(PostgresSession session, int tenantId);
//
// The SQL cut at its parameters, each column bound to a member with PostgreSQL's type name (format_type, no modifiers)
// and nullability, as `oam sql prepare` describes them; base parameters as unnamed NpgsqlParameter<T>.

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
            SELECT o.id, o.number, o.total, o.status, o.created_at,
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
            new SqlColumn("CreatedAt", "created_at", "timestamp with time zone", false),
            new SqlColumn("CustomerName", "customer_name", "character varying", false),
            new SqlColumn("CustomerCountry", "customer_country", "character varying", true),
            new SqlColumn("Note", "note", "character varying", true),
        ],
        parameterCount: 1);

    private static readonly SqlSourceDescription _pgLines = new(
        "OpenAutoMapper.Samples.OData.Data.OrderData.Lines",
        new SqlTemplate(["SELECT l.id, l.order_id, l.product, l.quantity, l.unit_price FROM order_lines l WHERE l.tenant_id = ", ""], [0]),
        [
            new SqlColumn("Id", "id", "integer", false),
            new SqlColumn("OrderId", "order_id", "integer", false),
            new SqlColumn("Product", "product", "character varying", false),
            new SqlColumn("Quantity", "quantity", "integer", false),
            new SqlColumn("UnitPrice", "unit_price", "numeric", false),
        ],
        parameterCount: 1);

    public static SqlSource<OrderDto> Orders(PostgresSession session, int tenantId) =>
        new(session, PostgresDialect.Instance, _pgOrders, [new SqlParam("tenantId", () => new NpgsqlParameter<int> { TypedValue = tenantId })]);

    public static SqlSource<OrderLineDto> Lines(PostgresSession session, int tenantId) =>
        new(session, PostgresDialect.Instance, _pgLines, [new SqlParam("tenantId", () => new NpgsqlParameter<int> { TypedValue = tenantId })]);
}
