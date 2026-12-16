---
layout: default
title: PostgreSQL
parent: SQL Mapping
nav_order: 1
---

# PostgreSQL

`OpenAutoMapper.Sql.Postgres` maps PostgreSQL results to C# types at build time, over Npgsql, without an ORM and
without runtime reflection (Native AOT). Queries are written and called as with SQL Server (see
[SQL Mapping](sql.md)); what differs is how the build learns what a query returns.

## How the build checks a query

The SQL Server generator parses T-SQL and binds it to table metadata. The PostgreSQL generator parses nothing:
PostgreSQL itself describes each query, without running it, and `oam sql prepare` writes that description into your
project. The build reads it from there; it never connects to a database.

```
your [Sql] methods ──build──> oam sql prepare ──describe──> PostgreSQL
                                     │
                                     └──writes──> SqlDescriptions.cs ──build──> checked code
```

So whatever PostgreSQL accepts is supported, with the exact types PostgreSQL infers: CTEs (also `WITH RECURSIVE`
and data-modifying CTEs), `ON CONFLICT`, `RETURNING`, `LATERAL`, `DISTINCT ON`, `FILTER`, window functions,
`FOR UPDATE SKIP LOCKED`, jsonb operators, arrays, full-text search, advisory locks, functions and views.

| | With a current description | Without one (new or changed query) |
|---|---|---|
| Build | Every result column checked against the row type: name, type, NOT NULL. Errors OMSQL010–012, OMSQL019. | Builds, with warning OMSQL021. |
| Running | Reads by position after checking the column names once per result. | Maps members to columns by name once per result; a missing column throws `ShapeMismatchException`. A method returning `SqlSource<T>` (an OData base query) throws `InvalidOperationException` instead, so its entity set answers 500 until the query is described. |
| Parameters | Checked against the SQL's placeholders either way (OMSQL003/004). | |

## Quick start

```sh
dotnet add package OpenAutoMapper.Sql.Postgres
dotnet tool install -g OpenAutoMapper.Cli
```

Optionally, write row types from the database (records with PostgreSQL's types; no table metadata is needed):

```sh
export MY_PG="Host=localhost;Database=shop;Username=app;Password=..."
oam sql scaffold --connection-env MY_PG --schema shop --records --namespace Shop.Data --output Data
```

Declare queries:

```csharp
using OpenAutoMapper.Sql;

namespace Shop.Data;

public sealed record Item(long ItemId, string Sku, string? Name, decimal Price, string[] Tags);

public static partial class ItemQueries
{
    [Sql("select item_id, sku, name, price, tags from shop.item where sku = @sku")]
    public static partial Task<Item?> FindAsync(this ISqlSession session, string sku, CancellationToken cancellationToken = default);

    [Sql("select item_id, sku, name, price, tags from shop.item where item_id = any(@ids) order by item_id")]
    public static partial Task<IReadOnlyList<Item>> ManyAsync(this ISqlSession session, long[] ids, CancellationToken cancellationToken = default);
}
```

Describe them, then build again:

```sh
oam sql prepare --project . --connection-env MY_PG
```

```csharp
// SqlDescriptions.cs (written by oam sql prepare; commit it)
[assembly: SqlDescribed(@"Shop.Data.ItemQueries.FindAsync", @"ab1041348409df85",
    ColumnNames = new string[] { @"item_id", @"sku", @"name", @"price", @"tags" },
    ColumnTypes = new string[] { @"bigint", @"character varying", @"text", @"numeric", @"text[]" },
    ColumnNullability = new string[] { @"not null", @"not null", @"null", @"not null", @"not null" })]
```

Call them with a `PostgresSession` over an open connection (or `WithSessionAsync` over an `NpgsqlDataSource`):

```csharp
using Npgsql;
using OpenAutoMapper.Sql.Postgres;

await using var dataSource = NpgsqlDataSource.Create(connectionString);
var item = await dataSource.WithSessionAsync((session, ct) => session.FindAsync("SKU-1", ct), cancellationToken);

// Or over an open connection / transaction you manage directly:
await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
var item2 = await connection.AsSession().FindAsync("SKU-1", cancellationToken);
```

`PostgresSession(connection, transaction, commandTimeout)` binds every command to the connection, an optional
transaction and an optional timeout in seconds. You own the connection. If your code holds an abstract `DbConnection`,
use `PostgresSession.From(connection)` or `connection.AsPostgresSession()`. Set `VerifyShape = false` on a session
when CI schema checks already guard against drift and you want to skip per-execution column-name verification on hot
described queries.

Snake_case columns map to PascalCase members: `item_id` reads into `ItemId` (names are compared ignoring case, then
also ignoring underscores), so no aliases are needed. For columns whose names differ from the C# member, mark the
property or positional record parameter with `[SqlColumnName("expires_at")]` (or standard `[Column("expires_at")]`).

Methods may return `ValueTask` / `ValueTask<T>` as well as `Task` / `Task<T>` to avoid `Task` state-machine allocations
when Npgsql completes small reads synchronously from its socket buffer. Generated PostgreSQL methods read directly from
sealed `NpgsqlDataReader` with `CommandBehavior.SingleRow` on single-row and scalar queries.

A `byte` member reads a `smallint` column (PostgreSQL has no one-byte integer). The read is checked, as for an enum:
a value outside 0–255 throws instead of wrapping.

## Keeping descriptions current

The description of a query is keyed by its SQL and its parameter types: change either, and the build warns
(OMSQL021) until `oam sql prepare` runs again. A schema change doesn't change the key, so check in CI that the file is
still what the database reports:

```sh
oam sql prepare --project . --connection-env CI_PG --check   # exit 1 when a description is missing, stale or changed
```

`oam sql verify` and `OpenAutoMapper.Sql.Testing` check the queries against a database as for SQL Server (see
[Schema checks](sql.md#schema-checks)); for the describer use `new PostgresSchemaDescriber(new PostgresSession(connection))`.
Note that for PostgreSQL, a clean build with `OMSQL021` treated as an error plus `oam sql prepare --check` already
verifies end-to-end schema agreement (C# types checked against `SqlDescriptions.cs` at build time, `SqlDescriptions.cs`
checked against PostgreSQL by `--check`). When also running `SchemaVerifier` tests across many queries, share one open
connection and one `PostgresSchemaDescriber` instance (e.g. via an xUnit class fixture) so its catalog cache is reused.

Projects with `TreatWarningsAsErrors` turn OMSQL021 into an error, which is a reasonable gate in CI; `oam sql prepare`
builds with OMSQL021 kept a warning (every other warning stays an error), so it can describe what doesn't build yet.
`prepare` reports what PostgreSQL says about each query, not how its columns fit the row type (OMSQL010–012): build
after it, and the build does.

## NULL

PostgreSQL reports which table column a result column comes from, so a column taken straight from a NOT NULL table
column is NOT NULL, and one from a nullable column is nullable. It doesn't report nullability for anything else, so
these are **unknown**:

- expressions: `count(*)`, `coalesce(...)`, `x::text`, `upper(name)`, function results;
- columns of views (PostgreSQL never marks them NOT NULL);
- every column of a statement with `LEFT`, `RIGHT` or `FULL JOIN`, or with `ROLLUP`, `CUBE` or `GROUPING SETS`.

An unknown column may be read into a non-nullable member: the generated reader checks it and throws
`UnexpectedNullException` (naming the query and the column) if a NULL arrives, instead of a cast error from the driver.
A column known to be nullable needs a nullable member (OMSQL012).

## Parameters

Parameters are written `@name` (or `:name`) as Npgsql reads them, and sent as typed `NpgsqlParameter<T>` (no boxing):

| C# | Sent as |
|---|---|
| `bool`, `short`, `int`, `long` | `boolean`, `smallint`, `integer`, `bigint` |
| `byte`, an enum | `smallint`, or its underlying integer type |
| `decimal`, `double`, `float` | `numeric`, `double precision`, `real` |
| `string` | `text` |
| `Guid`, `byte[]` | `uuid`, `bytea` |
| `DateOnly`, `TimeOnly`, `TimeSpan` | `date`, `time`, `interval` |
| `DateTimeOffset` | `timestamp with time zone`, converted to UTC (the same instant; Npgsql refuses other offsets) |
| `DateTime` | as Npgsql decides by `Kind`: `Utc` is `timestamptz`, otherwise `timestamp` |
| `uint`, `ulong` | `xid`, `xid8` (for `xmin` compare-and-set) |
| `T[]`, `List<T>`, `IReadOnlyList<T>`, `IEnumerable<T>` | an array of `T` (`= any(@ids)`, `unnest(@ids)`); other sequences are copied to an array |
| a list of rows: `IReadOnlyList<TRow>`, `IEnumerable<TRow>`, … of a class or record of `string`, `int`, `long`, `decimal`, `Guid`, `DateTime`, `DateOnly` members | `jsonb`, read by `jsonb_to_recordset(@rows) AS r(<column> <type>, …)` (1.4.0): one object per row, keyed by the definition list's column names (see below) |

A list of rows inserts or updates a collection in one statement, inside the session's transaction:

```csharp
public sealed record NewNote(long ItemId, string Body);

[Sql("insert into shop.note (item_id, body) select r.item_id, r.body from jsonb_to_recordset(@rows) as r(item_id bigint, body text)")]
public static partial Task<int> AddNotesAsync(this ISqlSession session, IReadOnlyList<NewNote> rows, CancellationToken cancellationToken);
```

`jsonb_to_recordset` matches keys exactly, and reads NULL for a key it doesn't find; so the generator writes each
member under the name of the column that reads it (as PostgreSQL folds it: `item_id`, or `"ItemId"` quoted), matching
columns to members by name, ignoring case and underscores. The build refuses another use of the parameter, a column
without a member and a member no column reads (`[SqlIgnore]` leaves one out), OMSQL027 (`json_to_recordset` too: the
list is sent as `jsonb`); `oam sql prepare` checks the types. A `DateTime` read as `timestamptz` must have `Kind`
`Utc`, as Npgsql requires (another one throws an `ArgumentException`); one read as `timestamp` is written without an
offset.

`[SqlParam("jsonb")]` sets a type C# can't say (`jsonb`, `json`, `citext`, `inet`, an enum type, ...); a cast in the
SQL (`@attrs::jsonb`) works too. A placeholder `@name` without a method parameter is an error (OMSQL003): Npgsql would
leave it in the SQL, where PostgreSQL reads `@` as its absolute-value operator.

The generator reads placeholders, strings and comments exactly as Npgsql does, and sends a single statement with
positional placeholders (`$1`), rewritten once at build time, so Npgsql doesn't rewrite it on every call. Because the
SQL text is constant and every parameter is typed, enabling Npgsql's `Max Auto Prepare` in the connection string lets
Npgsql auto-prepare hot queries with no code changes. The few
spellings Npgsql and PostgreSQL read differently (a `$` or a dollar-quote tag next to a character above U+00FF, `e'`
right after a digit or `_`, a placeholder named `e` before a string) are an error (OMSQL001): a space fixes them. This
assumes `standard_conforming_strings` is on, PostgreSQL's default since 9.1 (`oam sql prepare` refuses a database with
it off). Two method parameters whose names differ only by case are an error (OMSQL002): placeholders match ignoring
case.

## Writes and optimistic concurrency

`RETURNING` returns values from a write. `xmin`, the transaction id of a row's last change, is a concurrency token
every table has:

```csharp
[Sql("select item_id, xmin as version from shop.item where sku = @sku")]
public static partial Task<Versioned?> VersionAsync(this ISqlSession session, string sku, CancellationToken cancellationToken);

[Sql("update shop.item set price = @price where item_id = @id and xmin = @version returning xmin")]
public static partial Task<uint?> SetPriceAsync(this ISqlSession session, decimal price, long id, uint version, CancellationToken cancellationToken);

if (await session.SetPriceAsync(25.00m, read.ItemId, read.Version, cancellationToken) is null)
{
    // Someone else changed the row since it was read.
}
```

`Task<int>` on SQL that returns no rows is the number of rows changed. Several statements in one method run as one
batch (one of them may return rows); use a transaction for atomicity.

## Retries

`NpgsqlException.IsTransient` classifies errors that are safe to retry (serialization failures, deadlocks, lost
connections). Retry the whole unit of work, never one command inside a transaction.

## SQL built at runtime

As with SQL Server, a `[SqlReader]` method maps the rows of a command you build; columns are matched by name when it
runs. Add `NpgsqlParameter<T>` parameters to it; never put values into the SQL text.

## Both providers in one project

A method on `PostgresSession` is always PostgreSQL's and one on `SqlServerSession` SQL Server's. A method on
`ISqlSession` belongs to the one SQL generator the project runs; with both it is an error (OMSQL022): take the
concrete session type. A generator also reaches a project through a project reference to a library that uses it; a
library can keep it to itself with `PrivateAssets="all"` on its package reference.

## Native AOT

Generated code uses no reflection. Npgsql supports Native AOT; the repository's PostgreSQL sample is published with
`PublishAot=true` and run against PostgreSQL in CI.

## Requirements

- .NET SDK 10.0.100 or later to build; projects target net8.0, net10.0 or net11.0.
- Npgsql 9.0.4 or later on net8.0, 10.0.3 or later on net10.0 and net11.0 (brought in by the package).
- `oam sql prepare` and the schema checks: PostgreSQL 12 or later. CI tests against PostgreSQL 18.

## Limitations

- One result set per method (OMSQL014).
- PostgreSQL enum and composite types aren't mapped to C# types; read them as text (`status::text`).
- Nullability of expressions is a runtime check, not a build error.
