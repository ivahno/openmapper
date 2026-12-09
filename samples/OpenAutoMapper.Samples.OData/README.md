# OpenAutoMapper.Samples.OData

OData over view models, native (ADR 0004): a minimal API published with Native AOT that answers `$select`, `$filter`,
`$orderby`, `$expand`, `$apply`, paging, `$count` and `$metadata` over PostgreSQL or SQL Server. Each request is
composed as parameterized SQL around a base query that the build has checked. Nothing is reflected at runtime.

## What you write

Per entity set, three things. The generators write the rest.

**1. A view model** (`ViewModels/`): a `partial` type marked `[ODataEntity]`. It is the OData contract. A member typed
as another `[ODataEntity]`, or as a list of one, is a navigation: it is absent unless the request expands it. It joins
on a foreign key the view model declares, by convention (`Customer` on `CustomerId`; `OrderDto.Lines` on
`OrderLineDto.OrderId`) or with `[ForeignKey]`; the build checks it (OMODATA009). The OData generator implements
`IODataEntity<T>` on the type: the member table and a JSON writer for the selected members. Every other public property
is an OData member, a computed one too (`LineTotal`).

```csharp
[ODataEntity]
public sealed partial record OrderLineDto
{
    public int Id { get; init; }
    public int OrderId { get; init; }
    public string Product { get; init; } = "";
    public int Quantity { get; init; }
    public decimal UnitPrice { get; init; }
    public long ProductId { get; init; }
    public byte Discount { get; init; }

    // Computed: the base query returns it too (quantity * unit_price AS line_total), as it does every OData member, so
    // the database filters and sorts on it.
    public decimal LineTotal => Quantity * UnitPrice;

    [ForeignKey(nameof(ProductId))]   // not ProductDetailsId, the name the convention would look for
    public ProductDto? ProductDetails { get; init; }
}
```

**2. A base query per provider** (`Data/*.Postgres.cs`, `Data/*.SqlServer.cs`): a `[Sql]` method that returns
`SqlSource<T>`. It runs nothing. It describes the SQL, and OData wraps it as `SELECT … FROM (<base>) AS q WHERE …
ORDER BY …`. Put mandatory filters, such as the tenant, in the base query as ordinary parameters. Columns meet members
by name, ignoring case and underscores (`unit_price` fills `UnitPrice`); every OData member needs one (OMSQL011), and
navigations bind to none. The base query is a single `SELECT` with no top-level `ORDER BY` or paging (OMSQL023,
OMSQL024).

```csharp
public static partial class OrderData
{
    [Sql("SELECT l.id, l.order_id, l.product, l.quantity, l.unit_price, l.product_id, l.discount, l.quantity * l.unit_price AS line_total FROM order_lines l WHERE l.tenant_id = @tenantId")]
    public static partial SqlSource<OrderLineDto> Lines(PostgresSession session, int tenantId);
}
```

The SQL Server twin (`Data/OrderData.SqlServer.cs`) is the same SQL over `dbo.` tables and takes a `SqlServerSession`.

**3. An entity set** (`Endpoints/ODataService.Postgres.cs`, and `.SqlServer.cs`): its name and its base query, for the
request's session and user.

```csharp
return app.MapODataService<PostgresSession>("/odata", serviceRoot: serviceRoot)
    .MapEntitySet("Orders", (s, user) => OrderData.Orders(s, user.TenantId()))
    .MapEntitySet("OrderLines", (s, user) => OrderData.Lines(s, user.TenantId()))
    .MapEntitySet("Customers", (s, user) => CustomerData.Customers(s, user.TenantId()))
    .MapEntitySet("Products", (s, _) => ProductData.Products(s));
```

`user.TenantId()` is the sample's own helper (`Endpoints/Tenant.cs`), not the library's: it reads the `tenant` claim and
throws `ODataException(400, "MissingTenant", …)` without one.

A navigation reads the entity set of its target type: `Orders?$expand=Lines` reads `OrderLines`, built for the same
request, so the tenant filter is in every query, at any depth (`Customers?$expand=Orders($expand=Lines)`).

`Program.cs` picks the provider, registers one session per request and maps the service, which requires the tenant
policy when JWT is on. The tenant comes from the `X-Tenant` header in development, or from the JWT's `tenant` claim when
`Auth:Enabled` is true (`Endpoints/Auth.cs`, `Endpoints/Tenant.cs`).

`@odata.context` and `@odata.nextLink` are path-absolute (`/odata/$metadata#Orders`), so the `Host` header a client
sends never reaches a payload. Set `OData:ServiceRoot` (the `serviceRoot` of `MapODataService`) to the public URL for
absolute ones, for example behind a proxy. `AllowedHosts` in `appsettings.json` lets in only `localhost`, `127.0.0.1`
and `[::1]`; add the names the service answers to when you deploy it.

## What the build checks it against

| File | Written by | Used by |
|---|---|---|
| `Data/SqlDescriptions.cs` | `oam sql prepare` (PostgreSQL describes each query) | the PostgreSQL generator: column names, types, NOT NULL |
| `Data/SqlMetadata.SqlServer.cs` | `oam sql scaffold` (table metadata) | the SQL Server generator, which parses the SQL and binds it |

Commit both. Files named `*.SqlServer.cs` are left out of the PostgreSQL-only build.

## Run it

```sh
docker compose -f samples/OpenAutoMapper.Samples.OData/compose.yaml up -d --wait   # 127.0.0.1:25432 and :21433
docker exec -i oam-odata-pg psql -q -U postgres -d odata_sample < eng/odata-harness/db/postgres/init.sql
docker exec -i oam-odata-mssql /opt/mssql-tools18/bin/sqlcmd -C -S localhost -U sa -P 'OData_Sample_2026!' -b \
  < eng/odata-harness/db/sqlserver/init.sql

# PostgreSQL (appsettings.json); Database__Provider=sqlserver for SQL Server. An explicit URL: macOS's AirPlay
# Receiver holds port 5000, the default.
dotnet run --project samples/OpenAutoMapper.Samples.OData -- --urls http://127.0.0.1:5080

curl -G -H 'X-Tenant: 1' http://127.0.0.1:5080/odata/Orders --data-urlencode '$select=Number,Total' \
  --data-urlencode '$filter=Total gt 100' --data-urlencode '$orderby=Total desc' -d '$top=5' -d '$count=true'
curl -G -H 'X-Tenant: 1' http://127.0.0.1:5080/odata/Orders -d '$top=3' \
  --data-urlencode '$expand=Lines($select=Product,Quantity;$top=2),Customer'
curl 'http://127.0.0.1:5080/odata/$metadata'

docker compose -f samples/OpenAutoMapper.Samples.OData/compose.yaml down -v
```

`-p:Providers=postgres` builds PostgreSQL only. That binary has no SqlClient, and its Native AOT publish has no
trim or AOT warning. The default, `-p:Providers=all`, has both providers and carries SqlClient's own warnings
(ADR 0001 F1).

With JWT on, `eng/odata-harness/mint-token.py` mints a development token:

```sh
Auth__Enabled=true Auth__SigningKey=dev-only-signing-key-change-me-0123456789abcdef \
  dotnet run --project samples/OpenAutoMapper.Samples.OData -- --urls http://127.0.0.1:5080
curl -H "Authorization: Bearer $(python3 eng/odata-harness/mint-token.py --tenant 1)" 'http://127.0.0.1:5080/odata/Orders?$top=1'
```

`eng/odata-sample-ci.sh [rid] [--bench]` publishes both variants with Native AOT, starts and seeds the databases, and
runs the scripts of `eng/odata-harness/` against them: the corpus on each provider, parity, the hand-written SQL
comparison, fuzzing and the JWT checks (logs in `validation-screenshots/odata/logs/`). `eng/odata-evidence/` renders
those logs, and drives the sample from a browser page, for validation screenshots.

## After changing a query or the schema

`oam` is the `OpenAutoMapper.Cli` tool (`dotnet tool install -g OpenAutoMapper.Cli`; in this repository,
`dotnet run --project src/OpenAutoMapper.Cli -f net11.0 --`). Run these commands from the repository root, with the
databases running:

```sh
export ODATA_PG='Host=127.0.0.1;Port=25432;Database=odata_sample;Username=postgres;Password=odata'
export ODATA_MSSQL='Server=127.0.0.1,21433;Database=odata_sample;User Id=sa;Password=OData_Sample_2026!;TrustServerCertificate=True'

# A PostgreSQL query changed (or its tables did): describe the queries again.
oam sql prepare --project samples/OpenAutoMapper.Samples.OData --connection-env ODATA_PG \
  --output samples/OpenAutoMapper.Samples.OData/Data/SqlDescriptions.cs

# The SQL Server schema changed: scaffold the table metadata again. A changed SQL Server query needs nothing; the
# generator parses it at build time.
oam sql scaffold --connection-env ODATA_MSSQL --schema dbo --metadata-only --force \
  --metadata-file SqlMetadata.SqlServer.cs --output samples/OpenAutoMapper.Samples.OData/Data
```

Until it is described again, a changed PostgreSQL query fails the build with OMSQL021 (a warning that this repository
treats as an error).

To check that both files still match the databases without writing anything (exit 1 on drift):

```sh
oam sql prepare --project samples/OpenAutoMapper.Samples.OData --connection-env ODATA_PG \
  --output samples/OpenAutoMapper.Samples.OData/Data/SqlDescriptions.cs --check
oam sql scaffold --connection-env ODATA_MSSQL --schema dbo --verify-types --output samples/OpenAutoMapper.Samples.OData/Data
```

`oam sql verify` checks the queries of one provider per assembly. It refuses this project's default build, which has
both providers. Check the PostgreSQL queries on the PostgreSQL-only build:

```sh
dotnet build samples/OpenAutoMapper.Samples.OData -c Release -p:Providers=postgres
oam sql verify --assembly samples/OpenAutoMapper.Samples.OData/bin/postgres/Release/net11.0/OpenAutoMapper.Samples.OData.dll --connection-env ODATA_PG
```
