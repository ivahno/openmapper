---
layout: default
title: The oam Tool
nav_order: 11
---

# The oam Tool

`oam` (package `OpenAutoMapper.Cli`) supports [SQL Mapping](sql.md) the way `dotnet ef` supports EF Core: it writes
the table metadata and row types from a database, checks them and a built project against a database, and checks a
project's wiring.

```sh
dotnet tool install -g OpenAutoMapper.Cli     # or as a local tool: dotnet new tool-manifest; dotnet tool install OpenAutoMapper.Cli
oam --version
```

The tool runs on .NET 8, 10 or 11. Use the same version as your OpenAutoMapper packages (`oam doctor` checks the
packages agree with each other).

| Command | Purpose |
|---|---|
| [`oam sql scaffold`](#oam-sql-scaffold) | Write table metadata and row types from a database, or check the metadata against it. |
| [`oam sql proc-template`](#oam-sql-proc-template) | Write a result type for a procedure or a statement. |
| [`oam sql verify`](#oam-sql-verify) | Check a built project's queries and metadata against a database. |
| [`oam doctor`](#oam-doctor) | Check a project's OpenAutoMapper wiring. |

## Connections

The `sql` commands take the connection string one of three ways:

| Option | Source |
|---|---|
| `--connection-env <VAR>` | An environment variable (recommended, also in pipelines). |
| `--project <path> --connection-name <name>` | The project's configuration, as the app sees it: `appsettings.json`, `appsettings.Development.json`, user secrets (`UserSecretsId`), and `ConnectionStrings__<name>` environment variables; later wins. |
| `--connection <string>` | The string itself. Discouraged: it ends up in shell history. |

Connection strings and passwords are never printed, including in errors from the parser, SqlClient or the build.
Response files (`@file`) are not read, so an argument that starts with `@` stays as written.

## oam sql scaffold

Writes `[assembly: SqlColumn]` table metadata and a row type per table, view or procedure result.

```sh
oam sql scaffold --connection-env MY_DB --records --namespace Shop.Data --output Data
oam sql scaffold --connection-env MY_DB --metadata-only --force --output Data     # after a migration
oam sql scaffold --connection-env MY_DB --verify-types --output Data              # in CI
```

| Option | Meaning |
|---|---|
| `--schema <name>` | Only these schemas (repeat for several). |
| `--table <pattern>` | Tables to scaffold, `*` and `?` as wildcards (repeat for several). Default: all tables. |
| `--view <name>` | Views to scaffold (repeat for several). |
| `--procedure <schema.name>` | Procedures whose result types to scaffold (repeat for several). |
| `--namespace <ns>` | Namespace of the written types (default `Data`). |
| `--output <dir>` | Directory to write to, and with `--verify-types` to read (default `.`). |
| `--records` | Positional records instead of classes. |
| `--nullable enable\|disable` | Nullable reference annotations in the written code (default `enable`). |
| `--force` | Overwrite files that exist. Without it, nothing is written when any of the files exists, and they are named. |
| `--metadata-only` | Write only the metadata file, for projects that have their own types. |
| `--metadata-file <name>` | Name of the metadata file (default `SqlMetadata.cs`). |
| `--verify-types` | Compare the metadata files under `--output` with the database instead of writing. |

The metadata records each column's type and nullability as SQL Server describes them, so it passes the schema check
as written; keys, identity, `rowversion`, computed columns and views are marked. Row types use `global::System`
types, so they compile without implicit usings. A column whose name isn't a C# identifier gets a member name and a
comment telling you to alias it in the SQL. An object that can't be described (a broken view) is skipped and named,
and the exit code is 1.

`--verify-types` exits 0 when the metadata matches, 1 on drift, 2 when it couldn't check (no metadata files is a 2,
never a pass).

## oam sql proc-template

Writes a result type for one procedure or statement, for results SQL Server can't describe without running them
(temp tables, dynamic SQL).

```sh
oam sql proc-template --connection-env MY_DB --procedure dbo.ItemTotals --records --namespace Shop.Data --output Data
oam sql proc-template --connection-env MY_DB --sql "SELECT ... FROM #t" --param "@id int" --name ItemTotalsResult
```

| Option | Meaning |
|---|---|
| `--procedure <schema.name>` | The procedure. |
| `--sql <text>` / `--param "@name type"` | A statement instead of a procedure, and its parameters (repeat `--param`). |
| `--name <name>` | Name of the result type (default: the procedure's name + `Result`). |
| `--run-on-fixture` | If SQL Server can't describe it, run it with NULL parameters inside a rolled-back transaction to learn its shape; only on a database carrying the [fixture marker](sql.md#the-fixture-marker). Without it you get a stub to fill in. |

It also takes `--namespace`, `--output`, `--records`, `--nullable` and `--force` as above.

## oam sql verify

Checks what a built project asks of the database: every query its `[Sql]` methods registered and every table of its
metadata, with the [schema checks](sql.md#schema-checks) of `OpenAutoMapper.Sql.Testing`.

```sh
oam sql verify --project src/Shop --connection-env SHOP_TEST_DB
oam sql verify --assembly bin/Release/net10.0/Shop.dll --connection-env SHOP_TEST_DB
```

| Option | Meaning |
|---|---|
| `--project <path>` | The project to build and check (also where `--connection-name` reads configuration). |
| `--framework <tfm>` | The target framework to build and check, for multi-targeted projects (default: the first). |
| `--configuration <name>` | Build configuration (default `Debug`). |
| `--no-build` | Use the existing build output. |
| `--assembly <dll>` | Check a built assembly instead of building a project. |
| `--fixture` | Let queries SQL Server can't describe run, rolled back, on a fixture database. |
| `--allow-inconclusive` | Exit 0 even when some queries couldn't be checked (as long as something was). |

It reads the queries and metadata of the assembly and of the assemblies it was built with straight from their
metadata, without loading them, so a project built for a newer runtime than the tool's can be checked. Metadata is
taken only from assemblies carrying `[assembly: SqlMetadata]`, as in the generator; metadata declared in two
assemblies is an error.

Exit codes: 0 everything matches, 1 drift (or duplicate metadata), 2 couldn't check (no connection, nothing
registered, or queries left unchecked without `--allow-inconclusive`).

## oam doctor

Builds a project and checks its wiring:

- each generator is an analyzer exactly once (twice means every generated type is duplicated);
- the SQL generator is the merged one from `OpenAutoMapper.Sql.SqlServer` (it carries its own T-SQL parser, so
  another analyzer's copy of the parser can't replace it);
- all OpenAutoMapper packages have one version;
- table metadata isn't declared twice.

```sh
oam doctor --project src/Shop
oam doctor --project src/Shop --framework net10.0
```

It exits 0 when it found no problems.

## In a pipeline

```yaml
- run: dotnet tool restore
- run: dotnet oam sql scaffold --verify-types --output src/Shop/Data --connection-env SHOP_TEST_DB
- run: dotnet oam sql verify --project src/Shop --configuration Release --connection-env SHOP_TEST_DB
```

Point it at a database built from your migrations; mark it as a fixture if some queries need `--fixture`.
