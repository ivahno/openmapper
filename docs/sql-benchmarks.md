---
layout: default
title: SQL Benchmarks
parent: SQL Mapping
nav_order: 2
---

# SQL Benchmarks

The same operations four ways against PostgreSQL: hand-written ADO.NET (the baseline), OpenAutoMapper.Sql, EF Core
with `AsNoTracking`, and EF Core with compiled queries. Every contender opens its connection from the same
`NpgsqlDataSource` pool per operation (EF Core through a pooled context factory over it); writes run in a transaction
that is rolled back. Memory is BenchmarkDotNet's `Allocated` column: bytes allocated per operation.

| Operation | Contender | Mean | Allocated | Time vs ADO.NET | Allocated vs ADO.NET |
|---|---|---:|---:|---:|---:|
| By key | ADO.NET | 614.8 μs | 2.98 KB | 1.00 | 1.00 |
| | **OpenAutoMapper.Sql** | 637.1 μs | 2.93 KB | 1.04 | 0.98 |
| | EF Core | 662.8 μs | 10.09 KB | 1.08 | 3.39 |
| | EF Core, compiled | 640.9 μs | 4.86 KB | 1.05 | 1.63 |
| Ten keys (`= any(@ids)`) | ADO.NET | 664.1 μs | 4.93 KB | 1.00 | 1.00 |
| | **OpenAutoMapper.Sql** | 669.4 μs | 4.87 KB | 1.01 | 0.99 |
| | EF Core | 737.5 μs | 14.08 KB | 1.11 | 2.85 |
| A page of 100 | ADO.NET | 1.022 ms | 20.63 KB | 1.00 | 1.00 |
| | **OpenAutoMapper.Sql** | 1.063 ms | 20.54 KB | 1.04 | 1.00 |
| | EF Core | 1.751 ms | 49.56 KB | 1.71 | 2.40 |
| | EF Core, compiled | 1.573 ms | 41.66 KB | 1.54 | 2.02 |
| Join, projected (30 rows) | ADO.NET | 760.0 μs | 7.95 KB | 1.00 | 1.00 |
| | **OpenAutoMapper.Sql** | 765.9 μs | 7.83 KB | 1.01 | 0.99 |
| | EF Core | 842.9 μs | 23.78 KB | 1.11 | 2.99 |
| Count (a scan of 10,000 rows) | ADO.NET | 1.793 ms | 2.66 KB | 1.00 | 1.00 |
| | **OpenAutoMapper.Sql** | 1.636 ms | 2.53 KB | 0.91 | 0.95 |
| | EF Core | 1.636 ms | 7.20 KB | 0.91 | 2.71 |
| Insert, returning the key | ADO.NET | 1,184.5 μs | 4.67 KB | 1.00 | 1.00 |
| | **OpenAutoMapper.Sql** | 1,173.9 μs | 3.88 KB | 0.99 | 0.83 |
| | EF Core (`SaveChanges`) | 3,640.4 μs | 21.87 KB | 3.07 | 4.68 |
| Compare-and-set on `xmin` (read, then update) | ADO.NET | 1.668 ms | 5.33 KB | 1.00 | 1.00 |
| | **OpenAutoMapper.Sql** | 1.670 ms | 4.49 KB | 1.00 | 0.84 |
| | EF Core (`ExecuteUpdate`) | 1.793 ms | 23.11 KB | 1.07 | 4.34 |

What it shows:

- **Allocations** are the robust result: OpenAutoMapper.Sql allocates what hand-written ADO.NET does, or less, and
  EF Core 1.6 to 4.7 times more, also with compiled queries.
- **Time** is dominated by the round trip to the database; OpenAutoMapper.Sql is within a few percent of hand-written
  code everywhere, EF Core 5 to 11 percent slower on reads, 1.5 to 1.7 times on the page of 100 (it materializes
  entities), 3 times on the insert (change tracking and `SaveChanges`).
- A single statement is sent with positional parameters (`$1`), rewritten at build time: on the lookup, positional
  parameters allocate 12% less than named ones (2.62 KB against 2.98 KB) because Npgsql doesn't rewrite the SQL on
  every call.

## Setup

PostgreSQL 18 in Docker on the same machine (an Apple M1 Max, macOS), .NET 10, Npgsql 10.0.4, EF Core 10.0.15 with
Npgsql.EntityFrameworkCore.PostgreSQL 10.0.4, BenchmarkDotNet 0.15.8 in process, 10,000 items and 30,000 notes. The
page, join, count and compare-and-set rows come from runs of their category alone: in one long run of every category,
Docker's virtual machine on macOS added scheduling noise of up to half a millisecond to some categories (the
allocations didn't change). Expect different absolute numbers on other machines; the ratios are what to compare.

Run them yourself (Docker and the .NET 10 SDK):

```sh
eng/sql-benchmarks.sh artifacts/sql-benchmarks                 # all
eng/sql-benchmarks.sh artifacts/sql-benchmarks -- --filter '*.Page_*'
```

The code is in
[`tests/OpenAutoMapper.Benchmarks.Sql`](https://github.com/ivahno/openmapper/tree/main/tests/OpenAutoMapper.Benchmarks.Sql).
