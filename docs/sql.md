---
layout: default
title: SQL Mapping
nav_order: 10
has_children: true
---

# SQL Mapping

`OpenAutoMapper.Sql` maps SQL results to C# types at build time, without an ORM. You write the SQL on a `partial`
method; a source generator checks it against your table metadata and writes the ADO.NET code that runs it: typed
parameters, a reader that maps each row, no runtime reflection. It works under Native AOT and trimming.

It is for code that wants hand-written SQL (as with Dapper) but with build-time checks, exact parameter types and no
reflection. It doesn't track changes, generate SQL or migrate schemas.

| Package | What it holds |
|---|---|
| `OpenAutoMapper.Sql` | The provider-neutral core: `[Sql]`, `[SqlParam]`, `[SqlReader]`, `[SqlIgnore]`, the table metadata attributes, `ISqlSession`, the execution helpers the generated code calls. |
| `OpenAutoMapper.Sql.SqlServer` | SQL Server: the generator (with its T-SQL parser merged in), `SqlServerSession`, typed parameters, table-valued parameters, transient-error classification. Depends on Microsoft.Data.SqlClient. |
| `OpenAutoMapper.Sql.Postgres` | PostgreSQL: the generator (it reads what PostgreSQL describes, see [PostgreSQL](postgres.md)), `PostgresSession`, the describer. Depends on Npgsql. |
| `OpenAutoMapper.Sql.Testing` | Schema checks: every query and every metadata table compared with a real database, one test each. |
| `OpenAutoMapper.Cli` | The `oam` tool: scaffolding, schema checks from the command line, wiring checks. See [The oam Tool](cli.md). |

This page shows SQL Server; [PostgreSQL](postgres.md) works the same way from your code, and differs in how the build
learns what a query returns.

## Requirements

- .NET SDK 10.0.100 or later to build (the generators run on the compiler of SDK 10 or later; see
  [Getting Started](getting-started.md#requirements)). Projects can target net8.0, net10.0 or net11.0.
- `InvariantGlobalization=false`: SqlClient needs culture data, also under Native AOT (the Native AOT templates turn
  invariant mode on). `SqlServerSession` throws a clear `InvalidOperationException` if it is on.
- Microsoft.Data.SqlClient 7.1 on net8.0, 8.x on net10.0 and net11.0 (brought in by the package).
- SQL Server: CI tests against SQL Server 2022. The parser reads SQL Server 2022 syntax.

## Quick start

### 1. Install

```sh
dotnet add package OpenAutoMapper.Sql.SqlServer
dotnet tool install -g OpenAutoMapper.Cli
```

### 2. Scaffold the table metadata

The generator checks queries against metadata compiled into your project: one `[assembly: SqlColumn]` per column,
with the SQL Server type as text. `oam` writes it from a database (and, unless you pass `--metadata-only`, a row type
per table):

```sh
export MY_DB="Server=localhost;Database=Shop;Integrated Security=true;TrustServerCertificate=true"
oam sql scaffold --connection-env MY_DB --records --namespace Shop.Data --output Data
```

```csharp
// Data/SqlMetadata.cs (scaffolded)
using OpenAutoMapper.Sql;

[assembly: SqlMetadata]
[assembly: SqlDefaultSchema("dbo")]

[assembly: SqlTable("dbo", "Item")]
[assembly: SqlColumn("dbo", "Item", "ItemId", "int", IsKey = true, IsIdentity = true)]
[assembly: SqlColumn("dbo", "Item", "Sku", "varchar(20)")]
[assembly: SqlColumn("dbo", "Item", "Name", "nvarchar(200)", IsNullable = true)]
[assembly: SqlColumn("dbo", "Item", "Price", "decimal(12,2)")]
[assembly: SqlColumn("dbo", "Item", "RV", "rowversion", IsRowVersion = true)]
```

The metadata is code: it is reviewed and versioned with the queries that rely on it, and the build never reads a
database or a file outside the project. Scaffold it again (`--metadata-only --force`) when the schema changes; the
[schema checks](#schema-checks) tell you when it has drifted.

### 3. Declare queries

```csharp
using OpenAutoMapper.Sql;

namespace Shop.Data;

public sealed record ItemRow(int ItemId, string Sku, string? Name, decimal Price, byte[] RV);

public static partial class ItemQueries
{
    [Sql("SELECT ItemId, Sku, Name, Price, RV FROM dbo.Item WHERE Sku = @sku;")]
    public static partial Task<ItemRow?> FindAsync(this ISqlSession session, string sku, CancellationToken cancellationToken);

    [Sql("SELECT ItemId, Sku, Name, Price, RV FROM dbo.Item WHERE Price >= @minPrice ORDER BY ItemId;")]
    public static partial Task<IReadOnlyList<ItemRow>> PricedFromAsync(this ISqlSession session, decimal minPrice, CancellationToken cancellationToken);

    [Sql("SELECT COUNT(*) FROM dbo.Item;")]
    public static partial Task<int> CountAsync(this ISqlSession session, CancellationToken cancellationToken);
}
```

### 4. Call them

```csharp
using Microsoft.Data.SqlClient;
using OpenAutoMapper.Sql.SqlServer;

await using var connection = new SqlConnection(connectionString);
await connection.OpenAsync(cancellationToken);
var session = new SqlServerSession(connection);

var item = await session.FindAsync("SKU-1", cancellationToken);
```

`SqlServerSession(connection, transaction, commandTimeout)` binds every command to the connection, an optional
transaction and an optional timeout in seconds. You own the connection: open it, pool it, dispose it as usual.

## What the build checks

For each `[Sql]` method the generator parses the SQL and checks it against the metadata. A mistake is a build error
(OMSQL001–OMSQL028, all errors but the warning OMSQL021; see [Diagnostics](diagnostics.md#sql-diagnostics-omsql)),
reported on the attribute:

- **Tables and columns exist**, and an unqualified column isn't ambiguous across the joined tables.
- **Parameter types come from the columns.** `@sku` compared with a `varchar(20)` column is sent as `varchar(20)`, so
  SQL Server seeks the index without an implicit conversion (a plain `string` parameter would be `nvarchar` and scan).
  A parameter that meets no column (inside a function call, a procedure argument) needs `[SqlParam("type")]`.
- **Every result column has a member** of the result type and every member has a column (by name, ignoring case and
  underscores, so `created_at` fills `CreatedAt`; a column of the member's exact name wins; `[SqlIgnore]` skips a member). Types must fit: a nullable column needs a nullable member, an outer-joined column is
  nullable even if the table says NOT NULL.
- **Method parameters match the SQL's parameters**, none missing, none unused.
- **One result set** per method, no `SELECT *`, every expression named (`AS Name`).

The generator understands joins, correlated subqueries, CTEs, `UNION`, `IF`/`ELSE` and `TRY`/`CATCH` blocks,
`MERGE`, `OUTPUT`, table variables, temp tables, `TOP`/`OFFSET`, and `EXEC` of stored procedures.

## Method shapes

A `[Sql]` method is `static partial` in a `partial` (non-generic) type. It takes an `ISqlSession` (or
`SqlServerSession`) first, usually as an extension method, then the SQL's parameters, then a `CancellationToken` last.

| Return type | Meaning |
|---|---|
| `Task<T?>` | The first row, or null when none matches. `T` is a class or record (one row) or a scalar. |
| `Task<IReadOnlyList<T>>` | All rows. |
| `Task<int>`, `Task<long>`, `Task<string?>`, ... | A scalar: the first column of the first row (`SELECT COUNT(*) ...`, `OUTPUT INSERTED.Id`). |
| `Task<int>` on SQL that returns no rows | The number of rows the last INSERT, UPDATE, DELETE or MERGE changed. It works under `SET NOCOUNT ON`. |
| `Task` | Runs the SQL, returns nothing. |
| `SqlSource<T>` | Runs nothing: a base query that [OData](odata.md) composes around (see below). |

`Task<int>` is a row count only when the statement that runs last modifies data: `PRINT`, `SET`, `COMMIT` and the
end of a `TRY` block reset the count, so SQL that ends with one is an error (OMSQL002), not a silent 0.

### Base queries for OData (`SqlSource<T>`)

A method that returns `SqlSource<T>` is the base query of an [OData](odata.md) entity set. It describes its query without running it, so it is synchronous: it takes the
provider's session (`SqlServerSession` or `PostgresSession`, not `ISqlSession`, because the SQL dialect is fixed at
build time), then the SQL's parameters, and no `CancellationToken`. OData wraps the query as a derived table
(`SELECT … FROM (<base>) AS q WHERE … ORDER BY …`), so the build checks more than for other methods:

- the SQL is a single `SELECT` (OMSQL023). On SQL Server that includes all of its text: the base is cut where the T-SQL
  parser ends the query, and the parser ends it before a trailing `FOR SYSTEM_TIME` of a table without an alias
  (`FROM dbo.orders FOR SYSTEM_TIME ALL`), so anything but whitespace, comments and `;` after the query is OMSQL023.
  Give that table an alias (`FOR SYSTEM_TIME ALL AS o`), or move it into a CTE or a derived table;
- its top level has no `ORDER BY`, `TOP`, `OFFSET`/`FETCH`, `INTO`, `FOR` or `OPTION` (PostgreSQL: `ORDER BY`,
  `LIMIT`, `OFFSET`, `FETCH`, `INTO`) (OMSQL024); inside a subquery or a CTE they are fine;
- every column has a unique name (OMSQL009, OMSQL019) and is listed: no `*` (OMSQL008).

Its columns bind to `T`'s members by the same name rules as rows (OMSQL010, OMSQL011, OMSQL012), but the members are
`T`'s OData members, as the OData generator reads them: every public instance property with a public getter, own and
inherited, computed ones included, without `[ODataIgnore]` or `[JsonIgnore]`. `T` is never constructed (OData writes
each row as JSON), so setters and constructors don't matter; a computed member (`public string Display => …`) needs a
column the query computes (`first || ' ' || last AS display`). `[SqlIgnore]` doesn't leave a member out here: it is
error OMSQL025; use `[ODataIgnore]`. A member typed as an `[ODataEntity]`, or a collection of one (`List<OrderLineDto>`,
`CustomerDto`), is a navigation: it binds to no column, and OData fills it from the entity set mapped for its type. On
SQL Server a `WITH` list is moved before the composed `SELECT`, because SQL Server can't nest a CTE in a derived table,
and its CTEs get a prefix of their own (`oa1a2b3c4d_priced`; an unaliased reference keeps the old name as its alias), so
several bases' lists share a statement and none hides a table another base names. SQL Server matches a table name to a
CTE under the database's collation, which may equate names that look different (`æ` and `ae`, katakana and hiragana,
`order_lɪnes` and `order_lines`, `ssz` and `szsz` in Hungarian), so the build doesn't guess. In a base query with a
`WITH`:

- give every table its schema (`dbo.orders`); a schema-qualified name never refers to a CTE, unless its last part
  starts with `#` (below);
- spell a CTE reference exactly as the CTE is named (only trailing spaces may differ). It is renamed with the CTE where
  SQL Server binds it: in the query, in a later CTE, or in the CTE itself;
- any other table name without a schema is error OMSQL026, wherever it is: `FROM`, `JOIN`, `APPLY`, a subquery, a CTE,
  or a one-part table-valued function (`fn(1)`; built-in rowset functions such as `STRING_SPLIT` and `OPENJSON` take no
  schema and are fine);
- don't start a CTE's name with `#`, and read temporary tables only in a base query without a `WITH`. SQL Server ignores
  the server, database and schema in front of a name that starts with `#`, so `tempdb..#x`, `dbo.#x` and `.#x` refer
  to a CTE named `#x`, and after the renaming such a reference would read a temporary table (a global `##x` may be
  another session's). A CTE whose name starts with `#`, and a table name whose last part does (`#t`, `tempdb..#t`,
  `dbo.##t`), are error OMSQL026;
- two CTEs whose names differ only in case are error OMSQL028, and a CTE name over 117 characters is OMSQL027.

A column read through a CTE or a derived table has no store type at build time. On PostgreSQL the columns come from
`oam sql prepare`, as for any query; until a source is described it builds with OMSQL021, and calling it throws
`InvalidOperationException` (its entity set answers 500).

```csharp
[Sql("""
    SELECT o.Id, o.Number, o.Total, c.Name AS CustomerName
    FROM dbo.Orders AS o JOIN dbo.Customers AS c ON c.Id = o.CustomerId
    WHERE o.TenantId = @tenantId
    """)]
public static partial SqlSource<OrderDto> Orders(SqlServerSession session, int tenantId);

// SQL Server, with a WITH: the tables carry their schema, and the CTE is referenced exactly as it is named.
[Sql("""
    WITH recent AS (SELECT o.Id, o.Number, o.Total, o.CustomerId FROM dbo.Orders AS o WHERE o.TenantId = @tenantId)
    SELECT r.Id, r.Number, r.Total, c.Name AS CustomerName
    FROM recent AS r JOIN dbo.Customers AS c ON c.Id = r.CustomerId
    """)]
public static partial SqlSource<OrderDto> RecentOrders(SqlServerSession session, int tenantId);
```

Result types of the other methods are classes with settable properties or positional records (`[SqlIgnore]` on a member, or on a record's constructor parameter, leaves it out). For SQL written in code, readers check the result's column names once per result set and then read by position; a procedure's result is matched to members by name. The generated code follows your
project's nullable context, with or without nullable reference types.

## Parameters

- **Strings and binary values** take the size of their column, but a longer value is sent with a wider size instead
  of being cut: SqlClient silently sends only the first `Size` characters, so a too-long key would otherwise match
  its truncated prefix.
- **`[SqlParam("varchar(50)")]`** sets a type the generator can't infer, or overrides one. The schema check warns when
  an override disagrees with what SQL Server infers.
- **`LIKE`** on a `char`/`nchar` column sends the pattern as `varchar`/`nvarchar`: padded to the column width, a
  pattern would match nothing.
- **Table-valued parameters**: `[SqlParam("dbo.IntList", IsTableType = true)] IEnumerable<int> ids` sends a list as a
  table type (`int`, `long` and `Guid` lists; anything else as `IEnumerable<SqlDataRecord>`, built with `SqlServerTvp`).
  An empty list is fine.

```csharp
[Sql("SELECT i.ItemId, i.Sku FROM dbo.Item AS i JOIN @ids AS x ON x.Value = i.ItemId ORDER BY i.ItemId;")]
public static partial Task<IReadOnlyList<IdSku>> ItemsInAsync(this ISqlSession session,
    [SqlParam("dbo.IntList", IsTableType = true)] IEnumerable<int> ids, CancellationToken cancellationToken);
```

## Writes and optimistic concurrency

`OUTPUT` returns values from a write: the new identity of an insert, or the new `rowversion` of an update. With a
`rowversion` column this gives compare-and-set: the update applies only when the row is unchanged since it was read,
and returns null otherwise.

```csharp
[Sql("UPDATE dbo.Item SET Price = @price OUTPUT INSERTED.RV WHERE ItemId = @id AND RV = @rv;")]
public static partial Task<byte[]?> SetPriceAsync(this ISqlSession session, decimal price, int id, byte[] rv, CancellationToken cancellationToken);

var newVersion = await session.SetPriceAsync(25.00m, item.ItemId, item.RV, cancellationToken);
if (newVersion is null)
{
    // Someone else changed the row: reload it and let the user decide.
}
```

SQL Server refuses a plain `OUTPUT` clause on a table with triggers. The generator therefore routes every `OUTPUT`
whose column types it knows through a table variable (`OUTPUT ... INTO @t; SELECT ... FROM @t`), so the same SQL
works with and without triggers.

Several statements in one method run as one batch. Use a transaction for atomicity:

```csharp
await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);
var tx = new SqlServerSession(connection, transaction);
await tx.SetPriceAsync(25.00m, id, rv, cancellationToken);
await transaction.CommitAsync(cancellationToken);
```

## Stored procedures and temp tables

`EXEC dbo.ItemTotals @itemId = @id;` runs a procedure. The generator doesn't read procedure definitions, so each
parameter needs its type (`[SqlParam("int")] int id`), and the result columns are mapped by name and checked when the
method runs: a column the type expects but the procedure doesn't return throws `ShapeMismatchException` (no silent
default). The schema checks compare the procedure's result with the type before that happens.

Write the result type with `oam sql proc-template --procedure dbo.Proc`. SQL Server can't describe a procedure that
uses temp tables without running it; `--run-on-fixture` runs it, rolled back, on a database that carries the
[fixture marker](#the-fixture-marker).

## SQL built at runtime

For SQL assembled at runtime (dynamic filters, sort columns), build the command yourself and let a `[SqlReader]`
method map the rows. The columns are checked by name when it runs.

```csharp
[SqlReader]
public static partial Task<IReadOnlyList<IdSku>> ReadIdSkusAsync(DbCommand command, CancellationToken cancellationToken);

var command = session.CreateCommand($"SELECT ItemId, Sku FROM dbo.Item WHERE {filter} ORDER BY ItemId;");
command.Parameters.Add(SqlServerParameters.VarChar("@sku", sku, 20));
var rows = await ItemQueries.ReadIdSkusAsync(command, cancellationToken);
```

`SqlServerParameters` creates typed parameters (`VarChar`, `NVarChar`, `Int`, `Decimal`, `DateTime2`, `RowVersion`,
`Structured`, ...) with the same size handling as generated code. Never concatenate values into SQL text.

## Retries

`SqlServerTransientErrors.IsTransient(exception)` classifies SQL Server errors that are safe to retry (deadlock
victim, timeouts, Azure SQL throttling, failover). Use it with a resilience library, for example Polly:

```csharp
var pipeline = new ResiliencePipelineBuilder()
    .AddRetry(new RetryStrategyOptions { ShouldHandle = new PredicateBuilder().Handle<Exception>(SqlServerTransientErrors.IsTransient) })
    .Build();

var item = await pipeline.ExecuteAsync(async ct => await session.FindAsync(sku, ct), cancellationToken);
```

Retry a write only when it is idempotent or runs in a transaction that is retried as a whole.

## Schema checks

The build checks queries against the metadata; the schema checks check the metadata and the queries against a real
database, so a migration that changes a column type fails a test instead of production. Every query the generator
compiles is recorded in the assembly (`[assembly: SqlQuery(...)]`) with its parameters and result columns.

`OpenAutoMapper.Sql.Testing` runs one check per query and per metadata table:

```csharp
using OpenAutoMapper.Sql.Schema;
using OpenAutoMapper.Sql.SqlServer;
using OpenAutoMapper.Sql.Testing;

public sealed class SchemaTests
{
    public static IEnumerable<object[]> Queries =>
        QueryRegistry.Names(typeof(ItemQueries).Assembly).Select(n => new object[] { n });

    public static IEnumerable<object[]> Tables =>
        MetadataRegistry.Names(typeof(ItemQueries).Assembly).Select(n => new object[] { n });

    [Theory, MemberData(nameof(Queries))]
    public async Task Query_matches_the_database(string name)
    {
        await using var connection = await TestDatabase.OpenAsync();
        var verifier = new SchemaVerifier(new SqlServerSchemaDescriber(new SqlServerSession(connection)));
        (await verifier.VerifyAsync(QueryRegistry.Get(typeof(ItemQueries).Assembly, name))).ThrowIfFailed();
    }

    [Theory, MemberData(nameof(Tables))]
    public async Task Table_matches_the_database(string name)
    {
        await using var connection = await TestDatabase.OpenAsync();
        var verifier = new SchemaVerifier(new SqlServerSchemaDescriber(new SqlServerSession(connection)));
        (await verifier.VerifyAsync(MetadataRegistry.Get(typeof(ItemQueries).Assembly, name))).ThrowIfFailed();
    }
}
```

A query check compares result columns by name, their types and nullability (an error where the build relied on a
column being NOT NULL), and the parameter types SQL Server infers (a `varchar` parameter where it expects `nvarchar`
fails). A table check compares every metadata column's type and nullability. A login without permission to run a
statement gets an inconclusive report rather than a failure.

`oam sql verify --project <project>` runs the same checks from the command line or a pipeline, without a test project.

### The fixture marker

SQL Server describes most queries without running them (`sp_describe_first_result_set`). It can't describe a batch
that uses temp tables, some branches, or dynamic SQL. Those are run with NULL parameters inside a transaction that is
rolled back, and only on a database marked as a disposable fixture:

```sql
EXEC sys.sp_addextendedproperty @name = N'oam.fixture', @value = 1;
```

Elsewhere they are reported as not checked. Never mark a database that holds data you need.

## Native AOT

Generated code uses no reflection and no runtime code generation, so it publishes with `PublishAot=true` and trimming.
Set `InvariantGlobalization=false`. Microsoft.Data.SqlClient 8.x itself reports a few trim/AOT warnings in its
authentication-provider bootstrap and in System.Configuration.ConfigurationManager; SQL authentication works despite
them. The repository's SQL sample is published with Native AOT and run against SQL Server in CI.

## Limitations

- One result set per method (`OMSQL014`); split multi-result batches.
- No `SELECT *` (`OMSQL008`): list the columns, so the build can check them.
- Generic methods and methods in generic types aren't supported.
- The SQL must be a string literal on the attribute (`OMSQL020`); for SQL built at runtime use `[SqlReader]`.
- Procedure results are checked at runtime and by the schema checks, not at build time.

## Sample

[`samples/OpenAutoMapper.Samples.Sql`](https://github.com/ivahno/openmapper/tree/main/samples/OpenAutoMapper.Samples.Sql)
uses metadata and records written by `oam sql scaffold`, a procedure result type from `oam sql proc-template`,
table-valued parameters, compare-and-set on a table with a trigger, and a `[SqlReader]`, and is published with Native
AOT and run against SQL Server in CI.
