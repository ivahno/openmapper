using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Npgsql;
using OpenAutoMapper.Sql.Postgres.IntegrationTests.Data;
using OpenAutoMapper.Sql.Postgres.IntegrationTests.Fixture;
using Xunit;

namespace OpenAutoMapper.Sql.Postgres.IntegrationTests;

/// <summary>Lists (1.3.2 S5) against PostgreSQL: values as arrays, rows as jsonb read by jsonb_to_recordset.</summary>
[Collection(PostgresGroup.Name)]
[Trait("Category", "SqlIntegration")]
public sealed class JsonParameterTests(PostgresFixture fixture)
{
    private static readonly CancellationToken _none = CancellationToken.None;

    [PgFact]
    public async Task A_thousand_rows_insert_in_one_statement_inside_a_transaction_that_rolls_back_on_a_later_failure()
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync(_none);
        var before = await CountNotesAsync(connection, null);
        await using (var transaction = await connection.BeginTransactionAsync(_none))
        {
            var session = new PostgresSession(connection, transaction);
            (await session.AddNotesAsync(Enumerable.Range(1, 1_000).Select(i => new NewNote(1, $"bulk {i}")).ToList(), _none)).Should().Be(1_000);
            (await CountNotesAsync(connection, transaction)).Should().Be(before + 1_000);
            (await session.AddNotesAsync([], _none)).Should().Be(0, "an empty list is []");
            var failure = await Assert.ThrowsAsync<PostgresException>(() => session.AddNotesAsync([new NewNote(99_999, "no such item")], _none));
            failure.SqlState.Should().Be("23503", "the later statement violates the foreign key");
            await transaction.RollbackAsync(_none);
        }

        (await CountNotesAsync(connection, null)).Should().Be(before, "the transaction rolled the 1,000 rows back");
        await Assert.ThrowsAsync<ArgumentNullException>(() => new PostgresSession(connection).AddNotesAsync(null!, _none));
    }

    [PgFact]
    public async Task Values_round_trip_through_the_jsonb()
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync(_none);
        await using var transaction = await connection.BeginTransactionAsync(_none);
        var session = new PostgresSession(connection, transaction);
        var at = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc).AddTicks(1234560);
        var id = Guid.Parse("b4f1c8de-0000-4000-8000-0000000000ff");
        (await session.AddItemsAsync(
        [
            new("JV-1", "O'Brien \\ \"q\" é中", 9999999999.99m, at, new DateOnly(2026, 12, 31), id),
            new("JV-2", null, 0.01m, at, null, null),
        ], _none)).Should().Be(2);

        var first = await session.ItemBySkuAsync("JV-1", _none);
        first!.Name.Should().Be("O'Brien \\ \"q\" é中");
        first.Price.Should().Be(9999999999.99m);
        first.CreatedAt.UtcDateTime.Should().Be(at, "a DateTime into timestamptz is taken as UTC, to the microsecond");
        first.ShippedOn.Should().Be(new DateOnly(2026, 12, 31));
        first.ExternalId.Should().Be(id);
        var second = await session.ItemBySkuAsync("JV-2", _none);
        second!.Name.Should().BeNull();
        second.Price.Should().Be(0.01m);
        second.ShippedOn.Should().BeNull();
        second.ExternalId.Should().BeNull();
        await transaction.RollbackAsync(_none);
    }

    [PgFact]
    public async Task The_seven_kinds_of_values_are_arrays_for_any()
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync(_none);
        var session = new PostgresSession(connection);
        (await session.CountAnyAsync([], [], [], [], [], [], [], _none)).Should().Be(0);
        (await session.CountAnyAsync(["SKU-3"], [], [], [], [], [], [], _none)).Should().Be(1);
        (await session.CountAnyAsync([], [25.00m, 9.50m], [], [], [], [], [], _none)).Should().Be(2);
        (await session.CountAnyAsync([], [], [Guid.Parse("a3b1c2d4-0000-4000-8000-000000000001")], [], [], [], [], _none)).Should().Be(1);
        (await session.CountAnyAsync([], [], [], [new DateOnly(2026, 1, 15)], [], [], [], _none)).Should().Be(1);
        (await session.CountAnyAsync([], [], [], [], [2], [], [], _none)).Should().Be(1);
        (await session.CountAnyAsync([], [], [], [], [], [], new List<long> { 1, 3 }, _none)).Should().Be(2);
        var stamp = await ScalarAsync<DateTime>(connection, "select created_at from shop.item where sku = 'SKU-2'");
        var sameStamp = await ScalarAsync<long>(connection, "select count(*) from shop.item where created_at = (select created_at from shop.item where sku = 'SKU-2')");
        sameStamp.Should().BePositive();
        (await session.CountAnyAsync([], [], [], [], [], [DateTime.SpecifyKind(stamp, DateTimeKind.Utc)], [], _none)).Should().Be(sameStamp, "the seed rows share one insert's now()");
    }

    private static async Task<long> CountNotesAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction)
    {
        await using var command = new NpgsqlCommand("select count(*) from shop.note", connection, transaction);
        return (long)(await command.ExecuteScalarAsync(_none))!;
    }

    private static async Task<T> ScalarAsync<T>(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync(_none))!;
    }
}
