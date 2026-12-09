# ADR 0004 — OData over view models: one query front end, a native SQL path and an IQueryable path

- **Status:** Proposed (2026-12-08; pending maintainer review). The native path is implemented on
  `feat/1.3.0-odata` (see "Implementation results"); the IQueryable path (D4) is not.
- **Date:** 2026-12-08
- **Scope:** new packages `OpenAutoMapper.OData` and `OpenAutoMapper.OData.AspNetCore`, later
  `OpenAutoMapper.OData.EntityFrameworkCore` (D10 as amended); additions to `OpenAutoMapper.Sql`, `.Sql.SqlServer`,
  `.Sql.Postgres` and the mapper's projection generator
- **Amends:** ADR 0001 (a `[Sql]` method may return a composable source, which OData wraps in SQL composed at
  runtime), ADR 0002 (the runtime SQL translation each provider owns gains a composition dialect)

## Context

A Web API should answer OData requests against its view models (DTOs): `$select`, `$filter`, `$orderby`,
`$expand`, `$apply` (group by, aggregate), `$top`/`$skip`/`$count` and server-driven paging, plus `$metadata` so
that generic OData clients (Excel, Power BI, OData Connected Service) can discover the API. It has to be simple to
wire (a view model and an endpoint) and fast, and it has to work under Native AOT. Today nothing on .NET offers all three:

- **Microsoft.AspNetCore.OData** serves controllers and, since 9.4.0, minimal APIs (`WithODataResult()`). We found
  no statement of trimming or Native AOT support. It applies a query as LINQ built at runtime over an `IQueryable`,
  which EF Core can't run under Native AOT (next points).
- **MVC controllers can't be published with Native AOT.** Verified 2026-12-08: an app calling `AddControllers()`
  fails `PublishAot` with `IL2026 … MVC does not currently support trimming or native AOT` on net10.0 (runtime
  10.0.15) and on net11.0 (SDK 11.0.100). Minimal APIs publish cleanly. Microsoft's "ASP.NET Core support for
  Native AOT" page for ASP.NET Core 11 (updated 2026-12-03) agrees:
  - MVC is "Not supported", and so is **OData**.
  - Minimal APIs have "Partial support": request and response bodies need System.Text.Json source generation.
  - Of authentication schemes, only JWT is supported. "Other Authentication" and Session are not.
  - The app types that support Native AOT are minimal APIs, gRPC and worker services.
- **EF Core can't run dynamic queries under Native AOT.** EF Core 10's documentation lists them as unsupported
  ("cannot be statically analyzed"); NativeAOT needs precompiled queries, which an OData request can't be.

The library already removes runtime reflection from mapping (the generator emits projections as
`Expression<Func<S,D>>`) and from SQL access (`[Sql]` methods with generated readers). An OData request looks fully
dynamic, but everything it can name is a member of the view model, which the generator sees at build time: each
member's type, its column or source expression, and how to read and write it. The request is therefore data (a
parsed tree and a selection mask) that generated, typed code interprets. No runtime code generation is needed.

## Feasibility results

Throwaway code outside the repository (macOS arm64; .NET SDK 10.0.102 and 11.0.100; PostgreSQL 18.7, SQL Server
2022 in containers; Npgsql 10.0.3, EF Core 10.0.15, Npgsql.EntityFrameworkCore.PostgreSQL 10.0.4).

### P1 — Native path: minimal API + composed SQL over PostgreSQL, Native AOT

A minimal API with a hand-written stand-in for the generated member table (OData name, column alias, kind, typed
read-by-ordinal and JSON write, capabilities), a span-based parser, and a composer that wraps a base `SELECT` as a
derived table.

- `PublishAot` with `TrimMode=full`, `IlcTreatWarningsAsErrors`, `TreatWarningsAsErrors`: **0 warnings, 0 errors**,
  with `NpgsqlSlimDataSourceBuilder` (no `Enable*` calls needed for int4/int8/text/numeric/timestamptz). On SDK
  10.0.102 the restore first failed with NU1903 for the implicit `Microsoft.DotNet.ILCompiler` 10.0.2; pinning
  `RuntimeFrameworkVersion` 10.0.15 fixed it.
- The query binds through a static `BindAsync` over a static-abstract `IODataEntity` interface; the request
  delegate generator and ILC accept it. A custom `IResult` streams `{"@odata.context","@odata.count","value"}`
  straight from the `DbDataReader` to `Response.BodyWriter`, writing only the selected members.
- Correct against hand-written SQL for `$select`, `$filter` (comparisons, `and`/`or`/`not`, `contains`/
  `startswith`/`endswith` with LIKE escaping, datetimeoffset literals), `$orderby` + `$top`/`$skip` + `$count`
  (count in the same `NpgsqlBatch`, one round trip), and `$apply=groupby((…),aggregate(…))` followed by `$filter`/
  `$orderby`/`$top` on the aliases. An injection attempt (`Number eq 'x'' or 1=1 --'`) is one parameter and returns
  no rows; an unknown member returns 400 with an OData error.
- PostgreSQL pushes the outer predicates into the base query (EXPLAIN shows them on the base scans), also through a
  CTE.
- Numbers: 11.3 MB binary; cold start to the first database-backed 200 response: median 217 ms; typical query
  (filter + contains + orderby + `$top=10` + `$count` + `$select`) over keep-alive: p50 1.18 ms, p99 1.61 ms;
  30 MiB RSS.
- Constraints found:
  - A base query with its own `ORDER BY`/`LIMIT` changes meaning when wrapped.
  - Columns need unique explicit names.
  - A trailing `--` comment needs a newline before the closing parenthesis.
  - Composed parameters must be numbered after the base query's own.
  - Aggregates change type (`SUM(int)` is bigint, `AVG` numeric with PostgreSQL's scale).
  - A NUL character in a string literal reached the server and returned 500 instead of 400.

### P2 — IQueryable path over generated projections (EF Core 10; SQLite, PostgreSQL, SQL Server)

The full projection is written as the generator emits it (a C# lambda). The runtime composes typed fragments a
generator could emit, with no `MakeGenericMethod`/`MakeGenericType` and no member lookup by name. Every case below
was compared with a hand-written LINQ twin on each provider, and the SQL was inspected.

- **Passes on all three providers:**
  - `$filter` after the projection (comparisons, enums, dates, flattened members, `contains`/`startswith`/`tolower`,
    `any`/`all` over a collection, `and`/`or`/`not`).
  - Typed `OrderBy`/`ThenBy` + `Skip`/`Take`.
  - `$select` by re-projecting DTO to DTO: unused columns and joins disappear from the SQL.
  - `$expand` with nested filter/orderby/top/select, translated to `ROW_NUMBER() OVER (PARTITION BY …)`.
  - `$apply` with runtime-chosen grouping members and aggregates through a generated key class and aggregate-row
    class (SQL identical to an anonymous-type `GroupBy`), followed by `$orderby`/`$top` on aggregates.
- **Composition rules found:**
  - Filter and sort before reducing the projection. Reducing first fails to translate
    (`new OrderDto { … }.Total` can't be translated).
  - A collection filter is inlined to the entity side before the expand rewrite; the inliner must drop `.ToList()`.
  - Whole-set totals group by a constant; grouping by an empty key fails on every provider
    (`Sequence contains no elements`).
  - Enum ordering comparisons need generated typed templates (`Expression.GreaterThan` throws on enums).
  - A `decimal.Compare(a, b) > 0` template is silently wrong on SQLite.
- **Parameters:**
  - Values passed as `Expression.Constant` are inlined into the SQL. Five value sets produced five distinct SQL
    texts and 16–24 new compiled-query cache entries.
  - A holder object, with its member taken from a typed lambda, produces one SQL text and no new cache entries.
- **Trim/AOT:**
  - The composition code builds with zero IL2xxx/IL3xxx warnings under `IsAotCompatible`.
  - Under a NativeAOT publish, the hand-written stand-in projections warn (IL2026, `Expression.Bind` from the
    compiler's object-initializer lowering; P3 confirms the real generator does the same). They still ran correctly.
    A static constructor with `[UnconditionalSuppressMessage]` and `[DynamicDependency]` silences the warning; that
    only shows it can be silenced, not that it fixes anything.
  - The composer's decimal comparisons (`Expression.GreaterThan` on `decimal`) throw at runtime under NativeAOT
    unless `decimal`'s operators are kept (`[DynamicDependency(PublicMethods, typeof(decimal))]`). This belongs to the
    composer, not to generated code.
  - `MemberInfo.MetadataToken` is unavailable under NativeAOT; members are compared with `Equals`.

### P3 — Projection prerequisites (current generator, SDK 11.0.100)

- A positional-record view model either fails to build (OM1050, then CS7036 in the generated code, when a parameter
  is flattened) or gets no `ProjectTo…` at all, silently (when every parameter matches by name).
- A nested view model with no `CreateProjection` of its own is emitted as `new AddressDto()`, so its members are
  silently empty.
- `init`-only records work.
- A NativeAOT publish (`TrimMode=full`) of the real generator's projections warns IL2026 in each projection's
  static constructor, once per object-initializer binding (two for a two-member pair, three for a three-member
  pair). The native binary runs and returns the same results.

### P4 — Native path on PostgreSQL and SQL Server: `$expand`, a parameterized base query, optional JWT

A runnable prototype kept outside the repository (`../odata-native-example`, beside it; not throwaway). It is a
minimal API published with Native AOT. It uses the published OpenAutoMapper.Sql.Postgres and .SqlServer 1.2.1 for
real: `PostgresSession`, `SqlServerSession`, `CreateCommand` and `SqlServerParameters.FromStoreType`. The generated
code and the future library code are hand-written stand-ins, and each file says which. That includes the `[Sql]`
attribute that returns `SqlSource<T>`. The only real generated code is a 1.2.1 `[SqlReader]` on a side endpoint
(`/rows`), and the core mapper package isn't used. On 2026-12-08 the following were re-run independently of the
prototype's author:

- both publishes and their warning counts;
- the corpus on each provider, with and without JWT;
- parity, the hand-written SQL comparison and both fuzz modes;
- manual probes and the composed SQL logs.

The Npgsql 42601 result, OMSQL022 and the numbers come from the author's logs.

- **Builds** (`TrimMode=full`, `TreatWarningsAsErrors`, `InvariantGlobalization=false`, which `SqlServerSession`
  requires):
  - PostgreSQL only, with JwtBearer 10.0.15 referenced, `IlcTreatWarningsAsErrors`: **0 warnings**, 17.5 MiB.
  - Both providers: **7 warnings, all from Microsoft.Data.SqlClient 8.0.0** (ADR 0001 F1): IL2026 ×4 in
    `SqlAuthenticationProviderRegistry.EnsureBootstrapped`, IL2104 for SqlClient and
    System.Configuration.ConfigurationManager, and IL3053 for SqlClient.Extensions.Abstractions. They are not
    suppressed, and the publish script fails on any other IL warning. 27.4 MiB.
- **Results:**
  - The corpus has 113 cases, and their expected results come from the seed data model, not from the app. All 113
    pass on each provider. With JWT on, 110 of 110 pass: the 3 header-only cases are skipped.
  - Both providers return the same rows for every URL except two kinds:
    - 6 URLs where collation decides. SQL Server's default `SQL_Latin1_General_CP1_CI_AS` is case-insensitive,
      while PostgreSQL's `en_US.utf8` is case-sensitive.
    - Formats: the `timestamptz` offset, and the scale of `AVG(decimal)`.
  - Hand-written SQL run in the containers matches.
  - 1,000 structural and 1,000 hostile-literal fuzz requests per provider: no 5xx.
- **G1 (part):** `$expand` of a collection navigation with nested `$filter`/`$orderby`/`$top`/`$select`/`$count`.
  - The children come from a second statement in the same round trip. It keeps only the parent page's keys,
    through a subquery over the same composed page. It pages each parent's children with
    `ROW_NUMBER() OVER (PARTITION BY …)` and counts them with `COUNT(*) OVER (PARTITION BY …)`.
  - Children are buffered per key; parents stream from the reader.
  - `any`/`all` become correlated `EXISTS`/`NOT EXISTS` over the child's base query, so the tenant filter applies
    there too.
  - The developer declares the child source and the keys:
    `.Expand(o => o.Lines, OrderData.Lines(s, tenant), parentKey: o => o.Id, childKey: l => l.OrderId)`.
- **G2 (part):** on SQL Server, the prototype uses:
  - `OFFSET … FETCH` for paging;
  - named parameters typed by `SqlServerParameters.FromStoreType` from each column's store type, widened when a
    literal doesn't fit (`Total gt 1000.001`, `Id eq 99999999999`);
  - `LIKE … ESCAPE`, with `[` escaped as well;
  - `COUNT_BIG` for counts;
  - one command, with its statements joined by `;`.
- **G3:** the base query's own parameter comes first in every statement (`$1` on PostgreSQL, `@tenantId` on SQL
  Server). A second source with the same name gets `@tenantId2`, and the composed values follow.
- **PostgreSQL batching:** Npgsql 10.0.3 rejects several statements in one command when they use positional `$n`
  parameters (42601), so the native path sends an `NpgsqlBatch`.
- **D7:** the null rules are lowered into explicit `IS NULL` guards, and both providers apply them the same way.
  `not contains(Note,'gift')` excludes null notes; `CustomerCountry ne 'US'` includes null countries.
- **Errors:**
  - A NUL character, an unknown member, a syntax error or a limit exceeded: a 400 OData error.
  - An unknown key, or another tenant's key: 404.
  - A missing tenant: 400 with the `X-Tenant` header, 401 with JWT on.
- **JWT** is optional. JwtBearer adds no warnings and about 6 MiB to the binary. The tenant comes from the token's
  `tenant` claim, and the `X-Tenant` header is then ignored. It was tested only with a symmetric development key,
  not with an authority or a JWKS endpoint.
- **SQL Server authentication:** only SQL logins were tested. SqlClient's 7 warnings sit in its authentication
  provider bootstrap, so Entra ID (Azure AD) authentication under Native AOT is untested.
- **`[SqlReader]`:**
  - A generated 1.2.1 `[SqlReader]` can read a composed command, but it can't serve `$select`: missing columns
    throw `ShapeMismatchException`. The OData path needs the generated select-mask writer instead.
  - When a project references both provider packages, a reader that takes `ISqlSession` fails with OMSQL022. It must
    take the provider's session type.
- **Numbers** (measured by the prototype's bench script; not re-measured in the check):

  | | PostgreSQL | SQL Server (amd64 emulation) |
  |---|---|---|
  | Cold start, median | 150 ms | 168 ms |
  | Typical query, p50 | 1.19 ms | 2.28 ms |
  | `$expand`, p50 | 1.47 ms | 3.04 ms |
  | RSS | 53 MiB | 65 MiB |

- **Not covered:**
  - single-valued navigations, nested `$expand` and `$expand=*`;
  - `$apply` together with `$expand` or grouping paths;
  - a base query that starts with `WITH`, which SQL Server can't nest (CTE hoisting);
  - `$metadata` read back by Microsoft.OData.Edm's CSDL reader;
  - arithmetic, `has`, `$search`, `$compute` and parameter aliases: each returns a 400 that names the feature.

### Not yet proven (gate OD1, before product code; each with stop-and-report)

- **G1:** native `$expand` (single and collection navigations, nested options) and `any`/`all` over a child source.
  *Partly proven (P4):* collection navigations with nested options, and `any`/`all`. *Open:* single-valued
  navigations and nested `$expand`.
- **G2:** the native path on SQL Server (CTE hoisting, `OFFSET`/`FETCH`, typed parameters from store types,
  collation behaviour of `contains`). *Mostly proven (P4):* everything except CTE hoisting. Collation decides
  string results (P4 lists the URLs). A SQL Server binary carries SqlClient 8.0.0's own 7 trim/AOT warnings
  (ADR 0001 F1), so it isn't warning-free.
- **G3:** a base query with its own parameters (composed numbering after them). *Proven (P4)* on both providers.
- **G4:** the real SQL generators (ScriptDom binding for SQL Server, `[SqlDescribed]` for PostgreSQL) emitting the
  composable source, including view models with navigation members (which bind to no base column). *Done
  (implementation):* both generators emit `SqlSource<T>`, and the native sample runs on their output with no
  stand-ins (see "Implementation results").
- **G5:** net8.0 and net11.0 behaviour, not only builds: the native path on net8.0 with Npgsql 9.0.4; the IQueryable
  path on net8.0 with EF Core 8 (if it fails, D10 drops EF Core 8 and the EF package targets net10.0/net11.0 only).
  Also `$metadata` accepted by Microsoft.OData.Edm's CSDL reader, and `@odata.nextLink`. *`@odata.nextLink`
  proven (P4). The CSDL part is done (see "Implementation results"). The native path against a database on net8.0
  with Npgsql 9.0.4, and the IQueryable path, are open.*
- **G6:** OData's null rules taken from the authoritative text of OData 4.01 Part 2 (§5.1.1.1, §5.1.1.4, §5.1.2).
  D7 currently rests on a summary of those sections, not on verbatim quotes.

## Decision

- **D1 — One front end, two execution paths.** A single parser, validator and query plan serve:
  - **(a) the native path:** view models over SQL the developer writes through `OpenAutoMapper.Sql`. It runs
    under Native AOT with minimal APIs.
  - **(b) the IQueryable path:** view models over `CreateProjection` and any LINQ provider. EF Core needs JIT.

  The same URL gives the same JSON on both paths against the same database (D7). Native AOT means minimal APIs;
  controllers are supported on JIT only, because MVC itself is not trimmable.
- **D2 — The view model is the contract.** A view model marked `[ODataEntity]` is `partial`, and the OData
  generator implements `IODataEntity<TSelf>` on it. The implementation provides:
  - the member table (OData name, kind, capabilities, key, navigations);
  - a JSON writer that writes only the selected members;
  - its CSDL fragment;
  - for the IQueryable path, typed member fragments, typed ordering, comparison templates, and the group-key and
    aggregate-row classes.

  Static abstract members need no registry, reflection or module initializer, and work when the view model lives
  in another project. The OData generator is the only one that writes per-view-model output, so a consumer of the
  mapper, a SQL provider and OData gets each piece once.
- **D3 — The native path composes around a build-time-checked base query.**
  - **The base query.** A `[Sql]` method may return `SqlSource<T>` (new, in `OpenAutoMapper.Sql`). It describes
    the query without running it: base SQL, base parameters, and the column, store type and reader of each member.
  - **Build-time binding.** The provider generator binds the base query's columns to `T`'s members with the existing
    strict rules. Navigation members (D8) are exempt: they bind to no base column and are filled from child sources.
    It rejects a base with `ORDER BY`, `TOP`/`LIMIT`/`OFFSET`/`FETCH`, duplicate or unnamed columns, or more than one
    statement, and it hoists a SQL Server CTE.
  - **Composition at runtime.** OData composes `SELECT <selected> FROM (<base>) AS q WHERE … ORDER BY … <paging>`.
    Every identifier comes from generated constants, and every client value is a typed parameter numbered after the
    base's own. `$count` runs in the same batch. `$apply` becomes `GROUP BY` with server-generated aliases.
    `$expand` and `any`/`all` run over a child source declared in C#, as batched queries with
    `ROW_NUMBER() OVER (PARTITION BY …)` for nested paging; the API is settled by G1.
  - **Where the code lives.** Quoting, paging, LIKE escaping, function templates and typed parameter creation form a
    composition dialect owned by each provider package (ADR 0002), including a new runtime parameter factory for
    PostgreSQL. `OpenAutoMapper.OData` holds the provider-neutral composer and references no driver (D10 as amended).
  - **Scope.** The base query keeps its mandatory filters (tenant, security) as ordinary parameters. ADR 0001's "SQL
    is a literal" rule still holds for the base. The composed text is never user-written.
- **D4 — The IQueryable path composes over the generated projection.**
  - **Order:** `$filter`/`$orderby` on `IQueryable<TDto>` after the full projection, then `$select` as a DTO-to-DTO
    re-projection.
  - **Navigations:** `$expand` and `any`/`all` rewrite the projection's navigation binding on the entity side.
  - **Projection access:** the mapper generator exposes each projection through a public generic registry
    (`Projection<TSource,TDest>.Expression`), which replaces today's internal `if` chain.
  - **Values:** client values go through a holder, so providers parameterize them.
  - **Grouping:** `$apply` uses the generated key and aggregate-row classes; whole-set totals group by a constant.
  - **Async:** async execution and `$count` come from `OpenAutoMapper.OData.EntityFrameworkCore`.
- **D5 — Hosting.**
  - **Minimal APIs:** `ODataQuery<T>` binds through `BindAsync` and returns 400 with an OData error for bad input.
    `ODataResult<T>` implements `IResult` and `IActionResult` and streams the response.
  - **Endpoints:** `MapODataService("/odata")` maps the service document and `$metadata`.
    `MapEntitySet<T>("Orders", handler)` maps the collection, `/$count` and lookup by key, and registers the set
    for `$metadata`.
  - **Controllers:** they use the same types through a model binder (`AddControllers().AddODataQueries()`).
  - **Paging:** server-driven paging writes `@odata.nextLink`.
  - **URLs:** `@odata.context`, `@odata.nextLink` and the service document's URL are path-absolute
    (`/odata/$metadata#Orders`, which OData JSON 4.01 §4.3 and §4.5.1 allow), or start with
    `ODataServiceBuilder.ServiceRoot` when it is set. The request's `Host` header never reaches a payload.
- **D6 — Syntax supported in 1.3.0.**
  - **`$select`:** members, complex paths, `*`.
  - **`$filter` operators:** `eq ne gt ge lt le and or not in has`, arithmetic, parentheses, parameter aliases.
  - **`$filter` functions:**
    - string: `contains startswith endswith length indexof substring tolower toupper trim concat`;
    - date and time: `year month day hour minute second date time now`;
    - math: `round floor ceiling`;
    - collections: `any`/`all`.
  - **Literals:** string, integer, decimal, double, boolean, guid, date, datetimeoffset, enum, `null`.
  - **`$orderby`:** multiple keys.
  - **Paging and counting:** `$top`, `$skip`, `$count=true`, `/$count`.
  - **`$expand`:** nested `$select $filter $orderby $top $skip $count $expand`.
  - **`$apply`:** `filter`, `groupby`, `aggregate` (`sum average min max countdistinct $count`), chained with `/`,
    then `$filter $orderby $top $skip $count`.
  - **Query option names:** case-insensitive, and the `$` prefix is optional (4.01).
  - **Non-goals for 1.3.0:** writes, `$batch`, `$search`, `$compute`, delta, `$ref`, derived types and casts, open
    types, `$levels`, functions and actions, geo types, ETags.
- **D7 — OData's null rules, made explicit before translation.** From OData 4.01 Part 2 §5.1.1.1–§5.1.2 (as
  summarized; G6 confirms the verbatim text):
  - **Comparisons:** `eq`/`ne` treat null as a value (`null eq null` is true; `Name ne 'x'` is true when `Name` is
    null). `gt`/`ge`/`lt`/`le` with a null operand are false.
  - **Logic:** `and`/`or`/`not` are three-valued (`not null` is null). A canonical function with a null argument
    returns null.
  - **Filtering:** `$filter` omits rows whose expression is false or null.

  So `not(Total gt 5)` keeps rows where `Total` is null, while `not(contains(Name,'x'))` omits rows where `Name` is
  null. SQL's three-valued comparisons and EF Core's C#-style null compensation each get some of these wrong. The
  front end therefore lowers the tree into explicit null guards (`IS NULL`/`IS NOT NULL` terms) before either path
  translates it, so both paths follow the spec by construction.
  - String comparisons and `contains` follow the database collation. This is documented, because SQL Server's
    default is case-insensitive.
  - Numbers and dates are written by one writer on both paths.
  - A parity suite runs one query corpus through both paths on the same database and compares the JSON with
    expected results derived from these rules.
- **D8 — Defaults.**
  - **Exposure:** every public scalar member of an `[ODataEntity]` view model can be selected, filtered, sorted and
    grouped. Members typed as another `[ODataEntity]`, or as a collection of one, are navigations: absent unless
    expanded. Other nested types are complex values, always included.
  - **Opt-outs:** `[ODataIgnore]` and `[ODataMember(Filter = false, …)]`; `[ODataEntity(Strict = true)]` makes every
    capability opt-in.
  - **Limits** (per entity set, overridable): page size and MaxTop 100; MaxNodeCount 100; MaxExpansionDepth 2;
    MaxAnyAllDepth 2; MaxInItems 100; MaxOrderByKeys 5; query length 4096 characters.
  - **Limits added by the 1.3.0 security review** (overridable unless marked fixed):
    - MaxNodeCount and MaxAnyAllCount (10) are budgets of the whole request: `$filter`, every `$apply` step, every
      `$expand` option at every level and every expansion of a parameter alias count together. MaxAnyAllDepth stays a
      nesting limit within one expression.
    - MaxFunctionDepth 8 (function calls nested in an expression); MaxApplyTransformations 10.
    - MaxSqlLength 256 KiB: the SQL of one round trip, checked while it is written. Every dialect template writes each
      argument once, so the SQL grows linearly with the expression.
    - At most 2,000 parameters per round trip (fixed: SQL Server refuses more than 2,100).
    - MaxResponseRows 25,000 (the page and every expanded row; each child statement returns at most one more) and
      MaxResponseBytes 32 MiB (the buffered JSON).
    - Inside a lambda, any/all must start from a lambda variable (re-reading the root's collection is quadratic).
  - **Errors:** client input never produces a 500. A NUL character or a malformed literal is a 400; a limit exceeded
    is a 400 that names the limit. A query that runs past its command or statement timeout is a 503 (`QueryTimeout`),
    logged as one warning line. A 501 names nothing internal: the details go to the log.
- **D9 — Names.** A member's OData name is its JSON name: `[JsonPropertyName]` or the C# name. An assembly attribute
  selects camelCase. Query identifiers match exactly; a case-insensitive match is accepted only when it is
  unambiguous.
- **D10 — Packages** (all net8.0, net10.0, net11.0; versioned with the rest as 1.3.0). *Amended 2026-12-08 during
  implementation:* two packages, not four. The separate `OpenAutoMapper.OData.Sql` is merged into the core, which
  references `OpenAutoMapper.Sql` (driver-free) but no driver, so an app installs one OData package less and the
  composer needs no second package boundary. The EF Core package comes later, with the IQueryable path (D4).

  | Package | Contents | Depends on |
  |---|---|---|
  | `OpenAutoMapper.OData` | Parser, validation, query plan, the native composer and executor over `SqlSource<T>`, JSON envelope and error writer, CSDL composition; ships the OData generator (analyzer, staged then packed like the others, with the OM0001 compiler check as its `buildTransitive` targets) | `OpenAutoMapper.Sql` |
  | `OpenAutoMapper.OData.AspNetCore` | Endpoints (`MapODataService`, `MapEntitySet`), the service document, `$metadata`, OData errors, paging links. No MVC binder. Carries no analyzer: its dependency on `OpenAutoMapper.OData` brings the generator. | `OpenAutoMapper.OData`; framework reference `Microsoft.AspNetCore.App` |
  | `OpenAutoMapper.OData.EntityFrameworkCore` (later) | Async execution and count for EF Core | `OpenAutoMapper.OData`, `Microsoft.EntityFrameworkCore` |

  The core package references no database driver, no ASP.NET Core and no EF Core.
- **D11 — AOT bar.**
  - The OData packages, the `SqlSource<T>` code and generated OData code are `IsAotCompatible` with zero trim/AOT
    warnings.
  - Generated projections stop warning (P3): their members are kept with `[DynamicDependency]`, and only then is the
    IL2026 suppressed, with a test that the native binary still maps every member.
  - The IQueryable composer keeps `decimal`'s operators (P2).
  - The native sample is published with Native AOT and run in CI against PostgreSQL and SQL Server.
  - An app that references SQL Server inherits Microsoft.Data.SqlClient 8.0.0's own trim/AOT warnings (ADR 0001 F1;
    P4 has 7). They aren't suppressed. As in `eng/sql-aot-sample.sh`, any IL warning that doesn't come from
    SqlClient or System.Configuration.ConfigurationManager fails the build. A PostgreSQL-only app publishes with
    zero warnings.
  - The IQueryable path is documented as JIT when EF Core is the provider.

## Implementation results (2026-12-08, `feat/1.3.0-odata`)

- **G4.** The PostgreSQL generator emits `SqlSource<T>` from `[SqlDescribed]` descriptions, and the SQL Server
  generator from its ScriptDom binding, moving a base query's `WITH` list in front of the composed statement. Both
  check the base rules (OMSQL023, OMSQL024) and bind navigation members to no column. The native sample
  (`samples/OpenAutoMapper.Samples.OData`) runs on their output with no hand-written stand-ins: `eng/odata-sample-ci.sh`
  publishes it with Native AOT and runs the corpus on both providers, parity, hand-written SQL and fuzzing.
- **G5, CSDL part.** Microsoft.OData.Edm's `CsdlReader` reads the `$metadata` that `MapODataService` serves for the
  sample's view models, and its validation finds no error (`SampleMetadataTests`, on net8.0, net10.0 and net11.0). A
  live check of a running app's `$metadata` with the same reader also passes.
- **Deviations from the decision**, recorded by the implementation:
  - **Responses are buffered, not streamed (D5).** The executor writes the whole response into a pooled buffer and
    sends it with its length, so that an error before the end still becomes a proper status. The buffer is bounded
    by the page size.
  - **Expanded children are capped at `MaxTop` per parent.** A nested `$expand` without `$top` returns at most
    `MaxTop` children per parent (100 by default), and an expanded collection has no next link. `$count=true` inside
    `$expand` gives the full count.
  - **Date parts are taken in UTC.** `year`, `month`, `day`, `hour`, `minute`, `second`, `date` and `time` of a
    `DateTimeOffset` value are computed in UTC on both providers (`AT TIME ZONE 'UTC'` on PostgreSQL, `SWITCHOFFSET`
    on SQL Server), so both answer alike whatever offset a value was stored with.

## Consequences

- One `[Sql]` base query and one partial view model are enough for a native OData endpoint. The SQL a request runs
  is composed at runtime but built only from generated identifiers and typed parameters, and the base query keeps
  every build-time check.
- Two execution paths double the translation surface. The parity suite (D7) is the guard. If the IQueryable path
  slips, the native path ships without it.
- Navigations on the native path need explicit child sources. The library doesn't infer joins.
- `$metadata` makes the API discoverable by generic clients. CSDL correctness is tested against Microsoft.OData.Edm,
  as a test-only dependency.
- Projection fixes (constructor-bound view models, nested projections, a public projection registry) change the
  mapper's generated code. They ship as 1.3.0 behaviour changes with diagnostics, not silently.
