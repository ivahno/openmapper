# OpenAutoMapper.OData

OData over view models, native: `$select`, `$filter`, `$orderby`, `$expand`, `$apply` (group by, aggregate), `$top`,
`$skip`, `$count`, server-driven paging and `$metadata`. Each request becomes parameterized SQL composed around a base
query you write with [OpenAutoMapper.Sql](https://www.nuget.org/packages/OpenAutoMapper.Sql), which the build checks.
The code that reads rows and writes JSON is generated, so nothing is reflected or compiled at runtime and an app
publishes with Native AOT.

This package holds `[ODataEntity]` and its source generator, the query parser, the SQL composer, and the JSON and
`$metadata` writers. It references no database driver and no ASP.NET Core. To serve HTTP, install
[OpenAutoMapper.OData.AspNetCore](https://www.nuget.org/packages/OpenAutoMapper.OData.AspNetCore), which brings this
package, plus a SQL provider:

```sh
dotnet add package OpenAutoMapper.OData.AspNetCore
dotnet add package OpenAutoMapper.Sql.Postgres        # or OpenAutoMapper.Sql.SqlServer
```

```csharp
using System.ComponentModel.DataAnnotations.Schema;
using OpenAutoMapper.OData;
using OpenAutoMapper.Sql;
using OpenAutoMapper.Sql.Postgres;

[ODataEntity]
public sealed partial record OrderDto
{
    public int Id { get; init; }                // the key: [Key], or the member named Id
    public string Number { get; init; } = "";
    public decimal Total { get; init; }
    public int CustomerId { get; init; }

    [ForeignKey(nameof(CustomerId))]            // also the convention for a navigation named Customer
    public CustomerDto? Customer { get; init; }
}

[ODataEntity]
public sealed partial record CustomerDto
{
    public int Id { get; init; }
    public string Name { get; init; } = "";
}

public static partial class OrderData
{
    // The base query: OData composes $filter, $orderby and paging around it; the tenant filter always applies.
    [Sql("SELECT o.id, o.number, o.total, o.customer_id FROM orders o WHERE o.tenant_id = @tenantId")]
    public static partial SqlSource<OrderDto> Orders(PostgresSession session, int tenantId);
}
```

Without HTTP, `ODataQuery.Parse<OrderDto>("$filter=Total gt 100&$top=10").ApplyTo(OrderData.Orders(session, tenant))
.ToListAsync()` materializes a page of view models. The generator reports mistakes in `[ODataEntity]` types as errors
OMODATA001–OMODATA009.

- Guide: https://ivahno.github.io/openmapper/odata.html
- Diagnostics: https://ivahno.github.io/openmapper/diagnostics.html
