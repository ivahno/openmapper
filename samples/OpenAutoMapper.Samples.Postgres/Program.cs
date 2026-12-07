using System.Globalization;
using Npgsql;
using NpgsqlTypes;
using OpenAutoMapper.Samples.Postgres;
using OpenAutoMapper.Sql.Postgres;

var connectionString = Environment.GetEnvironmentVariable("OAM_SAMPLE_PG")
    ?? throw new InvalidOperationException("Set OAM_SAMPLE_PG to a PostgreSQL connection string (Database = the sample database).");
var ct = CancellationToken.None;

await using var dataSource = NpgsqlDataSource.Create(connectionString);
await using var connection = await dataSource.OpenConnectionAsync(ct);
var session = new PostgresSession(connection);

Line("Items:");
foreach (var item in await session.ItemsAsync(ct))
{
    Line($"  {item.ItemId} {item.Sku} {item.Name ?? "-"} {item.Price} tags [{string.Join(",", item.Tags)}] attrs {item.Attrs ?? "-"} grade {item.Grade} shipped {(item.ShippedOn?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "-")} external {(item.ExternalId?.ToString() ?? "-")} photo {(item.Photo is null ? "-" : item.Photo.Length + " bytes")} created in UTC {item.CreatedAt.Offset == TimeSpan.Zero}");
}

Line($"Notes of items [1, 3]: {string.Join(", ", (await session.NotesAsync([1, 3], ct)).Select(n => $"{n.ItemId}: {n.Body}"))}");
Line($"Notes per item (left join): {string.Join(", ", (await session.ItemNotesAsync(ct)).Select(n => $"{n.Sku} {n.Name ?? "-"} {n.Notes}"))}");
Line($"Tagged kitchen: {await session.CountTaggedAsync(["kitchen"], ct)}");
Line($"Color of SKU-1 (jsonb ->>): {await session.ColorAsync("SKU-1", ct)}");

var command = (NpgsqlCommand)session.CreateCommand("select item_id, sku from shop.item where price > @min order by item_id");
command.Parameters.Add(new NpgsqlParameter<decimal>("min", NpgsqlDbType.Numeric) { TypedValue = 20m });
Line($"Reader over SQL built at runtime: {string.Join(", ", (await Queries.ReadIdSkusAsync(command, ct)).Select(r => r.Sku))}");

// Writes, in one transaction that is rolled back: the sample can run again and print the same.
await using (var transaction = await connection.BeginTransactionAsync(ct))
{
    var tx = new PostgresSession(connection, transaction);
    var read = await tx.VersionAsync("SKU-2", ct);
    var fresh = await tx.SetPriceAsync(11.00m, read!.ItemId, read.Version, ct);
    var stale = await tx.SetPriceAsync(12.00m, read.ItemId, read.Version, ct);
    Line($"Compare-and-set on xmin: fresh {(fresh is null ? "?" : "updated")}, stale {(stale is null ? "conflict" : "?")}");

    var first = await tx.UpsertAsync("SKU-NEW", "New", 1.50m, ["new"], "{\"color\": \"green\"}", ct);
    var again = await tx.UpsertAsync("SKU-NEW", "New", 2.50m, ["new"], null, ct);
    Line($"Upsert (on conflict): same row {first == again}, color {await tx.ColorAsync("SKU-NEW", ct)}");
    Line($"Deleted notes of item 1: {await tx.DeleteNotesAsync(1, ct)}");
    await transaction.RollbackAsync(ct);
}

Line($"After rollback, notes per item: {string.Join(", ", (await session.ItemNotesAsync(ct)).Select(n => $"{n.Sku} {n.Notes}"))}");
return 0;

static void Line(string text) => Console.WriteLine(text);
