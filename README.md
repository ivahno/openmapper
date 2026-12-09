# OpenAutoMapper

**A Native AOT-first, high-performance object mapper for .NET — inspired by AutoMapper, powered by Roslyn source generators.**

[![CI](https://img.shields.io/github/actions/workflow/status/ivahno/openmapper/ci.yml?branch=dev&label=CI)](https://github.com/ivahno/openmapper/actions)
[![NuGet](https://img.shields.io/nuget/v/OpenAutoMapper?label=NuGet)](https://www.nuget.org/packages/OpenAutoMapper)
[![.NET](https://img.shields.io/badge/.NET-8.0%20%7C%2010.0%20%7C%2011.0-blue)](https://dotnet.microsoft.com/)
[![License](https://img.shields.io/badge/License-MIT-green)](https://github.com/ivahno/openmapper/blob/main/LICENSE)

---

## Why OpenAutoMapper?

.NET is moving fast. Native AOT, trimming, and source generators are the new baseline for high-performance applications. But the most popular object mapper — AutoMapper — was designed in a pre-AOT world. It relies on runtime reflection, `Expression.Compile()`, and dynamic code generation, which means:

- **It breaks under `PublishAot=true`** — `Expression.Compile()` throws `PlatformNotSupportedException` in NativeAOT.
- **It has measurable startup cost** — reflection-based configuration scanning adds 30-50 ms before the first request.
- **It allocates on every map** — delegate dispatch and internal bookkeeping create GC pressure on hot paths.
- **Errors surface at runtime** — unmapped properties, misconfigured profiles, and type mismatches only fail when the mapping runs, not when you build.

OpenAutoMapper solves all four problems. The Roslyn source generator emits plain C# mapping code at compile time — the same code you would write by hand. There is nothing to compile at runtime, nothing to reflect over, and nothing that can surprise you in production. Errors become compiler diagnostics. Performance matches hand-written code. And it works everywhere .NET runs, including NativeAOT, Blazor WASM, and trimmed microservices.

On top of the technical issues, AutoMapper's shift from a permissive open-source license to a more restrictive model raised concerns for teams that depend on predictable licensing for their infrastructure libraries. OpenAutoMapper is and will remain **MIT-licensed** — no license changes, no usage restrictions, no surprises.

If you already use AutoMapper, migrating is a namespace change — the API is identical by design.

---

## SQL mapping without an ORM: SQL Server and, new in 1.2, PostgreSQL

`OpenAutoMapper.Sql` maps SQL results to C# types at build time. You write the SQL on a `partial` method; the generator checks it against table metadata compiled into your project (parameter types, result columns, nullability) and writes the ADO.NET code: typed parameters, a reader per row, no reflection, Native AOT ready. The `oam` tool scaffolds that metadata from your database (like `dotnet ef dbcontext scaffold`) and checks a built project's queries against a database in CI.

```bash
dotnet add package OpenAutoMapper.Sql.SqlServer
dotnet tool install -g OpenAutoMapper.Cli
oam sql scaffold --connection-env MY_DB --records --output Data
```

```csharp
public static partial class ItemQueries
{
    [Sql("SELECT ItemId, Sku, Price FROM dbo.Item WHERE Sku = @sku;")]
    public static partial Task<Item?> FindAsync(this ISqlSession session, string sku, CancellationToken cancellationToken);
}
```

| Package | What it is |
|---|---|
| [OpenAutoMapper.Sql.SqlServer](https://www.nuget.org/packages/OpenAutoMapper.Sql.SqlServer) | The SQL Server generator and runtime (brings `OpenAutoMapper.Sql`) |
| [OpenAutoMapper.Sql.Postgres](https://www.nuget.org/packages/OpenAutoMapper.Sql.Postgres) | The PostgreSQL generator and runtime over Npgsql: queries checked against what PostgreSQL itself describes (`oam sql prepare`) |
| [OpenAutoMapper.Sql.Testing](https://www.nuget.org/packages/OpenAutoMapper.Sql.Testing) | Schema checks: every query and table against a real database, one test each |
| [OpenAutoMapper.Cli](https://www.nuget.org/packages/OpenAutoMapper.Cli) | The `oam` tool: scaffolding, `oam sql prepare`, `oam sql verify`, `oam doctor` |

Guides: [SQL Mapping](https://ivahno.github.io/openmapper/sql.html) · [PostgreSQL](https://ivahno.github.io/openmapper/postgres.html) · [The oam Tool](https://ivahno.github.io/openmapper/cli.html)

---

## OData over view models, native (new in 1.3)

`OpenAutoMapper.OData` serves `$select`, `$filter`, `$orderby`, `$expand`, `$apply`, paging, `$count` and `$metadata` over your view models from a minimal API that publishes with Native AOT. A request becomes one batch of parameterized SQL composed around a base query you write with `[Sql]`, which the build checks; the code that reads rows and writes JSON is generated, with no runtime reflection.

```bash
dotnet add package OpenAutoMapper.OData
dotnet add package OpenAutoMapper.Sql.Postgres     # or OpenAutoMapper.Sql.SqlServer
```

```csharp
[ODataEntity]
public sealed partial record OrderDto
{
    public int Id { get; init; }
    public string Number { get; init; } = "";
    public decimal Total { get; init; }
    public List<OrderLineDto> Lines { get; init; } = [];   // a navigation: joins on OrderLineDto.OrderId
}

[ODataEntity]
public sealed partial record OrderLineDto
{
    public int Id { get; init; }
    public int OrderId { get; init; }
    public int Quantity { get; init; }
}

public static partial class OrderData
{
    [Sql("SELECT o.id, o.number, o.total FROM orders o WHERE o.tenant_id = @tenantId")]
    public static partial SqlSource<OrderDto> Orders(PostgresSession session, int tenantId);

    [Sql("SELECT l.id, l.order_id, l.quantity FROM order_lines l WHERE l.tenant_id = @tenantId")]
    public static partial SqlSource<OrderLineDto> Lines(PostgresSession session, int tenantId);
}

// Program.cs: one PostgresSession per request (the service takes it from the request's services), then the service.
var builder = WebApplication.CreateSlimBuilder(args);
builder.Services.AddSingleton(new NpgsqlSlimDataSourceBuilder(builder.Configuration.GetConnectionString("shop")!).Build());
builder.Services.AddScoped(sp => sp.GetRequiredService<NpgsqlDataSource>().CreateConnection());
builder.Services.AddScoped(sp => new PostgresSession(sp.GetRequiredService<NpgsqlConnection>(), commandTimeout: 30));
var app = builder.Build();

var odata = app.MapODataService<PostgresSession>("/odata");
odata.MapEntitySet("Orders", (session, user) => OrderData.Orders(session, user.TenantId()));       // TenantId(): your helper
odata.MapEntitySet("OrderLines", (session, user) => OrderData.Lines(session, user.TenantId()));
// GET /odata/Orders?$filter=Total gt 100&$orderby=Total desc&$top=10&$count=true&$expand=Lines
```

`user.TenantId()` is your own helper, not part of the library: it reads the tenant from the user's claims and throws
`ODataException(400, "MissingTenant", …)` when there is none. The guide shows one.

| Package | What it is |
|---|---|
| [OpenAutoMapper.OData](https://www.nuget.org/packages/OpenAutoMapper.OData) | `[ODataEntity]` and its generator, the query parser, the SQL composer, the JSON and `$metadata` writers, and `MapODataService`/`MapEntitySet` for minimal APIs |

Guide: [OData](https://ivahno.github.io/openmapper/odata.html)

---

## Quick Start

### 1. Install the NuGet package

```bash
dotnet add package OpenAutoMapper
```

### 2. Define a mapping profile

```csharp
using OpenAutoMapper;

public class OrderProfile : Profile
{
    public OrderProfile()
    {
        CreateMap<Order, OrderDto>();
    }
}
```

### 3. Create a configuration and mapper

```csharp
var config = new MapperConfiguration(cfg =>
{
    cfg.AddProfile<OrderProfile>();
});

var mapper = config.CreateMapper();
```

### 4. Map objects

```csharp
var order = new Order { Id = 1, CustomerName = "Jane Doe", Total = 49.99m };
var dto = mapper.Map<OrderDto>(order);
```

No reflection. No runtime code generation. Everything is emitted at compile time by the Roslyn source generator.

---

## Key Features

- **AOT-safe by design** — fully compatible with `PublishAot=true` and `TrimMode=full`
- **Zero reflection at runtime** — all mapping code is generated at compile time as plain C#
- **Zero-allocation flat maps** — simple property-to-property maps avoid heap allocations where possible
- **Direct extension methods** — `source.MapToDto()` calls bypass interface dispatch for maximum throughput on hot paths
- **AutoMapper-compatible API** — `Profile`, `CreateMap`, `ForMember`, `IMapper`, `ProjectTo<T>()` all work as expected
- **Compile-time diagnostics** — unmapped properties, open generics, and misconfiguration are reported as compiler warnings/errors (OM-series codes)
- **EF Core projections** — `CreateProjection<S,D>()` and `ProjectTo<T>()` translate to expression trees for efficient SQL generation
- **Dependency injection** — `services.AddAutoMapper()` works as a drop-in replacement
- **Init-only & record types** — `init` properties and positional records are mapped correctly
- **Constructor mapping** — `ForCtorParam()` maps values into constructor parameters for immutable types
- **ForAllMembers** — apply a configuration action (e.g., `Ignore()`) to every destination member at once
- **IncludeMembers** — flatten child objects from the source into the destination
- **Enum strategies** — map enums by name, by value, or case-insensitive via `CreateMap<S,D>().UseEnumMappingStrategy()`
- **AllowNullCollections** — preserve `null` collection properties instead of substituting empty collections
- **Dictionary-to-object mapping** — map `Dictionary<string, object>` keys to destination properties by name
- **Deep cloning** — `UseDeepCloning()` produces fully independent copies of object graphs
- **Multiple source mapping** — `IncludeSource<T>()` merges multiple source types into a single destination
- **Named mappings** — map the same type pair with different configurations using named/tagged profiles

---

## Performance

Benchmarked on .NET 10 (BenchmarkDotNet, Apple M-series, Release mode):

| Scenario | OpenAutoMapper | Mapperly 4.3 | Mapster 10.0 | AutoMapper 16.1 | Hand-written |
|---|---|---|---|---|---|
| Flat DTO (10 props) | **14.16 ns** | 14.68 ns | 21.14 ns | 59.82 ns | 13.70 ns |
| Nested DTO | **~19 ns** | ~19 ns | ~28 ns | ~85 ns | ~18 ns |
| Collection (100 items) | **~2.1 us** | ~2.1 us | ~3.5 us | ~8.2 us | ~2.0 us |
| Startup (cold start) | **~0 ms** | ~0 ms | ~5 ms | ~30 ms | N/A |

OpenAutoMapper matches hand-written performance when called via the generated extension method (`source.MapToDestDto()`). The `IMapper` interface path adds ~5 ns of dispatch overhead — use direct calls on hot paths.

### NativeAOT Performance

Under NativeAOT (where AutoMapper and Mapster cannot run):

| Scenario | OpenAutoMapper | Mapperly | Hand-written |
|---|---|---|---|
| Flat DTO | **14.62 ns** (0.94x) | 15.10 ns (0.98x) | 15.48 ns |
| Nested DTO | 19.86 ns (1.10x) | 19.61 ns (1.08x) | 18.10 ns |

> Run benchmarks yourself: `dotnet run --project tests/OpenAutoMapper.Benchmarks/ -c Release -- --filter '*Competitive*'`

---

## EF Core Projections

OpenAutoMapper generates `Expression<Func<S,D>>` trees that EF Core translates directly to SQL — no entity materialization, no N+1 queries:

```csharp
// Profile
public class OrderProfile : Profile
{
    public OrderProfile()
    {
        CreateProjection<Customer, CustomerDto>();
        CreateProjection<Address, AddressDto>();
        CreateProjection<Order, OrderSummaryDto>();
        CreateProjection<OrderLine, OrderLineDto>();
    }
}

// Query — generates a single SELECT with only the DTO columns
var summaries = await db.Orders
    .Where(o => o.Total > 100m)
    .OrderByDescending(o => o.Total)
    .ProjectToOrderSummaryDto()
    .Take(20)
    .ToListAsync();
```

The generator handles nested objects, nested collections, and convention-based flattening:

```csharp
// Nested object: Customer.Address → CustomerDto.Address (AddressDto)
var customers = db.Customers.ProjectToCustomerDto().ToList();

// Nested collection: Order.Lines → OrderDetailDto.Lines (List<OrderLineDto>)
var details = db.Orders.ProjectToOrderDetailDto().ToList();

// Flattening by convention: Order.Customer.Name → OrderDto.CustomerName
var orders = db.Orders.ProjectToOrderDto().ToList();
```

See the [EF Core sample](https://github.com/ivahno/openmapper/tree/main/samples/OpenAutoMapper.Samples.EfCore) for a complete working example, and the [Projections guide](https://ivahno.github.io/openmapper/projections.html) for the full API.

### Projection Limitations

The source generator emits expression trees at compile time. This means:

- **Navigation-chain `MapFrom` expressions** like `s.Customer.Name` or `s.Lines.Count` are not translated into the generated expression tree. Use convention-based flattening instead (name the DTO property `CustomerName` to auto-map from `Customer.Name`).
- **Runtime-only features** (`BeforeMap`, `AfterMap`, `Condition`, `ConstructUsing`) cannot be used in projections — they cannot be translated to SQL.
- **Dictionary properties** are not supported in projections and will emit diagnostic OM1042.

---

## What Makes This Different

AutoMapper is a mature, battle-tested library — but it relies heavily on runtime reflection and `Expression.Compile()`, which makes it incompatible with Native AOT and incurs startup and per-map overhead.

OpenAutoMapper takes a different approach:

1. **Roslyn source generator** — the mapping code is emitted as plain C# during compilation, not at runtime.
2. **No `Expression.Compile()`** — expressions are only used for EF Core `ProjectTo<T>()` projections (which are translated to SQL, not compiled).
3. **Same API surface** — if you know AutoMapper, you already know OpenAutoMapper. `Profile`, `CreateMap`, `ForMember`, `Ignore`, `ReverseMap`, `IMapper` — it is all here.
4. **Diagnostic-first** — misconfiguration is caught at compile time with clear OM-series diagnostic messages, not at runtime with cryptic exceptions.

---

## AOT Limitations

OpenAutoMapper is designed for Native AOT from the ground up. However, a few things to be aware of:

- **Open generic mappings** (`CreateMap(typeof(Wrapper<>), typeof(WrapperDto<>))`) are not supported — the generator needs concrete types.
- **Interface destination types** are not supported — the generator must know which concrete type to instantiate.
- **Dynamic/runtime map creation** is not available — all mappings must be declared at compile time.
- **Custom `ITypeConverter<S,D>` implementations** must be concrete, non-generic classes.

See the [AOT Guide](https://ivahno.github.io/openmapper/aot-guide.html) for full details.

---

## Migration from AutoMapper

Migrating from AutoMapper is a three-step process:

### Step 1: Replace the NuGet package

```bash
dotnet remove package AutoMapper
dotnet remove package AutoMapper.Extensions.Microsoft.DependencyInjection
dotnet add package OpenAutoMapper
dotnet add package OpenAutoMapper.DependencyInjection
```

### Step 2: Update the using statements

```diff
- using AutoMapper;
+ using OpenAutoMapper;
```

### Step 3: Build and fix diagnostics

```bash
dotnet build
```

The source generator will report any unsupported patterns as OM-series diagnostics. Fix those and you are done.

See the full [Migration Guide](https://ivahno.github.io/openmapper/migration-from-automapper.html) for a detailed walkthrough.

---

## Documentation

- [Getting Started](https://ivahno.github.io/openmapper/getting-started.html)
- [Configuration](https://ivahno.github.io/openmapper/configuration.html)
- [Collections](https://ivahno.github.io/openmapper/collections.html)
- [Projections (EF Core)](https://ivahno.github.io/openmapper/projections.html)
- [Advanced Topics](https://ivahno.github.io/openmapper/advanced.html)
- [Migration from AutoMapper](https://ivahno.github.io/openmapper/migration-from-automapper.html)
- [AOT Guide](https://ivahno.github.io/openmapper/aot-guide.html)
- [Diagnostics Reference](https://ivahno.github.io/openmapper/diagnostics.html)
- [SQL Mapping](https://ivahno.github.io/openmapper/sql.html): build-time SQL without an ORM (`OpenAutoMapper.Sql`, `OpenAutoMapper.Sql.SqlServer`)
- [PostgreSQL](https://ivahno.github.io/openmapper/postgres.html): the PostgreSQL provider and `oam sql prepare` (`OpenAutoMapper.Sql.Postgres`)
- [OData](https://ivahno.github.io/openmapper/odata.html): OData over view models, native and AOT-friendly (`OpenAutoMapper.OData`)
- [The oam Tool](https://ivahno.github.io/openmapper/cli.html): scaffolding and schema checks (`OpenAutoMapper.Cli`)

---

## Contributing

Contributions are welcome! Please see the following guidelines:

1. Fork the repository and create a feature branch from `main`.
2. Ensure all existing tests pass: `dotnet test`
3. Add tests for any new functionality.
4. Run `dotnet build -c Release` to confirm no warnings-as-errors.
5. Submit a pull request with a clear description of the change.

### Building from Source

```bash
git clone https://github.com/OpenAutoMapper/OpenAutoMapper.git
cd OpenAutoMapper
dotnet restore
dotnet build -c Release
dotnet test
```

---

## License

This project is licensed under the [MIT License](https://github.com/ivahno/openmapper/blob/main/LICENSE).

Copyright (c) 2026 D. Ivahno
