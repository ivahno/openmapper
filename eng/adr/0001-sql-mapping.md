# ADR 0001 — `OpenAutoMapper.Sql`: build-time SQL mapping without an ORM

- **Status:** Accepted (2026-12-06, maintainer approval). D2 settled 2026-12-06 by the merge prototype (see D2).
- **Date:** 2026-12-06
- **Scope:** new packages `OpenAutoMapper.Sql`, `OpenAutoMapper.Sql.Testing`, `OpenAutoMapper.Cli` (`oam`)
- **Amended by:** ADR 0002 (provider-neutral core; SQL Server specifics move to `OpenAutoMapper.Sql.SqlServer`; store types as text)

## Context

Users who drop an ORM for plain `Microsoft.Data.SqlClient` and hand-written SQL still need typed parameters, row
mapping and early detection of mistakes. The goal is to generate that plumbing at build time, without runtime
reflection, so it works under Native AOT, following established .NET practice:

- SQL is a string literal on a partial method, as with `[GeneratedRegex]` and `[LoggerMessage]`.
- Database metadata is C#, written by a CLI, as EF Core's scaffolding writes entity types.
- Checks against a real database run as tests, not during the build.

This ADR records the feasibility checks run before any product code (F1–F7) and the decisions they support.

## Feasibility results

All prototypes were throwaway code outside the repository. "Local" means the maintainer's Mac (arm64) and Linux
containers on it; SQL Server 2022 (16.0.4315) ran in a container.

### F1 — `Microsoft.Data.SqlClient` under Native AOT

A console app published with `PublishAot=true` connected and checked: typed `varchar`/`nvarchar`/`datetime2(7)`/
`decimal(9,2)` parameters, commit and rollback, ordinal reads (`FieldCount`, `GetName`), non-ASCII text, a
table-valued parameter (`SqlDataRecord`), `UPDATE … OUTPUT INSERTED.<rowversion> WHERE … AND <rowversion> = @v`
with a fresh value (one row) and a stale value (no row, no exception), and `sp_describe_first_result_set`.

| Runtime | RID | SqlClient | Result |
|---|---|---|---|
| net11.0 | osx-arm64 (native) | 8.0.0 | PASS (10/10) |
| net11.0 | linux-arm64 (native, in container) | 8.0.0 | PASS (10/10) |
| net11.0 | linux-x64 (amd64 container under emulation) | 8.0.0 | PASS (10/10) |
| net10.0 | osx-arm64 | 8.0.0 | PASS (10/10) |
| net8.0 | osx-arm64 | 7.1.2 | PASS (10/10) |
| net8.0 | osx-arm64 | 8.0.0 | **FAIL**: `PlatformNotSupportedException` at runtime (8.0.0 has no net8.0 build; the netstandard2.0 build is a stub) |
| net11.0 | win-x64 | 8.0.0 | **Published** in CI (OM6, AOT Validation job, every push), only SqlClient's own warnings; not run (no SQL Server on the Windows runner) |
| net11.0 | linux-x64 (CI, native) | 8.0.0 | PASS: the SQL sample published with Native AOT and run against SQL Server 2022 on every push (OM6) |

Findings:

1. **Invariant globalization is not supported** by SqlClient (`NotSupportedException: Globalization Invariant Mode
   is not supported`). The Native AOT templates turn it on, so consumers must set `InvariantGlobalization=false`
   (and ship ICU on Linux).
2. **Third-party trim/AOT warnings** come from SqlClient 8.0.0's authentication-provider bootstrap and
   `System.Configuration.ConfigurationManager` (IL2026 ×4, IL2104 ×2, IL3053 ×1). SQL authentication works
   despite them. They are outside this repository's assemblies.

### F2 — T-SQL parsing inside the generator

A netstandard2.0 incremental generator bundling `Microsoft.SqlServer.TransactSql.ScriptDom` 180.154.0
(netstandard2.0, MIT, no dependencies, ~6.9 MB) in `analyzers/dotnet/cs` was consumed through a real package feed:

- `TSql160Parser` parsed `[Sql]` literals in `dotnet build`; a syntax error became a build error at the attribute.
- Parameters bound to columns through aliases and a `JOIN` (`@code → varchar(20)`, `@name → nvarchar(50)`,
  `@since → datetime2(7)`); a parameter compared with an unknown column became a build error.
- **No isolation between analyzers: the highest version wins.** Two analyzers in one consumer, one bundling
  ScriptDom 180.154.0 (assembly version 18.0.0.0) and the other 161.9142.1 (16.1.0.0), each reported the version
  it actually loaded, in a fresh compiler process (`UseSharedCompilation=false`). In both arrangements (either
  analyzer bundling the newer build) both got 18.0.0.0. A generator compiled against 16.1 ran correctly on 18.0.
- **Not verified:** Visual Studio's .NET Framework analyzer host.

### F3 — Metadata as C#, keyed by table

Table-keyed metadata (`[assembly: SqlColumn(schema, table, column, storeType)]` plus an `[assembly: SqlMetadata]`
marker) was found both in the same project (`ForAttributeWithMetadataName` with a `CompilationUnitSyntax` predicate)
and in a referenced project (`CompilationProvider.Select` over referenced assemblies carrying the marker).

### F4 — Incrementality

With `trackIncrementalGeneratorSteps`: after an unrelated edit, the `[Sql]` method steps were `Unchanged`, the
metadata step re-ran but produced an equal model (`Unchanged`), the combined step was `Cached` and all outputs were
`Cached`, so nothing was re-parsed. After editing one `[Sql]` literal, only that method and its output were `Modified`.

### F5 — Packaging

The generator and ScriptDom packed together under `analyzers/dotnet/cs` and were delivered to a consumer from a
local feed, next to a second analyzer package. The release guards must check both DLLs (see D2).

### F6 — API contract (design, no prototype needed)

See D5.

### F7 — Audit findings in dependencies (observed)

On 2026-12-06 CI on `main`/`dev` was red because AutoMapper 16.2.0 (benchmarks only) picked up two high-severity
advisories after 1.0.2 shipped; `TreatWarningsAsErrors` turns NuGet audit warnings into restore errors. Fixed by
bumping to 16.3.0. New dependencies (SqlClient, ScriptDom, Testcontainers) widen this exposure. See D6.

## Decisions (proposed)

- **D1 — SqlClient by target framework.** `OpenAutoMapper.Sql` references `Microsoft.Data.SqlClient` 7.1.x for
  `net8.0` and 8.0.x for `net10.0`/`net11.0` (conditional package references). Docs state the net8 ceiling (a net8
  app that takes SqlClient 8.x fails at runtime). Invariant globalization is detected at runtime: the
  session throws a clear exception on first use when invariant mode is on, which needs no build files in the
  package. An optional build-time diagnostic would need a `buildTransitive` props file declaring
  `CompilerVisibleProperty`; that is the maintainer's call (it is MSBuild wiring, not validation input).
- **D2 — ScriptDom packaging: merge (settled).** Merge prototype (2026-12-06): ScriptDom 180.154.0 merged into
  the prototype generator with `ilrepack /internalize` (dotnet-ilrepack 2.0.48), shipped as a single 6.9 MB
  analyzer DLL. In a consumer that also referenced an analyzer bundling ScriptDom 161.9142.1, our generator ran on
  its internalized parser and the other analyzer got its own 16.1.0.0 (before the merge both got 18.0.0.0); parse
  errors, binding and diagnostics behaved exactly as unmerged. The text below records the decision as proposed.
- **D2 (as proposed) — ScriptDom packaging (provisional).** Measured baseline: ScriptDom as a separate DLL next to the
  generator works and is unified upward with other analyzers' copies (F2). Recommended, but **not yet
  prototyped**: merge ScriptDom into the Sql generator assembly with its types internalized (e.g. ILRepack), so no
  same-named DLL meets another analyzer's copy in either direction. OM4 prototypes the merge first (parse,
  diagnostics and incrementality tests must still pass) and keeps the baseline if the merge proves brittle; with
  the baseline, the generator compiles against the oldest supported ScriptDom API and is tested against the
  newest. Release and smoke guards assert the generator package's analyzer contents either way. Visual Studio's
  host is checked manually before 1.1.
- **D3 — Metadata shape.** Assembly-level attributes in a generated C# file per table: `[assembly: SqlTable(schema,
  name)]`, `[assembly: SqlColumn(...)]` for every column (store type, length, unicode, precision/scale, nullability,
  key, identity, rowversion, original name), and `[assembly: SqlMetadata]`. `oam sql scaffold` writes them, either
  alone (`--metadata-only`) or next to generated row types. Default schema: `[assembly: SqlDefaultSchema("dbo")]`.
- **D4 — Pipeline shape.** `ForAttributeWithMetadataName` for `[Sql]` methods and same-project metadata;
  `CompilationProvider.Select` reduced to an equatable model for referenced metadata (marker-filtered); the full
  `Compilation` is never combined into outputs. The incrementality test from F4 becomes a regression test.
- **D5 — API contract.**
  - `[Sql("…")]` on a `partial` method of a `partial` class (static or instance); the SQL is a string literal (raw
    literals allowed), otherwise a build error.
  - First parameter: an `ISqlSession` (connection plus optional transaction); last parameter: `CancellationToken`.
  - Return types: `Task<T?>` (row or null), `Task<IReadOnlyList<T>>`, `Task<int>` (row count, never
    `ExecuteNonQuery`'s value under `NOCOUNT ON`), `Task<TScalar>`; `OUTPUT` queries return row-or-null.
  - Binding: a parameter compared with or assigned to a column takes that column's type; `[SqlParam]` overrides;
    an unresolved parameter is a build error. Aliases resolve through `FROM`/`JOIN`; ambiguous unqualified columns
    are errors; CTE, derived-table and function columns need `[SqlParam]`; `TOP`/`OFFSET`/`FETCH` are typed by rule.
    `SELECT *` and unaliased expressions are errors.
  - The generator always emits a body (no CS8795) and a registry of every query as constant data for
    `OpenAutoMapper.Sql.Testing` and `oam sql verify`.
  - *Amended in OM4 (2026-12-06):* non-literal SQL is OMSQL020; a body is emitted even with a shape error
    (it throws), except where none can be written (a generic method, a type that isn't `partial`).
    `[SqlReader]` methods take a caller-built `DbCommand` (SQL assembled at runtime) and map its rows by member
    name, checked when they run; they have no registry entry. `OUTPUT` rows are routed through a table variable
    (`DECLARE @__oam_output …; … OUTPUT … INTO @__oam_output …; SELECT … FROM @__oam_output;`) whenever every
    output column's type is known, so `OUTPUT` works on tables with enabled triggers (a plain `OUTPUT` fails
    there with error 334) without trigger metadata. This rewrites SQL the user wrote; the registry records the
    SQL that is sent and the table variable's column types (`rowversion` → `binary(8)`, `char`/`varchar` →
    `nchar`/`nvarchar` so a column in a non-default collation keeps its characters). An `OUTPUT` of an
    expression with an unknown type is sent as written.
  - *Amended in 1.4.0 (S3):* a result type's members are strict by default: each one binds to a column or is
    `[SqlIgnore]` (OMSQL011). An opt-in, `[assembly: SqlNavigations(SqlNavigationHandling.Ignore)]` or
    `[SqlResult(Navigations = …)]` on a type (the type wins), leaves navigation-shaped members unbound. A member is
    navigation-shaped when its type is a class or interface that isn't a supported scalar, or an array or
    `IEnumerable<T>` of one. This lets EF Core's scaffolded entities serve as results. Scalars stay strict, so a
    missing scalar column is still an error; only the class-or-collection shape is exempt. A class the provider
    doesn't read (`Uri`, `IPAddress`) has that shape, so the opt-in accepts leaving one unselected; selecting a column
    into it is still OMSQL012. The assembly attribute applies to the assembly's `[Sql]` and `[SqlReader]` methods,
    wherever their result types are declared; `[SqlResult]` isn't inherited. The assembly attribute is read once (`ForAttributeWithMetadataName` on the compilation unit) and
    combined with each method after it is read, so editing it regenerates the methods and other edits keep them
    cached. Ignored members are listed by OMSQL026 (info, off by default) and aren't in the registry, so
    `oam sql verify` and `SchemaVerifier` check the columns as for any query. `SqlSource<T>` view models are exempt:
    the OData rule decides their members (ADR 0004 D8).
  - *Amended in 1.4.0 (S5):* a list parameter without a table type is sent as one JSON array (SQL Server,
    `nvarchar(max)`, read by `OPENJSON(@p) WITH (…)`) or, for rows, as `jsonb` (PostgreSQL, read by
    `jsonb_to_recordset`; a list of values stays a native array). The binder stays method-agnostic: it records each
    OPENJSON source (its WITH columns), the table column types each WITH column meets and the variable's other uses,
    without binding OPENJSON as a source, so SQL that 1.3.1 accepted (a `string` with OPENJSON) builds as before. The
    emitter checks only list parameters: OMSQL027 for a shape the list doesn't fit, OMSQL017 (its own advice) for a WITH
    type unlike the column it meets, which would make SQL Server convert the column. JSON paths are compared with member
    names exactly (SQL Server's paths and jsonb keys are case-sensitive and read NULL when they name nothing); on
    PostgreSQL the keys are the column definition list's names. A `DateTime` is written with three fractional digits
    for `datetime`/`smalldatetime` (which refuse seven), as UTC for `timestamptz`.
  - *Amended in 1.4.0 (S6):* a `SqlSource<T>` column keeps its store type through derived tables (plain column
    references, any depth) and `UNION` branches that agree; a base parameter compared with such a column is typed from
    it. The binder records these types apart from the ones it binds with (a derived table stays an unknown source), and
    only `SqlSource<T>` methods use them: a row method's generated reads depend on the known types and nullability, and
    must not change. A string or date view-model member still untyped is warning OMSQL028 (its filters would send
    `nvarchar(4000)`); `[SqlStoreType]` on the member gives the type when the generator can't.
- **D6 — Audit procedure.** A NuGet audit error in a non-shipping project (tests, benchmarks, samples) is fixed by
  a version bump in its own PR. In a shipping package's dependency, the bump ships in a patch release. A temporary
  `NuGetAuditSuppress` is allowed only with the advisory URL, a reason and a removal date in the PR; warnings are
  never downgraded globally.

## Consequences

- Consumers must disable invariant globalization and, on net8, stay on SqlClient 7.1.x.
- D2 is settled: the Sql generator ships with ScriptDom merged and internalized.
- The Sql generator carries a ~7 MB parser (internalized or bundled).
- Verified since (OM6): F1 natively on linux-x64 in CI (published and run against SQL Server) and on win-x64 and
  osx-arm64 (published, only SqlClient's own warnings). Still open: running on win-x64, and F2 under Visual Studio.
