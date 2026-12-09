# OpenAutoMapper.Sql.Postgres

PostgreSQL provider for [OpenAutoMapper.Sql](https://www.nuget.org/packages/OpenAutoMapper.Sql): build-time SQL
mapping over Npgsql, without an ORM and without runtime reflection (Native AOT).

The package carries the SQL generator. It doesn't parse SQL: `oam sql prepare` asks PostgreSQL to describe each
`[Sql]` query (without running it) and writes the answer into your project. The build then checks every result
column against the row type (names, types, NOT NULL) and writes plain ADO.NET code with typed `NpgsqlParameter<T>`
parameters. Whatever PostgreSQL accepts is supported: CTEs, `ON CONFLICT`, `RETURNING`, `LATERAL`, jsonb, arrays,
full-text search. A query that isn't described yet still works, mapped by name and checked when it runs (warning
OMSQL021); only an OData base query (a method returning `SqlSource<T>`) throws until it is described, so its entity set
answers 500.

```sh
dotnet add package OpenAutoMapper.Sql.Postgres
dotnet tool install -g OpenAutoMapper.Cli
oam sql prepare --project . --connection-env MY_PG     # describe every [Sql] query into SqlDescriptions.cs
```

```csharp
using Npgsql;
using OpenAutoMapper.Sql;
using OpenAutoMapper.Sql.Postgres;

public static partial class ItemQueries
{
    [Sql("select item_id, sku, price from shop.item where sku = @sku")]
    public static partial Task<Item?> FindAsync(this ISqlSession session, string sku, CancellationToken cancellationToken);

    [Sql("select item_id, sku, price from shop.item where item_id = any(@ids) order by item_id")]
    public static partial Task<IReadOnlyList<Item>> ManyAsync(this ISqlSession session, long[] ids, CancellationToken cancellationToken);

    // Compare-and-set on xmin: null when the row changed since it was read.
    [Sql("update shop.item set price = @price where item_id = @id and xmin = @version returning xmin")]
    public static partial Task<uint?> SetPriceAsync(this ISqlSession session, decimal price, long id, uint version, CancellationToken cancellationToken);
}

await using var dataSource = NpgsqlDataSource.Create(connectionString);
var item = await dataSource.WithSessionAsync((session, ct) => session.FindAsync("SKU-1", ct), cancellationToken);
// Or over an existing open connection / transaction:
// var item = await connection.AsSession(transaction).FindAsync("SKU-1", cancellationToken);
```

Also in the package: `PostgresSchemaDescriber`, for the schema checks in OpenAutoMapper.Sql.Testing and for `oam`.
Retries: `NpgsqlException.IsTransient`, around the whole unit of work.

Documentation: https://ivahno.github.io/openmapper/postgres.html
