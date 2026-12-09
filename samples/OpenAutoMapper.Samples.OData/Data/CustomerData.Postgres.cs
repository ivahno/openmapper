using OpenAutoMapper.Sql;
using OpenAutoMapper.Sql.Postgres;

namespace OpenAutoMapper.Samples.OData.Data;

public static partial class CustomerData
{
    /// <summary>The customers that have an order in the tenant.</summary>
    [Sql("SELECT c.id, c.name, c.country FROM customers c WHERE EXISTS (SELECT 1 FROM orders o WHERE o.customer_id = c.id AND o.tenant_id = @tenantId)")]
    public static partial SqlSource<CustomerDto> Customers(PostgresSession session, int tenantId);
}
