# OpenAutoMapper.Sql.SqlServer

SQL Server provider for [OpenAutoMapper.Sql](https://www.nuget.org/packages/OpenAutoMapper.Sql): build-time SQL
mapping over Microsoft.Data.SqlClient, without an ORM and without runtime reflection (Native AOT).

The package carries the SQL generator. At build time it parses each `[Sql]` method's T-SQL, gives every parameter
the exact type of the column it is compared with or assigned to (a `varchar` key is sent as `varchar`, so the index
is seeked without an implicit conversion), checks the result columns against the row type and the table metadata,
and writes plain ADO.NET code.

```sh
dotnet add package OpenAutoMapper.Sql.SqlServer
dotnet tool install -g OpenAutoMapper.Cli
oam sql scaffold --connection-env MY_DB --output Data     # table metadata and row types
```

```csharp
using Microsoft.Data.SqlClient;
using OpenAutoMapper.Sql;
using OpenAutoMapper.Sql.SqlServer;

public static partial class ItemQueries
{
    [Sql("SELECT ItemId, Sku, Price FROM dbo.Item WHERE Sku = @sku;")]
    public static partial Task<Item?> FindAsync(this ISqlSession session, string sku, CancellationToken cancellationToken);

    // Compare-and-set: null when the row changed since it was read.
    [Sql("UPDATE dbo.Item SET Price = @price OUTPUT INSERTED.RV WHERE ItemId = @id AND RV = @rv;")]
    public static partial Task<byte[]?> SetPriceAsync(this ISqlSession session, decimal price, int id, byte[] rv, CancellationToken cancellationToken);
}

await using var connection = new SqlConnection(connectionString);
await connection.OpenAsync(cancellationToken);
var item = await new SqlServerSession(connection).FindAsync("SKU-1", cancellationToken);
```

Also in the package: `SqlServerParameters` (typed parameters for hand-written commands), `SqlServerTvp`
(table-valued list parameters), `SqlServerExecution.RowCountAsync`, `SqlServerTransientErrors` for retry policies,
and `SqlServerSchemaDescriber` for the schema checks in OpenAutoMapper.Sql.Testing.

Requirements: SQL Server (CI tests against SQL Server 2022); `InvariantGlobalization=false` (SqlClient needs culture data,
also under Native AOT). Microsoft.Data.SqlClient 7.1 on net8.0, 8.x on net10.0 and net11.0. The merged T-SQL parser
(Microsoft.SqlServer.TransactSql.ScriptDom, MIT) is listed in THIRD-PARTY-NOTICES.md.

- Guide: https://ivahno.github.io/openmapper/sql.html
- The `oam` tool: https://ivahno.github.io/openmapper/cli.html
