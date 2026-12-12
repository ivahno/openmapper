# ADR 0004 — OData over view models: one query front end, a native SQL path and an IQueryable path

- **Status:** Accepted for 1.3.0 (2026-12-11; proposed 2026-12-08). The native path is implemented on
  `feat/1.3.0-odata` (see "Implementation results"); the IQueryable path (D4) is deferred. The final review removed
  SQL Server CTE hoisting, which the maintainer confirmed: a SQL Server base query that starts with `WITH` is refused
  (OMSQL023, D3).
- **Date:** 2026-12-08
- **Scope:** a new package `OpenAutoMapper.OData`, later `OpenAutoMapper.OData.EntityFrameworkCore` (D10 as amended);
  additions to `OpenAutoMapper.Sql`, `.Sql.SqlServer`, `.Sql.Postgres` and the mapper's projection generator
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
  *Proven (P4, implementation):* collection navigations with nested options, single-valued navigations, nested
  `$expand` (collection in collection, single in collection, collection in single, two levels by default) and
  `any`/`all`, nested too, on both providers in the sample's corpus.
- **G2:** the native path on SQL Server (CTE hoisting, `OFFSET`/`FETCH`, typed parameters from store types,
  collation behaviour of `contains`). *Proven (P4, implementation):* including CTE hoisting, which the sample's
  `Products` base query exercised on SQL Server, also under `$expand`. The final review removed hoisting (D3), and
  that base is now a derived table. Collation decides string results (P4 lists
  the URLs). A SQL Server binary carries SqlClient 8.0.0's own 7 trim/AOT warnings (ADR 0001 F1), so it isn't
  warning-free.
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
  D7 currently rests on a summary of those sections, not on verbatim quotes. *Done (conformance review, final
  code):* D7 checked against the verbatim text of OData 4.0 errata03 Part 2 (the version the service announces,
  `OData-Version: 4.0`) and 4.01 Part 2, and against Part 1 §11.2.6.2 for `$orderby`:
  - §5.1.1.1.1/§5.1.1.1.2: "The null value is equal to itself, and only to itself" and "is not equal to any value but
    itself". §5.1.1.1.3/§5.1.1.1.5 (`gt`, `lt`): "If any operand is null, the operator returns false."
  - §5.1.1.1.4/§5.1.1.1.6 (`ge`, `le`): "If only one operand is null, the operator returns false. If both operands are
    null, it returns true because null is equal to itself." (4.01: "See rules for gt and eq for details.") This was
    the one mismatch: D7 said `ge`/`le` with any null operand are false. Fixed; D7 now states the rule.
  - §5.1.1.1.7–§5.1.1.1.10 (`and`, `or`, `not`, `has`): null is unknown; `false and null` is false, `true or null` is
    true, `not null` and `has` with a null operand are null. §5.1.1.2: arithmetic with a null operand is null.
    §5.1.1.4: "If a parameter of a canonical function is null, the function returns null."
  - Part 1 §11.2.6.2: "Null values come before non-null values when sorting in ascending order and after non-null
    values when sorting in descending order."

  Everything else in D7 matches. A 194-URL differential against Microsoft.AspNetCore.OData with EF Core found no
  other native deviation; where the two differ, Microsoft's side departs from the text (`not contains` and `concat`
  with null, null ordering, `round` of a .5 midpoint, null literals and aliases with no value).

## Decision

- **D1 — One front end, two execution paths.** A single parser, validator and query plan serve:
  - **(a) the native path:** view models over SQL the developer writes through `OpenAutoMapper.Sql`. It runs
    under Native AOT with minimal APIs. *Built in 1.3.0.*
  - **(b) the IQueryable path:** view models over `CreateProjection` and any LINQ provider. EF Core needs JIT.
    *Deferred* (D4), so 1.3.0 has one path, and controllers are not supported.

  The same URL gives the same JSON on both paths against the same database (D7). Native AOT means minimal APIs;
  controllers would be supported on JIT only (with D4), because MVC itself is not trimmable.
- **D2 — The view model is the contract.** *As built.* A view model marked `[ODataEntity]` is `partial`, and the OData
  generator implements `IODataEntity<TSelf>` on it, explicitly, so the view model gains no public member. The
  implementation provides:
  - the member table (OData name, kind, key, navigations with their foreign keys, enum types);
  - a JSON writer that writes only the selected members.

  The view model is never constructed: rows go from the database reader to JSON. `$metadata` is composed at runtime
  from the member tables (with a `ReferentialConstraint` on each single-valued navigation); the generator writes no
  CSDL. An entity type is its CLR type (its one static member table), matched by instance at runtime; its OData name is
  the C# namespace and type name, and two types of one name in a project are an error (OMODATA010). A type with errors
  in its members gets an implementation that throws, so its OMODATA error is the build's only one.

  Navigations are declared once, in the view model: a single-valued navigation `X` joins the target's key with a
  member of this type (`XId` by convention), and a collection joins this type's key with a member of the target (this
  type's name without a Dto, ViewModel or Model suffix, plus `Id`); `[ForeignKey]`
  (`System.ComponentModel.DataAnnotations.Schema`) names any other member. The generator checks at build time that
  the member exists and that it and the key are both integers, both strings or both Guids (OMODATA009).

  Static abstract members need no registry, reflection or module initializer, and work when the view model lives
  in another project. The OData generator is the only one that writes per-view-model output, so a consumer of the
  mapper, a SQL provider and OData gets each piece once. *Deferred with D4:* the IQueryable path's typed member
  fragments, ordering and comparison templates, and group-key and aggregate-row classes.
- **D3 — The native path composes around a build-time-checked base query.**
  - **The base query.** A `[Sql]` method may return `SqlSource<T>` (new, in `OpenAutoMapper.Sql`). It describes
    the query without running it: base SQL, base parameters, and the column, store type and reader of each member.
  - **Build-time binding.** The provider generator binds the base query's columns to `T`'s members with the existing
    strict rules. *As built:* `T`'s members are its OData members, by the OData generator's own rule (one source file
    the three generators share): public readable instance properties, own and inherited, without `[ODataIgnore]` or
    `[JsonIgnore]`, computed ones included; each needs a column (OMSQL011, which suggests `[ODataIgnore]`), and
    `[SqlIgnore]` on one is an error (OMSQL025). Navigation members (D8) are exempt: they bind to no base column and are
    filled from child sources. It rejects a base with `ORDER BY`, `TOP`/`LIMIT`/`OFFSET`/`FETCH`, duplicate or unnamed
    columns, or more than one statement. *Until the final review* it hoisted a SQL Server CTE, renaming each base's
    CTEs with a prefix of their own so that the WITH lists of several bases share a statement and no CTE hides a table
    another base names (rounds 3 to 5 below hardened it; the final review, at the end of this item, removed it).
    *Security review round 3:* a reference is renamed only where SQL Server binds it to a CTE (the query, later CTEs,
    the CTE itself), because a missed reference reads the table without the CTE's filters; a CTE name the prefix would
    push past 128 characters is error OMSQL027. *Round 4:* SQL Server compares the names under the database's
    collation, and two attempts to reproduce that by folding names (width, accents, ß/ss, dotted or dotless i, then
    format characters) missed spellings it equates (æ/ae, œ/oe, kana, small capitals, characters without weight, Þ/Th,
    Hungarian ssz/szsz in plain ASCII), and depended on the build host's globalization data. The rule is now
    collation-independent and fails closed: in a base with a WITH, a table name without a schema is renamed only when it
    is spelled exactly as a CTE in scope (ordinal comparison; trailing spaces aside), and every other one, in FROM,
    JOIN, APPLY, a subquery or a CTE, one-part table-valued functions included, is error OMSQL026 (qualify the table,
    or spell the reference exactly); two CTEs equal ignoring case are error OMSQL028. A schema-qualified name never
    binds to a CTE, except one whose last part starts with '#' (below), and an exact one binds to it under every
    collation, so every reference is renamed correctly or the build fails. The cost: such bases schema-qualify their
    tables. *Round 5:* that exception: SQL Server ignores the server, database and schema in front of a temporary
    object's name, so tempdb..#x, dbo.#x, .#x and ...#x bind to a CTE named #x (a sweep of every BMP first character
    found '#' the only one, under every collation tried). Such a reference was neither renamed nor refused, and the
    composed query read a temporary table instead of the CTE, a global ##x perhaps another session's (the sample:
    180 lines for tenant 2's 60). In a base with a WITH, a CTE whose name starts with '#' and a table reference whose
    last part does, qualified or not, are now error OMSQL026 (a message of their own). Also round 5: ScriptDom ends a
    query before a trailing FOR SYSTEM_TIME of an unaliased table (and before the last ')' of CONTAINED IN (…)), and
    the base is cut at that extent, so the composed query silently lost the clause. Any token the cut leaves out other
    than whitespace, a comment, ';' or the WITH keyword is now error OMSQL023. PostgreSQL is not affected: its base is
    cut at its own lexer's statement boundary.
    *Final review (2026-12-10), as built for 1.3.0:* hoisting and the renaming are removed, and OMSQL026, OMSQL027 and
    OMSQL028 with them. The CTE findings of rounds 3 to 5 all came from them, and their soundness rested on finding
    every T-SQL construct that can name a CTE, in ScriptDom versions to come. A SQL Server base that starts with
    `WITH` is now error OMSQL023: SQL Server can't nest a CTE in a derived table, so a non-recursive CTE is written as
    a derived table, and a recursive one as a view or an inline table-valued function. The check of the text left
    outside the query (OMSQL023) stays. PostgreSQL nests a base's `WITH` inside the derived table as written.
  - **Composition at runtime.** OData composes `SELECT <selected> FROM (<base>) AS q WHERE … ORDER BY … <paging>`.
    Every identifier comes from generated constants, and every client value is a typed parameter numbered after the
    base's own. `$count` runs in the same batch. `$apply` becomes `GROUP BY` with server-generated aliases.
    `$expand` and `any`/`all` read the base query of the entity set mapped for the navigation's target type (D5), as
    batched queries with `ROW_NUMBER() OVER (PARTITION BY …)` for nested paging, and as correlated `EXISTS`.
  - **Where the code lives.** Quoting, paging, LIKE escaping, function templates and typed parameter creation form a
    composition dialect owned by each provider package (ADR 0002), including a new runtime parameter factory for
    PostgreSQL. `OpenAutoMapper.OData` holds the provider-neutral composer and references no driver (D10 as amended).
  - **Scope.** The base query keeps its mandatory filters (tenant, security) as ordinary parameters. ADR 0001's "SQL
    is a literal" rule still holds for the base. The composed text is never user-written.
- **D4 — The IQueryable path composes over the generated projection.** *Deferred: not in 1.3.0.* The design below
  stands for a later release, with `OpenAutoMapper.OData.EntityFrameworkCore` (D10).
  - **Order:** `$filter`/`$orderby` on `IQueryable<TDto>` after the full projection, then `$select` as a DTO-to-DTO
    re-projection.
  - **Navigations:** `$expand` and `any`/`all` rewrite the projection's navigation binding on the entity side.
  - **Projection access:** the mapper generator exposes each projection through a public generic registry
    (`Projection<TSource,TDest>.Expression`), which replaces today's internal `if` chain.
  - **Values:** client values go through a holder, so providers parameterize them.
  - **Grouping:** `$apply` uses the generated key and aggregate-row classes; whole-set totals group by a constant.
  - **Async:** async execution and `$count` come from `OpenAutoMapper.OData.EntityFrameworkCore`.
- **D5 — Hosting.** *As built.*
  - **Minimal APIs only.** `MapODataService<TSession>("/odata", limits, serviceRoot)` maps the service document and
    `$metadata`, and returns a builder (an `IEndpointConventionBuilder`, so `RequireAuthorization` and other
    conventions apply to every endpoint of the service). Each request resolves one `TSession` from its services.
  - **Entity sets.** `MapEntitySet(name, (session, user) => SqlSource<T>)` maps the collection, `/$count` and lookup
    by key, and lists the set in the service document and `$metadata`; `T` comes from the source. The request is bound
    and validated by the library (an OData error for bad input), composed around the source, run in one round trip
    and written into a pooled buffer that is sent with its length.
  - **Navigations.** `$expand` and `any`/`all`, at any depth, read the source of the entity set mapped for the
    navigation's target type, built on first use for the same request, session and user, so each set's mandatory
    filters (the tenant) apply wherever its rows appear. A service maps each view model type once: a type or a name
    mapped twice throws in `MapEntitySet`. A navigation whose target type no set maps throws when the application has
    started (the host logs it as its startup error) and when the endpoints are built (on the first request), unless the
    navigation is `[ODataIgnore]`. *As built:* after logging it the service stops the host with exit code 1 (fail fast).
  - **Without HTTP.** *Deferred* (removed before 1.3.0; back in 1.4.0, below). A parsed query applied to a source
    and materialized as view models (`ODataQuery.Parse(…).ApplyTo(…).ToListAsync()`), with `MapGetWithODataErrors` for
    an endpoint of one's own, was built and then dropped in review: it needed a generated reader (constructor
    selection, required members, the defaults instance) and a second set of rules for which members a source fills,
    and without navigations it served few cases. The library is one OData service on minimal APIs.
    *Amended in 1.4.0:* it returns without the generated reader: `ODataQuery.Parse<T>` (the service's parser, limits and
    errors; `$expand`, `$apply` and any/all are a 400 there) runs over a `SqlSource<T>` as `CountAsync`, `ReadRowsAsync`
    (rows, not view models: the selected members' values, read by each member's kind from the member table the JSON
    writer uses, no reflection, streamed from one reader; paging none, as the query, or as the service; a row cap that
    throws a 413) and `WriteJsonAsync` (the service's collection body). Nothing constructs `T`, so the constructor,
    required-member and defaults questions that sank the first version don't arise, and generated code doesn't change.
    A statement is cancelled on an early exit, and the caller's token handed to the provider, only on a connection the
    call opened outside an ambient transaction: an open connection may hold a transaction the session doesn't know of,
    which a cancellation would abort (PostgreSQL then commits nothing). There the token is checked between rows and
    the rest is drained. An error in it is thrown to a caller that left (mapped as a read's: 400, 503), since it may
    have aborted the caller's transaction; after the read's own error it is dropped.
  - **A hook on each page.** *Added in 1.4.0.* `MapEntitySet(name, source, new ODataEntitySetOptions { OnPageWritten })`
    is awaited once per 200 of the collection or a lookup by key, after the body is complete and before it is sent,
    with the request's `HttpContext`, the entity set and the top-level rows' keys (`ODataKey`, null for a NULL column),
    for an audit of which rows a user was shown. The keys are read even when `$select` leaves them out: the composer
    adds them after the selected columns, where the read stays sequential (`CommandBehavior.SequentialAccess`), and
    reads them after the row; when `$select` has the key the page is read without sequential access. What the hook
    throws is logged and dropped; it must not write the response. Without a hook nothing changes (the baseline).
  - **Paging:** server-driven paging writes `@odata.nextLink`.
  - **URLs:** `@odata.context`, `@odata.nextLink` and the service document's URL are path-absolute
    (`/odata/$metadata#Orders`, which OData JSON 4.01 §4.3 and §4.5.1 allow), or start with the `serviceRoot` given to
    `MapODataService`. The request's `Host` header never reaches a payload.
  - *Dropped:* `ODataQuery<T>` binding through `BindAsync`, an `ODataResult<T>` implementing `IResult` and
    `IActionResult`, and the controllers' model binder (`AddODataQueries()`): the library binds the request itself,
    and MVC can't be published with Native AOT.
- **D6 — Syntax supported in 1.3.0.**
  - **`$select`:** members and `*` (no complex types, so no paths).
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
  - *Amended in 1.4.0:* `cast(literal, Edm.Type)` is folded at parse time into the literal written in the target type
    (identity casts, integers to the integer types that hold them and to Edm.Decimal/Double/Single, decimals to
    Edm.Double, `cast(null, …)`), because grid clients write every date filter that way; other literal conversions are a
    400 InvalidValue, and casts of members or expressions, of `$it` and to non-primitive types stay unsupported.
- **D7 — OData's null rules, made explicit before translation.** From OData 4.0 errata03 and 4.01 Part 2
  §5.1.1.1–§5.1.2, and Part 1 §11.2.6.2 for `$orderby` (G6 checked the verbatim text):
  - **Comparisons:** `eq`/`ne` treat null as a value (`null eq null` is true; `Name ne 'x'` is true when `Name` is
    null). `gt`/`lt` with a null operand are false; `ge`/`le` are false when exactly one operand is null and true when
    both are null (§5.1.1.1.4, §5.1.1.1.6: "null is equal to itself").
  - **Logic:** `and`/`or`/`not` are three-valued (`not null` is null). A canonical function with a null argument
    returns null.
  - **Filtering:** `$filter` omits rows whose expression is false or null.
  - **Ordering:** nulls come first ascending and last descending (Part 1 §11.2.6.2).

  So `not(Total gt 5)` keeps rows where `Total` is null, while `not(contains(Name,'x'))` omits rows where `Name` is
  null. SQL's three-valued comparisons and EF Core's C#-style null compensation each get some of these wrong. The
  front end therefore lowers the tree into explicit null guards (`IS NULL`/`IS NOT NULL` terms) before either path
  translates it, so both paths follow the spec by construction.
  - String comparisons and `contains` follow the database collation. This is documented, because SQL Server's
    default is case-insensitive.
  - Numbers and dates are written by one writer on both paths.
  - A parity suite runs one query corpus through both paths on the same database and compares the JSON with
    expected results derived from these rules.
- **D8 — Defaults.** *As built.*
  - **Exposure:** every public scalar member of an `[ODataEntity]` view model can be selected, filtered, sorted and
    grouped. Members typed as another `[ODataEntity]`, or as a collection of one, are navigations: absent unless
    expanded. Any other type is an error (OMODATA004): there are no complex values.
  - **Opt-outs:** `[ODataIgnore]` (or `[JsonIgnore]`) leaves a member or a navigation out. *Dropped:* per-capability
    opt-outs (`[ODataMember(Filter = false, …)]`) and `[ODataEntity(Strict = true)]`.
  - **Limits** (per service, `MapODataService(prefix, limits)`): page size and MaxTop 100; MaxNodeCount 100;
    MaxExpansionDepth 2; MaxAnyAllDepth 2; MaxOrderByKeys 5; query length 4096 characters. *Review round 2:*
    MaxInItems (it couldn't fire while at least MaxNodeCount: each item is a node) and MaxApplyTransformations (each
    `filter` step is at least one node) are removed; MaxNodeCount bounds both, and tests keep the reviewer's inputs
    400s. *Final review:* MaxOrderByKeys is removed. A member named again in `$orderby` is ignored, so the member
    table bounds the keys of an entity set (a test sorts on every member 40 times and gets one key each; an unknown
    member stays a 400). *Security review round 3 (F4):* that holds for an entity set, not after `$apply`, whose output
    members the client names: `groupby((Id),aggregate($count as a0,…,a124))&$orderby=a0,…,a124` sorted on 126 keys.
    Each aggregate now costs two nodes of MaxNodeCount (its expression and its alias) and each `$orderby` key one, so
    MaxNodeCount bounds them too (a member named again still adds no key and costs nothing).
  - **Limits added by the 1.3.0 security review** (overridable unless marked fixed):
    - MaxNodeCount and MaxAnyAllCount (10) are budgets of the whole request: `$filter`, every `$apply` step (its
      aggregates and their aliases included), `$orderby` keys, every `$expand` option at every level and every
      expansion of a parameter alias count together. MaxAnyAllDepth stays a nesting limit within one expression.
    - Function calls nest at most 8 deep in an expression (fixed since review round 2: a higher value only brought back
      SQL Server's 32-nested-subquery errors); MaxApplyTransformations 10 (removed in round 2, see above).
    - MaxSqlLength 256 KiB: the SQL of one round trip, checked while it is written. Every dialect template writes each
      argument once, so the SQL grows linearly with the expression.
    - At most 2,000 parameters per round trip (fixed: SQL Server refuses more than 2,100).
    - MaxResponseRows 25,000 (the page and every expanded row; each child statement returns at most one more) and
      MaxResponseBytes 32 MiB (the buffered JSON).
    - *Final review:* MaxExpandCount 8 (the `$expand` items of every level together; each also costs a node of
      MaxNodeCount) and MaxSkip 10,000. `MapODataService` validates the limits it is given.
    - Inside a lambda, any/all must start from a lambda variable (re-reading the root's collection is quadratic).
  - **Errors:** client input never produces a 500. A NUL character or a malformed literal is a 400; a limit exceeded
    is a 400 that names the limit. A query that runs past its command or statement timeout is a 503 (`QueryTimeout`),
    logged as one warning line. No connection in time (an exhausted pool, a server that doesn't answer) is a 503
    (`ServiceUnavailable`) with `Retry-After`, also one warning line; the limits bound a request's size, not how many
    are in flight, so the guide recommends ASP.NET Core's rate limiter per tenant. *Review round 2:* the 501s are
    gone: every OData member has a column by construction, and renamed CTEs can't clash.
- **D9 — Names.** *As built.* A member's OData name is its JSON name: `[JsonPropertyName]` or the C# name, an OData
  identifier (OMODATA008). An entity or enum type's name is its C# type name, suffix included (`OrderDto`), in its C#
  namespace. Query identifiers match exactly; a case-insensitive match is accepted only when it is unambiguous.
  *Dropped:* the assembly attribute selecting camelCase; rename members with `[JsonPropertyName]`. *Amended in 1.4.0:*
  it returns, because a service replacing a Microsoft.AspNetCore.OData one with `EnableLowerCamelCase()` would otherwise
  need a `[JsonPropertyName]` on every member (88 in the case that asked for it), each a chance to misspell a name the
  clients depend on. `[assembly: ODataNaming(ODataNamingPolicy.CamelCase)]`, or `[ODataEntity(Naming = …)]` for one
  type (which wins), renames members and navigations; `[JsonPropertyName]` wins over both; collisions are OMODATA005.
  The generator implements Microsoft.OData.ModelBuilder's `LowerCamelCaser` rule (no package dependency), checked
  against it on a test vector; System.Text.Json's `JsonNamingPolicy.CamelCase` differs on a name that starts with an
  upper-case letter whose second character isn't upper case and is followed by two upper-case ones, or by one that
  ends the name (`MyURL`: `myurl` here, `myURL` in System.Text.Json; `B2BOrder`: `b2bOrder`,
  `b2BOrder`), which the tests pin. The assembly's
  policy is read once per compilation and applied in a step after each type is read, so editing it regenerates every
  view model and editing anything else leaves them cached. Without the attribute the generated code is byte-identical.
- **D10 — Packages** (all net8.0, net10.0, net11.0; versioned with the rest as 1.3.0). *Amended 2026-12-08:* one
  package, not four. During implementation the separate `OpenAutoMapper.OData.Sql` merged into the core; in review
  round 2, with the path without HTTP gone (D5), the core had no use without its hosting, so
  `OpenAutoMapper.OData.AspNetCore` merged into it too. The EF Core package comes later, with the IQueryable path (D4).

  | Package | Contents | Depends on |
  |---|---|---|
  | `OpenAutoMapper.OData` | Parser, validation, query plan, the native composer and executor over `SqlSource<T>`, JSON envelope and error writer, CSDL composition, and the minimal-API hosting (`MapODataService`, `MapEntitySet`; no MVC binder); ships the OData generator once (analyzer, staged then packed like the others, with the OM0001 compiler check as its `buildTransitive` targets) | `OpenAutoMapper.Sql`; framework reference `Microsoft.AspNetCore.App` |
  | `OpenAutoMapper.OData.EntityFrameworkCore` (later) | Async execution and count for EF Core | `OpenAutoMapper.OData`, `Microsoft.EntityFrameworkCore` |

  The package references no database driver and no EF Core.
- **D11 — AOT bar.**
  - The OData packages, the `SqlSource<T>` code and generated OData code are `IsAotCompatible` with zero trim/AOT
    warnings.
  - Generated projections stop warning (P3): their members are kept with `[DynamicDependency]`, and only then is the
    IL2026 suppressed, with a test that the native binary still maps every member.
  - The IQueryable composer keeps `decimal`'s operators (P2). *Deferred with D4.*
  - The native sample is published with Native AOT and run in CI against PostgreSQL and SQL Server.
  - An app that references SQL Server inherits Microsoft.Data.SqlClient 8.0.0's own trim/AOT warnings (ADR 0001 F1;
    P4 has 7). They aren't suppressed. As in `eng/sql-aot-sample.sh`, any IL warning that doesn't come from
    SqlClient or System.Configuration.ConfigurationManager fails the build. A PostgreSQL-only app publishes with
    zero warnings.
  - The IQueryable path is documented as JIT when EF Core is the provider. *Deferred with D4.*
  - *Amended in 1.4.0:* the native AOT probe (`eng/odata-aot-probe.sh`) also runs a query without HTTP (`ODataQuery`:
    count, rows and JSON over a `SqlSource<T>`), with zero trim/AOT warnings; the JSON written for list parameters
    (`SqlJson`, ADR 0001 D5) uses `Utf8JsonWriter` with generated writers, no reflection.
- **D12 — `DateTime` members in a time zone.** *Added in 1.4.0.* A service may say which zone its `DateTime` columns
  hold wall-clock time in (`ODataServiceOptions.DateTimeZone`, default UTC, which keeps 1.3.1's output byte for byte;
  the no-change baseline in `tests/OpenAutoMapper.OData.Tests/Baseline` proves it). With another zone:
  - values are written at the zone's offset for the stored time; a time a DST change skips or repeats takes
    `TimeZoneInfo.GetUtcOffset`'s (standard) offset; a value of `Kind` `Utc` or `Local` is an instant shown in the zone.
    Rows of a type with `DateTime` members are then written member by member through the runtime writer
    (`ODataJson.WriteMember`) in declaration order, so generated code doesn't change and view models built by the 1.3.1
    generator keep working;
  - a `DateTimeOffset` literal compared with such a member becomes `TimeZoneInfo.ConvertTime(literal, zone).DateTime`,
    a parameter of the column's type, so the column is compared as stored and its indexes serve;
  - `now()` compared with one is the server's UTC clock plus the zone's offset at the time the request is composed
    (`ScalarFunction.LocalNow`, an integer parameter). *Changed in review:* the first design sent the zone's Windows id
    (SQL Server's `AT TIME ZONE`) or IANA id (PostgreSQL's), but .NET maps ids to names the databases don't all know
    (`Asia/Calcutta` is missing from Debian's tzdata in the PostgreSQL 18 image, `British Columbia Standard Time` from
    SQL Server 2022), and those failed only at request time. With the offset no id reaches the database, any zone works,
    and the rules are .NET's everywhere;
  - a member whose column holds instants (`timestamp with time zone`, `datetimeoffset` as its store type) is compared as
    an instant, literals and `now()` as without a zone;
  - date parts are those of the stored value; comparing the member with a `DateTimeOffset` member is a 400.
  These are Microsoft.AspNetCore.OData's rules with `ODataOptions.TimeZone`, measured on 9.7.0 and pinned by
  `tests/OpenAutoMapper.OData.Parity.Tests` (UTC, America/Los_Angeles, Europe/Berlin, Asia/Kolkata; rows at the DST
  changes; both providers). Where Microsoft's in-memory binder fails (`in` over a `DateTime` property throws; its filter
  compares a `Kind` `Utc` value as wall-clock time), the service follows the rules above, and the suite checks the rows
  against the fixture's own data.

## Implementation results (2026-12-08, `feat/1.3.0-odata`)

- **G4.** The PostgreSQL generator emits `SqlSource<T>` from `[SqlDescribed]` descriptions, and the SQL Server
  generator from its ScriptDom binding (which, since the final review, refuses a base that starts with `WITH`, D3). Both
  check the base rules (OMSQL023, OMSQL024) and bind navigation members to no column. The native sample
  (`samples/OpenAutoMapper.Samples.OData`) runs on their output with no hand-written stand-ins: `eng/odata-sample-ci.sh`
  publishes it with Native AOT and runs the corpus on both providers, parity, hand-written SQL and fuzzing.
- **G5, CSDL part.** Microsoft.OData.Edm's `CsdlReader` reads the `$metadata` that `MapODataService` serves for the
  sample's view models, and its validation finds no error (`SampleMetadataTests`, on net8.0, net10.0 and net11.0). A
  live check of a running app's `$metadata` with the same reader also passes.
- **G1, G2.** The sample's corpus (262 cases after review round 2, 289 after the final review, each on PostgreSQL and
  SQL Server) covers collection and single-valued navigations, nested `$expand` in each combination, nested
  `any`/`all`, and a base query read through a CTE on PostgreSQL and through a derived table on SQL Server (a hoisted
  CTE until the final review), under `$expand` too. A runtime test proves that every base query of a nested `$expand` and of nested `any`/`all` carries the
  tenant parameter of the request's user.
- **Navigations declared once.** The prototype's per-set declarations (`.Expand(navigation, source, parentKey,
  childKey)` on each entity set) were replaced before release by foreign keys in the view model (D2) and by reading
  the entity set mapped for the target type (D5): every set supports every navigation, wrong keys are build errors,
  and nothing is declared per request.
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

- **Review round 2** (ease of use, simplicity, security; 2026-12-08), as built:
  - The path without HTTP is gone (D5, deferred), and with it the generated reader and OMODATA007; the two packages
    are one (D10).
  - One member rule (D3): the SQL generators read a `SqlSource<T>`'s members with the OData generator's own rule, so
    a computed member, a positional record's extra member or a `[SqlIgnore]` member is a build error, not a 501 on
    every request. The sample's `OrderLineDto.LineTotal => Quantity * UnitPrice` is computed by both base queries and
    filtered, sorted and summed in the corpus.
  - `$metadata` is composed at runtime from the member tables; each element is byte-for-byte what the generated
    fragments were (only the order of the sample's types changed), and CsdlReader still validates it.
  - Entity types are matched by CLR type (D2); two types of one OData name are OMODATA010 or refused by
    `MapEntitySet`.
  - Limits (D8): MaxInItems and MaxApplyTransformations removed, function nesting fixed at 8; the reviewer's inputs
    are still 400s through MaxNodeCount (tests and corpus).
  - SQL Server CTEs are renamed per base, so two hoisted WITH lists share a statement (no 501) and a CTE can't hide a
    table of another base (an integration test runs it on SQL Server 2022). *Removed by the final review (D3).*
  - No connection in time is a 503 with `Retry-After` (checked against PostgreSQL 18 and SQL Server 2022 with a pool
    of 1, and end to end on the Native AOT sample: the request that holds the only connection answers 200, the others
    503); a service root with user information is refused; an unmapped navigation target stops the host.
  - The sample CI after the round: 262 of 262 corpus cases on each provider and on the PostgreSQL-only binary (0 IL
    warnings); parity with 0 unexpected differences; hand-written SQL matches; 1,000 structural and 1,000 hostile
    fuzz requests per provider with no 5xx.

- **Final review** (2026-12-10), as built:
  - SQL Server CTE hoisting and its renaming are removed, with OMSQL026–OMSQL028; a SQL Server base that starts
    with `WITH` is OMSQL023 (D3). The sample's SQL Server `Products` base is a derived table.
  - Limits (D8): MaxExpandCount and MaxSkip are added, and `MapODataService` validates the limits it is given.
  - The sample CI after the review: 289 of 289 corpus cases on each provider and on the PostgreSQL-only binary (0 IL
    warnings); parity with 0 unexpected differences; hand-written SQL matches; structural and hostile fuzzing with
    no 5xx.

## Consequences

- One `[Sql]` base query and one partial view model are enough for a native OData endpoint. The SQL a request runs
  is composed at runtime but built only from generated identifiers and typed parameters, and the base query keeps
  every build-time check.
- Two execution paths double the translation surface. The parity suite (D7) is the guard. If the IQueryable path
  slips, the native path ships without it.
- Navigations on the native path join on the foreign keys the view models declare (by convention or `[ForeignKey]`),
  and read the entity set mapped for their target type. The library doesn't infer joins from the database.
- `$metadata` makes the API discoverable by generic clients. CSDL correctness is tested against Microsoft.OData.Edm,
  as a test-only dependency.
- Projection fixes (constructor-bound view models, nested projections, a public projection registry) change the
  mapper's generated code. They ship as 1.3.0 behaviour changes with diagnostics, not silently.
