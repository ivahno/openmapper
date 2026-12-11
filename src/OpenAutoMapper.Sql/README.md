# OpenAutoMapper.Sql

Build-time SQL mapping for .NET without an ORM: you write the SQL, a source generator writes the ADO.NET code that
runs it and maps the rows. No runtime reflection, so it works under Native AOT.

This is the provider-neutral core: the `[Sql]`, `[SqlParam]`, `[SqlReader]` and table metadata attributes,
`ISqlSession`, and the execution helpers the generated code calls. Install it through a provider package, which also
carries the generator:

```sh
dotnet add package OpenAutoMapper.Sql.SqlServer
```

```csharp
using OpenAutoMapper.Sql;

public sealed record Item(int ItemId, string Sku, decimal Price);

public static partial class ItemQueries
{
    [Sql("SELECT ItemId, Sku, Price FROM dbo.Item WHERE Sku = @sku;")]
    public static partial Task<Item?> FindAsync(this ISqlSession session, string sku, CancellationToken cancellationToken);
}
```

The generator checks the SQL against table metadata (`[assembly: SqlColumn(...)]`, written by the `oam` tool) at build
time: parameter types come from the columns they are compared with, result columns must match the members of the
row type, and mistakes are build errors.

- Guide: https://ivahno.github.io/openmapper/sql.html
- The `oam` tool (scaffolding, schema checks): https://ivahno.github.io/openmapper/cli.html
- Diagnostics OMSQL001–OMSQL025: https://ivahno.github.io/openmapper/diagnostics.html
- `SqlSource<T>` base queries for OData: https://ivahno.github.io/openmapper/odata.html
