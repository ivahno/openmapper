# ADR 0003 — PostgreSQL provider: the database describes the SQL

- **Status:** Accepted for 1.2.0 (2026-12-07; implemented on feat/1.2.0-postgres, pending maintainer review)
- **Date:** 2026-12-07
- **Scope:** new package `OpenAutoMapper.Sql.Postgres`; additions to `OpenAutoMapper.Sql`, `OpenAutoMapper.Sql.Testing`
  and `OpenAutoMapper.Cli`
- **Amends:** ADR 0002 (the planned PostgreSQL provider: parser choice, nullability, package versions)

## Context

ADR 0002 planned a PostgreSQL provider for 1.2 and left the parser open ("a multi-dialect managed parser or
libpg_query"). The SQL Server generator parses T-SQL with ScriptDom and binds it against table metadata compiled
into the project. Doing the same for PostgreSQL needs a parser that runs inside the compiler:

- **No managed parser fits.** The maintained managed multi-dialect parser (SqlParserCS 0.6.x) ships only net8.0,
  net9.0 and net10.0 builds; a Roslyn generator must load as netstandard2.0. libpg_query is native code, which a
  generator can't load reliably on every host.
- **Writing one is the wrong cost.** Binding also needs PostgreSQL's type inference for operators, functions and
  casts, i.e. its catalog.

PostgreSQL can describe a statement without running it: the extended protocol's Parse/Describe returns each
parameter's type and each result column's type, plus the source table and column of every column that comes
straight from a table (also through CTEs and subqueries). From that, a column's NOT NULL is one catalog lookup.

## Feasibility results

Throwaway code outside the repository; PostgreSQL 18.7 in a container; Npgsql 10.0.3/10.0.4.

### P1 — Describing a large real-world corpus

A production application's PostgreSQL data access was used as a corpus: its schema installed in a scratch
database (about 150 tables) and every constant SQL string in its sources extracted (1,174 distinct statements:
`ON CONFLICT`, `RETURNING`, recursive CTEs, `LATERAL`, `DISTINCT ON`, aggregate `FILTER`, `FOR UPDATE SKIP LOCKED`,
jsonb operators, arrays with `= any(@p)` and `unnest`, `xid8`, full-text search, advisory locks). Each was described
through Npgsql (`CommandBehavior.SchemaOnly`, parameters sent untyped).

- **1,164 of 1,174 (99.1%) described.** Of the 10 others, 8 failed only because the parameters were sent untyped
  (`now() - @p0` resolves `@p0` as `timestamptz` unless it is sent as `interval`, which the generated code does: it
  types every parameter from its C# type), and 2 were not standalone statements (a fragment of composed SQL, a
  migration step).
- **Result columns (1,140):** 47.9% come straight from a NOT NULL table column, 8.3% from a nullable column, 43.8% are
  expressions (`::text` casts, `coalesce`, aggregates), whose nullability PostgreSQL does not report.
- **Outer joins:** 22 of 619 row-returning statements (3.6%), with 5.1% of all result columns.

### P2 — Outer-join nullability from the plan

`EXPLAIN (VERBOSE, FORMAT JSON, GENERIC_PLAN)` shows join types and which relation is on the nullable side, and
also when the planner turns an outer join into an inner one. Through the extended protocol, though, the bound
parameter values (NULL) are folded into the plan (`One-Time Filter: false`), so it only works through a
separate `PREPARE`/`EXPLAIN EXECUTE` path. For 5.1% of columns that is not worth a second describe path.

## Decision

- **D1 — The database is the parser.** The PostgreSQL generator does not parse SQL. `oam sql prepare` describes
  every `[Sql]` query against a database (parameters typed as the generated code sends them) and writes the result
  into the project as C# (`[assembly: SqlDescribed(...)]`, keyed by the method and a hash of its SQL and
  parameter types). The build reads only those attributes; it never reads a database or a file outside the project.
  `oam sql prepare --check` fails when a description is missing, stale or no longer matches the database (CI).
- **D2 — A query without a current description still builds**, with warning OMSQL021: members are mapped by name
  and checked when the method runs (the path procedures and `[SqlReader]` already use). With a description, the
  build checks it as it does for SQL Server: every column has a member and every member a column, types fit, and a
  nullable column needs a nullable member.
- **D3 — Three-state nullability.** A column is NOT NULL (straight from a NOT NULL table column, in a statement
  without an outer join), nullable (straight from a nullable column), or unknown (expressions, and every column of
  a statement with `LEFT`/`RIGHT`/`FULL JOIN`). An unknown column may map to a non-nullable member; the reader
  checks it and throws `UnexpectedNullException` (naming the query and column) instead of a driver cast error.
- **D4 — Parameters are written as Npgsql reads them** (`@name` and `:name`) and typed from their C# types
  (`NpgsqlParameter<T>`, no boxing); `[SqlParam("jsonb")]` sets a type C# can't express. Arrays (`T[]`, `List<T>`,
  `IReadOnlyList<T>`) replace table-valued parameters (`= any(@ids)`). Npgsql rewrites `@name` to `$n` on every
  execution, measured at 0.36 KB (12%) on a by-key lookup (more with long SQL; auto-prepare doesn't avoid it), so the
  generator rewrites a single statement once, at build time, and sends it positionally; several statements keep their
  names (Npgsql splits them). The scan that finds placeholders is a port of Npgsql's own (its lexical states and
  character classes), and SQL that Npgsql and PostgreSQL read differently (a `$` or a dollar-quote tag next to a
  character above U+00FF, `e'` after a digit or `_`) is a build error: a placeholder hidden from one of them would run
  as PostgreSQL's `@` (absolute value) operator.
- **D5 — Provider routing.** A `[Sql]` method belongs to the provider of its session parameter (`SqlServerSession`,
  `PostgresSession`). With `ISqlSession` it belongs to the one SQL generator the project runs; with both it is an
  error (OMSQL022, reported by the PostgreSQL generator with a throwing body) asking for the concrete session type.
  A generator can't see other generators, referenced assemblies don't tell (a provider's runtime can arrive
  transitively without its generator), and package assets that flow don't either (a packed library's dependencies
  reach its consumers without their analyzers by default, but with their `buildTransitive` files; through a project
  reference the analyzers reach the app too). So the packages' targets read the
  compiler's own analyzer list just before its options are written and set compiler-visible properties
  (`OamSqlServerGenerator`, `OamSqlPostgresGenerator`) from what is really there. `[SqlQuery]` records the provider.
- **D6 — Package versions.** `OpenAutoMapper.Sql.Postgres` depends on Npgsql 9.0.4 on net8.0 (Microsoft.Extensions
  floor 8.0.2) and Npgsql 10.0.3 on net10.0 and net11.0 (floor 10.0.0). Npgsql 11 needs Microsoft.Extensions 11.0.0
  and has no net8.0 build, so it stays a consumer's choice; Dependabot ignores Npgsql majors.
- **D7 — Code shared with the SQL Server generator** (method reading, models, the result-member binding) is linked
  source in both generators, which stay separate assemblies; each keeps its own type rules and parameter code.

- **D8 — oam builds for metadata only.** `oam sql prepare` and `verify` build with `OamSqlPrepare=true`, which the
  packages' targets turn into `WarningsNotAsErrors=OMSQL021`: a query not described yet doesn't stop the build that
  describes it, and every other warning a project treats as an error still is one.

## Review findings acted on (2026-12-07)

Three independent reviews (security, performance, simplicity) of the first implementation:

- Security: the placeholder scan disagreed with Npgsql on `--` comments ended by `\r` and on continued `E''` strings,
  which could leave an unbound `@id` in the SQL; replaced by the port above. Narrowing reads (`byte`, enums) are
  `checked`. `oam sql prepare` replaces only a file it wrote (or with `--force`) and writes nothing when a query fails.
  The first routing props were packed where they flowed without their generator.
- Performance: descriptions are read from syntax (re-binding every assembly attribute per edit cost 70–200 ms at
  1,200 queries); `PostgresSession` takes commands from the connection, which recycles them; the underscore name match
  allocates nothing; the describer caches type names and column facts per run; an `IReadOnlyList<T>` parameter is
  passed as the `IList<T>` it usually is.
- Simplicity: the shared code had made `uint`/`ulong` scalars for SQL Server too (where they would have read 0): now
  PostgreSQL's only. Text both generators write the same way is one shared file; SQL Server's 42 generated files of the
  integration tests and the sample are byte-identical to 1.1.0's.

A final round of the same three reviews, and a differential test that runs Npgsql's own parser (by reflection) over
60,000 random inputs built from the characters where lexers disagree:

- Security: the port read a statement's first character after `;` differently from Npgsql (which compares it with
  itself), now exact; a dollar-quote tag with any character above U+00FF and a placeholder named `e` before a string
  are OMSQL001; two parameters that differ only by case are OMSQL002 (placeholders match ignoring case);
  `OamSqlPrepare` is a compiler-visible property, so the next ordinary build compiles again instead of keeping the
  output that let OMSQL021 through (shown failing without it, and checked by the packaged smoke test); `oam sql prepare`
  refuses `standard_conforming_strings=off` and replaces its file in one move. Every input the generator accepts now
  splits, rewrites and binds exactly as Npgsql does.
- Performance: the description step hands the syntax node on and reads it in a `Select`, so an unrelated edit re-reads
  nothing (a syntax provider's transform runs on every compilation); incrementality tests check every step. Snake_case
  columns in place match without building a lookup. The benchmarks page from a fixed offset and keep EF Core's
  savepoint (an extra round trip the others don't pay) out of the insert.
- Simplicity: one name rule (`SqlColumnNames`, linked into the PostgreSQL generator; `SqlShape.NamesMatch` for the
  checks), which also fixed `oam sql verify` failing snake_case columns of undescribed queries; one PostgreSQL type
  table (`PgTypeNames`, compiled into the generator and the runtime); the method and row rendering shared by both
  emitters (SQL Server's output still byte-identical); one docker helper for the PostgreSQL scripts.

## Consequences

- Changing a query's SQL needs a database at hand to refresh its description (as with SQLx's offline mode);
  until then the query works, checked at runtime, with a warning.
- Build-time checks cover what PostgreSQL itself accepts, including syntax the SQL Server generator would need a
  parser feature for.
- Nullability of expressions is a runtime check, not a build error.
