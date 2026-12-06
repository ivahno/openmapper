# ADR 0002 — Provider-neutral `OpenAutoMapper.Sql` core and provider packages

- **Status:** Accepted (2026-12-06, maintainer approval)
- **Amends:** ADR 0001 (D1 package placement, D3 type representation, D5 session type)

## Context

ADR 0001 scoped 1.1 to SQL Server, and the OM3 runtime put SqlClient types into the
`OpenAutoMapper.Sql` package and `SqlDbType` into the metadata attributes. PostgreSQL support is
wanted later. After 1.1 is on NuGet, separating the two would be a breaking change for every
consumer; before the first release it costs one refactoring.

## Decision

- **`OpenAutoMapper.Sql` (core) is driver-free:** the `[Sql]`/`[SqlParam]` attributes, the
  table-keyed metadata attributes, `ISqlSession` over `DbConnection`/`DbTransaction`/`DbCommand`,
  `SqlExecution` (first-or-default, list, scalar) and `SqlShape` over `DbDataReader`.
- **Types are the database's own names, as text:** `[SqlColumn(..., "varchar(20)")]`,
  `[SqlParam("decimal(9,2)")]`, `[SqlParam("dbo.IntList", IsTableType = true)]`. The same attributes
  serve every provider; each provider translates the text, at build time in its generator and at
  runtime where SQL is built dynamically.
- **Provider packages hold everything driver- or dialect-specific**, in their own namespace:
  `OpenAutoMapper.Sql.SqlServer` has `SqlServerSession`, `SqlServerParameters` (typed factories and
  `FromStoreType`), `SqlServerStoreType`, `SqlServerTvp`, `SqlServerExecution.RowCountAsync`
  (`SELECT @@ROWCOUNT`), `SqlServerTransientErrors`, the invariant-globalization guard and the
  SqlClient dependency (ADR 0001 D1 versions). The SQL Server generator (with ScriptDom merged,
  ADR 0001 D2) ships in this package.
- **1.1 ships SQL Server only.** A PostgreSQL provider (`OpenAutoMapper.Sql.Postgres`) is planned for
  1.2: Npgsql; a PostgreSQL parser for the generator (to be evaluated, e.g. a multi-dialect managed
  parser or libpg_query); `CommandBehavior.SchemaOnly` describe for the schema check; arrays
  (`= ANY(@ids)`) instead of table-valued parameters; `RETURNING` instead of `OUTPUT`; Npgsql's own
  transient-error classification; Native AOT verified as in ADR 0001 F1.

## Consequences

- Consumers reference the provider package (it brings the core); generated code depends on the
  core abstractions plus the provider's parameter and row-count helpers.
- No breaking change is needed to add another provider.
