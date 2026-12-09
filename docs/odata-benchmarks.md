---
layout: default
title: OData Benchmarks
nav_order: 12
---

# OData Benchmarks

**Status: final.** Measured on commit 179e1f6, on an Apple M1 Max (10 cores, 64 GiB) with macOS 26.5.2. No other
builds or agents ran during the run; desktop applications kept the 1-minute load average at 6 to 10 (6.35 at the start,
8.00 at the end). Each setup was measured in 3 interleaved rounds; the tables show the median, with the range of the 3
round values in brackets.

The question: on the same data and the same URLs, how does the native OData path (the sample
`samples/OpenAutoMapper.Samples.OData`, published with Native AOT) compare with the standard stack,
Microsoft.AspNetCore.OData + EF Core?

## Summary

- **On the sample's own queries the native sample is 1.5 to 2 times as fast as the standard stack.** Typical: p50
  0.99 ms against 1.98 ms, and 6,763 against 3,595 requests/s. `$expand`: p50 1.51 ms against 2.31 ms, and 5,369
  against 2,953 requests/s. The typical and expand URLs ask for `$count=true`, which costs the standard stack a second
  round trip.
- **On the simplest queries the gap is small, and on `$count` the standard stack ties.** `/$count` with a filter: p50
  0.95 ms on the standard stack against 1.01 ms natively, and under load it served more, 6,838 against 6,071
  requests/s (the native rounds ranged from 5,897 to 8,033). `$apply=groupby`: 1.04 ms natively against 1.09 ms.
  `$top=10`, `$select` and `$orderby`+`$skip`: 13 to 16% slower on the standard stack. Under load it serves 76 to 86% of
  the native throughput on these and on groupby.
- **Where else the standard stack is ahead: some tails, and the size on disk.** At p99 its `$expand` tail is shorter: 5.07 ms against 6.20 ms
  natively (5.53 ms on the JIT). So is its `$select` p99 (2.44 against 2.58 ms), and its p95 on `$count` and `$select`
  is level with the native one or slightly lower. On the typical URL its tail is twice the native one (p99 4.61
  against 2.24 ms). On disk the framework-dependent app is smaller: 11.6 MiB against the 17.6 MiB native binary, where
  the .NET runtime (113.6 MiB) is already installed.
- **Allocations: the standard stack allocates 9 to 13 times more per request** (154 to 435 KB against 16 to 49 KB).
- **Startup and memory are where Native AOT pays:** first database-backed 200 after 79 ms against 1,142 ms; 35 to
  39 MiB resident against 251 to 270 MiB.
- **Native AOT does not make warm requests faster.** The same sample on the JIT (b) has a p50 within 8% of (a) either
  way (lower on five URLs, higher on typical and expand) and more throughput on every URL (2 to 13%, and 30% on
  `$count`). What AOT buys is startup (79 ms against 292 ms) and memory (35 to 39 MiB against 120 to 124 MiB).
- **The standard stack cannot be published with Native AOT.** With the repository's settings the build fails. With
  warnings allowed it publishes, with 99 trim/AOT warning lines, then aborts at startup in Microsoft.OData.ModelBuilder.
- **Native sample:**

  | Check | Measured | Target | Result |
  |---|---|---|---|
  | typical p50 | 0.99 ms | ≤ 1.5 ms | pass |
  | `$expand` p50 | 1.51 ms | ≤ 2 ms | pass |
  | cold start | 79 ms | ≤ 250 ms | pass |
  | allocations | 16 to 49 KB per request | recorded | done |
  | comparison with Microsoft.AspNetCore.OData + EF Core | this page | done | done |

## Results

Medians of 3 rounds; the range of the 3 round values is in brackets. Latency is the time
from sending the request to reading the whole response; it includes the Python client's own overhead, the same for
every setup. (d) does not appear: it does not start.

### Cold start, memory, size

| Setup | Cold start to first DB-backed 200 | RSS after the k6 load | RSS after the latency runs | On disk |
|---|---|---|---|---|
| (a) native sample, AOT | **79 ms** (75-81) | **39 MiB** (39-40) | **35 MiB** (35-36) | **17.6 MiB** (one file) |
| (b) native sample, JIT | 292 ms (274-300) | 124 MiB (124-124) | 120 MiB (120-121) | 2.8 MiB + shared runtime 113.6 MiB |
| (c) AspNetCore.OData + EF Core, JIT | 1,142 ms (1,073-1,159) | 270 MiB (266-270) | 251 MiB (247-255) | 11.6 MiB + shared runtime 113.6 MiB |
| (d) AspNetCore.OData + EF Core, AOT | does not start | | | 45.0 MiB (one file) |

Cold start is the median of 15 spawns, 5 per round (the range is that of the 3 round medians), with warm OS file
caches. The RSS figures come after 16 concurrent connections of load, so they are not comparable with `bench.py`'s RSS,
which it takes after 440 sequential requests.

### Sequential keep-alive latency, p50 (ms)

1,000 requests per URL on one connection, after the warm-up and the load.

| URL | (a) native, AOT | (b) native, JIT | (c) AspNetCore.OData + EF Core | (c) / (a) |
|---|---|---|---|---|
| typical | **0.99** (0.96-1.20) | 1.00 (0.99-1.22) | 1.98 (1.94-2.01) | 2.00 |
| expand | **1.51** (1.47-1.58) | 1.63 (1.35-1.72) | 2.31 (2.22-2.43) | 1.53 |
| top10 | **1.10** (0.90-1.17) | 1.01 (0.99-1.08) | 1.25 (1.18-1.34) | 1.13 |
| count | **1.01** (0.93-1.06) | 1.00 (0.96-1.01) | 0.95 (0.93-0.97) | 0.94 |
| select3 | **1.01** (0.94-1.08) | 0.98 (0.96-1.01) | 1.17 (1.14-1.19) | 1.16 |
| orderby-skip | **1.13** (0.96-1.13) | 1.08 (1.03-1.11) | 1.30 (1.23-1.31) | 1.16 |
| groupby | **1.04** (0.94-1.09) | 1.00 (0.99-1.05) | 1.09 (0.99-1.13) | 1.04 |

### Sequential keep-alive latency, p95 and p99 (ms)

| URL | (a) p95 | (b) p95 | (c) p95 | (a) p99 | (b) p99 | (c) p99 |
|---|---|---|---|---|---|---|
| typical | 1.47 | 1.78 | 2.71 | 2.24 | 2.99 | 4.61 |
| expand | 2.85 | 3.53 | 3.62 | 6.20 | 5.53 | 5.07 |
| top10 | 1.51 | 1.65 | 1.57 | 2.38 | 2.60 | 2.81 |
| count | 1.39 | 1.49 | 1.35 | 2.14 | 2.71 | 2.89 |
| select3 | 1.58 | 1.50 | 1.52 | 2.58 | 2.86 | 2.44 |
| orderby-skip | 1.58 | 1.88 | 1.70 | 2.11 | 4.14 | 2.60 |
| groupby | 1.40 | 1.75 | 1.48 | 2.11 | 3.58 | 2.26 |

The tails vary most between rounds (the ranges are in the raw log). At p99 the standard stack has the shortest
`$expand` tail of the three setups: 5.07 ms, against 6.20 ms natively and 5.53 ms on the JIT.

### Throughput (requests/s)

k6, 16 keep-alive connections, 8 s per URL. Every response was a 200.

| URL | (a) native, AOT | (b) native, JIT | (c) AspNetCore.OData + EF Core | (c) / (a) |
|---|---|---|---|---|
| typical | 6,763 (5,477-6,836) | 6,891 (6,838-6,991) | 3,595 (3,261-3,652) | 0.53 |
| expand | 5,369 (4,164-5,628) | 5,545 (5,392-5,641) | 2,953 (2,660-3,026) | 0.55 |
| top10 | 6,418 (5,516-6,888) | 7,058 (7,003-7,078) | 5,538 (5,154-5,735) | 0.86 |
| count | 6,071 (5,897-8,033) | 7,921 (7,877-8,070) | 6,838 (6,423-6,956) | 1.13 |
| select3 | 6,643 (5,524-7,352) | 7,511 (7,440-7,586) | 5,737 (5,430-5,930) | 0.86 |
| orderby-skip | 6,775 (4,941-6,806) | 7,019 (6,880-7,239) | 5,182 (4,670-5,203) | 0.76 |
| groupby | 7,247 (5,597-7,482) | 7,431 (7,379-8,252) | 6,089 (5,662-6,379) | 0.84 |

Latency under that load, p50 / p99 (ms):

| URL | (a) native, AOT | (b) native, JIT | (c) AspNetCore.OData + EF Core |
|---|---|---|---|
| typical | 2.15 / 5.26 | 2.11 / 4.99 | 3.94 / 10.07 |
| expand | 2.71 / 6.67 | 2.60 / 6.62 | 4.77 / 11.56 |
| top10 | 2.12 / 6.44 | 2.04 / 5.44 | 2.44 / 7.28 |
| count | 2.20 / 5.80 | 1.84 / 4.10 | 1.91 / 6.07 |
| select3 | 2.05 / 6.87 | 1.91 / 4.69 | 2.25 / 7.55 |
| orderby-skip | 2.13 / 5.55 | 2.06 / 5.20 | 2.53 / 8.86 |
| groupby | 2.00 / 4.83 | 1.95 / 4.68 | 2.17 / 7.02 |

### Allocations per request (bytes)

3,000 sequential requests per URL, after a k6 warm-up. Everything the process allocates during the requests is
counted, Kestrel included. (b) and (c) are the exact reading through the startup hook. (a) is the runtime's EventPipe
allocation counter, read with dotnet-counters: a native binary cannot load the hook. Measured both ways on (b) and
(c), the counter agrees with the hook within 0.6% on (b) and 0.8% on (c), on every URL.

| URL | (a) native, AOT | (b) native, JIT | (c) AspNetCore.OData + EF Core | (c) / (a) |
|---|---|---|---|---|
| typical | **26,587** | 25,980 | 256,579 | 9.7 |
| expand | **48,753** | 47,786 | 435,485 | 8.9 |
| top10 | **18,872** | 18,461 | 161,851 | 8.6 |
| count | **16,346** | 15,848 | 181,245 | 11.1 |
| select3 | **16,884** | 16,376 | 220,148 | 13.0 |
| orderby-skip | **20,563** | 20,099 | 185,979 | 9.0 |
| groupby | **17,347** | 16,957 | 153,999 | 8.9 |

The native sample allocates 2 to 3% less on the JIT than with AOT (counter against counter, 1.6 to 3.3%).

## Setups

| | Server | Build | Runs on |
|---|---|---|---|
| (a) | the native sample, PostgreSQL only (`-p:Providers=postgres`) | Native AOT, as `eng/odata-sample-ci.sh` publishes it | a single native binary |
| (b) | the same sample | JIT, framework-dependent publish (`-p:PublishAot=false`) | the shared .NET 11 runtime |
| (c) | Microsoft.AspNetCore.OData + EF Core (`tests/OpenAutoMapper.Benchmarks.OData.Comparison`) | JIT, framework-dependent publish | the shared .NET 11 runtime |
| (d) | the same app as (c) | `-p:PublishAot=true` | does not run (see [Native AOT for the standard stack](#native-aot-for-the-standard-stack)) |

All four serve the same database: one PostgreSQL 18 container seeded from the sample's
`eng/odata-harness/db/postgres/init.sql` (two tenants, 60 orders, 180 lines, 10 customers, 6 products). The driver checks
`pg_stat_activity` on that container while each server runs, so no server reads another database.

### The standard stack, as written

`tests/OpenAutoMapper.Benchmarks.OData.Comparison` is the way the Microsoft.AspNetCore.OData documentation builds a
service: an `ODataConventionModelBuilder` model of the sample's view models (`OrderDto`, `OrderLineDto`,
`CustomerDto`, `ProductDto`, member for member), one `ODataController` per entity set, and `[EnableQuery]` on an action
that returns an `IQueryable` of the view model, projected from EF Core entities with `Select`. The same rules as the
sample:

- **Tenant.** The `X-Tenant` header (the sample's development mode). EF Core applies it the documented way for
  multi-tenancy: global query filters on orders and lines read a `TenantId` property of the context, which the
  controller sets before the query; customers are those with an order in the tenant; products are global.
- **Limits.** `PageSize = 100`, `MaxTop = 100` and `MaxExpansionDepth = 2`, as the sample's `ODataLimits` defaults,
  and `MaxOrderByNodeCount = 5` (no URL here orders by more than one key).
- **EF Core.** `AddDbContextPool`, `NoTracking`, Npgsql with `Maximum Pool Size=20` as the sample.

Choices that favour the standard stack, made so that the comparison measures the stack and not a naive app:

- **Navigations are projected only when the request uses them.** A projection with every navigation in it makes EF
  Core load each order's lines and customer for a plain `$top=10`. The app removes the bindings of navigations that
  neither `$expand` nor `$filter`/`$orderby`/`$apply` uses (what AutoMapper's `ExplicitExpansion` does).
- **The projections are static and each pruned variant is built once.** A first version built the projection with the
  tenant captured in each request: 107 µs and 43 KB per request before EF Core saw the query. A plain inline `Select`
  of the 18 scalar members costs 12 µs and 14 KB per request. The cached projections cost a dictionary lookup instead,
  so the standard stack here is a little cheaper than typical code that writes its `Select` inline.

Two things the standard stack does differently, by design:

- `$count=true` is a second database round trip (`SELECT count(*)` after the page); the native path counts in the same
  batch. The typical and the expand URLs both ask for a count.
- The app uses `WebApplication.CreateBuilder` and MVC controllers, the documented hosting for Microsoft.AspNetCore.OData;
  the sample uses `CreateSlimBuilder` and minimal APIs.

## URLs

All requests send `X-Tenant: 1` (tenant 1 has 40 orders). The first two are the sample's own `bench.py` URLs,
imported from it.

| Name | URL (decoded) |
|---|---|
| typical | `/odata/Orders?$filter=Total gt 100 and contains(CustomerName,'a')&$orderby=Total desc&$top=10&$count=true&$select=Id,Number,Total,CustomerName` |
| expand | `/odata/Orders?$filter=Total gt 100&$orderby=Total desc&$top=10&$count=true&$select=Id,Number,Total&$expand=Lines($select=Product,Quantity;$orderby=Quantity desc;$top=3)` |
| top10 | `/odata/Orders?$top=10` (all 18 members) |
| count | `/odata/Orders/$count?$filter=Status eq 'Paid' and Total gt 500` |
| select3 | `/odata/Orders?$select=Id,Number,Total` (40 rows) |
| orderby-skip | `/odata/Orders?$orderby=CreatedAt desc&$skip=10&$top=10` |
| groupby | `/odata/Orders?$apply=groupby((Status),aggregate(Total with sum as Sum,$count as Count))` |

Every URL could be expressed in Microsoft.AspNetCore.OData, and EF Core translated each one to a single SQL statement
(plus the count query where `$count=true`); nothing was evaluated on the client.

## Correctness first

Before measuring, `compare.py check` sends every URL to (a), (b) and (c), for tenant 1 and tenant 2, and compares the
responses: status, `@odata.count`, the ids in order, and every value after normalizing representation.

- **Same rows everywhere.** Ids, counts, `$count` and the groups agree on all 14 URL × tenant pairs, and (b) answers
  exactly as (a).
- **One value difference: ties in a nested `$top`.** For the expand URL on tenant 2, three orders have lines with the
  same `Quantity`, and the two services keep different lines among them. For order 33 the third line is `Widget`
  (id 332) natively and `Doohickey` (id 335) on the standard stack, both with quantity 4. The native composer breaks
  ties by the key. Microsoft.AspNetCore.OData orders the nested `$top` by `Quantity` only
  (`ROW_NUMBER() OVER (PARTITION BY order_id ORDER BY quantity DESC)`), so its choice depends on the plan. OData leaves
  the order of ties unspecified, so both answers are valid. The benchmark runs tenant 1, where there is no tie.
- **Representation differences (same value, different text):** `CreatedAt` `+00:00` (native) vs `Z` (standard);
  `DeliveryTime` `09:07:13` vs `09:07:13.0000000`; flags enums `Express,Fragile` vs `Express, Fragile`; and
  Microsoft.AspNetCore.OData writes `"@odata.id": null` in every `$apply` row.

## Method

Driver: `eng/odata-bench.sh` (publishes, starts the database, checks, measures) and
`tests/OpenAutoMapper.Benchmarks.OData.Comparison/bench/compare.py`. Per round, each setup in turn (the order rotates
between rounds, so drifting load spreads over all setups):

1. **Cold start:** spawn the server, poll until the typical URL (database-backed) answers 200; 5 spawns.
2. **Warm-up:** 4 s of k6 load per URL, not measured. A few seconds of sequential requests are not enough for the JIT
   setups: in a trial with an earlier build of (c), its `$top=10` p50 still fell from 2.49 ms to 1.76 ms after a second
   8-second warm-up.
3. **Throughput:** k6, 16 keep-alive connections, 8 s per URL; every response must be 200.
4. **Latency:** 1,000 sequential requests per URL on one keep-alive connection (Python `http.client`, which adds the
   same client overhead to every setup), after 0.5 s of sequential warm-up; p50, p95, p99.
5. **RSS** (`ps`) after the load and after the latency runs.

Then **allocations per request**, once per setup: after a k6 warm-up, 3,000 sequential requests per URL, with idle
gaps between URLs. On the JIT setups the app's assembly is loaded into the server as a `DOTNET_STARTUP_HOOKS` hook
that reports `GC.GetTotalAllocatedBytes(precise: true)` on a local port, and the driver reads it before and after. On
every setup, the native binary included (it has EventPipe), dotnet-counters records the runtime's
`dotnet.gc.heap.total_allocated` counter each second, and the driver sums it over each window minus the idle rate. Where
both exist they agree within 0.8%. The count includes everything the process allocates in the window: Kestrel, the
OData layer, EF Core or the native composer, Npgsql, and the JSON writer.

**Sizes:** the native binary (symbols excluded); for the JIT setups the framework-dependent publish folder, which also
needs the shared runtime (Microsoft.NETCore.App 11.0.0, 85.1 MiB, and Microsoft.AspNetCore.App 11.0.0, 28.5 MiB).

**GC:** Server GC with DATAS in every setup: `System.GC.Server=true` in (b) and (c)'s runtimeconfig, and
`System.GC.Server=true`, `System.GC.DynamicAdaptationMode=1` in (a)'s ILC knobs. This drives the RSS figures.

## Native AOT for the standard stack

Setup (d) is the comparison app published with `-p:PublishAot=true`, nothing else changed and nothing suppressed.

**1. With the repository's settings (`TreatWarningsAsErrors=true`), the build fails.** The AOT analyzers flag the app's
own code, and warnings are errors here:

```text
Data/AppDb.cs(10,62): error IL2026: Using member 'Microsoft.EntityFrameworkCore.DbContext.DbContext(DbContextOptions)' which has 'RequiresUnreferencedCodeAttribute' can break functionality when trimming application code. EF Core isn't fully compatible with trimming, and running the application may generate unexpected runtime failures. Some specific coding pattern are usually required to make trimming work properly, see https://aka.ms/efcore-docs-trimming for more details.
Data/AppDb.cs(10,62): error IL3050: Using member 'Microsoft.EntityFrameworkCore.DbContext.DbContext(DbContextOptions)' which has 'RequiresDynamicCodeAttribute' can break functionality when AOT compiling. EF Core isn't fully compatible with NativeAOT, and running the application may generate unexpected runtime failures.
Program.cs(16,1): error IL2026: Using member 'Microsoft.Extensions.DependencyInjection.MvcServiceCollectionExtensions.AddControllers(IServiceCollection)' which has 'RequiresUnreferencedCodeAttribute' can break functionality when trimming application code. MVC does not currently support trimming or native AOT. https://aka.ms/aspnet/trimming
```

**2. With `-p:TreatWarningsAsErrors=false` (the default of a new project), it publishes** a 45.0 MiB binary. The
publish log has 99 distinct IL warning lines; three of them are the analyzer's copies of ILC warnings for the same call
sites. By code: 80 × IL2026, 2 × IL3050, 1 × IL3000, 9 × IL2104 and 7 × IL3053. Most IL2026 lines come
from MVC (model binding, application parts, diagnostics). These assemblies report trim (IL2104) or AOT (IL3053)
warnings of their own: Microsoft.AspNetCore.Mvc, .Mvc.ApiExplorer, .Mvc.Core, .Mvc.DataAnnotations,
**Microsoft.AspNetCore.OData**, **Microsoft.OData.Edm**, **Microsoft.OData.ModelBuilder**,
**Microsoft.EntityFrameworkCore**, **Microsoft.EntityFrameworkCore.Relational** and
**Npgsql.EntityFrameworkCore.PostgreSQL**.

**3. The binary aborts at startup (exit code 134) and never serves a request.** The OData model builder no longer sees
the `[Key]` of the view models:

```text
Unhandled exception. System.InvalidOperationException: The entity set 'Orders' is based on type 'OpenAutoMapper.Benchmarks.OData.Comparison.OrderDto' that has no keys defined.
   at Microsoft.OData.ModelBuilder.ODataModelBuilder.ValidateModel(IEdmModel)
   at Microsoft.OData.ModelBuilder.ODataConventionModelBuilder.GetEdmModel()
   at Program.<>c.<<Main>$>b__0_1(ODataOptions)
   at Microsoft.Extensions.Options.OptionsFactory`1.CreateAndConfigure(String)
   ...
   at Microsoft.AspNetCore.OData.Routing.ODataRoutingApplicationModelProvider..ctor(IOptions`1 options)
```

**A manual diagnostic probe, not part of the script or the measurements.** To see which layer fails next, the app's own
assembly was rooted (`<TrimmerRootAssembly>`, through a targets file outside the repository), once, before this run; its
logs are not among this run's. The binary then fails one step later, still in the OData model builder: `Enum.GetValues` needs an array type that AOT did not generate.

```text
Unhandled exception. System.NotSupportedException: 'OpenAutoMapper.Benchmarks.OData.Comparison.OrderStatus[]' is missing native code or metadata. This can happen for code that is not compatible with trimming or AOT. ...
   at System.Array.CreateInstance(Type elementType, Int32 length)
   at System.RuntimeType.GetEnumValues()
   at Microsoft.OData.ModelBuilder.ODataConventionModelBuilder.AddEnumType(Type)
   ...
   at Microsoft.AspNetCore.Builder.ControllerEndpointRouteBuilderExtensions.MapControllers(IEndpointRouteBuilder)
```

So the first layer that fails at run time is Microsoft.OData.ModelBuilder, at startup. **MVC's controller discovery
and EF Core were never reached, so nothing about their AOT behaviour at run time was observed here.** EF Core's own
documentation adds that Native AOT needs a compiled model and precompiled queries, and that queries composed at run
time are not supported. Those are exactly the queries `[EnableQuery]` composes. This is documentation, not something
this run tested. Getting further would mean working around the warnings, which is what this comparison does not do.
For the same reason there is no (d) row in the results.

## Caveats

- **Conditions.** No other builds, test runs or agents ran during the run; desktop applications did. The 1-minute load
  average was 6.35 at the start and 8.00 at the end, on 10 cores (`uptime`'s 5- and 15-minute averages read 11 to 15;
  at the end they also cover the benchmark's own processes). Interleaved rounds and medians soften such load, they
  don't remove it. The k6 figures are the most exposed, because the server, k6 and Docker's VM share the cores: (a)'s
  throughput varied most between rounds (5,897 to 8,033 requests/s on `$count`).
- **Code.** Measured on commit 179e1f6. Later commits changed the measured code: the generated writer checks every
  member for NULL, PostgreSQL parameters are sent at the column's width, and `ge`/`le` gained a both-null branch. An
  A/B on commit cb15132 checked them. It ran the native PostgreSQL-only binaries of both commits, interleaved, 3 rounds
  each, with `eng/odata-harness/bench.py` against the same seeded database. Medians: typical p50 1.31 ms (179e1f6)
  vs 1.28 ms (cb15132), `$expand` p50 1.66 vs 1.64 ms, cold start 90 vs 91 ms. There was no regression. The absolute
  figures are higher than in the tables above because the machine's load average was about 16 during the A/B.
- **Warm-up.** Each setup gets 4 s of k6 load per URL before anything is measured (5,100 to 32,800 requests per URL).
  The median change of p50 from the first half of a latency run to the second is -0.2% for (a), +0.8% for (b) and
  -0.2% for (c). The native binary cannot tier, so its figure is the noise level, and the JIT setups show no sign of
  still warming up (`report` prints these).
- **Versions.** The standard stack is EF Core 10.0.15 with Npgsql.EntityFrameworkCore.PostgreSQL 10.0.4 (Npgsql
  10.0.4), Microsoft.AspNetCore.OData 9.7.0, Microsoft.OData.Core 8.5.0 and Microsoft.OData.ModelBuilder 2.0.0, running
  on .NET 11.0.0 like the sample. These are the versions pinned in `Directory.Packages.props`. EF Core 11.0.1 and
  Npgsql.EntityFrameworkCore.PostgreSQL 11.0.0 are also stable but were not measured. Microsoft.AspNetCore.OData 10 is
  still in preview. The sample uses Npgsql 10.0.3, the library floor.
- **The standard stack is the favourable version** (see [The standard stack, as written](#the-standard-stack-as-written)):
  navigations are projected only when used, the projections are cached, `DbContext` pooling, no tracking.
- **What the stacks do differently by design.** `$count=true` is a second round trip on the standard stack. Hosting
  differs: MVC controllers and `CreateBuilder` against minimal APIs and `CreateSlimBuilder`. Both are part of what each
  stack is.
- **The dataset is small** (60 orders). Every query is dominated by fixed per-request costs (HTTP, parsing,
  composition, the round trip, serialization), not by the database. With large tables both stacks would spend more of
  each request in PostgreSQL, so the ratios should shrink; that was not measured.
- **Allocations** count everything the process allocates during the requests, Kestrel included. For (a) they come from
  the runtime's EventPipe counter: on (b) that counter agrees with the exact `GC.GetTotalAllocatedBytes` reading within
  0.6%. The allocation pass ran in the same run, right after the timed rounds, on the same binaries and database.
- **Cold start** is measured with warm OS file caches: the binaries were just published, and every round spawns each
  server 5 times. A first start after a reboot is slower for every setup.
- **One machine, one OS:** Apple M1 Max (10 cores, 64 GiB), macOS 26.5.2, PostgreSQL 18.7 in Docker 29.8.2 (an arm64
  Linux VM), .NET SDK 11.0.100, k6 1.6.0, Python 3.11.5. The script is written for macOS (`sysctl`, `stat -f`).

## Reproduce

Docker, k6 and the .NET 11 SDK; about 40 minutes:

```sh
eng/odata-bench.sh               # 3 rounds; --rounds N, --keep (leave the database running)
```

It starts and seeds its own PostgreSQL 18 (compose project `oam-odata-bench`, container `oam-bench-pg`,
`127.0.0.1:35432`) and removes it at the end. It publishes the four setups, records the AOT attempt, runs the
correctness check (and stops if the services disagree), then measures. The full output goes to
`validation-screenshots/odata/logs/bench-comparison.txt` and the raw numbers to `bench-comparison.json` (git-ignored).
The code is in `tests/OpenAutoMapper.Benchmarks.OData.Comparison` (the app and `bench/compare.py`).
