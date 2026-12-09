// STAND-IN: replaced by generator output at integration.
// The [Sql] declaration it replaces: customers that have an order in the tenant.
//     [Sql("SELECT c.id, c.name, c.country FROM dbo.customers c WHERE EXISTS (SELECT 1 FROM dbo.orders o WHERE o.customer_id = c.id AND o.tenant_id = @tenantId)")]
//     public static partial SqlSource<CustomerDto> Customers(SqlServerSession session, int tenantId);

using OpenAutoMapper.Sql;
using OpenAutoMapper.Sql.Composition;
using OpenAutoMapper.Sql.SqlServer;

namespace OpenAutoMapper.Samples.OData.Data;

public static partial class CustomerData
{
    private static readonly SqlSourceDescription _msCustomers = new(
        "OpenAutoMapper.Samples.OData.Data.CustomerData.Customers",
        new SqlTemplate(["SELECT c.id, c.name, c.country FROM dbo.customers c WHERE EXISTS (SELECT 1 FROM dbo.orders o WHERE o.customer_id = c.id AND o.tenant_id = ", ")"], [0]),
        [
            new SqlColumn("Id", "id", "int", false),
            new SqlColumn("Name", "name", "nvarchar(100)", false),
            new SqlColumn("Country", "country", "nvarchar(2)", true),
        ],
        parameterCount: 1);

    public static SqlSource<CustomerDto> Customers(SqlServerSession session, int tenantId) =>
        new(session, SqlServerDialect.Instance, _msCustomers, [new SqlParam("tenantId", () => SqlServerParameters.Int("@tenantId", tenantId))]);
}
