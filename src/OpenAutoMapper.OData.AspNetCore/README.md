# OpenAutoMapper.OData.AspNetCore

ASP.NET Core minimal-API hosting for [OpenAutoMapper.OData](https://www.nuget.org/packages/OpenAutoMapper.OData):
native OData over view models, published with Native AOT. `MapODataService` serves the service document and
`$metadata`; `MapEntitySet` serves a collection, `/$count` and lookup by key, with OData errors, `@odata.nextLink`
paging and cancellation from the request. No MVC and no reflection.

Installing this package brings OpenAutoMapper.OData and its source generator. Add a SQL provider for the base queries:

```sh
dotnet add package OpenAutoMapper.OData.AspNetCore
dotnet add package OpenAutoMapper.Sql.Postgres        # or OpenAutoMapper.Sql.SqlServer
```

```csharp
var odata = app.MapODataService<PostgresSession>("/odata");   // the service document and /odata/$metadata
odata.MapEntitySet("Orders", (session, user) => OrderData.Orders(session, user.TenantId()));
odata.MapEntitySet("OrderLines", (session, user) => OrderData.Lines(session, user.TenantId()));
```

`GET /odata/Orders?$filter=Total gt 100&$orderby=Total desc&$top=10&$count=true` then runs one parameterized query
around `OrderData.Orders`, a `[Sql]` method that returns `SqlSource<OrderDto>`. `$expand=Lines` and `Lines/any(…)`
read the entity set mapped for the navigation's type, so its tenant filter applies too. `MapODataService` also takes
the service's `ODataLimits` and its public URL. Under Native AOT, an app on PostgreSQL publishes with no trim or AOT
warning; an app on SQL Server carries Microsoft.Data.SqlClient's own warnings.

Guide: https://ivahno.github.io/openmapper/odata.html
