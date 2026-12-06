# OpenAutoMapper.Sql.Testing

Schema checks for [OpenAutoMapper.Sql](https://www.nuget.org/packages/OpenAutoMapper.Sql): compares with a real
database every query the SQL generator registered (result columns, their types and nullability, the parameter types
the database infers) and every table of the `[SqlColumn]` metadata the code was built with. Run it in your test suite
against a database built from your migrations, one test per query or table, in any test framework.

```csharp
using OpenAutoMapper.Sql.Schema;
using OpenAutoMapper.Sql.SqlServer;
using OpenAutoMapper.Sql.Testing;

public static IEnumerable<object[]> Queries =>
    QueryRegistry.Names(typeof(ItemQueries).Assembly).Select(n => new object[] { n });

[Theory, MemberData(nameof(Queries))]
public async Task Query_matches_the_database(string name)
{
    await using var connection = await OpenAsync();
    var verifier = new SchemaVerifier(new SqlServerSchemaDescriber(new SqlServerSession(connection)));
    (await verifier.VerifyAsync(QueryRegistry.Get(typeof(ItemQueries).Assembly, name))).ThrowIfFailed();
}
```

Tables work the same way with `MetadataRegistry.Names` and `MetadataRegistry.Get`. A query SQL Server can't describe
without running it (temp tables, dynamic SQL) is run with NULL parameters inside a rolled-back transaction, and only
on a database carrying the fixture marker (`oam.fixture = 1`); elsewhere it is reported as not checked. The same
checks run from the command line with `oam sql verify`.

- Guide: https://ivahno.github.io/openmapper/sql.html#schema-checks
