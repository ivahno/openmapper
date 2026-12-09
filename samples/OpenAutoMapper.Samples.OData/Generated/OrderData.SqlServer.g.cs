// STAND-IN: replaced by generator output at integration.
// What the SQL Server generator emits for the [Sql] declarations of OrderData over SqlServerSession (the same SQL as
// OrderData.Postgres.g.cs with dbo. tables): store types from the scaffolded table metadata it binds against, base
// parameters created as the [Sql] method would (the dialect renames them).

using OpenAutoMapper.Sql;
using OpenAutoMapper.Sql.Composition;
using OpenAutoMapper.Sql.SqlServer;

namespace OpenAutoMapper.Samples.OData.Data;

public static partial class OrderData
{
    private static readonly SqlSourceDescription _msOrders = new(
        "OpenAutoMapper.Samples.OData.Data.OrderData.Orders",
        new SqlTemplate(
            ["""
            SELECT o.id, o.number, o.total, o.status, o.created_at,
                   c.name AS customer_name, c.country AS customer_country, o.note
            FROM dbo.orders o
            JOIN dbo.customers c ON c.id = o.customer_id
            WHERE o.tenant_id = 
            """, ""],
            [0]),
        [
            new SqlColumn("Id", "id", "int", false),
            new SqlColumn("Number", "number", "varchar(20)", false),
            new SqlColumn("Total", "total", "decimal(12,2)", false),
            new SqlColumn("Status", "status", "int", false),
            new SqlColumn("CreatedAt", "created_at", "datetimeoffset(7)", false),
            new SqlColumn("CustomerName", "customer_name", "nvarchar(100)", false),
            new SqlColumn("CustomerCountry", "customer_country", "nvarchar(2)", true),
            new SqlColumn("Note", "note", "nvarchar(200)", true),
        ],
        parameterCount: 1);

    private static readonly SqlSourceDescription _msLines = new(
        "OpenAutoMapper.Samples.OData.Data.OrderData.Lines",
        new SqlTemplate(["SELECT l.id, l.order_id, l.product, l.quantity, l.unit_price FROM dbo.order_lines l WHERE l.tenant_id = ", ""], [0]),
        [
            new SqlColumn("Id", "id", "int", false),
            new SqlColumn("OrderId", "order_id", "int", false),
            new SqlColumn("Product", "product", "nvarchar(100)", false),
            new SqlColumn("Quantity", "quantity", "int", false),
            new SqlColumn("UnitPrice", "unit_price", "decimal(10,2)", false),
        ],
        parameterCount: 1);

    public static SqlSource<OrderDto> Orders(SqlServerSession session, int tenantId) =>
        new(session, SqlServerDialect.Instance, _msOrders, [new SqlParam("tenantId", () => SqlServerParameters.Int("@tenantId", tenantId))]);

    public static SqlSource<OrderLineDto> Lines(SqlServerSession session, int tenantId) =>
        new(session, SqlServerDialect.Instance, _msLines, [new SqlParam("tenantId", () => SqlServerParameters.Int("@tenantId", tenantId))]);
}
