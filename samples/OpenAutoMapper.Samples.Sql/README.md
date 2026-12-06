# OpenAutoMapper.Samples.Sql

Build-time SQL mapping end to end, published with Native AOT. CI runs it against SQL Server on every push
(the `SQL AOT Sample` job).

- `Data/SqlMetadata.cs` and the records in `Data/` were written by `oam sql scaffold --records`;
  `Data/ItemTotalsWithTempResult.cs` by `oam sql proc-template --procedure dbo.ItemTotalsWithTemp --run-on-fixture`
  (the procedure uses a temp table, so SQL Server can't describe it without running it).
- `Queries.cs` declares `[Sql]` methods over those records; the SQL generator writes their bodies at build time and
  checks every query against the metadata.
- `Program.cs` reads and writes (all writes in one transaction that is rolled back) and prints the results;
  `expected-output.txt` is what it must print.

Run it against a disposable SQL Server (the setup drops and recreates the database named in the connection string):

```sh
export OAM_SAMPLE_CONNECTION="Server=localhost,1433;User Id=sa;Password=...;TrustServerCertificate=true;Initial Catalog=OamSample"
dotnet run --project samples/OpenAutoMapper.Samples.Sql -- setup     # schema + fixture marker
oam sql scaffold --verify-types --output samples/OpenAutoMapper.Samples.Sql/Data --connection-env OAM_SAMPLE_CONNECTION
oam sql verify --project samples/OpenAutoMapper.Samples.Sql --fixture --connection-env OAM_SAMPLE_CONNECTION
eng/sql-aot-sample.sh linux-x64                                      # publish with Native AOT, run, compare
```

Native AOT needs `InvariantGlobalization=false` (SqlClient needs culture data). SqlClient 8.x reports a few trim/AOT
warnings of its own (ADR 0001 F1); `eng/sql-aot-sample.sh` allows those and fails on any other.
