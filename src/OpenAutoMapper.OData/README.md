# OpenAutoMapper.OData

OData over view models on ASP.NET Core minimal APIs, native: `$select`, `$filter`, `$orderby`, `$expand`, `$apply`
(group by, aggregate), `$top`, `$skip`, `$count`, server-driven paging and `$metadata`. Each request becomes
parameterized SQL composed around a base query you write with
[OpenAutoMapper.Sql](https://www.nuget.org/packages/OpenAutoMapper.Sql), which the build checks. The code that writes
rows as JSON is generated, so nothing is reflected or compiled at runtime and an app publishes with Native AOT.

This one package holds `[ODataEntity]` and its source generator, the query parser, the SQL composer, the JSON and
`$metadata` writers, and the hosting: `MapODataService` and `MapEntitySet` (no MVC, no reflection). Add a SQL provider
for the base queries:

```sh
dotnet add package OpenAutoMapper.OData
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

public static partial class ShopData
{
    // The base queries: OData composes $filter, $orderby and paging around them; the tenant filter always applies.
    // Every OData member of the view model needs a column (OMSQL011).
    [Sql("SELECT o.id, o.number, o.total, o.customer_id FROM orders o WHERE o.tenant_id = @tenantId")]
    public static partial SqlSource<OrderDto> Orders(PostgresSession session, int tenantId);

    [Sql("SELECT c.id, c.name FROM customers c WHERE c.tenant_id = @tenantId")]
    public static partial SqlSource<CustomerDto> Customers(PostgresSession session, int tenantId);
}
```

```csharp
using Npgsql;
using OpenAutoMapper.Sql.Postgres;

var builder = WebApplication.CreateSlimBuilder(args);

// A request takes one PostgresSession from its services: register one per request, over a pooled data source.
// The connection starts closed; OData opens it for the request.
builder.Services.AddSingleton(new NpgsqlSlimDataSourceBuilder(builder.Configuration.GetConnectionString("shop")!).Build());
builder.Services.AddScoped(sp => sp.GetRequiredService<NpgsqlDataSource>().CreateConnection());
builder.Services.AddScoped(sp => new PostgresSession(sp.GetRequiredService<NpgsqlConnection>(), commandTimeout: 30));

var app = builder.Build();

var odata = app.MapODataService<PostgresSession>("/odata");   // the service document and /odata/$metadata
odata.MapEntitySet("Orders", (session, user) => ShopData.Orders(session, user.TenantId()));
odata.MapEntitySet("Customers", (session, user) => ShopData.Customers(session, user.TenantId()));

app.Run();
```

`user.TenantId()` is your own helper, not part of the library: it reads the tenant from the authenticated user's claims
and throws `ODataException(400, "MissingTenant", …)` when there is none (the guide shows one).

`GET /odata/Orders?$filter=Total gt 100&$orderby=Total desc&$top=10&$count=true` then runs one parameterized query
around `ShopData.Orders`. `$expand=Customer` reads the entity set mapped for the navigation's type, so its tenant filter
applies too. `MapODataService` also takes the service's `ODataLimits` and its public URL. Under Native AOT, an app on
PostgreSQL publishes with no trim or AOT warning; an app on SQL Server carries Microsoft.Data.SqlClient's own warnings.
The generator reports mistakes in `[ODataEntity]` types as errors (OMODATA001–OMODATA010).

- Guide: https://ivahno.github.io/openmapper/odata.html
- Diagnostics: https://ivahno.github.io/openmapper/diagnostics.html
