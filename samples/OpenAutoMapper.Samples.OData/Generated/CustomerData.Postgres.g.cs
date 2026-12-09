// STAND-IN: replaced by generator output at integration.
// The [Sql] declaration it replaces: customers that have an order in the tenant.
//     [Sql("SELECT c.id, c.name, c.country FROM customers c WHERE EXISTS (SELECT 1 FROM orders o WHERE o.customer_id = c.id AND o.tenant_id = @tenantId)")]
//     public static partial SqlSource<CustomerDto> Customers(PostgresSession session, int tenantId);

using Npgsql;
using OpenAutoMapper.Sql;
using OpenAutoMapper.Sql.Composition;
using OpenAutoMapper.Sql.Postgres;

namespace OpenAutoMapper.Samples.OData.Data;

public static partial class CustomerData
{
    private static readonly SqlSourceDescription _pgCustomers = new(
        "OpenAutoMapper.Samples.OData.Data.CustomerData.Customers",
        new SqlTemplate(["SELECT c.id, c.name, c.country FROM customers c WHERE EXISTS (SELECT 1 FROM orders o WHERE o.customer_id = c.id AND o.tenant_id = ", ")"], [0]),
        [
            new SqlColumn("Id", "id", "integer", false),
            new SqlColumn("Name", "name", "character varying", false),
            new SqlColumn("Country", "country", "character varying", true),
        ],
        parameterCount: 1);

    public static SqlSource<CustomerDto> Customers(PostgresSession session, int tenantId) =>
        new(session, PostgresDialect.Instance, _pgCustomers, [new SqlParam("tenantId", () => new NpgsqlParameter<int> { TypedValue = tenantId })]);
}
