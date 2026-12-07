using OpenAutoMapper.Samples.Postgres.Data;
using OpenAutoMapper.Sql;

namespace OpenAutoMapper.Samples.Postgres;

/// <summary>A query result that isn't a table's row: an item with its notes' count.</summary>
public sealed record ItemNotes(string Sku, string? Name, long Notes);

public sealed record Versioned(long ItemId, uint Version);

public sealed class IdSku
{
    public long ItemId { get; set; }

    public string Sku { get; set; } = "";
}

public static partial class Queries
{
    // Item and Note are scaffolded row types: every column, snake_case mapped to PascalCase.
    [Sql("select item_id, sku, name, price, tags, attrs::text as attrs, grade, created_at, shipped_on, external_id, photo from shop.item order by item_id")]
    public static partial Task<IReadOnlyList<Item>> ItemsAsync(this ISqlSession session, CancellationToken cancellationToken);

    [Sql("select note_id, item_id, body, created_at from shop.note where item_id = any(@itemIds) order by body")]
    public static partial Task<IReadOnlyList<Note>> NotesAsync(this ISqlSession session, long[] itemIds, CancellationToken cancellationToken);

    [Sql("""
        select i.sku, i.name, count(n.note_id) as notes
        from shop.item i left join shop.note n on n.item_id = i.item_id
        group by i.sku, i.name
        order by i.sku
        """)]
    public static partial Task<IReadOnlyList<ItemNotes>> ItemNotesAsync(this ISqlSession session, CancellationToken cancellationToken);

    [Sql("select count(*)::int from shop.item where tags @> @tags")]
    public static partial Task<int> CountTaggedAsync(this ISqlSession session, string[] tags, CancellationToken cancellationToken);

    [Sql("select attrs ->> 'color' from shop.item where sku = @sku")]
    public static partial Task<string?> ColorAsync(this ISqlSession session, string sku, CancellationToken cancellationToken);

    [Sql("select item_id, xmin as version from shop.item where sku = @sku")]
    public static partial Task<Versioned?> VersionAsync(this ISqlSession session, string sku, CancellationToken cancellationToken);

    // Compare-and-set on xmin: null when the row changed since its version was read.
    [Sql("update shop.item set price = @price where item_id = @id and xmin = @version returning xmin")]
    public static partial Task<uint?> SetPriceAsync(this ISqlSession session, decimal price, long id, uint version, CancellationToken cancellationToken);

    [Sql("""
        insert into shop.item (sku, name, price, tags, attrs)
        values (@sku, @name, @price, @tags, @attrs)
        on conflict (sku) do update set price = excluded.price
        returning item_id
        """)]
    public static partial Task<long> UpsertAsync(this ISqlSession session, string sku, string? name, decimal price, string[] tags, [SqlParam("jsonb")] string? attrs, CancellationToken cancellationToken);

    [Sql("delete from shop.note where item_id = @itemId")]
    public static partial Task<int> DeleteNotesAsync(this ISqlSession session, long itemId, CancellationToken cancellationToken);

    // SQL built at runtime: the columns are checked by name when it runs.
    [SqlReader]
    public static partial Task<IReadOnlyList<IdSku>> ReadIdSkusAsync(System.Data.Common.DbCommand command, CancellationToken cancellationToken);
}
