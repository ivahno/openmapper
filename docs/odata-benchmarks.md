---
layout: default
title: OData Benchmarks
nav_order: 12
---

# OData Benchmarks

**Status: preliminary.** These numbers come from a machine that was busy with other builds and test runs at the same
time: the load average on its 10 cores was 18 to 24 when the run started and 66 when it ended. Each setup was measured in 3 interleaved rounds and the
tables show the median; the spread is in brackets. The coordinator will re-run `eng/odata-bench.sh` on a quiet
machine before these numbers are quoted anywhere.

The question: on the same data and the same URLs, how does the native OData path (the sample
`samples/OpenAutoMapper.Samples.OData`, published with Native AOT) compare with the standard stack,
Microsoft.AspNetCore.OData + EF Core?

## Summary

- **The native sample is about twice as fast as the standard stack on the sample's own queries.** Typical: p50
  1.10 ms against 2.15 ms, and 7,097 against 3,448 requests/s. `$expand`: p50 1.42 ms against 2.44 ms. The typical and
  expand URLs ask for `$count=true`, which costs the standard stack a second round trip.
- **On the simplest queries the gap is small, and on `$count` there is none.** `/$count` with a filter: p50 0.97 ms
  natively against 0.98 ms, which is equal within noise. `$apply=groupby`: 1.00 ms against 1.13 ms. `$top=10`,
  `$select` and `$orderby`+`$skip`: 25 to 30% slower on the standard stack. Under load it serves 77 to 86% of the
  native throughput on these. In the medians of latency, throughput, allocations, startup and memory, the standard
  stack did not beat the native sample anywhere. Its one smaller figure is on disk: 11.6 MiB of framework-dependent
  app against the 18.2 MiB native binary, where the .NET runtime (113.6 MiB) is already installed.
- **Allocations: the standard stack allocates 5 to 8 times more per request** (154 to 436 KB against 28 to 59 KB).
- **Startup and memory are where Native AOT pays:** first database-backed 200 after 74 ms against 1,173 ms; 37 to
  42 MiB resident against 263 to 270 MiB.
- **Native AOT is not what makes the sample fast once it is warm.** The same sample on the JIT (b) is as fast or
  slightly faster: p50 1 to 8% lower, throughput 1 to 9% higher. AOT buys startup (74 ms against 311 ms) and memory
  (37 MiB against 126 MiB).
- **The standard stack cannot be published with Native AOT.** With the repository's settings the build fails. With
  warnings allowed it publishes, with 99 trim/AOT warning lines, then aborts at startup in Microsoft.OData.ModelBuilder.
- **Native sample, on this noisy machine:**

  | Check | Measured | Target | Result |
  |---|---|---|---|
  | typical p50 | 1.10 ms | ≤ 1.5 ms | pass |
  | `$expand` p50 | 1.42 ms | ≤ 2 ms | pass |
  | cold start | 74 ms | ≤ 250 ms | pass |
  | allocations | 28 to 59 KB per request | recorded | done |
  | comparison with Microsoft.AspNetCore.OData + EF Core | this page | done | done |

  The same binary's earlier `eng/odata-harness/bench.py` figures were 79 ms, 1.10 ms and 1.41 ms. That this run matches them
  suggests the sequential latencies were not badly distorted by the load on the machine. Throughput (k6, the server and
  Docker's VM share the CPUs) is more exposed to it.

## Results

Medians of 3 rounds; the range of the 3 round values is in brackets. Latency is the time
from sending the request to reading the whole response; it includes the Python client's own overhead, the same for
every setup. (d) does not appear: it does not start.

### Cold start, memory, size

| Setup | Cold start to first DB-backed 200 | RSS after the k6 load | RSS after the latency runs | On disk |
|---|---|---|---|---|
| (a) native sample, AOT | **74 ms** (51-90) | **42 MiB** (41-42) | **37 MiB** (36-38) | **18.2 MiB** (one file) |
| (b) native sample, JIT | 311 ms (297-315) | 130 MiB (129-131) | 126 MiB (124-128) | 2.8 MiB + shared runtime 113.6 MiB |
| (c) AspNetCore.OData + EF Core, JIT | 1,173 ms (1,162-1,186) | 270 MiB (266-274) | 263 MiB (260-265) | 11.6 MiB + shared runtime 113.6 MiB |
| (d) AspNetCore.OData + EF Core, AOT | does not start | | | 45.0 MiB (one file) |

Cold start is the median of 15 spawns, 5 per round, with warm OS file caches. The RSS figures come after 16
concurrent connections of load, so they are not comparable with `bench.py`'s 45 MiB, which it takes after 440
sequential requests.

### Sequential keep-alive latency, p50 (ms)

1,000 requests per URL on one connection, after the warm-up and the load.

| URL | (a) native, AOT | (b) native, JIT | (c) AspNetCore.OData + EF Core | (c) / (a) |
|---|---|---|---|---|
| typical | **1.10** (1.07-1.13) | 1.08 (1.03-1.08) | 2.15 (1.81-2.19) | 1.95 |
| expand | **1.42** (1.40-1.72) | 1.41 (1.37-1.42) | 2.44 (2.40-2.50) | 1.72 |
| top10 | **1.05** (1.03-1.06) | 0.97 (0.97-1.03) | 1.33 (1.32-1.41) | 1.27 |
| count | **0.97** (0.95-0.99) | 0.91 (0.91-0.97) | 0.98 (0.93-1.13) | 1.01 |
| select3 | **0.98** (0.97-1.00) | 0.94 (0.91-0.97) | 1.23 (1.18-1.57) | 1.26 |
| orderby-skip | **1.05** (1.05-1.22) | 1.00 (0.98-1.00) | 1.37 (1.32-1.80) | 1.30 |
| groupby | **1.00** (1.00-1.17) | 0.95 (0.92-0.95) | 1.13 (1.13-1.36) | 1.13 |

### Sequential keep-alive latency, p95 and p99 (ms)

| URL | (a) p95 | (b) p95 | (c) p95 | (a) p99 | (b) p99 | (c) p99 |
|---|---|---|---|---|---|---|
| typical | 1.55 | 1.36 | 3.15 | 2.52 | 2.38 | 6.59 |
| expand | 3.20 | 3.17 | 4.85 | 7.42 | 8.15 | 7.65 |
| top10 | 1.76 | 1.65 | 2.60 | 4.04 | 4.28 | 5.37 |
| count | 1.35 | 1.54 | 1.60 | 2.56 | 2.68 | 3.36 |
| select3 | 1.24 | 1.69 | 1.83 | 2.06 | 3.46 | 4.39 |
| orderby-skip | 1.52 | 1.45 | 2.51 | 3.22 | 2.95 | 6.08 |
| groupby | 1.44 | 1.59 | 1.56 | 2.92 | 2.74 | 3.01 |

The tails are where the busy machine shows most (the full ranges are in the raw log). At p99 the expand URL is a
tie: 7.42, 8.15 and 7.65 ms. So is groupby, at 2.92, 2.74 and 3.01 ms.

### Throughput (requests/s)

k6, 16 keep-alive connections, 8 s per URL. Every response was a 200.

| URL | (a) native, AOT | (b) native, JIT | (c) AspNetCore.OData + EF Core | (c) / (a) |
|---|---|---|---|---|
| typical | 7,097 (5,003-7,189) | 7,287 (6,986-7,306) | 3,448 (3,129-3,542) | 0.49 |
| expand | 5,285 (2,162-5,587) | 5,641 (5,478-5,721) | 2,791 (1,561-2,836) | 0.53 |
| top10 | 7,078 (4,176-7,159) | 7,455 (6,020-7,480) | 5,504 (4,667-5,545) | 0.78 |
| count | 8,269 (8,211-8,503) | 8,379 (8,231-8,499) | 6,851 (6,826-7,248) | 0.83 |
| select3 | 7,396 (7,232-7,723) | 8,070 (7,857-8,108) | 5,689 (5,577-5,750) | 0.77 |
| orderby-skip | 6,958 (5,948-7,204) | 7,484 (7,404-7,492) | 5,367 (5,010-5,405) | 0.77 |
| groupby | 7,470 (7,129-8,033) | 8,052 (7,712-8,156) | 6,450 (6,371-6,586) | 0.86 |

Latency under that load, p50 / p99 (ms):

| URL | (a) native, AOT | (b) native, JIT | (c) AspNetCore.OData + EF Core |
|---|---|---|---|
| typical | 2.05 / 4.92 | 1.98 / 4.92 | 3.94 / 10.25 |
| expand | 2.70 / 6.90 | 2.56 / 6.42 | 4.93 / 12.05 |
| top10 | 2.00 / 6.26 | 1.92 / 5.19 | 2.38 / 7.74 |
| count | 1.73 / 3.94 | 1.71 / 4.19 | 1.79 / 6.41 |
| select3 | 1.89 / 5.34 | 1.77 / 4.83 | 2.19 / 8.03 |
| orderby-skip | 2.04 / 5.70 | 1.92 / 5.05 | 2.46 / 7.58 |
| groupby | 1.90 / 5.14 | 1.78 / 4.61 | 2.00 / 6.83 |

### Allocations per request (bytes)

3,000 sequential requests per URL, after a k6 warm-up. Everything the process allocates during the requests is
counted, Kestrel included. (b) and (c) are the exact reading through the startup hook. (a) is the runtime's EventPipe
allocation counter, read with dotnet-counters: a native binary cannot load the hook. Measured both ways on (b) and
(c), the counter agrees with the hook within 0.2% on every URL.

| URL | (a) native, AOT | (b) native, JIT | (c) AspNetCore.OData + EF Core | (c) / (a) |
|---|---|---|---|---|
| typical | **37,948** | 37,795 | 256,607 | 6.8 |
| expand | **58,953** | 58,591 | 435,523 | 7.4 |
| top10 | **31,540** | 31,613 | 161,959 | 5.1 |
| count | **27,755** | 27,725 | 181,395 | 6.5 |
| select3 | **28,238** | 28,213 | 220,539 | 7.8 |
| orderby-skip | **33,149** | 33,247 | 185,976 | 5.6 |
| groupby | **28,759** | 28,839 | 154,207 | 5.4 |

The native sample allocates the same on the JIT as with AOT (within 1%).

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
both exist they agree within 0.2%. The count includes everything the process allocates in the window: Kestrel, the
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
assembly was rooted (`<TrimmerRootAssembly>`, through a targets file outside the repository; logs
`validation-screenshots/odata/logs/bench-publish-d3-rooted.log` and `bench-run-d-rooted.log`). The binary then fails one step later, still in the
OData model builder: `Enum.GetValues` needs an array type that AOT did not generate.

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

- **The machine was busy.** Other agents were building and running tests on it at the same time: the load average was
  18 to 24 at the start and 66 at the end, on 10 cores. Interleaved rounds and medians soften this, they don't remove
  it. The k6 figures are the most exposed, because the server, k6 and Docker's VM compete for the same cores. **Re-run
  `eng/odata-bench.sh` on a quiet machine before quoting these numbers.**
- **Warm-up.** Each setup gets 4 s of k6 load per URL before anything is measured (4,700 to 32,000 requests per URL).
  The median change of p50 from the first half of a latency run to the second is +0.1% for (a), -1.3% for (b) and
  -1.7% for (c). The native binary cannot tier, so its figure is the noise level, and the JIT setups show no sign of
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
  0.2%. The allocation pass ran right after the timed run, on builds of the same sources, with the database
  re-seeded identically.
- **Cold start** is measured with warm OS file caches: the binaries were just published, and every round spawns each
  server 5 times. A first start after a reboot is slower for every setup.
- **One machine, one OS:** Apple M1 Max (10 cores, 64 GiB), macOS 26.5.2, PostgreSQL 18.7 in Docker 29.8.2 (an arm64
  Linux VM), .NET SDK 11.0.100, k6 1.6.0, Python 3.11.5. The script is written for macOS (`sysctl`, `stat -f`).

## Reproduce

Docker, k6 and the .NET 11 SDK; about 30 minutes:

```sh
eng/odata-bench.sh               # 3 rounds; --rounds N, --keep (leave the database running)
```

It starts and seeds its own PostgreSQL 18 (compose project `oam-odata-bench`, container `oam-bench-pg`,
`127.0.0.1:35432`) and removes it at the end. It publishes the four setups, records the AOT attempt, runs the
correctness check (and stops if the services disagree), then measures. The full output goes to
`validation-screenshots/odata/logs/bench-comparison.txt` and the raw numbers to `bench-comparison.json` (git-ignored).
The code is in `tests/OpenAutoMapper.Benchmarks.OData.Comparison` (the app and `bench/compare.py`).
