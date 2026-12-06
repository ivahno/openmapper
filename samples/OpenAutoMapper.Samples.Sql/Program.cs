using System.Globalization;
using Microsoft.Data.SqlClient;
using OpenAutoMapper.Samples.Sql;
using OpenAutoMapper.Sql.SqlServer;

var connectionString = Environment.GetEnvironmentVariable("OAM_SAMPLE_CONNECTION")
    ?? throw new InvalidOperationException("Set OAM_SAMPLE_CONNECTION to a SQL Server connection string (Initial Catalog = the sample database).");
var ct = CancellationToken.None;

if (args is ["setup"])
{
    await Setup.RunAsync(connectionString, ct);
    return 0;
}

await using var connection = new SqlConnection(connectionString);
await connection.OpenAsync(ct);
var session = new SqlServerSession(connection);

Line($"Items:");
foreach (var item in await session.ItemsAsync(ct))
{
    Line($"  {item.ItemId} {item.Sku} {item.Name ?? "-"} {item.Price} weight {(item.Weight?.ToString(CultureInfo.InvariantCulture) ?? "-")} created {item.CreatedAt:O} shipped {(item.ShippedOn?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "-")} synced {(item.SyncedAt?.ToString("O", CultureInfo.InvariantCulture) ?? "-")} active {item.IsActive} external {(item.ExternalId?.ToString() ?? "-")} rv {item.RV.Length} bytes");
}

Line($"Warehouses: {string.Join(", ", (await session.WarehousesAsync(ct)).Select(w => $"{w.WarehouseCode} {w.DisplayName} ({w.RegionCode})"))}");
Line($"Active items: {await session.CountItemsAsync(true, ct)}");
Line($"Items in [2, 1, 99]: {Ids(await session.ItemsInAsync([2, 1, 99], ct))}");
Line($"Items in []: {Ids(await session.ItemsInAsync([], ct))}");
Line($"Items in 1..20000: {Ids(await session.ItemsInAsync(Enumerable.Range(1, 20_000), ct))}");
Line($"Totals (procedure with a temp table): {string.Join(", ", (await session.ItemTotalsAsync(ct)).OrderBy(t => t.Sku, StringComparer.Ordinal).Select(t => string.Create(CultureInfo.InvariantCulture, $"{t.Sku} {t.Total}")))}");

var filter = "IsActive = 1";
var command = session.CreateCommand($"SELECT Sku, ItemId FROM dbo.Item WHERE {filter} ORDER BY ItemId;");
Line($"Reader over SQL built at runtime ({filter}): {Ids(await Queries.ReadIdSkusAsync(command, ct))}");

// Writes, all in one transaction that is rolled back: the sample can run again and print the same.
await using (var transaction = (SqlTransaction)await connection.BeginTransactionAsync(ct))
{
    var tx = new SqlServerSession(connection, transaction);

    var version = await tx.ShipmentVersionAsync("SHP-2026-000001", ct);
    var fresh = await tx.SetQuantityAsync("SHP-2026-000001", 5, version!, ct);
    var stale = await tx.SetQuantityAsync("SHP-2026-000001", 6, version!, ct);
    Line($"Compare-and-set: fresh {(fresh is { Length: 8 } ? "updated" : "?")}, stale {(stale is null ? "conflict" : "?")}");

    var audits = await tx.AuditCountAsync(1, ct);
    var itemVersion = await tx.ItemVersionAsync(1, ct);
    var repriced = await tx.SetPriceAsync(25.00m, 1, itemVersion!, ct);
    Line($"Compare-and-set on a table with a trigger: {(repriced is { Length: 8 } ? "updated" : "?")}, audit rows +{await tx.AuditCountAsync(1, ct) - audits}");

    Line($"Label in a Cyrillic collation, through OUTPUT: {await tx.TouchLabelAsync(1, ct)}");
    Line($"Upsert: existing {await tx.UpsertShipmentAsync("SHP-2026-000001", 1, 7, ct)} row(s), new {await tx.UpsertShipmentAsync("SHP-2026-000099", 2, 1, ct)} row(s)");

    var created = new DateTime(2026, 3, 1, 1, 2, 3).AddTicks(1_234_567);
    var id = await tx.AddItemAsync("SKU-SAMPLE", "WH-NORTH", 9.99m, created, true, ct);
    var back = await tx.CreatedAtAsync(id, ct);
    Line($"Inserted item {(id > 2 ? "got a new identity" : "?")}; datetime2 {back:O} {(back == created ? "round-trips exactly" : "CHANGED")}");

    await transaction.RollbackAsync(ct);
}

Line($"Done; all writes rolled back.");
return 0;

static string Ids(IReadOnlyList<IdSku> rows) => rows.Count == 0 ? "none" : string.Join(", ", rows.Select(r => string.Create(CultureInfo.InvariantCulture, $"{r.ItemId} {r.Sku}")));

static void Line(FormattableString text) => Console.WriteLine(text.ToString(CultureInfo.InvariantCulture));
