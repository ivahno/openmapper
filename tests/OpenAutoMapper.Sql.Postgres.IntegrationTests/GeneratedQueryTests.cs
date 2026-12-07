using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Npgsql;
using OpenAutoMapper.Sql.Postgres.IntegrationTests.Data;
using OpenAutoMapper.Sql.Postgres.IntegrationTests.Fixture;
using Xunit;

namespace OpenAutoMapper.Sql.Postgres.IntegrationTests;

/// <summary>The generated methods against a real PostgreSQL: every write runs in a transaction that is rolled back.</summary>
[Collection(PostgresGroup.Name)]
public sealed class GeneratedQueryTests(PostgresFixture fixture)
{
    private static readonly CancellationToken None = CancellationToken.None;

    private async Task InTransaction(Func<PostgresSession, Task> test)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync(None);
        await using var transaction = await connection.BeginTransactionAsync(None);
        await test(new PostgresSession(connection, transaction));
        await transaction.RollbackAsync(None);
    }

    [PgFact]
    public async Task A_row_maps_snake_case_columns_and_every_type() => await InTransaction(async session =>
    {
        var item = await session.ItemBySkuAsync("SKU-1", None);

        item.Should().NotBeNull();
        item!.Sku.Should().Be("SKU-1");
        item.Name.Should().Be("Kettle");
        item.Price.Should().Be(25.00m);
        item.Tags.Should().Equal("kitchen", "steel");
        item.Attrs.Should().Contain("\"color\": \"red\"");
        item.Grade.Should().Be(Grade.Good);
        item.ShippedOn.Should().Be(new DateOnly(2026, 1, 15));
        item.ExternalId.Should().Be(Guid.Parse("a3b1c2d4-0000-4000-8000-000000000001"));
        item.Photo.Should().Equal(1, 2);
        item.CreatedAt.Offset.Should().Be(TimeSpan.Zero);
        (await session.ItemBySkuAsync("NOPE", None)).Should().BeNull();
    });

    [PgFact]
    public async Task Arrays_are_parameters() => await InTransaction(async session =>
    {
        (await session.ItemsByIdsAsync([3, 1, 99], None)).Select(i => i.Sku).Should().Equal("SKU-1", "SKU-3");
        (await session.ItemsByIdsAsync([], None)).Should().BeEmpty();
        (await session.CountTaggedAsync(["kitchen"], None)).Should().Be(2);
    });

    [PgFact]
    public async Task Inserts_return_keys_and_upserts_update() => await InTransaction(async session =>
    {
        var id = await session.InsertAsync("NEW-1", null, 3.25m, ["a"], "{\"color\": \"blue\"}", Grade.Best, null, Guid.NewGuid(), None);
        var inserted = await session.ItemBySkuAsync("NEW-1", None);
        inserted!.ItemId.Should().Be(id);
        inserted.Name.Should().BeNull();
        inserted.Grade.Should().Be(Grade.Best);
        (await session.ColorAsync("NEW-1", None)).Should().Be("blue");

        var first = await session.UpsertAsync("NEW-2", 1.00m, None);
        var second = await session.UpsertAsync("NEW-2", 2.00m, None);
        second!.ItemId.Should().Be(first!.ItemId);
        (await session.ItemBySkuAsync("NEW-2", None))!.Price.Should().Be(2.00m);
    });

    [PgFact]
    public async Task Xmin_gives_compare_and_set() => await InTransaction(async session =>
    {
        var read = await session.VersionAsync("SKU-2", None);

        var changed = await session.SetPriceAsync(11.00m, read!.ItemId, read.Version, None);
        changed.Should().NotBeNull("the row is unchanged since it was read");

        var stale = await session.SetPriceAsync(12.00m, read.ItemId, read.Version, None);
        stale.Should().BeNull("the version read before the first update is stale: a conflict, not an exception");
        (await session.ItemBySkuAsync("SKU-2", None))!.Price.Should().Be(11.00m);
    });

    [PgFact]
    public async Task Row_counts_scalars_and_a_DateTimeOffset_in_another_offset() => await InTransaction(async session =>
    {
        var at = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.FromHours(2));
        (await session.TouchAsync("SKU-3", at, None)).Should().Be(1);
        (await session.CreatedAtAsync("SKU-3", None)).Should().Be(at, "the same instant, stored in UTC");

        (await session.DeleteNotesAsync(1, None)).Should().Be(2);
        (await session.DeleteLikeAsync("SKU-", None)).Should().Be(3);
        await session.LockAsync("oam-test", None);
    });

    [PgFact]
    public async Task Nullability_follows_the_join() => await InTransaction(async session =>
    {
        (await session.NotesAsync(None)).Should().HaveCount(3);
        (await session.NotesOrNoneAsync(None)).Should().ContainSingle(n => n.Sku == "SKU-2" && n.Body == null);

        // body is NOT NULL in its table, but a LEFT JOIN makes it NULL for SKU-2: the strict member is checked when read.
        var act = () => session.NotesOrNoneStrictAsync(None);
        (await act.Should().ThrowAsync<UnexpectedNullException>()).Which.Column.Should().Be("Body");
    });

    [PgFact]
    public async Task Views_and_SQL_built_at_runtime() => await InTransaction(async session =>
    {
        (await session.SummariesAsync(None)).Select(s => (s.Sku, s.Notes)).Should().Equal(("SKU-1", 2L), ("SKU-2", 0L), ("SKU-3", 1L));

        var command = (NpgsqlCommand)session.CreateCommand("select item_id, sku from shop.item where price > @min order by item_id");
        command.Parameters.Add(new NpgsqlParameter<decimal>("min", NpgsqlTypes.NpgsqlDbType.Numeric) { TypedValue = 20m });
        (await Queries.ReadIdSkusAsync(command, None)).Select(r => r.Sku).Should().Equal("SKU-1", "SKU-3");
    });
}
