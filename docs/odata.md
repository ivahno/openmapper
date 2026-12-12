---
layout: default
title: OData
nav_order: 12
---

# OData

`OpenAutoMapper.OData` serves OData queries over your view models: `$select`, `$filter`, `$orderby`, `$expand`,
`$apply` (group by and aggregate), `$top`, `$skip`, `$count`, server-driven paging and `$metadata`, so that grids,
generic OData clients and your own front end can query an API without an endpoint per query.

It is native. Each request becomes one batch of parameterized SQL, composed around a base query that you write
with [`[Sql]`](sql.md) and that the build checks against the database. The code that reads rows and writes JSON is
generated at build time. Nothing is reflected or compiled at runtime, so a minimal API that uses it publishes with
Native AOT.

Why not Microsoft.AspNetCore.OData? It applies a query as LINQ built at runtime over an `IQueryable`, and EF Core can't
run such queries under Native AOT. Microsoft's page on Native AOT support in ASP.NET Core lists MVC and OData as not
supported. This library takes the other route: everything a request can name is a member of a view model, which the
generator knows at build time, so the request is data that generated code interprets.

One package, `OpenAutoMapper.OData`, holds `[ODataEntity]` and its generator, the query parser, the SQL composer, the
JSON and `$metadata` writers, and the hosting (`MapODataService`, `MapEntitySet`; ASP.NET Core is a framework
reference). It references no database driver: you also need a SQL provider, `OpenAutoMapper.Sql.Postgres` or
`OpenAutoMapper.Sql.SqlServer`.

## Requirements

- .NET SDK 10.0.100 or later to build. Projects can target net8.0, net10.0 or net11.0.
- ASP.NET Core minimal APIs. Controllers aren't supported.
- SQL Server: `InvariantGlobalization=false`, as for any SQL Server project (see [SQL Mapping](sql.md#requirements)).

## Install

```sh
dotnet add package OpenAutoMapper.OData
dotnet add package OpenAutoMapper.Sql.Postgres        # or OpenAutoMapper.Sql.SqlServer
dotnet tool install -g OpenAutoMapper.Cli             # oam: describes PostgreSQL queries, scaffolds SQL Server metadata
```

Start from an ASP.NET Core minimal API published with Native AOT, e.g. `dotnet new webapiaot -n Shop` (it sets
`<PublishAot>true</PublishAot>`). With SQL Server, also set `<InvariantGlobalization>false</InvariantGlobalization>`:
SqlClient needs culture data. The connection string the walk-through reads (`GetConnectionString("shop")`) goes in
`appsettings.json`:

```json
{ "ConnectionStrings": { "shop": "Host=localhost;Database=shop;Username=app;Password=…" } }
```

To pin the tool's version in the repository instead, install it as a local tool: `dotnet new tool-manifest` (once),
then `dotnet tool install --local OpenAutoMapper.Cli`, and run it as `dotnet oam …` (`dotnet tool restore` on another
machine).

## Walk-through

The example serves orders and their lines, per tenant, from PostgreSQL. The SQL Server variant differs only where
shown. The complete, runnable version is the [sample](#sample).

### 1. The view model

The view model is the OData contract. Mark it `[ODataEntity]` and make it `partial`: the OData generator implements
`IODataEntity<T>` on it (the member table and a JSON writer for the selected members; `$metadata` is composed from the
member table).

```csharp
using OpenAutoMapper.OData;

namespace Shop;

[ODataEntity]
public sealed partial record OrderDto
{
    public int Id { get; init; }
    public string Number { get; init; } = "";
    public decimal Total { get; init; }
    public OrderStatus Status { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public int CustomerId { get; init; }
    public string? Note { get; init; }

    // Navigations: written only when the request expands them.
    public CustomerDto? Customer { get; init; }           // joins on CustomerId here, by convention
    public List<OrderLineDto> Lines { get; init; } = [];   // joins on OrderLineDto.OrderId, by convention
}

[ODataEntity]
public sealed partial record OrderLineDto
{
    public int Id { get; init; }
    public int OrderId { get; init; }
    public string Product { get; init; } = "";
    public int Quantity { get; init; }
}

[ODataEntity]
public sealed partial record CustomerDto
{
    public int Id { get; init; }
    public string Name { get; init; } = "";
}

public enum OrderStatus { New, Paid, Shipped, Cancelled }
```

- **Members.** Every public instance property with a public getter is an OData property, in declaration order (base
  types first), computed ones (`public string Display => …`) included. Its name is its `[JsonPropertyName]`, else the
  C# name, or the C# name in lower camel case under the naming policy (below). `[ODataIgnore]` or `[JsonIgnore]` leaves
  a member out. The same rule tells the SQL generators which columns the base query must return (step 2).
- **Lower camel case.** `[assembly: ODataNaming(ODataNamingPolicy.CamelCase)]` names every member and navigation of the
  assembly's view models in lower camel case (`CustomerName` is `customerName`), in payloads, `$metadata`, query
  options and the columns of a query without HTTP; `[ODataEntity(Naming = ODataNamingPolicy.CamelCase)]` (or
  `AsDeclared`) sets it for one type and wins over the assembly's; a `[JsonPropertyName]` wins over both. Type and enum
  names keep their C# spelling. The names are those Microsoft.OData.ModelBuilder's `EnableLowerCamelCase()` gives, so a
  service that replaces one built with it keeps its names: `HTTPStatus` is `httpStatus`, `ID` is `id`, `OrderID` is
  `orderID`, `MyURL` is `myurl`, `B2BOrder` is `b2bOrder`. System.Text.Json's `JsonNamingPolicy.CamelCase` agrees
  except on a name that starts with an upper-case letter whose second character isn't upper case and is followed by two
  upper-case ones, or by one that ends the name (it writes `myURL`, `b2BOrder`, `a_B`); put a
  `[JsonPropertyName]` on such a member to choose. Two members the policy gives one name (`URL` and `Url`) are error
  OMODATA005.
- **Types.** `bool`, `byte`, `short`, `int`, `long`, `float`, `double`, `decimal`, `string`, `Guid`, `DateTime`,
  `DateTimeOffset`, `DateOnly`, `TimeOnly`, enums over `byte`, `short`, `int` or `long` (stored as their numbers), and
  their nullable forms. Any other type is error OMODATA004: there are no complex (nested) types.
- **Key.** The member marked `[Key]`, else the one named `Id`. It can't be nullable. Lookup by key (`Orders(5)`) and
  navigations need a key of one member.
- **Navigations.** A member typed as another `[ODataEntity]`, or as `List<T>`, `IReadOnlyList<T>`, `IList<T>`,
  `ICollection<T>`, `IEnumerable<T>` or `T[]` of one, is a navigation. It is absent from the payload unless the request
  expands it. Its rows come from the entity set mapped for its target type (step 4), joined on a foreign key that the
  view model declares:
  - a single-valued navigation `X` joins the target's key with a member of this type, `XId` by convention;
  - a collection joins this type's key with a member of the target: by convention, this type's name without a `Dto`,
    `ViewModel` or `Model` suffix, plus `Id` (`OrderDto.Lines` joins on `OrderLineDto.OrderId`);
  - for any other name, put `[ForeignKey]` (`System.ComponentModel.DataAnnotations.Schema`) on the navigation:
    `[ForeignKey(nameof(ProductId))] public ProductDto? ProductDetails { get; init; }`, or, on a collection,
    `[ForeignKey(nameof(OrderLineDto.OrderId))]`.

  The build checks that the foreign key is an OData member, and that it and the key it joins are both integers, both
  strings or both Guids (error OMODATA009). `[ODataIgnore]` leaves a navigation out.
- **Never constructed.** OData writes each row as JSON straight from the database reader, so a view model needs no
  particular constructor or setters: records, positional records and classes work alike.
- **Names in `$metadata`.** The entity type's name is the C# type name (`OrderDto`, suffix included) and its namespace
  the C# namespace (`Default` for the global namespace). Two types that would take one OData name (nested types of
  the same name in one namespace, say) are error OMODATA010.

The generated members implement the interface explicitly, so the view model gains no public member.

### 2. The base query

The base query is a `[Sql]` method that returns `SqlSource<T>`. It runs nothing: it describes the SQL, and OData
wraps it as `SELECT … FROM (<base>) AS q WHERE … ORDER BY …`. Put the mandatory filters in it, such as the tenant, as
ordinary parameters: every request composes around them and can only narrow the result.

```csharp
using OpenAutoMapper.Sql;
using OpenAutoMapper.Sql.Postgres;

namespace Shop.Data;

public static partial class OrderData
{
    [Sql("""
        SELECT o.id, o.number, o.total, o.status, o.created_at, o.customer_id, o.note
        FROM orders o
        WHERE o.tenant_id = @tenantId
        """)]
    public static partial SqlSource<OrderDto> Orders(PostgresSession session, int tenantId);

    [Sql("SELECT l.id, l.order_id, l.product, l.quantity FROM order_lines l WHERE l.tenant_id = @tenantId")]
    public static partial SqlSource<OrderLineDto> Lines(PostgresSession session, int tenantId);

    [Sql("SELECT c.id, c.name FROM customers c WHERE c.tenant_id = @tenantId")]
    public static partial SqlSource<CustomerDto> Customers(PostgresSession session, int tenantId);
}
```

On SQL Server, write the same SQL over `dbo.` tables and take a `SqlServerSession`
(`using OpenAutoMapper.Sql.SqlServer;`).

The rules (details in [SQL Mapping](sql.md#base-queries-for-odata-sqlsourcet)):

- The method is synchronous. It takes the provider's session type (not `ISqlSession`), then the SQL's parameters, and
  no `CancellationToken`.
- The SQL is a single `SELECT` (OMSQL023). Its top level has no `ORDER BY`, no paging (`TOP`, `LIMIT`,
  `OFFSET`/`FETCH`) and no `INTO` (OMSQL024). Subqueries and CTEs may use them.
- Every column has a unique, explicit name (OMSQL008, OMSQL009, OMSQL019).
- Columns meet members by name, ignoring case and underscores: `customer_name` fills `CustomerName`. Every OData
  member needs a column (OMSQL010, OMSQL011, OMSQL012), a computed one too: the database computes it, so clients can
  filter and sort on it (`l.quantity * l.unit_price AS line_total` for `public decimal LineTotal => Quantity * UnitPrice;`).
  Leave a member out of OData with `[ODataIgnore]`; `[SqlIgnore]` doesn't apply here (OMSQL025). Navigations bind to
  no column.
- An enum member reads an integer column holding the enum's numbers. The column may be narrower or wider than the
  enum (an `int` enum in a `smallint` column): a filter sends a value at the column's width, and a member whose value
  the column can't hold (`Escalated = 40000` over a `smallint`) at a wider one, so it matches no row. This needs no extra conversions on
  `NpgsqlSlimDataSourceBuilder`.
- On SQL Server, top-level `WITH` (CTE) clauses are refused (OMSQL023) because SQL Server cannot nest a CTE in a derived
  table; rewrite it as a derived table (`FROM (SELECT …) AS x`), view, or inline table-valued function. PostgreSQL nests
  `WITH` as written.
- On SQL Server, the base is cut where the T-SQL parser ends its query, which is before a trailing `FOR SYSTEM_TIME` of
  a table without an alias; anything after the query other than whitespace, comments and `;` is OMSQL023. Give that
  table an alias (`FROM dbo.orders FOR SYSTEM_TIME ALL AS o`).

### 3. Let the build check the SQL

**PostgreSQL** describes each query without running it. `oam sql prepare` asks it and writes the answer into your
project as `SqlDescriptions.cs`. Commit that file. The build then checks every column against the view model:

```sh
export SHOP_PG='Host=localhost;Database=shop;Username=app;Password=...'
oam sql prepare --project . --connection-env SHOP_PG            # after changing a query or the schema
oam sql prepare --project . --connection-env SHOP_PG --check    # in CI: exit 1 when the file is out of date
```

Until a query is described, it builds with warning OMSQL021, and calling the method throws
`InvalidOperationException`, so its entity set answers 500. `prepare` doesn't report how the columns fit the view model
(OMSQL010–OMSQL012): build after it, and the build does. See [PostgreSQL](postgres.md).

**SQL Server** needs the table metadata, written by `oam sql scaffold`. The generator parses the SQL and binds it to
the metadata, so a changed query needs nothing more:

```sh
export SHOP_SQL='Server=localhost;Database=shop;Integrated Security=true;TrustServerCertificate=true'
oam sql scaffold --connection-env SHOP_SQL --metadata-only --output Data           # writes Data/SqlMetadata.cs
oam sql scaffold --connection-env SHOP_SQL --metadata-only --force --output Data   # after a migration
```

The column types decide the parameters a filter sends: `Sku eq 'x'` on a `varchar(20)` column sends a `varchar(20)`,
so the column's index is sought; on a column the generator can't type it sends `nvarchar(4000)`, which SQL Server
compares by converting the column. A column keeps its type through derived tables (`FROM (SELECT r.Sku FROM dbo.T AS
r) AS q`, at any depth) and through `UNION` branches whose types agree; a computed column (`a + b`) has none, a `CAST`
or `CONVERT` has its own. A base-query parameter compared with such a column is typed from it. A string or `DateTime`
member still without a type is warning OMSQL028; give it `[SqlStoreType("varchar(20)")]` to set the type its filters
send (`[property: SqlStoreType(…)]` on a positional record's parameter; a column the generator types keeps its own, and
the attribute is then a warning).

See [The oam Tool](cli.md).

### 4. The endpoints

```csharp
using Npgsql;
using OpenAutoMapper.Sql.Postgres;
using Shop.Data;

var builder = WebApplication.CreateSlimBuilder(args);

// One session per request over a pooled data source. The connection starts closed: OData opens it for the request.
builder.Services.AddSingleton(new NpgsqlSlimDataSourceBuilder(builder.Configuration.GetConnectionString("shop")!).Build());
builder.Services.AddScoped(sp => sp.GetRequiredService<NpgsqlDataSource>().CreateConnection());
builder.Services.AddScoped(sp => new PostgresSession(sp.GetRequiredService<NpgsqlConnection>(), commandTimeout: 30));

var app = builder.Build();
if (app.Environment.IsDevelopment())
{
    app.UseTenantHeader();   // development only: X-Tenant header -> tenant claim (your helper, step 5)
}

var odata = app.MapODataService<PostgresSession>("/odata");   // the service document and /odata/$metadata
odata.MapEntitySet("Orders", (session, user) => OrderData.Orders(session, user.TenantId()));   // TenantId(): your helper, step 5
odata.MapEntitySet("OrderLines", (session, user) => OrderData.Lines(session, user.TenantId()));
odata.MapEntitySet("Customers", (session, user) => OrderData.Customers(session, user.TenantId()));

app.Run();
```

`MapODataService<TSession>` maps a service whose requests each take one `TSession` from the request's services.
`MapEntitySet` takes the set's name and its base query for the request's session and `ClaimsPrincipal`; the view model
comes from the `SqlSource<T>` the lambda returns. Each entity set answers `GET /odata/Orders` (the collection),
`GET /odata/Orders/$count` (the number of matching rows, as `text/plain`; takes `$filter`) and `GET /odata/Orders(5)` or
`Orders(Id=5)` (one entity or 404; takes `$select` and `$expand`). The library sends the count, the expanded children
and the page in one round trip.

**A navigation reads the entity set of its target type.** `$expand=Lines` and `Lines/any(…)` read the base query of
`OrderLines`, built for the same request, session and user, at any depth: `Customers?$expand=Orders($expand=Lines)` works
as `Orders?$expand=Lines` does. So the filters of a set's base query, such as the tenant, apply wherever its rows appear.
Two rules make this unambiguous:

- **A service maps each view model once.** Mapping a type, or a name, a second time throws
  `InvalidOperationException` in `MapEntitySet`. For a second view of the same rows, declare another view model.
- **Every navigation leads to a mapped type.** When a navigation's target type has no entity set, the service throws
  `InvalidOperationException` naming the navigation when the application has started: the host logs it at Critical
  level as "An error occurred starting the application", and the service stops the application with exit code 1, so it
  fails fast instead of answering every request 500. Map the target type, or mark the navigation `[ODataIgnore]`.
  (A host that never starts gets the error when ASP.NET Core builds the endpoints. With authorization configured,
  ASP.NET Core builds them during startup, so the same message is logged as "Application startup exception" and the
  process ends with an unhandled-exception exit code, 134 on macOS and Linux.)

Run it in the Development environment, where the `X-Tenant` hook of step 5 applies, on the port the requests below
use. Run the published binary from its publish folder, where `appsettings.json` is:

```sh
ASPNETCORE_ENVIRONMENT=Development dotnet run --urls http://localhost:5080          # from the project
ASPNETCORE_ENVIRONMENT=Development ./Shop --urls http://localhost:5080              # the published Native AOT binary
```

A published binary runs as Production by default, on port 5000. There the hook is off, so the request below, sent to
port 5000, answers 400 `MissingTenant` until authentication supplies the tenant (step 5).

```sh
curl -G -H 'X-Tenant: 1' http://localhost:5080/odata/Orders --data-urlencode '$select=Number,Total' \
  --data-urlencode '$filter=Total gt 100' --data-urlencode '$orderby=Total desc' -d '$top=5' -d '$count=true'
```

```json
{"@odata.context":"/odata/$metadata#Orders(Number,Total)","@odata.count":2,
 "value":[{"Number":"SO-0003","Total":300.00},{"Number":"SO-0001","Total":120.00}]}
```

JSON is written with System.Text.Json's default (safe) encoder, which escapes HTML-sensitive characters such as `'`, `<`
and `&`: `Death's End` arrives as `"Death\u0027s End"`, which every JSON parser reads back as `Death's End`.

**A hook on each page written.** To audit which rows a user was shown, give an entity set
`ODataEntitySetOptions.OnPageWritten`:

```csharp
odata.MapEntitySet("Orders", (session, user) => OrderData.Orders(session, user.TenantId()), new ODataEntitySetOptions
{
    OnPageWritten = (page, ct) => audit.RecordAsync(page.HttpContext.User, page.EntitySet, page.Keys.Select(k => k.Value), ct),
});
```

It is called once for each successful response of the collection or of a lookup by key (a 200), after the body is
complete and before it is sent, and awaited. `page.Keys` holds the top-level rows' keys in response order (one value
per key member; `Value` for a key of one member), read even when `$select` leaves the key out (it isn't written then);
expanded rows aren't in them. It isn't called for `/$count`, `$apply` (its rows have no keys) or errors, and a page with
no row has no keys. A key's values are typed as in a query without HTTP (an enum key is its underlying number as a
`long`; a `DateTime` key is the stored value), and null when the key column held NULL (a view whose join can return a
row without one); `ODataKey` compares by value and has a public constructor for testing a hook. Use `page.HttpContext`
during the call only, and don't write to the response: the body is written after the hook, and the status,
`Content-Type` and `Content-Length` are set after it (other headers it sets are sent). An exception the hook throws is
logged (`ODataPageHookFailure`), even when the client has gone, and dropped: the response is sent as it was. When the
key is in `$select` the page is read without `CommandBehavior.SequentialAccess` (the provider buffers each row); when
it isn't, the key is read after the row's columns and the read stays sequential.

### 5. Authentication and tenant parameters

Take mandatory parameters such as the tenant from the authenticated user, never from the query string. In the entity
sets above, `user.TenantId()` is **your own helper, not part of the library**. One that reads a `tenant` claim, and,
for local development only, a hook that turns an `X-Tenant` header into that claim (the requests above use it):

```csharp
using System.Globalization;
using System.Security.Claims;
using OpenAutoMapper.OData;

public static class Tenant
{
    // Your helper: the tenant of the authenticated user, or a 400 OData error.
    public static int TenantId(this ClaimsPrincipal user) =>
        int.TryParse(user.FindFirst("tenant")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
            ? id
            : throw new ODataException(400, "MissingTenant", "The request has no tenant.");

    // Development only, and never together with JWT: X-Tenant: 1 becomes the claim tenant=1, so a header alone would choose the tenant.
    public static IApplicationBuilder UseTenantHeader(this IApplicationBuilder app) => app.Use(static (ctx, next) =>
    {
        if (ctx.Request.Headers["X-Tenant"] is [{ } value])
        {
            ctx.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("tenant", value)], authenticationType: "X-Tenant"));
        }

        return next(ctx);
    });
}
```

`ODataException` is in the `OpenAutoMapper.OData` namespace; its constructor is
`ODataException(int status, string code, string message, string? target = null, Exception? innerException = null)`.
Thrown while a base query is built (in the lambda of an entity set, or a helper it calls), it becomes an OData error
with that status. Call `app.UseTenantHeader()` only when JWT is off, in development: step 4 calls it behind
`app.Environment.IsDevelopment()`.

Microsoft's page on Native AOT support in ASP.NET Core lists JWT bearer as the only authentication scheme supported
under Native AOT. Add the package `Microsoft.AspNetCore.Authentication.JwtBearer`, register the scheme **and** a
`tenant` policy, and require it for the whole service:

```csharp
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(o =>
    {
        o.MapInboundClaims = false;   // keep the "tenant" claim name as issued
        o.TokenValidationParameters = new TokenValidationParameters
        {
            ValidIssuer = builder.Configuration["Auth:Issuer"],
            ValidAudience = builder.Configuration["Auth:Audience"],
            // A symmetric key (at least 32 bytes) for development; with an identity provider, set o.Authority instead.
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(builder.Configuration["Auth:SigningKey"]!)),
        };
    });
builder.Services.AddAuthorization(o => o.AddPolicy("tenant", p => p.RequireAuthenticatedUser().RequireClaim("tenant")));

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();

var odata = app.MapODataService<PostgresSession>("/odata");
odata.RequireAuthorization("tenant");   // every endpoint of the service, $metadata and the service document included
```

Without `AddAuthorization`, the application stops at startup ("Unable to find the required services … AddAuthorization");
without the `tenant` policy, every request answers 500 ("The AuthorizationPolicy named: 'tenant' was not found"). With
JWT on, don't call `UseTenantHeader()`: the token's `tenant` claim is the tenant.

The service builder is an `IEndpointConventionBuilder`, so endpoint conventions apply to every endpoint it maps. The
sample tests JWT under Native AOT with a symmetric signing key only; an authority or a JWKS endpoint hasn't been tested
under Native AOT here.

## Supported syntax

This is the complete list. Anything else is a 400 that names the feature (code `NotSupported`), or a 400 for an
unknown name.

**Query options.** Names are case-insensitive and the `$` is optional, so `top=5` is `$top=5`. Other options without a
`$` are ignored, and kept in `@odata.nextLink`. An option given twice (also as `$top` and `top`) is a 400.

| Option | Accepted |
|---|---|
| `$select` | Property names and `*`. A navigation only together with its `$expand`. |
| `$filter` | Expressions, below. |
| `$orderby` | Property names, each optionally `asc` or `desc`. A property named again is ignored (its first key decides), so there is at most one key per property. |
| `$top`, `$skip` | Non-negative integers. `$top` is at most 100. |
| `$count` | `true` or `false`. Also the `/$count` route. |
| `$expand` | Navigation names, each with optional `(…)` options separated by `;`. |
| `$apply` | `filter`, `groupby` and `aggregate`, below. |
| `$format` | `json`, or a value starting with `application/json`. |
| `@name` | Parameter aliases, used in `$filter`. |

**Operators**, lowercase only:

| Kind | Operators |
|---|---|
| Logical | `and`, `or`, `not`, parentheses |
| Comparison | `eq`, `ne`, `gt`, `ge`, `lt`, `le` |
| Membership | `in` with a list of literals: `Id in (1,2,3)`, `Status in ('New','Paid')`. Each item counts toward `MaxNodeCount`. |
| Flags | `has` with an enum literal: `Tags has 'Gift'`, `Tags has Shop.OrderTags'Gift,Express'` |
| Arithmetic | `add`, `sub`, `mul`, `div`, `mod` (not on `double` or `float`), unary `-` |

A Boolean member is a condition on its own: `$filter=IsGift`, `$filter=not IsGift`.

**Functions**, lowercase only:

| Kind | Functions |
|---|---|
| String | `contains`, `startswith`, `endswith` (the second argument must be a string literal), `indexof`, `length`, `substring` (2 or 3 arguments), `tolower`, `toupper`, `trim`, `concat` (2 arguments) |
| Date and time | `year`, `month`, `day` (of a date or a date-time), `hour`, `minute`, `second` (of a time or a date-time), `date`, `time` (of a date-time), `now()` |
| Math | `round`, `floor`, `ceiling` |
| Collections | `Nav/any(x: …)`, `Nav/any()`, `Nav/all(x: …)` over a collection navigation. Inside, `x/Member` is the child's member and a bare name is the parent's. Nested at most 2 deep. |
| Type | `cast(literal, Edm.Type)` of a literal (below) |

**`cast` of a literal.** Grid clients write every date filter as
`(CreatedAt ge cast(2026-12-11T00:00:00-08:00,Edm.DateTimeOffset)) and (CreatedAt lt cast(…))`. The service folds such a
cast while it parses the request (no SQL `CAST`): the result is the literal written in the target type, and the filter
is composed exactly as with that literal, including the conversion of a `DateTimeOffset` literal to a `DateTime`
member's time zone. Supported: the identity cast of any literal (`cast(2026-12-11T00:00:00Z,Edm.DateTimeOffset)`,
`cast('x',Edm.String)`, `cast(2026-12-11,Edm.Date)`, `cast(-(5),Edm.Int32)`, …), an integer to `Edm.Byte`, `Edm.Int16`,
`Edm.Int32` or `Edm.Int64` when it fits, an integer to `Edm.Decimal` or `Edm.Double`, an integer a float holds exactly to
`Edm.Single`, a decimal to `Edm.Double`, and `cast(null, Edm.Type)` (a null of that type, compared only with what the
type compares with). The type name may be quoted (`'Edm.DateTimeOffset'`), casts nest, and a cast can stand in an `in`
list or an alias's value; each counts toward `MaxNodeCount` and the call depth like a function. Any other conversion of
a literal (`cast(2026-12-11,Edm.DateTimeOffset)`, `cast('5',Edm.Int32)`, `cast(300,Edm.Byte)`, `cast(2.5,Edm.Int32)`)
is a 400 `InvalidValue` that names the cast, where OData's rules would make it null and Microsoft.AspNetCore.OData
truncates some of them; a cast of a member or an expression, `cast(Edm.Type)` (a cast of `$it`) and a cast to a type
other than an Edm primitive type are 400 `NotSupported`. Two differences from Microsoft.AspNetCore.OData 9.7.0: it
refuses casts in `in` lists, and it rounds `cast(0.1,Edm.Double)` through a float, so `Ratio eq cast(0.1,Edm.Double)`
finds no row stored as 0.1 there; here a cast keeps the literal's value.

**Literals:**

| Type | Example |
|---|---|
| String | `'O''Brien'` (a quote is doubled) |
| Integer | `42`, `-7`, `99999999999` |
| Decimal | `1.5`, `12345678901234567890.5` |
| Double | `1.5e3` |
| Boolean, null | `true`, `false`, `null` |
| Date | `2026-01-02` |
| DateTimeOffset | `2026-01-02T03:04:05Z`, `2026-01-02T03:04:05.123+02:00` (send `+` as `%2B`) |
| TimeOfDay | `13:20`, `13:20:00`, `09:07:13.5` (hours 00–23) |
| Guid | `01234567-89ab-cdef-0123-456789abcdef`, without quotes |
| Enum | `'Paid'`, `'2'` (a member's value), `'Gift,Express'` (flags), or qualified: `Shop.OrderStatus'Paid'` |
| Alias | `@x`, given as `&@x=5`. An alias given no value is `null`. An alias's value can't refer to another alias. |

**`$expand` options.** On a collection navigation: `$select`, `$filter`, `$orderby`, `$top`, `$skip`, `$count`,
`$expand`. On a single-valued navigation: `$select` and `$expand`. At most 2 levels deep.

```
$expand=Lines($filter=Quantity gt 1;$orderby=Quantity desc;$top=2;$select=Product,Quantity;$count=true)
$expand=Lines($select=Id;$expand=Product($select=Name)),Customer($select=Name)
```

**`$apply`.** `filter(…)` steps (each counts toward `MaxNodeCount`), then at most one `groupby((…))` or `aggregate(…)`,
chained with `/`. Nothing may follow `groupby` or `aggregate`. Each aggregate counts as two nodes toward `MaxNodeCount`
(its expression and its alias), and each `$orderby` key as one.

```
$apply=groupby((Status),aggregate(Total with sum as Sum,$count as Count))
$apply=filter(Total gt 100)/groupby((Status,CustomerId))
$apply=aggregate(Total with average as Avg,Total with max as Max,CustomerName with countdistinct as Customers)
```

Aggregates are `$count as X` and `Member with sum|average|min|max|countdistinct as X`. `sum` and `average` need a
number; `min` and `max` refuse `Guid` and `bool`. After `$apply`, `$filter`, `$orderby`, `$select`, `$top`, `$skip`
and `$count` apply to its output, whose properties are the grouping properties and the aliases (matched exactly).
`$apply` can't be combined with `$expand`.

**Names.** A property or navigation name matches exactly, or ignoring case when that is unambiguous (`total` finds
`Total`).

**Lookup by key.** `Orders(5)`, `Orders(Id=5)`, `Products('ABC')`, `Things(01234567-89ab-cdef-0123-456789abcdef)`.
The key member is an integer, a string or a GUID.

## Semantics

### Nulls

The library applies OData's null rules on both providers, by rewriting the filter with explicit `IS NULL` guards
before it becomes SQL:

- `eq` and `ne` treat null as a value: `Note eq null` finds nulls, and `Note ne 'GIFT'` includes null notes.
- `gt` and `lt` with a null operand are false. `ge` and `le` are false when exactly one operand is null and true when
  both are, because null is equal to itself (OData 4.0 Part 2 §5.1.1.1.4, §5.1.1.1.6): `Note ge null` finds null
  notes, and `Weight ge Rating` includes the rows where both are null.
- `and`, `or` and `not` are three-valued, and a function or arithmetic with a null argument is null.
- `$filter` keeps a row only when the expression is true.

So `not(Total gt 5)` keeps rows whose `Total` is null, while `not contains(Note,'gift')` drops rows whose `Note` is
null.

In `$orderby`, nulls come first in ascending order and last in descending order, on both providers (OData Part 1
§11.2.6.2).

A null literal on the left of `in` or `has` (`null in (…)`, `tolower(null) in (…)`, `null has 'Gift'`) is a 400.

### Strings and collation

String comparisons, `contains`, `startswith`, `endswith` and the order of strings follow the database's collation.
SQL Server's default collation (`SQL_Latin1_General_CP1_CI_AS`) is case-insensitive. PostgreSQL's usual ones
(`en_US.utf8`, `C`) are case-sensitive: `contains(CustomerName,'acme')` doesn't match `Acme Corp`. Use
`contains(tolower(CustomerName),'acme')` where case must not matter. Such an expression can't use an ordinary index.

`contains`, `startswith` and `endswith` become `LIKE` with the text as a parameter. `%`, `_` and `\` (and `[` on SQL
Server) in it match themselves.

### Numbers

- A literal is converted to the type of the member it is compared with when no information is lost, so the parameter
  matches the column. A literal that doesn't fit (`Id eq 99999999999` on an `int`) keeps its own type.
- `div` of two integers is integer division. Division by a literal zero is a 400, also for `double` and `float`, where
  OData (Part 2 §5.1.1.2.5) gives `INF`, `-INF` or `NaN` instead. Division by zero in the data, an overflow or an
  invalid function argument is a 400 with code `DataError`.
- `round` rounds halves away from zero on both providers.
- Decimals are written as JSON numbers with the scale the database returns (`300.00`). `average` of a decimal has the
  database's scale, so it differs between providers. Integers, including `Int64`, are JSON numbers. Doubles that
  aren't finite are written as `"NaN"`, `"INF"` and `"-INF"`.
- Aggregates: `$count` and `countdistinct` are `Edm.Int64`, `sum` of an integer is `Edm.Int64`, `average` of an
  integer is `Edm.Double`, and otherwise the member's own type.

### Dates, times and time zones

- `DateTimeOffset` literals carry an offset and compare as instants.
- `year`, `month`, `day`, `hour`, `minute`, `second`, `date` and `time` of a `DateTimeOffset` member are taken in UTC on
  both providers. An order created at `2026-01-02T23:30:00-05:00` has `day(CreatedAt) eq 3`.
- PostgreSQL returns `timestamptz` values in UTC (`"2026-01-03T04:30:00+00:00"`). SQL Server returns a `datetimeoffset`
  with the offset it was stored with.
- A `DateTime` member is an `Edm.DateTimeOffset`. By default it holds UTC: it is written with `+00:00`, and a
  `DateTimeOffset` literal compared with it is converted to UTC. For columns that hold local wall-clock time, set the
  service's time zone (below).
- A `Date` literal can't be compared with a date-time member: write `CreatedAt ge 2026-01-01T00:00:00Z`.
- `DateOnly` is written as `2026-01-02`, and `TimeOnly` as `13:20:00`, with the fraction of a second when there is one.
- `now()` is the database server's clock: `now()` on PostgreSQL (the start of the transaction) and
  `SYSDATETIMEOFFSET()` on SQL Server.

#### `DateTime` members in a time zone

When `DateTime` columns hold wall-clock time in a time zone (an application that stored `DateTime.Now`, or a legacy
schema), give the service that zone:

```csharp
var odata = app.MapODataService<SqlServerSession>("/odata", new ODataServiceOptions
{
    DateTimeZone = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles"),
});
```

For the service's `DateTime` and `DateTime?` members:

- A value is written at the zone's offset for that time: `2026-12-11T08:00:00` is `"2026-12-11T08:00:00-08:00"`, and
  `2026-07-01T08:00:00` is `"2026-07-01T08:00:00-07:00"`. A time that a DST change skips or repeats takes the standard
  offset, as `TimeZoneInfo.GetUtcOffset` gives it: `2026-11-01T01:30:00`, which occurs twice in Los Angeles, is written
  `-08:00`. A value within hours of `0001-01-01` or `9999-12-31` that the offset would move outside `DateTimeOffset`'s
  range is written at offset zero.
- A `DateTimeOffset` literal compared with the member (`eq`, `ne`, `gt`, `ge`, `lt`, `le`, `in`, in `$filter`,
  `$apply`'s `filter`, `$expand` options and `any`/`all`) is converted to the zone's wall-clock time and sent as the
  member's type: the grid's day `Stamp ge 2026-12-11T00:00:00-08:00 and Stamp lt 2026-12-12T00:00:00-08:00` selects the
  rows stored on 2026-12-11 between midnight and midnight. The column is compared as stored, so its indexes are used.
- `now()` compared with the member is the database server's clock in the zone: its UTC time plus the zone's current
  offset, which the service takes when it composes the request (`DATEADD(second, @p, SYSUTCDATETIME())` on SQL Server,
  `((now() AT TIME ZONE 'UTC') + make_interval(secs => $1))` on PostgreSQL). No zone id is sent to the database, so any
  zone works, a custom one too.
- `year`, `month`, `day`, `hour`, `minute`, `second`, `date` and `time` of the member are those of the stored value.
  Those of `now()` stay UTC's (as on Microsoft's stack): `date(Stamp) eq date(now())` compares the zone's date with
  UTC's; compare with literals for the zone's day.
- Comparing the member with a `DateTimeOffset` member (`Stamp gt CreatedAt`) is a 400: one side would have to be
  converted on every row. Compare each with a literal instead. (Microsoft.AspNetCore.OData refuses it too.)
- A `DateTime` member whose column holds instants (PostgreSQL's `timestamp with time zone`, which Npgsql reads as a
  `DateTime` with `Kind` `Utc`) is written as its instant shown in the zone, as Microsoft.AspNetCore.OData writes such
  values, and literals and `now()` are compared with it as instants, as without a zone; so are `$apply`'s `min` and
  `max` of it. The column's store type decides (from the base query's description): one without a store type is taken
  for wall-clock time.
- `$metadata` and `$orderby` don't change. `DateTimeOffset`, `Date` and `TimeOfDay` members aren't affected.

A zone with UTC's rules behaves exactly as no zone. These rules are Microsoft.AspNetCore.OData's with
`ODataOptions.TimeZone` set to the same zone; a parity suite (`tests/OpenAutoMapper.OData.Parity.Tests`) runs the same
requests against both stacks, on both databases, in four zones, over rows at the DST changes.

### Enums

Enum members are written as member names (`"Paid"`), a combination of flags as `"Gift,Express"`, and a value that
isn't a member as its number in a string. In a filter, an enum compares with a member name (`'Paid'`, or qualified
`Shop.OrderStatus'Paid'`), a combination of flag names, or a member's number in a string (`'1'`); `gt`, `lt`, … and
`$orderby` follow the numeric values. A number that is no member's value (`'9'`) and a bare number (`Status eq 2`) are a
400: a stored value that isn't a member is written as its number but can't be filtered on by it.

## Queries without HTTP

An export (a grid's rows to a spreadsheet), a report or a background job can run a grid's query without calling the
service: `ODataQuery.Parse<T>` parses and validates the query options with the service's parser, limits and errors, and
the query then runs over any base query of `T` on the caller's session (the caller owns the connection and the
transaction). Nothing constructs `T`: a row holds the selected members' values.

```csharp
var query = ODataQuery.Parse<OrderDto>(httpContext.Request.QueryString, options);   // or Request.Query, or "$filter=…&$orderby=…"
long total = await query.CountAsync(OrderData.Orders(session, tenantId), ct);
await foreach (ODataRow row in query.ReadRowsAsync(OrderData.Orders(session, tenantId),
                   new ODataReadOptions { Paging = ODataPaging.None, MaxRows = 1_000_000 }, ct))
{
    for (var i = 0; i < row.FieldCount; i++)
    {
        sheet.Write(row.GetName(i), row.GetValue(i));   // or GetString(i), GetDateTime(i), GetDecimal(i), …
    }
}
```

- **Options:** `$filter`, `$orderby`, `$select`, `$top`, `$skip`, `$count` and parameter aliases. `$expand` and `$apply`
  are a 400 `NotSupported`, and so is `any`/`all` (a navigation reads the entity set the service maps for its target),
  when the query is parsed. The string overload takes a query string (with or without its `?`), a path starting with
  `/`, or an absolute URL (what follows a `#` and precedes the `?` is ignored), percent-encoded as in a URL: a `+` is a
  space, so send a plus as `%2B`, and a `#` starts a fragment, so send one as `%23`. `MaxQueryLength` counts the query string with its `?`, as the service does; from an
  `IQueryCollection` the encoding is no longer known, so it counts what a client that percent-encodes spaces and
  reserved characters would send (pass `Request.QueryString` for the exact count).
  `options` (an `ODataServiceOptions`, optional — register one singleton and share it between `MapODataService` and
  `ODataQuery.Parse` so exports stay in sync with the service) gives the limits and the time zone, which converts
  literals and `now()` compared with `DateTime` members as the service does.
- **Columns:** `query.Columns`, in the order `$select` lists them, else in member order, with their OData names.
- **Rows** stream from one reader in `$orderby` order, then by the key: an export reads every row in one statement,
  with no `OFFSET` paging that could skip or repeat rows between pages. An `ODataRow` is valid until the next row is
  read. Stopping early (a `break`, an exception, the cancellation token) cancels the command, so the rows left aren't
  read, when the call opened the connection itself. A connection that was already open may hold a transaction, the
  session's or one begun on the connection or in SQL, and so may an ambient `System.Transactions` one. A cancellation
  would abort it (PostgreSQL then commits nothing; SQL Server with `XACT_ABORT ON` rolls it back). There nothing
  cancels a running statement: the token is checked before the statement and between rows, not handed to the provider,
  and an early exit reads the rest and drops it (as long as reading it takes). An error in the rest (a row that fails
  to compute, a broken connection) is thrown when the caller left (a `break`, or in place of its own exception), as a
  read's error is (400 for a data error, 503 for a timeout): it may have aborted the caller's transaction, which
  PostgreSQL would then commit as nothing without an error. When the read ended by its own error (a 400, 413, 503 or
  the token), that one is thrown. Values are as stored: a `DateTime` isn't moved to the service's time zone, an enum
  is its number (`GetString` gives its member names, as the service writes them). The typed getters read their own
  type only (`GetInt32` of an `Int32` member); `GetValue` reads any column, `GetFieldType` says which type it returns,
  and `GetOrdinal(name)` looks up a selected column by OData name.
- **Paging** (`ODataReadOptions.Paging`): `ODataPaging.Query` (the default) takes `$top` and `$skip` as given, without a
  page size; `ODataPaging.None` reads every matching row and ignores `$top`, `$skip` and `$count` (the grid's URL as it
  is, for an export); `ODataPaging.Server` reads what the service's first page would hold.
- **`MaxRows`** caps a read (null, the default, is no cap): the row past it throws an `ODataException` with status 413,
  after the rows before it were returned.
- **`CountAsync`** is what `@odata.count` reports: the rows the filter selects, `$top` and `$skip` aside.
  **`WriteJsonAsync`** writes the rows as the service's JSON writes a collection (`{"@odata.count":…,"value":[…]}`, with
  `DateTime` values in the zone), streamed into the caller's stream, without `@odata.context` or `@odata.nextLink`.
- The connection is opened when it is closed, and closed again when the read ends. A filter the database can't evaluate
  over the data is a 400, a timeout a 503, as in the service.

The parity suite runs its whole corpus both ways, on both databases and in four time zones (the same rows, values,
order and counts), compares `Paging.Server` and `Paging.None` with the service's pages, and reads and writes 200,000
rows with `Paging.None` while sampling the memory retained (well under a megabyte in its runs; it fails above 16 MiB).

## Paging and `@odata.nextLink`

- A response holds at most the page size, 100 by default. When more rows match, it ends with `@odata.nextLink`: the
  same URL with `$skip` advanced (and `$top` reduced, if given), keeping the other options.
- A client can ask for smaller pages with `Prefer: odata.maxpagesize=N`. The response then carries
  `Preference-Applied`. Larger pages than the page size are never sent.
- Rows are ordered by `$orderby`, then by the key, so pages don't overlap or skip rows. Without `$orderby` the order is
  the key's. After `$apply`, the grouping properties take the key's place.
- `$count=true` counts every matching row, not the page.
- Expanded collections have no next link: each parent gets at most `MaxTop` children (100 by default), or its nested
  `$top`. Ask for `$count=true` inside `$expand` to see how many there are.

## `$metadata`

`GET /odata/$metadata` is a CSDL 4.0 XML document (`application/xml`) composed from the generated member tables:

- one `Schema` per C# namespace, with each entity type and enum type once (every navigation leads to a mapped type, so
  the entity types are those of the entity sets). A type's name is its C# name;
- an `EntityContainer` named `Container`, in the namespace of the first entity set mapped, with an `EntitySet` per
  `MapEntitySet` and a `NavigationPropertyBinding` to the set that serves each navigation's type;
- on a single-valued navigation, a `ReferentialConstraint` from its foreign key to the target's key, and
  `Nullable="false"` when the foreign key can't be null (CSDL ties the two). A response still writes the navigation as
  `null` when the target's base query doesn't return the row (another tenant's, for example);
- `Edm.Byte`, `Edm.Int16`, `Edm.Int32`, `Edm.Int64`, `Edm.Single`, `Edm.Double`, `Edm.Decimal`, `Edm.Boolean`,
  `Edm.String`, `Edm.Guid`, `Edm.Date`, `Edm.TimeOfDay` and `Edm.DateTimeOffset` (for `DateTimeOffset` and `DateTime`),
  with `Nullable="false"` where the C# member can't be null;
- enum types with their members, and `IsFlags` for `[Flags]` enums.

Microsoft.OData.Edm's `CsdlReader` reads and validates the sample's `$metadata` in the test suite. `GET /odata` is
the service document, the JSON list of entity sets. Every response carries `OData-Version: 4.0`.

## Limits

The limits of a service, as `ODataLimits` names them, with their defaults:

| `ODataLimits` property | Default | What it bounds |
|---|---|---|
| `PageSize` | 100 | Rows per response; beyond them, `@odata.nextLink`. |
| `MaxTop` | 100 | `$top`, also inside `$expand`; and the children per parent of an expansion without its own `$top`. |
| `MaxSkip` | 10,000 | `$skip`, at the root and inside `$expand`. |
| `MaxNodeCount` | 100 | Operators, operands and calls of the whole request: `$filter`, every `$apply` step, `$orderby`, every `$expand` option at every level and every use of a parameter alias count together. It also bounds the items of an `in` list and the `filter(…)` steps of `$apply`, each at least one node, the aggregates of `$apply` (two nodes each, with the alias) and the keys of `$orderby` (one each; a member named again adds no key). |
| `MaxExpansionDepth` | 2 | `$expand` levels. |
| `MaxExpandCount` | 8 | Total `$expand` items across all nesting levels in one request. |
| `MaxAnyAllDepth` | 2 | Nesting of `any`/`all` within one expression. |
| `MaxAnyAllCount` | 10 | `any`/`all` operators in the whole request (each is a correlated subquery). |
| `MaxQueryLength` | 4096 | Characters in the query string, checked before it is parsed. |
| `MaxSqlLength` | 262,144 (256 KiB) | Characters of SQL composed for one round trip, checked as it is written. |
| `MaxResponseRows` | 25,000 | Rows in one response: the page and every expanded row at every level. |
| `MaxResponseBytes` | 33,554,432 (32 MiB) | JSON one response may buffer. |

Three more are fixed: function calls nest at most 8 deep in an expression (`tolower(trim(Name))` is 2; SQL Server writes
`indexof` as a subquery and allows 32 nested ones, so a higher limit would only bring back server errors), an
expression nests at most 64 levels, and a round trip has at most 2,000 parameters (SQL Server refuses more than
2,100). Exceeding any limit is a 400 with code `LimitExceeded` that names it.

Set them for the whole service when you map it:

```csharp
var odata = app.MapODataService<PostgresSession>("/odata", new ODataLimits { PageSize = 50, MaxTop = 200, MaxExpansionDepth = 1 });
```

The session's command timeout and the request's cancellation (`RequestAborted`) apply to the database call.

## Errors and status codes

An error is an OData error body, `application/json; odata.metadata=minimal`:

```json
{"error":{"code":"UnknownProperty","message":"Property \u0027Nope\u0027 does not exist on OrderDto.","target":"$filter"}}
```

`target` names the query option or alias when there is one. Messages about expressions give the position. (The `'` is
escaped by System.Text.Json's default encoder, as in data; a JSON parser reads `'Nope'`.)

| Status | When | Codes |
|---|---|---|
| 400 | A client mistake: syntax, unknown names, types, limits, unsupported features, data errors | `SyntaxError`, `TypeError`, `InvalidLiteral`, `InvalidValue`, `UnknownProperty`, `UnknownNavigation`, `UnknownFunction`, `UnknownType`, `UnknownAggregate`, `UnknownQueryOption`, `InvalidQueryOption`, `InvalidExpand`, `InvalidApply`, `InvalidSelect`, `InvalidKey`, `DuplicateQueryOption`, `DuplicateExpand`, `LimitExceeded`, `NotSupported`, `DataError` |
| 404 | No entity has the key | `NotFound` |
| 503 | The query ran past the session's command timeout, or a statement or lock timeout of the database: ask for less. Logged as one Warning line. | `QueryTimeout` |
| 503 | No connection could be had in time: the pool had none free within the connection's timeout, or the server didn't answer. The response carries `Retry-After: 1`. Logged as one Warning line. | `ServiceUnavailable` |
| 500 | Anything else, such as a database that refuses the connection. Logged at Error level (category `OpenAutoMapper.OData`); the body says only that the request failed. | `ServerError` |

The lambda of an entity set (or your helper in it, like `user.TenantId()`) can throw `ODataException` for its own
errors (step 5). If the client disconnects, nothing is written.

The response is written into a pooled buffer and then sent with its length, so an error that happens midway still
becomes a proper status. The buffer holds one page.

## Security model

- **The base query is the boundary.** OData composes around it as a derived table, so a request can only narrow what
  the base query returns. Put tenant and permission filters there, as parameters taken from the authenticated user.
  `$expand` and `any`/`all` read the base query of the entity set mapped for the navigation's target type, built for
  the same request, session and user, so each set's filters apply wherever its rows appear, at every depth.
- **No client text in SQL.** Identifiers come only from generated metadata and composer-made aliases, and every value
  from the client, keys included, is a typed parameter. Tests assert that composed SQL contains no client literal and
  no client-chosen identifier.
- **The view model is what's exposed.** Every member can be selected, filtered, sorted and grouped by anyone who can
  call the endpoint. Leave secrets out of the view model, or mark them `[ODataIgnore]`.
- **Work is bounded.** The limits above cap the query's size, nesting and page, and the session's command timeout
  caps its time. Some queries are still expensive: `contains` (`LIKE '%…%'`), a deep `$skip`, or a filter or sort on
  an unindexed column. Index what clients filter and sort on, or lower the limits.
- **Concurrency.** The limits bound the size of one request, not how many are in flight. Many concurrent requests can
  exhaust the connection pool: the waiting ones then get a 503 with `Retry-After` (above), whoever sent them. Bound the
  requests per tenant with ASP.NET Core's rate limiter, which works under Native AOT (checked by publishing the
  PostgreSQL-only sample with this code and `IlcTreatWarningsAsErrors`: no warning):

  ```csharp
  using System.Threading.RateLimiting;

  builder.Services.AddRateLimiter(o =>
  {
      o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
      o.AddPolicy("per-tenant", ctx => RateLimitPartition.GetConcurrencyLimiter(
          ctx.User.FindFirst("tenant")?.Value ?? "",
          _ => new ConcurrencyLimiterOptions { PermitLimit = 8, QueueLimit = 32 }));
  });
  // …
  app.UseAuthentication();
  app.UseAuthorization();
  app.UseRateLimiter();                       // after authentication: the partition is the user's tenant
  odata.RequireRateLimiting("per-tenant");    // every endpoint of the service
  ```

  Keep the sum of the permits within the pool (Npgsql's `Maximum Pool Size`, SqlClient's `Max Pool Size`; 100 by
  default).
- **Client input is answered with 400 or 404.** The sample's CI fuzzes both providers with structural and hostile
  input and fails on any 5xx.
- **Logging.** At Debug level the category `OpenAutoMapper.OData` logs each composed statement with the client's
  values (base query parameters are not logged). Keep it off in production if those values are sensitive.
- **Authentication** is ASP.NET Core's: put `RequireAuthorization` on the service builder. `$metadata` then needs it
  too.
- **Links.** `@odata.context`, `@odata.nextLink` and the service document's URLs are path-absolute
  (`/odata/$metadata#Orders`, which OData's JSON format allows), built from the path base and the prefix: the `Host`
  header, which the client chooses, never reaches a payload. For absolute URLs, for example behind a proxy that serves
  the service under another path, give the public URL when you map the service:
  `app.MapODataService<PostgresSession>("/odata", serviceRoot: new Uri("https://api.example.com/odata"))`. It must be an
  absolute http or https URL without user information, a query or a fragment.

## Native AOT

- `MapODataService` and `MapEntitySet` register plain request delegates: no MVC, no reflection, no runtime code
  generation. The packages are `IsAotCompatible`.
- An app on PostgreSQL publishes with no trim or AOT warning. The sample does so with `IlcTreatWarningsAsErrors`, using
  `NpgsqlSlimDataSourceBuilder`.
- An app on SQL Server inherits Microsoft.Data.SqlClient's own warnings. The sample's CI allows only those. With
  SqlClient 8.0.0 they are `IL2026` four times in `SqlAuthenticationProviderRegistry.EnsureBootstrapped`, `IL2104` for SqlClient and for
  System.Configuration.ConfigurationManager, and `IL3053` for SqlClient.Extensions.Abstractions. Leave
  `IlcTreatWarningsAsErrors` off for such an app, and check that no other warning appears. SQL logins work; Entra ID
  (Azure AD) authentication under Native AOT is untested. Set `InvariantGlobalization=false`.
- JWT bearer is the only authentication scheme Microsoft lists as supported under Native AOT. `CreateSlimBuilder`
  leaves HTTPS configuration out: terminate TLS in front of the app, or see Microsoft's Native AOT documentation.
- Any JSON of your own (other endpoints) needs System.Text.Json source generation, like any Native AOT minimal API.

## Diagnostics

The OData generator reports errors on `[ODataEntity]` types:

| Code | Meaning | Fix |
|---|---|---|
| OMODATA001 | The type, or a type containing it, isn't `partial`. | Add `partial`. |
| OMODATA002 | The type is generic, or nested in a generic type. | Use a non-generic type. |
| OMODATA003 | No key: no `[Key]` member and no member named `Id`, or the key is nullable. | Mark a non-nullable member `[Key]`. |
| OMODATA004 | A member's type can't be exposed (a class that isn't an `[ODataEntity]`, a dictionary, an unsupported scalar). | Change its type, or mark it `[ODataIgnore]`. |
| OMODATA005 | Two members have the same OData name (also when the naming policy gives two names one spelling, `URL` and `Url`). | Rename one with `[JsonPropertyName]`, or mark it `[ODataIgnore]`. |
| OMODATA006 | The type is `static` or `abstract`. | Use a concrete type. |
| OMODATA008 | An OData name isn't an identifier: a letter or `_`, then letters, digits or `_`, at most 128 characters. | Change the `[JsonPropertyName]`. |
| OMODATA009 | A navigation has no usable foreign key: no OData member of the conventional name or the `[ForeignKey]` name, a foreign key and key that aren't both integers, both strings or both Guids, or a target with a composite key. | Name the member with `[ForeignKey]` on the navigation, fix its type, or mark the navigation `[ODataIgnore]`. |
| OMODATA010 | Two types (entity or enum types) take the same OData name: the same name in the same C# namespace, such as nested types of one name. | Rename one, or move it to another namespace. |

A type with errors in its members still gets an implementation of `IODataEntity<T>` whose members throw, so its OMODATA
error is the build's only one.

The SQL generators check the base queries. The codes that matter most here are OMSQL023 (not a single `SELECT`, or a
top-level `WITH` CTE on SQL Server), OMSQL024 (top-level `ORDER BY`, paging, `INTO` or `FOR`), OMSQL008, OMSQL009 and
OMSQL019 (column names), OMSQL010 to OMSQL012 (columns against the view model's OData members), OMSQL025 (`[SqlIgnore]`
on an OData member), OMSQL002 (method shape; also a column that matches two members ignoring underscores) and, on
PostgreSQL, OMSQL021 (not described yet). See [Diagnostics](diagnostics.md#sql-diagnostics-omsql).

## Not supported

- Writes (`POST`, `PUT`, `PATCH`, `DELETE`), `$batch`, delta, `$ref`, ETags, functions and actions.
- `$search`, `$compute`, `$levels`, `$skiptoken`, `$deltatoken`, `$index`, `$schemaversion`, `$id`, and `$format`
  other than JSON.
- Complex (nested non-entity) types, derived types and type casts, open types, geo types, and the `duration` and
  `binary` literals.
- Composite keys in key lookups and navigations, and enum keys. A single-valued navigation whose foreign key is on the
  target (the principal side of a one-to-one).
- In `$select` and `$orderby`: paths and expressions. In `$expand`: `*`, paths, `$ref`, `/$count`, and `$apply` or
  `$format` inside. `$expand` together with `$apply`.
- In `$filter`: paths through a single-valued navigation (`Customer/Name`), `Nav/$count`, `$it`, `$root` and `$this`,
  `isof`, `cast` of anything but a literal, `divby`, comparisons between Boolean expressions, `in` with a non-literal, `has` with a non-literal,
  a non-literal second argument to `contains`, `startswith` or `endswith`, the `INF` and `NaN` literals, and the
  functions `matchesPattern`, `fractionalseconds`, `totalseconds`, `totaloffsetminutes`, `mindatetime`, `maxdatetime`,
  `hassubset`, `hassubsequence`, `case` and `geo.*`.
- In `$apply`: transformations other than `filter`, `groupby` and `aggregate`, anything after `groupby` or `aggregate`,
  and paths.
- Two entity sets of one view model type in one service.
- MVC controllers, and an IQueryable or EF Core path (deferred; ADR 0004 D4).

## Sample

[`samples/OpenAutoMapper.Samples.OData`](https://github.com/ivahno/openmapper/tree/main/samples/OpenAutoMapper.Samples.OData)
serves orders, lines, customers and products from PostgreSQL and SQL Server, with nested `$expand`, a computed member
(`OrderLineDto.LineTotal`) and optional JWT. CI (`eng/odata-sample-ci.sh`, with the scripts and seeds of `eng/odata-harness/`) publishes it
with Native AOT and runs it on both databases: a query corpus, parity between the providers, a comparison with
hand-written SQL, and fuzzing.
