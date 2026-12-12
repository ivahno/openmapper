# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Added

- `MapODataService(prefix, ODataServiceOptions options, configure?)`: the options carry the service's `Limits`, `ServiceRoot` and `DateTimeZone` (below); with `configure` the entity sets are mapped and their navigations validated before it returns, as with the configure overload. `new ODataServiceOptions()` behaves as no options. The overloads taking `limits` and `serviceRoot` stay and behave as before: the new one has a lower overload resolution priority, so every call that compiled against 1.3.1 binds as it did (C# 13 and later). C# 12, the net8.0 default, ignores the priority, and a call whose second and third arguments are both `null` or `default` (`MapODataService<S>(prefix, null, null)`, `(prefix, default, default)`, the mixed forms, or the static call) becomes ambiguous (CS0121): a compile error, never a different binding; name the arguments or leave them out.
- `ODataServiceOptions.DateTimeZone`: the time zone whose wall-clock time `DateTime` members hold (default UTC, as before). With another zone a `DateTime` value is written at the zone's offset (DST included; a skipped or repeated time takes the standard offset; a value read with `Kind` `Utc`, as Npgsql reads `timestamptz`, is an instant shown in the zone), a `DateTimeOffset` literal compared with a `DateTime` member is converted to the zone's wall-clock time, and `now()` compared with one is the database server's UTC clock plus the zone's current offset (no zone id is sent to the database, so any zone works). A member whose column holds instants is compared as an instant. Date parts are those of the stored value; comparing a `DateTime` member with a `DateTimeOffset` member is a 400. The rules are Microsoft.AspNetCore.OData's with `ODataOptions.TimeZone`, checked by a parity suite (`tests/OpenAutoMapper.OData.Parity.Tests`) against Microsoft.AspNetCore.OData 9.7.0 on SQL Server and PostgreSQL in UTC, America/Los_Angeles, Europe/Berlin and Asia/Kolkata, over rows at the DST changes; CI runs it on the SQL integration lanes. `ScalarFunction.LocalNow` is new in the composition dialect interface (a third-party dialect that doesn't write it fails only for `now()` compared with a `DateTime` member under a zone).
- `cast(literal, Edm.Type)` in `$filter`, as grid clients write every date filter (`(CreatedAt ge cast(2026-12-11T00:00:00-08:00,Edm.DateTimeOffset)) and …`): folded while the request is parsed, so it composes exactly as the plain literal (no SQL `CAST`; a `DateTimeOffset` compared with a `DateTime` member takes the service's time zone). Identity casts of every literal kind, integers to the integer types that hold them and to `Edm.Decimal`/`Edm.Double` (to `Edm.Single` when a float holds them exactly), decimals to `Edm.Double`, `cast(null, T)` (typed), negated literals, quoted type names, nested casts and casts in `in` lists and alias values are accepted; the parity suite checks the grid's shapes against Microsoft.AspNetCore.OData. Any other literal conversion is a 400 `InvalidValue` naming the cast and its position (OData's rules would give null; Microsoft's stack truncates some), and a cast of a member or an expression, of `$it` or to a non-primitive type stays a 400 `NotSupported`. The no-change baseline records the change (the casts that were a 400 in 1.3.1 now compose as their literals); the fuzzer's corpus has casts.
- A no-change baseline for the OData service (`tests/OpenAutoMapper.OData.Tests/Baseline`): what 1.3.1 writes for a corpus of requests, namely the composed SQL and parameters on both dialects, the errors, the JSON payloads (with `$expand`, `$apply`, key lookups and paging) with the statements each request ran, and `$metadata`. A service mapped without the new options, or with `new ODataServiceOptions()`, must write exactly the same; CI also checks it under a host time zone with DST.

### Changed

- Pull requests pass a SAST check (`.github/workflows/sast.yml`): Semgrep Community Edition over every tracked file (the C# sources, tests and samples, the workflows, the scripts, committed secrets), with the registry rule sets `p/default`, `p/csharp`, `p/github-actions`, `p/python` and `p/secrets`. A Medium, High or Critical finding, or a suppression comment without a rule id and a reason, fails the check unless a maintainer adds the `sast-override` label to the pull request. The ruleset on `dev` requires the check. Pushes and a weekly run report the same findings without failing. Run it locally with `eng/sast.sh <out-dir>`; CONTRIBUTING.md describes suppressions.
- The first scan's findings, each reviewed: the workflows pin every action to a commit SHA, with the version in a comment, instead of a movable tag. Dependabot proposes a version only after 7 days on the registry (`cooldown`), so a proposed version has cleared the release gate's 5-day package age check. Ten SQL text, XML, URL and subprocess findings are false positives and carry a suppression with the reason, among them the SQL Server and PostgreSQL sessions' `CreateCommand(string sql)`, which takes SQL text by design.

## [1.3.1] - 2026-12-11

### Changed

- Dependency updates from Dependabot, applied by hand where its pull request was wrong (#66 moved the net8.0 `Microsoft.Extensions.DependencyInjection.Abstractions` floor to 10.0.16 and added a direct `Microsoft.Extensions.Logging.Abstractions` reference to both SQL providers; neither is taken):
  - Build and test: Microsoft.SourceLink.GitHub 10.0.405, Microsoft.NET.Test.Sdk 18.13.0, and the .NET 10.0.16 servicing release of Microsoft.Extensions.DependencyInjection, Microsoft.Extensions.DependencyInjection.Abstractions, Microsoft.Extensions.Logging.Abstractions, Microsoft.AspNetCore.TestHost, Microsoft.EntityFrameworkCore and Microsoft.EntityFrameworkCore.Sqlite (tests).
  - The `oam` tool: System.CommandLine 2.0.16, which ships inside the tool.
- Releases pass a dependency gate (`.github/workflows/dependency-check.yml`): OWASP Dependency-Check over every package the solution resolves, and the age of each package version on nuget.org. A High or Critical finding (CVSS 7.0 or more) not covered by `eng/dependency-check-suppressions.xml`, or a package version published less than 5 days ago, stops the release unless the repository variable `RELEASE_GATE_OVERRIDE` names the tag being released. Pushes, pull requests and a weekly run report the same checks without failing. Dependency-Check uses the NVD API key in the `NVD_API_KEY` secret, or the public NVD mirror without it.
- CI runs the SQL Server and PostgreSQL integration suites on Windows too. Windows runners can't run Linux containers, so the job uses a SQL Server 2022 it installs and the runner's PostgreSQL 17. The fixtures accept an installed server: when `OAM_SQLSERVER_CONNECTION` or `OAM_POSTGRES_CONNECTION` holds a connection string, a run creates its own database on that server and drops it at the end, instead of starting a Testcontainers container.
- The packages' code and dependency floors are the same as in 1.3.0. Npgsql stays at 9.0.4 (net8.0) and 10.0.3 (net10.0, net11.0) (ADR 0003 D6): 9.0.5 and 10.0.4 carry no security fix, and Dependabot no longer proposes Npgsql minor or patch updates (the reason is in `.github/dependabot.yml`).

### Security

- The benchmarks pin Microsoft.Diagnostics.Runtime 4.2.751201: BenchmarkDotNet 0.15.8 (the latest) depends on 3.1.512801, inside CVE-2026-69805 (external control of a file path, elevation of privilege; fixed in 4.1.740301). Only this repository's benchmarks use it, and only BenchmarkDotNet's disassembly diagnoser, which no benchmark uses, loads it; no package depends on it. OWASP Dependency-Check found it; NuGet's audit doesn't list it.
- `dotnet package list --vulnerable --include-transitive` reports no vulnerable package in the repository. `Microsoft.Bcl.Cryptography` 10.0.16 (GHSA-jhxf-6qff-p2jg, CVE-2026-128145) is in 1.3.0.

## [1.3.0] - 2026-12-11

### Added

- OData over view models, native (ADR 0004): a new package, `OpenAutoMapper.OData` (net8.0, net10.0, net11.0). A request is composed into parameterized SQL around a base query written with `[Sql]` and checked at build time, and the code that reads rows and writes JSON is generated, so a minimal API that serves OData publishes with Native AOT. See the [OData guide](docs/odata.md).
  - `[ODataEntity]` (on a `partial` view model; `[ODataIgnore]`, `[JsonIgnore]`, `[JsonPropertyName]`, `[Key]` and `[ForeignKey]` are honoured) and its generator, which implements `IODataEntity<T>` explicitly (the view model gains no public member): the member table and a JSON writer for the selected members. A view model is never constructed; `$metadata` is composed at runtime from the member tables, and an entity type is its CLR type. The package also holds the query parser, the SQL composer and executor, the JSON and `$metadata` writers and the hosting below. It references `OpenAutoMapper.Sql` but no database driver, has a framework reference to ASP.NET Core, and carries its generator as an analyzer, with the compiler check (OM0001) as its build targets.
  - Hosting on minimal APIs: `app.MapODataService<TSession>("/odata", limits, serviceRoot)` serves the service document and `$metadata` (CSDL 4.0; Microsoft.OData.Edm's reader validates the sample's in the tests), and `MapEntitySet(name, (session, user) => source)` serves the collection, `/$count` and lookup by key over the base query the lambda returns for the request's session and user. Responses carry `@odata.count` and server-driven paging with `@odata.nextLink` (`Prefer: odata.maxpagesize` honoured), errors are OData error bodies (400 for client mistakes, 404 for an unknown key, 503 for a query timeout, and 503 with `Retry-After` when no connection could be had in time), and the request's cancellation reaches the database. Endpoint conventions such as `RequireAuthorization` apply to the whole service. `ODataException(status, code, message, target?, innerException?)`, thrown by an application's own code while a base query is built, becomes an OData error.
  - Query language: `$select`, `$filter` (`eq ne gt ge lt le and or not in has`, `add sub mul div mod`, string, date and math functions, `any`/`all` over collection navigations, parameter aliases), `$orderby`, `$top`, `$skip`, `$count`, `$expand` (collection and single-valued navigations, nested `$select $filter $orderby $top $skip $count $expand`, two levels by default), `$apply` (`filter`, `groupby`, `aggregate` with `sum average min max countdistinct $count`, then `$filter $orderby $top $skip $count` on the result) and `$format=json`. Option names are case-insensitive and the `$` is optional. Anything else is a 400 that names the feature.
  - OData's null rules hold on both providers: the filter is rewritten with explicit `IS NULL` guards before it becomes SQL. `gt`/`lt` with a null operand are false, and `ge`/`le` are true when both operands are null (OData 4.0 Part 2 §5.1.1.1.4, §5.1.1.1.6). Nulls sort first ascending and last descending, and pages are ordered by the key after `$orderby`, so they don't overlap.
  - Identifiers in composed SQL come only from generated metadata, and every client value, keys included, is a typed parameter. `ODataLimits` (per service) bounds the page size, `$top`, expression size (which also bounds `in` lists and `$apply` steps), `$expand` and `any`/`all` depth and the query length (and more, under Security); a `$orderby` has at most one key per member.
  - Navigations are declared once, in the view model: each joins on a foreign key named by convention (`Customer` on `CustomerId`; `OrderDto.Lines` on `OrderLineDto.OrderId`) or with `[ForeignKey]`, checked at build time, and its rows come from the entity set mapped for its target type, built for the same request, session and user, so a base query's tenant filter applies wherever its rows appear, at any depth. A service maps each view model once (two view models of one OData name are refused); a navigation to a type no entity set maps is the application's startup error, which stops the host with exit code 1, unless it is `[ODataIgnore]`. The count, the children of each expansion and the page go to the database in one round trip (an `NpgsqlBatch` on PostgreSQL, one command on SQL Server).
  - Not in 1.3.0: querying without HTTP (`ODataQuery.Parse`, `ToListAsync`, `MapGetWithODataErrors` and a generated reader were built, then removed before release; deferred, ADR 0004 D5).
  - Native AOT: the packages are `IsAotCompatible`, and an app on PostgreSQL publishes with no trim or AOT warning. An app on SQL Server carries only Microsoft.Data.SqlClient's own warnings.
  - Diagnostics OMODATA001–OMODATA010 (errors) for `[ODataEntity]` types: not partial, generic, no key, a member type OData can't expose, two members with one OData name, static or abstract, a name that isn't an OData identifier, a navigation without a usable foreign key, two types with one OData name. (OMODATA007, no constructor a reader could call, was retired before release.) A type with errors in its members still implements `IODataEntity<T>` with members that throw, so its error is the build's only one.
- `[Sql]` methods may return `SqlSource<T>` (ADR 0004 D3), the base query OData composes around: synchronous, on `SqlServerSession` or `PostgresSession`. Both generators check that the SQL is a single `SELECT` (OMSQL023; on SQL Server, top-level `WITH` CTEs are refused because SQL Server cannot nest a CTE in a derived table — rewrite as a derived table, view, or inline table-valued function) without `ORDER BY`, `TOP`, `LIMIT`, `OFFSET`/`FETCH`, `INTO`, `FOR` or `OPTION` at its top level (OMSQL024), bind its columns to `T`'s OData members by the existing name rules (the OData generator's member rule: public readable properties, computed ones included, without `[ODataIgnore]` or `[JsonIgnore]`; navigation members bind to no column; OMSQL011 suggests `[ODataIgnore]`, and `[SqlIgnore]` on such a member is the new error OMSQL025), and emit a description with the SQL cut at its parameters and each column's store type and nullability. PostgreSQL nests `WITH` CTEs as written; an undescribed PostgreSQL source throws when called (OMSQL021 says so). `oam sql prepare` and `oam sql verify` cover these methods like any other.
- `OpenAutoMapper.Sql.Composition`: the composition contract the generated `SqlSource<T>` code and the OData composer share (`ISqlDialect`, `SqlSourceDescription`, `SqlSourceColumn`, `SqlValue`, ...), hidden from IntelliSense as plumbing. `PostgresDialect` and `SqlServerDialect` implement it: quoting, paging, function and aggregate templates, typed parameters, timeouts, and one round trip per request. A value compared with a column is sent at the column's width when it fits (an `int` enum over a `smallint` column is a `short` on PostgreSQL, which `NpgsqlSlimDataSourceBuilder` writes without extra conversions), else as a wider type.
- Sample `OpenAutoMapper.Samples.OData`: a minimal API over PostgreSQL and SQL Server with nested `$expand`, a computed member and optional JWT, published with Native AOT and run in CI against both databases (`eng/odata-sample-ci.sh` with `eng/odata-harness/`: a query corpus on each provider, parity between them, hand-written SQL, fuzzing, JWT). `eng/odata-aot-probe.sh` publishes and runs the generator's code under Native AOT on every OS. The release dry run packs and checks the OData package, and the package smoke test builds and runs a consumer of `OpenAutoMapper.OData`, the mapper and the SQL Server provider (each generator an analyzer once).

### Security

- OData (ADR 0004 D8), from a security review of the 1.3.0 OData support: the cost of a request is bounded and client
  input yields a 400 that names the reason, never a 500. SQL Server's `indexof` no longer writes its arguments twice
  (nested calls doubled the SQL per level), and new limits cap function nesting (fixed at 8), composed SQL
  (`MaxSqlLength`), total `$expand` items (`MaxExpandCount`), `$skip` (`MaxSkip`), any/all operators and parameters per
  round trip, and the rows and bytes of a response (`MaxResponseRows`, `MaxResponseBytes`, enforced incrementally in a
  chunked pooled writer that clears buffers on return). `MaxNodeCount` covers the whole request, `in` lists, `$apply`
  steps and aggregates (with their aliases) and `$orderby` keys included. `@odata.context` and `@odata.nextLink` no
  longer come from the `Host` header: they are path-absolute unless `MapODataService` is given a `serviceRoot`, which
  may hold no user information. Timeouts (including SQL Server lock timeout 1222) are a 503, and so is a connection pool
  with no free connection in time (with `Retry-After`, logged as one warning line, not a 500 with a stack trace). Option
  names compare ignoring ASCII case only. LIKE escapes with `!` and never binds fixed-length `char`/`nchar`/`bpchar`
  patterns. PostgreSQL sends the CLR's date boundaries as dates, not ±infinity. Sets and navigation targets are matched
  by CLR type, not by OData name. On SQL Server, top-level `WITH` CTEs are forbidden on `SqlSource<T>` (OMSQL023), and a
  trailing `FOR SYSTEM_TIME` clause of a table without an alias, which the T-SQL parser leaves outside the query and the
  composed query lost, is OMSQL023 too, as is any other text after the query but whitespace, comments and `;`.
- `OpenAutoMapper.Sql.SqlServer` pins `Microsoft.Bcl.Cryptography` to `10.0.16` on `net10.0`/`net11.0`, clearing
  `GHSA-jhxf-6qff-p2jg` (`Microsoft.Bcl.Cryptography 10.0.15` pulled transitively by `Microsoft.Data.SqlClient 8.0.0`).

### Changed

- SQL Server: the generator binds a result column to a member ignoring underscores as well as case (`created_at` fills `CreatedAt`), as the PostgreSQL generator, the runtime and `oam sql verify` already did, so the same snake_case SQL builds against both providers. A column of a member's exact name (ignoring case) wins; a column that matches two members only ignoring underscores is OMSQL002, two columns that meet one member are OMSQL019, and a member no column filled is still OMSQL011. Queries that built before generate the same code.
- PostgreSQL: a `byte` member reads a `smallint` column (PostgreSQL has no one-byte integer; a `byte` parameter was already sent as `smallint`). The read is checked, as for an enum, so a value out of range throws instead of wrapping. It was OMSQL012 once the query was described, though the same member read the same column while it wasn't; `oam sql verify` follows the same rule.

## [1.2.1] - 2026-12-07

### Changed

- `SchemaVerifier` (`OpenAutoMapper.Sql.Testing`): when a PostgreSQL query's column type changed since the build, the error says to run `oam sql prepare` instead of to regenerate the table metadata.
- The release workflow runs the PostgreSQL integration tests before it packs, and the package smoke test builds a multi-line query checked out with CRLF against a description prepared from LF text, under warnings-as-errors.

### Fixed

- PostgreSQL: a description written by `oam sql prepare` on macOS or Linux didn't apply to a multi-line SQL literal checked out on Windows (or the reverse): the key the build compares included the literal's line endings, which a Windows checkout turns into CRLF, so the query built with OMSQL021 ("changed since it was described"; an error under warnings-as-errors) and without its build-time checks. Line endings no longer count in the key; keys of LF text are unchanged, so existing `SqlDescriptions.cs` files stay valid.
- `oam` takes a `postgres://` or `postgresql://` URI, or a connection string with `Username` (as in Npgsql's `Server=...;Username=...`), for PostgreSQL; it took them for SQL Server unless given `--provider postgres`.
- `oam sql scaffold` skips a multi-dimensional PostgreSQL array column (`integer[][]`), listed with the other skipped columns, instead of writing a jagged array (`int[][]`) Npgsql doesn't read.
- `oam sql prepare` reads an existing `SqlDescriptions.cs` with any line endings (a lone CR too), and the build output `oam` shows when a build fails splits on any line ending.
- Building from source: the SQL Server generator's merge step failed when `NUGET_PACKAGES` was set without a trailing slash; `eng/pack-and-verify.sh` reports a missing build before packing instead of NU5026.

## [1.2.0] - 2026-12-07

### Added

- PostgreSQL: the new package `OpenAutoMapper.Sql.Postgres` (Npgsql 9.0.4 or later on net8.0, 10.0.3 or later on net10.0/net11.0) brings `PostgresSession`, `PostgresSchemaDescriber` and a generator for `[Sql]` methods that parses no SQL: `oam sql prepare` has PostgreSQL describe each query without running it and writes `SqlDescriptions.cs` (`[assembly: SqlDescribed]`) into the project, and the build checks every result column against it (names, types, NOT NULL). Whatever PostgreSQL accepts works: CTEs, `ON CONFLICT`, `RETURNING`, `LATERAL`, jsonb, arrays, full-text search. A query without a current description still builds (warning OMSQL021), mapped by name and checked when it runs. Columns PostgreSQL can't promise are NOT NULL (expressions, views, outer joins, grouping sets) may map to non-nullable members, which the reader checks (`UnexpectedNullException`). Parameters are typed from their C# types as `NpgsqlParameter<T>` (arrays for `= any(@ids)`, `uint`/`ulong` as `xid`/`xid8` for `xmin` compare-and-set, `DateTimeOffset` in UTC, `[SqlParam("jsonb")]` for the rest), placeholders are read exactly as Npgsql reads them, and a single statement is sent positionally (`$1`), rewritten at build time. Native AOT with no trim or AOT warning. See ADR 0003 and the PostgreSQL guide.
- `oam sql prepare` (`--check` for CI, `--force`); `oam sql scaffold`, `verify` and `doctor` work with PostgreSQL (`--provider`, or `Host=` in the connection string); `oam sql scaffold` writes PostgreSQL row types (`text[]` as `string[]`, `timestamptz` as `DateTimeOffset`, `xid` as `uint`).
- `connection.AsSession()` and `dataSource.WithSessionAsync((session, ct) => ...)`: a `PostgresSession` over an open connection, or over one opened from an `NpgsqlDataSource` for the work and disposed after it.
- Sample `OpenAutoMapper.Samples.Postgres`, published with Native AOT and run against PostgreSQL in CI; a PostgreSQL integration test lane.
- Benchmarks of OpenAutoMapper.Sql against EF Core (AsNoTracking, compiled queries) and hand-written ADO.NET, speed and allocations (`tests/OpenAutoMapper.Benchmarks.Sql`, `eng/sql-benchmarks.sh`).
- Core: `SqlDescribedAttribute`, the registry's `Provider` and `DescriptionKey`, `SqlShape.NullColumn`/`UnexpectedNullException`, `SqlShape.NamesMatch`, `SqlExecution.ExecuteNonQueryAsync`, `DescribedColumn.NullabilityKnown`.

### Changed

- A `[Sql]` method belongs to the provider of its session type; with `ISqlSession` to the one SQL generator the project runs, and with both it is an error (OMSQL022). The packages' targets read which generators run from the compiler's analyzer list.
- Results matched by name at runtime (`[SqlReader]`, procedures, undescribed PostgreSQL queries) also match a column to a member ignoring underscores (`item_id` reads into `ItemId`), in place without allocating, out of place when no name matches exactly; `oam sql verify` and the PostgreSQL generator use the same rule (`SqlShape.NamesMatch`).
- `oam sql verify` and `prepare` build with OMSQL021 kept a warning (`OamSqlPrepare`), not with warnings-as-errors off; the next ordinary build compiles again rather than reuse that output.
- PostgreSQL: a raw positional placeholder (`$1`) in `[Sql]` text is OMSQL001 (it would alias the parameters the generator numbers); a `List<byte>` or `IReadOnlyList<byte>` parameter is OMSQL015 (`byte[]` is `bytea`); overloaded `[Sql]` methods that share a query name each find their own description (by key), in the build, `prepare` and `verify`; generated readers use the typed `DbDataReader` getters (`GetInt64`, `GetString`, ...) where one exists.
- `oam` masks the password of a `postgres://` or `postgresql://` URI too; `oam sql prepare --output` creates missing folders.
- `oam sql prepare` refuses a database with `standard_conforming_strings` off (the generator reads SQL as PostgreSQL does with it on), replaces the file in one move, and with `--check` names queries that failed to describe as failed (a header that only reads differently isn't a change).
- The 1.1.0 analyzer rules are recorded as shipped. SQL Server's generated code is unchanged (byte-identical for the repository's projects).

### Fixed

- The Performance Benchmarks CI job: its regression check pointed at a path that doesn't exist; it now reads the report and keeps its baseline in the Actions cache.

## [1.1.1] - 2026-12-07

### Security

- The repository's test tooling moves to Microsoft.NET.Test.Sdk 18.12.0, whose Microsoft.TestPlatform carries the fix for CVE-2026-105544 (elevation of privilege in VSTest's artifact post-processor). Only this repository's tests use it; no package depends on it.

### Changed

- Build and test dependencies: Microsoft.EntityFrameworkCore and Microsoft.EntityFrameworkCore.Sqlite 10.0.15 (tests), xunit.runner.visualstudio 4.0.2, coverlet.collector 10.1.1, Mapster 10.0.14 (benchmarks). The packages' code and runtime dependencies are the same as in 1.1.0.
- The README (also the mapper packages' page on nuget.org) introduces SQL mapping and the `oam` tool near the top, links to the documentation site with absolute URLs (relative links don't resolve on nuget.org), and its CI and .NET badges are current.
- Dependabot no longer proposes major updates of Microsoft.Data.SqlClient (8.x has no net8.0 build), Microsoft.Extensions.* (they set the packages' dependency floors), Microsoft.SourceLink.GitHub (11.x warns on net8.0 builds), System.CommandLine and AutoMapper; the reasons are in `.github/dependabot.yml`.

## [1.1.0] - 2026-12-07

### Added

- `IMapper.Map<List<TDest>>(items)` (and `TDest[]`, `IEnumerable<TDest>`, `IList<TDest>`, `ICollection<TDest>`, `IReadOnlyList<TDest>`, `IReadOnlyCollection<TDest>`) maps a collection root when only the element map is configured; previously it threw `InvalidOperationException`. Elements go through the element map, null elements stay null, and the generated code stays reflection-free (Native AOT).
- Target framework `net11.0`.
- New packages for build-time SQL mapping without an ORM: `OpenAutoMapper.Sql`, a driver-free core (`[Sql]`/`[SqlParam]` and table-keyed metadata attributes with database type names as text, `ISqlSession`, `SqlExecution` row-or-null/list/scalar helpers, `SqlShape` drift checks), and `OpenAutoMapper.Sql.SqlServer` (`SqlServerSession`, typed `SqlServerParameters` so `varchar` keys are seeked without implicit conversion, `SqlServerStoreType`, `SqlServerTvp` table-valued list parameters, `SqlServerExecution.RowCountAsync` that works under `NOCOUNT ON`, `SqlServerTransientErrors` for retry policies). SQL Server requires `InvariantGlobalization=false` and uses Microsoft.Data.SqlClient 7.1.x on net8.0 and 8.x on net10.0/net11.0. A PostgreSQL provider is planned.
- SQL Server generator, shipped in `OpenAutoMapper.Sql.SqlServer` (the T-SQL parser is merged in, so it can't clash with another analyzer's copy). Declare `[Sql("...")] static partial` methods that take an `ISqlSession` (or `SqlServerSession`) first and a `CancellationToken` last, and return `Task<T?>` (first row or null), `Task<IReadOnlyList<T>>`, `Task<scalar>`, `Task<int>` (row count of a data modification) or `Task`. At build time the generator parses the SQL, gives each parameter the exact type of the column it is compared with or assigned to (or the one in `[SqlParam]`), checks the result columns against the members of `T` (classes with settable properties or positional records; `[SqlIgnore]` to skip one, a record's constructor parameter included, which then takes its default value) and against the table metadata, and writes plain ADO.NET code: no reflection, Native AOT compatible. It understands joins (outer-joined columns are nullable), correlated subqueries, CTEs, `IF`/`ELSE` and `TRY` blocks, `MERGE`, `OUTPUT`, table variables, temp tables, `TOP`/`OFFSET`, and stored procedures with table-valued parameters (their columns are mapped by name and checked at runtime). Readers of SQL written in code check the result's column names once per result set and then read by position (a result that changed shape throws `ShapeMismatchException`); procedure results are matched to members by name. A list that comes back empty is an empty array, with nothing allocated. Table-valued parameters stream `int`/`long`/`Guid` lists with one reused record, whatever their length. `Task<int>` returns the row count only when the statement that runs last modifies data (PRINT, SET and the end of a TRY block reset it). A `LIKE` pattern on a `char`/`nchar` column is sent as `varchar`/`nvarchar`, as padding would make it match nothing. Generated code follows the consumer's nullable context. `OUTPUT` rows go through a table variable (`OUTPUT … INTO`), so `UPDATE … OUTPUT INSERTED.<rowversion>` compare-and-set works on tables with triggers, where a plain `OUTPUT` clause fails. `[SqlReader]` methods map the rows of a caller-built command (SQL assembled at runtime) by member name, checked when they run. Mistakes are build errors OMSQL001–OMSQL020 (see the diagnostics reference); a method with an error still gets a (throwing) body. Each query is recorded as `[assembly: SqlQuery(...)]` (parameters and result columns as parallel arrays) for the schema check and the CLI. The package carries `THIRD-PARTY-NOTICES.md` for the merged parser (MIT).
- Schema checks: `OpenAutoMapper.Sql.Testing` (`SchemaVerifier`) compares with a database every table of the `[SqlColumn]` metadata the code was built with (types, nullability, missing columns: parameter types and `OUTPUT` table variables derive from it) and every query the generator registered: result columns by name, their types, nullability (an error when the build knew the column was NOT NULL, a warning for expressions, where SQL Server can be conservative), and the parameter types the database infers (`varchar` sent where it expects `nvarchar` fails; a `[SqlParam]` override only warns). A login without permission to run a statement gets an inconclusive report, not a failure. One test per table and per query in any test framework (`MetadataRegistry.Names(assembly)` and `QueryRegistry.Names(assembly)` as theory data). The SQL Server side is `SqlServerSchemaDescriber` (`sp_describe_first_result_set`, `sp_describe_undeclared_parameters`); a query it can't describe (temp tables, branches, dynamic SQL) is run with NULL parameters and rolled back, only on a database carrying the fixture marker (`oam.fixture = 1`), otherwise reported as inconclusive. `QueryRegistry` (in `OpenAutoMapper.Sql`) reads the registry from a loaded assembly or from metadata-only attribute data.
- The `oam` dotnet tool (`OpenAutoMapper.Cli`): `oam sql scaffold` writes the `[assembly: SqlColumn]` table metadata (types and nullability as SQL Server describes them, so they pass the schema check as written; keys, identity, rowversion, computed and views marked) and row types (classes or records, nullable annotations on or off, System-qualified types so no implicit usings are needed; columns whose names aren't C# identifiers get a member name and a note to alias them) for tables, views and procedure results; `--metadata-only` writes only the metadata; `--verify-types` compares the metadata files with the database (exit 0 match, 1 drift, 2 couldn't check; never passes on no metadata). `oam sql proc-template` writes a result type for a procedure or statement, running an undescribable one only with `--run-on-fixture` on a database carrying the fixture marker (otherwise a stub to fill in). `oam sql verify` checks what a built project asks of the database: it builds the project (or takes `--no-build`, or `--assembly <dll>`), reads the query registries and the table metadata of the assembly and of the assemblies it was built with (the build's references; without a build, the assemblies beside it), metadata only from assemblies carrying `[SqlMetadata]` as in the generator, straight from the DLLs' metadata without loading them, so a project built for a newer runtime than the tool's can be checked, and runs the schema checks: exit 0 match, 1 drift (or metadata declared in two assemblies), 2 couldn't check (`--allow-inconclusive` accepts queries that weren't checked, as long as something was; `--fixture` lets undescribable queries run, rolled back, on a fixture database only). `QueryRegistry.ReadFile` and `MetadataRegistry.ReadFile` do the same reading for tests and tools. `oam doctor` checks a project's wiring: each generator an analyzer once, the merged SQL generator, one OpenAutoMapper version, no table metadata declared twice. The connection comes from an environment variable, the project's appsettings and user secrets, or (discouraged) the command line; connection strings and passwords are never printed, including in parser errors and exceptions.
- Sample `OpenAutoMapper.Samples.Sql`: metadata and records written by `oam sql scaffold`, a procedure result type by `oam sql proc-template`, `[Sql]` methods over them, published with Native AOT and run against SQL Server in CI (with `oam sql scaffold --verify-types` and `oam sql verify` on the way).
- String and binary parameters (generated, or from `SqlServerParameters`) take the column's size, but a longer value gets a wider size instead: SqlClient would silently send only the first `Size` characters, so an over-long key matched its truncated prefix and an over-long insert was stored truncated.
- Documentation: [SQL Mapping](docs/sql.md) and [The oam Tool](docs/cli.md); the SQL packages and the tool have READMEs of their own on nuget.org.
- `AddAutoMapper(cfg => ...)`, `AddOpenAutoMapper(cfg => ...)` and `AddKeyedOpenAutoMapper(key, cfg => ...)` in `OpenAutoMapper.DependencyInjection`: registration without assembly scanning, so trim and Native AOT don't warn.
- `[SourceMember("Name")]` (AutoMapper's annotation name) on destination members, equivalent to `[MapFrom]`, including dotted navigation paths; an unresolvable name is error OM1060.

### Fixed

- SQL Server type names in metadata and `[SqlParam]` are range-checked (`decimal`/`numeric` precision 1–38 and scale at most the precision, `datetime2`/`datetimeoffset`/`time` scale 0–7, no zero sizes, no `max` for fixed-length types) instead of overflowing silently; the schema check keeps the scale of `datetime2`/`datetimeoffset`/`time` columns it learns by running a query; table metadata is grouped by schema and table case-insensitively, as duplicates already were.
- `oam`: `-c=`/`-c:` and passwords with escaped quotes or semicolons are redacted too; a `UserSecretsId` that is a path is refused; a skipped column's comment stays one line; MSBuild's answers are read from a result file (`-getResultOutputFile`) instead of the console.
- `OpenAutoMapper.DependencyInjection` requires Microsoft.Extensions.DependencyInjection.Abstractions 10.0.0 on net10.0 (not the latest patch), so an app pinning an earlier 10.0.x doesn't fail restore with NU1605; on net11.0 the assembly is part of the framework.
- On a .NET SDK older than 9.0.300 the compiler can't load the generators (built on Roslyn 4.14) and only warned (CS9057), so the build succeeded without generated code and the mapper threw "No mapper factory registered" at runtime. The `OpenAutoMapper` and `OpenAutoMapper.Sql.SqlServer` packages now stop such a `dotnet build` with error `OM0001` (Visual Studio builds use Visual Studio's compiler and aren't checked). Build with the .NET SDK 10.0.100 or later (the oldest SDK CI builds consumers with; 9.0.300 works, but .NET 9 is out of support).
- Release builds stamp the tag's version into the assemblies, not only into the packages (the build used the version in `Directory.Build.props`, the pack the tag's).
- Projections (and maps) configured with a navigation path, `opt.MapFrom(s => s.Nav.Prop)` or `[MapFrom("Nav.Prop")]`, now follow the path. Previously only the last segment was kept, so the member was silently mapped from a same-named source member (wrong data, joins dropped in `ProjectTo` SQL) or silently left unmapped. An unresolvable path is now error OM1060 instead of a name-based fall-back.
- One source type mapped to several destination types (`CreateMap<A, B>()` and `CreateMap<A, C>()`, or a profile plus `[AutoMap]`) generated a mapper that didn't compile (CS0128, duplicate pattern variable in the dispatch). Each dispatch branch now has its own scope.
- The migration guide named a non-existent `OpenAutoMapper.Attributes` namespace; attributes are in `OpenAutoMapper`.
- In-memory maps followed navigation paths without null checks, so a null navigation threw `NullReferenceException`: flattening (`AddressCity` from `Address.City`), `[MapFrom("Nav.Prop")]`/`[SourceMember("Nav.Prop")]`, `MapFrom(s => s.Nav.Prop)` and `IncludeMembers` of a navigation not annotated nullable. A null navigation now leaves the member at its default (null, the default of a value type, or an empty collection unless null collections are allowed), as in AutoMapper, without running the member's conversion (`Enum.Parse`, `ToString()`); struct segments (`Created.Year`) aren't checked. Projections keep `source.Nav!.Prop` (the database applies its own null semantics).
- `IncludeMembers(s => s.Nav!)` (the null-forgiving operator a nullable navigation needs, since the parameter returns `object`) ignored the navigation, leaving its members unmapped.
- Generated mapping code no longer raises nullable warnings (CS8601, CS8602) in consumer builds: a nullable source member mapped to a non-nullable destination member is copied as is, as AutoMapper does, and generated files enable nullable annotations without warnings.
- On net8.0, `OpenAutoMapper.Sql.SqlServer` and `OpenAutoMapper.DependencyInjection` required Microsoft.Extensions 10.0.x (the DI package directly, the SQL Server package through central transitive pinning of SqlClient's dependencies), so a net8.0 application pinning Microsoft.Extensions 8.x failed restore with NU1605. Library packages now declare only what they reference (transitive pinning stays on for the tests and the tool, which ships its dependencies), so `OpenAutoMapper.Sql.SqlServer` depends on `OpenAutoMapper.Sql` and Microsoft.Data.SqlClient only, and the DI package's net8.0 dependency is Microsoft.Extensions.DependencyInjection.Abstractions 8.0.2; the release checks that no package requires a Microsoft.Extensions or System package above 8.x on net8.0.

### Changed

- `OpenAutoMapper.Generator` is no longer published as a package of its own (its last version is 1.0.2): the generator ships inside `OpenAutoMapper`, as it has since 1.0.1. A project referencing `OpenAutoMapper.Generator` directly should reference `OpenAutoMapper` instead.
- Generated mappers dispatch on the destination type first and map collection roots element by element without going back through `IMapper`; the SQL generator re-emits only the methods whose SQL changed, and `oam sql scaffold` and `oam sql verify` read the catalog and the assemblies in fewer passes.

### Removed

- Target framework `net9.0` (out of support); .NET 9 consumers use the `net8.0` assets.

## [1.0.2] - 2026-09-26

### Security

- Update Microsoft.SourceLink.GitHub to 10.0.401, which pulls Microsoft.Build.Tasks.Git 10.0.401 and clears GHSA-23fw-v26w-5fgq.
- Update Microsoft.EntityFrameworkCore.Sqlite to 10.0.12, which pulls SQLitePCLRaw 2.1.12 (SQLite 3.53.3) and clears GHSA-2m69-gcr7-jv3q.

### Changed

- Update the remaining direct NuGet packages to current stable versions, including Microsoft.Extensions 10.0.12, Roslyn 4.14.0, the test SDK 18.10.1, FluentAssertions 8.11.0, xunit.runner.visualstudio 4.0.0, AutoMapper 16.2.0, and Mapster 10.0.13.
- Update GitHub Actions `actions/checkout` to v7 and `actions/setup-dotnet` to v6.

## [Unreleased]

### Added

- Initial project structure and build infrastructure
- OpenAutoMapper.Abstractions: public API interfaces and types
- OpenAutoMapper.Core: Profile, MapperConfiguration, fluent API
- OpenAutoMapper.Generator: Roslyn incremental source generator
- OpenAutoMapper.DependencyInjection: DI integration
- CI/CD pipeline with GitHub Actions
- Comprehensive documentation
- `ForPath()` deep property path mapping with `??= new` intermediate initialization
- `RecognizePrefixes()` / `RecognizePostfixes()` for flexible property name matching
- Unflattening support (reverse of flattening, e.g., source `AddressCity` → dest `Address.City`)
- `IMemberValueResolver<TSource, TDest, TSourceMember, TDestMember>` wiring
- ForPath support in projection expressions (nested member initializers)
- .NET 10 target framework support (net10.0)
- Public generated extension methods (`source.MapToDest()`) for zero-dispatch performance
- Competitive benchmarks against AutoMapper 16.1, Mapster 10.0, and Mapperly 4.3
- NativeAOT benchmark app proving performance parity with hand-written code under AOT
- CI coverage gate (70% minimum line coverage)
- CI performance regression gate (150% threshold via benchmark-action)
- Init-only property and record type support in generated mappings
- Constructor mapping via `ForCtorParam()` for immutable types
- `ForAllMembers()` for applying a configuration action to every destination member
- `IncludeMembers()` for flattening multiple source child objects into a single destination
- Enum mapping strategies: `ByName`, `ByValue`, and `CaseInsensitive` (configurable per-map or globally)
- `AllowNullCollections` option (global and per-map) to preserve null instead of emitting empty collections
- Dictionary-to-object mapping (source `Dictionary<string, object>` keys mapped to destination properties)
- Deep cloning via `UseDeepCloning()` for creating fully independent object graphs
- Multiple source mapping via `IncludeSource<T>()` for merging several source types into one destination
- Named/tagged mappings for mapping the same type pair with different configurations
